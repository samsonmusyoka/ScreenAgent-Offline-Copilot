using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public class SafetyGateException : Exception
{
    public bool IsRateLimit { get; }
    public bool IsKillSwitch { get; }
    public SafetyGateException(string message, bool isRateLimit = false, bool isKillSwitch = false) : base(message)
    {
        IsRateLimit = isRateLimit;
        IsKillSwitch = isKillSwitch;
    }
}

/// <summary>
/// Hard-coded safety gates: forced confirmations, per-60s rate limits, auto-type rate limits and the
/// kill switch. Rules in this class are not configurable from settings or by the LLM.
/// </summary>
public sealed class SafetyGuard : IDisposable
{
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private readonly IConfirmationProvider? _confirmation;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<RateEvent>> _events = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _killCts = new();

    public event Action? Killed;
    public bool DryRun => _settings.Current.DryRun;

    public SafetyGuard(SettingsService settings, IConfirmationProvider? confirmation, IAppLogger logger, TimeProvider? time = null)
    {
        _settings = settings;
        _confirmation = confirmation;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Cancels everything tied to the current kill generation within milliseconds.</summary>
    public void Kill()
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            old = _killCts;
            _killCts = new CancellationTokenSource();
        }
        try { old.Cancel(); } catch (ObjectDisposedException) { }
        old.Dispose();
        _logger.Log("WARN", "KILL SWITCH engaged: active plan, audio, transcription, auto-answer and auto-type aborted");
        try { Killed?.Invoke(); } catch (Exception ex) { _logger.Log("ERROR", "Kill handler failed", ex); }
    }

    public CancellationToken CreateLinkedToken(CancellationToken outer)
    {
        lock (_gate) return CancellationTokenSource.CreateLinkedTokenSource(outer, _killCts.Token).Token;
    }

    public static bool RequiresHardConfirmation(ActionSpec action)
    {
        if (action.Bool("confirm")) return true;
        if (PrimitiveTypes.HardConfirm.Contains(action.Type)) return true;
        if (action.Type.Equals("custom", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(action.Str("script"))) return true;
        if (action.Type.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            var op = (action.Str("action") ?? string.Empty).ToLowerInvariant();
            if (op is "lock" or "sleep" or "shutdown" or "restart" or "logoff") return true;
        }
        if (action.Type.Equals("file", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(action.Str("op"), "delete", StringComparison.OrdinalIgnoreCase)) return true;
        if (action.Type.Equals("autotype_execute", StringComparison.OrdinalIgnoreCase))
        {
            var surfaceType = action.Str("surfaceType") ?? string.Empty;
            if (surfaceType.Equals(SurfaceTypes.Terminal, StringComparison.OrdinalIgnoreCase) || action.Bool("terminal")) return true;
        }
        if (action.Type.Equals("schedule", StringComparison.OrdinalIgnoreCase) &&
            action.Actions().Any(RequiresHardConfirmation)) return true;
        return false;
    }

    public static ConfirmationRequest BuildConfirmation(ActionSpec action)
    {
        var preview = action.ToJson(indented: false);
        return new ConfirmationRequest
        {
            Title = "ScreenAgent — confirmation required",
            ActionType = action.Type,
            RiskLevel = "high",
            Message = $"This action is gated by SafetyGuard and needs your explicit approval:\n\n{action.Type}\n\n{TextUtils.TruncateChars(preview, 700)}",
            Preview = preview
        };
    }

    public async Task EnsurePlanConfirmedAsync(ActionPlan plan, CancellationToken ct)
    {
        if (DryRun) return;
        var hasRisky = plan.Actions.Any(ContainsRisky);
        if (!plan.RequiresConfirmation && !hasRisky) return;
        if (plan.RequiresConfirmation || plan.Actions.Any(a => a.Bool("confirm")))
        {
            var ok = await _confirmation!.ConfirmAsync(new ConfirmationRequest
            {
                Title = "Confirm plan",
                Message = $"Run this plan?\n\n{plan.Intent}\n\n{TextUtils.TruncateChars(plan.ToJson(), 1400)}",
                ActionType = "plan",
                RiskLevel = "medium",
                Preview = plan.ToJson()
            }, ct).ConfigureAwait(false);
            if (!ok) throw new SafetyGateException("User declined plan confirmation.");
            return;
        }
        // Nested hard gates are confirmed per action by CheckActionAsync.
    }

    private static bool ContainsRisky(ActionSpec action)
    {
        if (RequiresHardConfirmation(action)) return true;
        foreach (var child in action.Actions("actions").Concat(action.Actions("then")).Concat(action.Actions("else")).Concat(action.Actions("catch")).Concat(action.Actions("finally")))
            if (ContainsRisky(child)) return true;
        return false;
    }

    public async Task<bool> AskUserAsync(ConfirmationRequest request, CancellationToken ct) =>
        _confirmation is not null && await _confirmation.ConfirmAsync(request, ct).ConfigureAwait(false);

    public async Task CheckActionAsync(ActionSpec action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (DryRun) return;

        if (RequiresHardConfirmation(action))
        {
            if (_confirmation is null)
                throw new SafetyGateException($"Confirmation provider unavailable for gated action '{action.Type}'.");
            var ok = await _confirmation.ConfirmAsync(BuildConfirmation(action), ct).ConfigureAwait(false);
            if (!ok) throw new SafetyGateException($"User declined confirmation for '{action.Type}'.");
        }

        // Reserve rate-limit slots only after confirmation passed, so declined prompts do not consume quota.
        ReserveRate(action);
    }

    public void ReserveRate(ActionSpec action)
    {
        var limits = _settings.Current.RateLimits;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Prune(now);
            var type = action.Type.ToLowerInvariant();
            if (Count("total", now) >= limits.TotalPerMinute) throw Rate("total actions per 60s");
            Add("total", now);

            if (type is "click_at" or "click_text" or "click_vision" or "double_click")
            {
                if (Count("clicks", now) >= limits.ClicksPerMinute) throw Rate("clicks per 60s");
                Add("clicks", now);
            }
            if (type is "like" or "subscribe")
            {
                if (Count("likes", now) >= limits.LikesPerMinute) throw Rate("likes/subscribes per 60s");
                Add("likes", now);
            }
            if (type is "type_text" or "stealth_typing" or "comment" or "send_message")
            {
                var text = type == "comment" || type == "send_message" ? action.StrOrEmpty("text") : action.StrOrEmpty("text");
                var chars = text.Length;
                var used = (int)(_events.TryGetValue("chars", out var list) ? list.Where(e => now - e.At < TimeSpan.FromMinutes(1)).Sum(e => e.Tag) : 0);
                if (chars > 0 && used + chars > limits.TypedCharsPerMinute) throw Rate("typed characters per 60s");
                if (chars > 0) Add("chars", now, chars);
            }
            if (type == "execute_script")
            {
                if (Count("scripts", now) >= limits.ScriptsPerMinute) throw Rate("script executions per 60s");
                Add("scripts", now);
            }
            if (type is "execute_script" or "system" or "send_message" or "comment" or "share")
                _logger.Log("INFO", $"SafetyGuard reserved gated action '{action.Type}'");
        }
    }

    public void CheckAutoTypeRate(int perMinute, int perHour)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Prune(now);
            if (Count("autotype_minute", now, TimeSpan.FromMinutes(1)) >= Math.Max(1, perMinute))
                throw new SafetyGateException("Auto-type rate limit reached (per minute).", isRateLimit: true);
            if (Count("autotype_hour", now, TimeSpan.FromHours(1)) >= Math.Max(1, perHour))
                throw new SafetyGateException("Auto-type rate limit reached (per hour).", isRateLimit: true);
        }
    }

    public void RecordAutoType()
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Prune(now);
            Add("autotype_minute", now, 1, TimeSpan.FromMinutes(1));
            Add("autotype_hour", now, 1, TimeSpan.FromHours(1));
        }
    }

    public void CheckAutoSendRate(int autoSendsPerHour)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Prune(now);
            if (Count("autosend_hour", now, TimeSpan.FromHours(1)) >= Math.Max(1, autoSendsPerHour))
                throw new SafetyGateException("Auto-send rate limit reached (per hour).", isRateLimit: true);
        }
    }

    public void RecordAutoSend()
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Prune(now);
            Add("autosend_hour", now, 1, TimeSpan.FromHours(1));
        }
    }

    public int CountRecent(string bucket, TimeSpan window)
    {
        lock (_gate)
        {
            Prune(_time.GetUtcNow());
            return Count(bucket, _time.GetUtcNow(), window);
        }
    }

    public int AutoTypeLastMinute => CountRecent("autotype_minute", TimeSpan.FromMinutes(1));
    public int AutoTypeLastHour => CountRecent("autotype_hour", TimeSpan.FromHours(1));
    public int AutoSendsLastHour => CountRecent("autosend_hour", TimeSpan.FromHours(1));

    public void ResetRateCounters()
    {
        lock (_gate) _events.Clear();
    }

    private static SafetyGateException Rate(string what) =>
        new($"Rate limit reached: {what}.", isRateLimit: true);

    private int Count(string bucket, DateTimeOffset now, TimeSpan? window = null)
    {
        if (!_events.TryGetValue(bucket, out var list)) return 0;
        var span = window ?? TimeSpan.FromMinutes(1);
        return list.Count(e => now - e.At < span);
    }

    private void Add(string bucket, DateTimeOffset now, int tag = 0, TimeSpan? window = null)
    {
        if (!_events.TryGetValue(bucket, out var list)) _events[bucket] = list = new List<RateEvent>();
        list.Add(new RateEvent(now, tag));
    }

    private void Prune(DateTimeOffset now)
    {
        var cutoff = now - TimeSpan.FromHours(1.5);
        foreach (var key in _events.Keys.ToList())
        {
            _events[key].RemoveAll(e => e.At < cutoff);
            if (_events[key].Count == 0) _events.Remove(key);
        }
    }

    private readonly record struct RateEvent(DateTimeOffset At, int Tag);

    public void Dispose()
    {
        _killCts.Cancel();
        _killCts.Dispose();
    }
}
