using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public sealed class ScheduledJob
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public DateTime DueUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public ActionPlan Plan { get; set; } = new();
    public int? RepeatEverySeconds { get; set; }
    public DateTime? UntilUtc { get; set; }
    public string? Cron { get; set; }
    public string Status { get; set; } = "pending"; // pending | running | done | cancelled | failed
    public DateTime? LastRunUtc { get; set; }
    public string LastResult { get; set; } = string.Empty;
    public int RunCount { get; set; }
    public bool OneShot => !RepeatEverySeconds.HasValue && string.IsNullOrWhiteSpace(Cron);

    public string CountdownText(DateTime nowUtc)
    {
        if (Status != "pending") return Status;
        var delta = DueUtc - nowUtc;
        if (delta <= TimeSpan.Zero) return "due now";
        return delta.TotalHours >= 1 ? $"{(int)delta.TotalHours}h {delta.Minutes}m" : delta.TotalMinutes >= 1 ? $"{(int)delta.TotalMinutes}m {delta.Seconds}s" : $"{Math.Max(0, (int)delta.TotalSeconds)}s";
    }
}

/// <summary>In-process timer queue with persistence. Uses no Windows Task Scheduler entries.</summary>
public sealed class SchedulerService : IDisposable
{
    private const string Kind = "scheduler_job";
    private readonly DocumentStore _store;
    private readonly IAppLogger _logger;
    private readonly SafetyGuard? _safety;
    private readonly object _gate = new();
    private readonly List<ScheduledJob> _jobs = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Func<ScheduledJob, CancellationToken, Task>? _handler;
    private readonly SemaphoreSlim _persistGate = new(1, 1);

    public event Action? JobsChanged;
    public event Action<ScheduledJob, string>? JobExecuted;

    public SchedulerService(DocumentStore store, IAppLogger logger, SafetyGuard? safety = null)
    {
        _store = store;
        _logger = logger;
        _safety = safety;
        if (_safety is not null) _safety.Killed += () => CancelAll("Kill switch");
    }

    public async Task StartAsync(Func<ScheduledJob, CancellationToken, Task> handler, CancellationToken ct = default)
    {
        _handler = handler;
        if (_loop is not null) return;
        var persisted = await _store.ListAsync<ScheduledJob>(Kind, ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            _jobs.Clear();
            foreach (var job in persisted)
            {
                if (job.Status is "running") job.Status = "pending";
                if (job.Status == "pending" && job.DueUtc < now)
                {
                    if (job.OneShot) { /* overdue one-shots run once on startup */ }
                    else if (!string.IsNullOrWhiteSpace(job.Cron)) job.DueUtc = CronExpression.GetNextOccurrence(job.Cron!, now) ?? now.AddMinutes(1);
                    else if (job.RepeatEverySeconds is > 0)
                    {
                        var seconds = job.RepeatEverySeconds.Value;
                        while (job.DueUtc < now) job.DueUtc = job.DueUtc.AddSeconds(seconds);
                    }
                }
                _jobs.Add(job);
            }
        }
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunLoopAsync(_cts.Token));
        JobsChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try { if (_loop is not null) await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    public async Task<ScheduledJob> ScheduleAsync(ActionPlan plan, ScheduleSpec spec, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var job = new ScheduledJob
        {
            Title = string.IsNullOrWhiteSpace(plan.Intent) ? "Scheduled plan" : plan.Intent,
            Plan = plan,
            DueUtc = spec.ResolveDueUtc(now),
            RepeatEverySeconds = spec.Repeat?.EverySeconds is > 0 ? spec.Repeat!.EverySeconds : null,
            UntilUtc = spec.Repeat?.UntilUtc,
            Cron = string.IsNullOrWhiteSpace(spec.Cron) ? null : spec.Cron,
            Status = "pending"
        };
        lock (_gate) _jobs.Add(job);
        await PersistAsync(job, ct).ConfigureAwait(false);
        _logger.Log("INFO", $"Scheduled '{job.Title}' for {job.DueUtc:O}");
        JobsChanged?.Invoke();
        return job;
    }

    public async Task<ScheduledJob> ScheduleCronAsync(ActionPlan plan, string cron, DateTime? untilUtc = null, CancellationToken ct = default)
    {
        if (!CronExpression.IsValid(cron)) throw new FormatException("Invalid cron expression: " + cron);
        var spec = new ScheduleSpec { Cron = cron, Repeat = untilUtc.HasValue ? new RepeatSpec { UntilUtc = untilUtc } : null };
        return await ScheduleAsync(plan, spec, ct).ConfigureAwait(false);
    }

    public ScheduledJob? Get(string id)
    {
        lock (_gate) return _jobs.FirstOrDefault(j => j.Id == id);
    }

    public IReadOnlyList<ScheduledJob> GetJobs()
    {
        lock (_gate) return _jobs.OrderBy(j => j.Status == "pending" ? 0 : 1).ThenBy(j => j.DueUtc).Select(Clone).ToList();
    }

    public async Task<bool> CancelAsync(string id, CancellationToken ct = default)
    {
        ScheduledJob? job;
        lock (_gate)
        {
            job = _jobs.FirstOrDefault(j => j.Id == id);
            if (job is null || job.Status is "done" or "cancelled") return false;
            job.Status = "cancelled";
        }
        await PersistAsync(job, ct).ConfigureAwait(false);
        JobsChanged?.Invoke();
        return true;
    }

    /// <summary>Synchronous so the kill switch can drop pending schedules immediately.</summary>
    public int CancelAll(string reason)
    {
        List<ScheduledJob> changed;
        lock (_gate)
        {
            changed = _jobs.Where(j => j.Status is "pending" or "running").ToList();
            foreach (var job in changed)
            {
                job.Status = "cancelled";
                job.LastResult = reason;
            }
        }
        foreach (var job in changed) _ = PersistAsync(job, CancellationToken.None);
        if (changed.Count > 0) JobsChanged?.Invoke();
        return changed.Count;
    }

    public async Task ClearFinishedAsync()
    {
        List<ScheduledJob> removed;
        lock (_gate)
        {
            removed = _jobs.Where(j => j.Status is "done" or "cancelled" or "failed").ToList();
            foreach (var job in removed) _jobs.Remove(job);
        }
        foreach (var job in removed) await _store.DeleteAsync(Kind, job.Id).ConfigureAwait(false);
        JobsChanged?.Invoke();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            List<ScheduledJob> due;
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                due = _jobs.Where(j => j.Status == "pending" && j.DueUtc <= now).OrderBy(j => j.DueUtc).ToList();
                foreach (var job in due) job.Status = "running";
            }
            if (due.Count == 0) continue;
            JobsChanged?.Invoke();
            foreach (var job in due)
            {
                if (ct.IsCancellationRequested) return;
                var result = "OK";
                var failed = false;
                try
                {
                    if (_handler is null) throw new InvalidOperationException("No scheduled-job handler registered.");
                    using var linked = _safety is not null ? CancellationTokenSource.CreateLinkedTokenSource(ct, _safety.CreateLinkedToken(CancellationToken.None)) : CancellationTokenSource.CreateLinkedTokenSource(ct);
                    await _handler(job, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    failed = true;
                    result = "Cancelled";
                }
                catch (Exception ex)
                {
                    failed = true;
                    result = "Failed: " + ex.Message;
                    _logger.Log("ERROR", $"Scheduled job '{job.Title}' failed", ex);
                }
                await CompleteJobAsync(job, failed, result, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task CompleteJobAsync(ScheduledJob job, bool failed, string result, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            if (job.Status == "cancelled") return; // kill switch or user cancelled while running
            job.LastRunUtc = now;
            job.LastResult = result;
            job.RunCount++;
            if (failed)
            {
                job.Status = "failed";
            }
            else if (!string.IsNullOrWhiteSpace(job.Cron))
            {
                job.DueUtc = CronExpression.GetNextOccurrence(job.Cron!, now) ?? now.AddMinutes(1);
                job.Status = job.UntilUtc.HasValue && job.DueUtc > job.UntilUtc.Value ? "done" : "pending";
            }
            else if (job.RepeatEverySeconds is > 0)
            {
                var seconds = job.RepeatEverySeconds.Value;
                var next = job.DueUtc.AddSeconds(seconds);
                while (next <= now) next = next.AddSeconds(seconds);
                job.DueUtc = next;
                job.Status = job.UntilUtc.HasValue && next > job.UntilUtc.Value ? "done" : "pending";
            }
            else
            {
                job.Status = "done";
            }
        }
        await PersistAsync(job, ct).ConfigureAwait(false);
        JobExecuted?.Invoke(job, result);
        JobsChanged?.Invoke();
    }

    private async Task PersistAsync(ScheduledJob job, CancellationToken ct)
    {
        await _persistGate.WaitAsync(ct).ConfigureAwait(false);
        try { await _store.SaveAsync(Kind, job.Id, Clone(job), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { _persistGate.Release(); }
    }

    private static ScheduledJob Clone(ScheduledJob j)
    {
        var clone = (ScheduledJob)JsonDefaults.Clone(j)!;
        return clone;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _persistGate.Dispose();
    }
}
