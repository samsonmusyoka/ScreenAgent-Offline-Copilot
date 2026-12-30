using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;
using ScreenAgent.Core.Services;

namespace ScreenAgent.Core.Automation;

/// <summary>Executes validated ActionPlans with safety gates, retries, verification and full logging.</summary>
public sealed partial class ActionExecutor
{
    private readonly AgentContext _ctx;
    private readonly List<ActionExecutionRecord> _records = new();
    private readonly object _recordGate = new();
    private readonly AsyncLocal<ElementInfo?> _currentElement = new();

    public event Action<ActionExecutionRecord>? ActionExecuted;

    public ActionExecutor(AgentContext ctx) => _ctx = ctx;

    public IReadOnlyList<ActionExecutionRecord> Records
    {
        get { lock (_recordGate) return _records.ToList(); }
    }

    public async Task<PlannedExecutionResult> ExecutePlanAsync(ActionPlan plan, CancellationToken ct = default)
    {
        var result = new PlannedExecutionResult { DryRun = _ctx.Safety.DryRun };
        var linked = _ctx.Safety.CreateLinkedToken(ct);
        try
        {
            if (plan.Schedule is not null)
            {
                if (_ctx.Scheduler is null) return FailPlan(result, "Scheduler service is not available.");
                var deferred = new ActionPlan
                {
                    Intent = plan.Intent,
                    Explanation = plan.Explanation,
                    RequiresConfirmation = plan.RequiresConfirmation,
                    Actions = plan.Actions,
                    RuleBased = plan.RuleBased,
                    SourceText = plan.SourceText,
                    Schedule = null
                };
                var job = await _ctx.Scheduler.ScheduleAsync(deferred, plan.Schedule, linked).ConfigureAwait(false);
                result.Success = true;
                result.Summary = $"Scheduled '{job.Title}' for {job.DueUtc.ToLocalTime():g} (job {job.Id[..8]}).";
                return result;
            }

            if (_ctx.Safety.DryRun)
            {
                result.Success = true;
                result.Summary = $"DRY RUN — {plan.Actions.Count} action(s) resolved, nothing executed.";
                foreach (var action in plan.Actions)
                    Record(action, ActionResult.Ok(action, "DRY RUN: " + action.ToJson(false)), dryRun: true);
                return result;
            }

            await _ctx.Safety.EnsurePlanConfirmedAsync(plan, linked).ConfigureAwait(false);

            var allOk = true;
            foreach (var action in plan.Actions)
            {
                linked.ThrowIfCancellationRequested();
                var actionResult = await ExecuteActionAsync(action, linked).ConfigureAwait(false);
                result.Results.Add(actionResult);
                if (actionResult.Success) continue;

                allOk = false;
                if (string.Equals(action.OnFail, "skip", StringComparison.OrdinalIgnoreCase))
                {
                    _ctx.Logger.Log("WARN", $"Action {action.Type} failed and was skipped (onFail=skip): {actionResult.Message}");
                    allOk = true; // explicit skip keeps the plan going
                    continue;
                }
                if (string.Equals(action.OnFail, "ask_user", StringComparison.OrdinalIgnoreCase))
                {
                    var asked = await _ctx.Safety.AskUserAsync(new ConfirmationRequest
                    {
                        Title = "Action failed — ask user",
                        Message = $"'{action.Type}' failed: {actionResult.Message}\n\nTry the recovery agent loop for the original intent?",
                        ActionType = "ask_user",
                        RiskLevel = "medium",
                        Preview = plan.Intent
                    }, linked).ConfigureAwait(false);
                    if (asked)
                    {
                        var recovery = await ExecuteActionAsync(ActionSpec.Create("agent_loop", new { goal = $"Recover from failed action '{action.Type}' while completing: {plan.Intent}", maxSteps = 6, stopWhen = "" }), linked).ConfigureAwait(false);
                        result.Results.Add(recovery);
                        if (recovery.Success) { allOk = true; continue; }
                    }
                    break;
                }
                break;
            }
            result.Success = allOk;
            result.Summary = allOk
                ? $"Completed {result.Results.Count(r => !r.Skipped)} action(s)."
                : "Plan stopped after a failed action: " + result.Results.LastOrDefault(r => !r.Success)?.Message;
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            result.Success = false;
            result.Summary = "Aborted (kill switch or cancellation).";
            return result;
        }
        catch (SafetyGateException ex)
        {
            result.Success = false;
            result.Cancelled = ex.IsKillSwitch;
            result.Summary = ex.Message;
            return result;
        }
    }

    private static PlannedExecutionResult FailPlan(PlannedExecutionResult result, string message)
    {
        result.Success = false;
        result.Summary = message;
        return result;
    }

    public async Task<ActionResult> ExecuteActionAsync(ActionSpec action, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var maxAttempts = Math.Clamp(action.Retry?.MaxAttempts ?? 1, 1, 5);
        ActionResult? last = null;
        try
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (_ctx.Safety.DryRun)
                {
                    last = ActionResult.Ok(action, "DRY RUN: " + action.ToJson(false));
                    Record(action, last, dryRun: true);
                    return last;
                }

                await _ctx.Safety.CheckActionAsync(action, ct).ConfigureAwait(false);
                var attemptWatch = Stopwatch.StartNew();
                try
                {
                    last = await ExecuteCoreAsync(action, ct).ConfigureAwait(false);
                }
                catch (SafetyGateException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ActionResult.Fail(action, $"{ex.GetType().Name}: {ex.Message}", attemptWatch.ElapsedMilliseconds);
                    _ctx.Logger.Log("ERROR", $"Action {action.Type} threw", ex);
                }
                last.Attempts = attempt;
                last.DurationMs = attemptWatch.ElapsedMilliseconds;

                if (last.Success && action.Verify is not null)
                {
                    var verified = await VerifyAsync(action.Verify, ct).ConfigureAwait(false);
                    if (!verified)
                    {
                        last = ActionResult.Fail(action, "Verification failed after executing: " + action.Verify.VerifySummary(), last.DurationMs);
                        last.Attempts = attempt;
                    }
                }
                if (last.Success) break;
                if (attempt < maxAttempts)
                {
                    var backoff = Math.Clamp(action.Retry?.BackoffMs ?? 400, 50, 10000);
                    _ctx.Logger.Log("WARN", $"Retrying {action.Type} in {backoff} ms (attempt {attempt + 1}/{maxAttempts}): {last.Message}");
                    await Task.Delay(backoff, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            last = ActionResult.Fail(action, "Aborted by kill switch or cancellation.", sw.ElapsedMilliseconds);
        }
        catch (SafetyGateException ex)
        {
            last = ActionResult.Fail(action, ex.Message, sw.ElapsedMilliseconds);
        }
        last ??= ActionResult.Fail(action, "No result.", sw.ElapsedMilliseconds);
        if (last.DurationMs == 0) last.DurationMs = sw.ElapsedMilliseconds;
        Record(action, last, dryRun: false);
        return last;
    }

    private void Record(ActionSpec action, ActionResult result, bool dryRun)
    {
        var record = new ActionExecutionRecord
        {
            ActionId = action.Id,
            Type = action.Type,
            Target = PrimitiveTypes.TargetSummary(action),
            Success = result.Success,
            Message = result.Message,
            DurationMs = result.DurationMs,
            Attempts = result.Attempts,
            DryRun = dryRun
        };
        lock (_recordGate)
        {
            _records.Add(record);
            if (_records.Count > 5000) _records.RemoveRange(0, 1000);
        }
        _ctx.Logger.Log(dryRun ? "DRY-RUN" : result.Success ? "INFO" : "WARN",
            $"ACTION {action.Type} [{record.Target}] -> {(result.Success ? "OK" : "FAIL")} ({result.DurationMs} ms): {TextUtils.TruncateChars(result.Message, 200)}");
        try { ActionExecuted?.Invoke(record); } catch { }
    }

    private async Task<bool> VerifyAsync(VerificationSpec verify, CancellationToken ct)
    {
        var timeout = Math.Clamp(verify.TimeoutMs <= 0 ? 2500 : verify.TimeoutMs, 100, 30000);
        var deadline = DateTime.UtcNow.AddMilliseconds(timeout);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
            var ok = true;
            if (!string.IsNullOrWhiteSpace(verify.TextVisible))
                ok &= state.AllText.Contains(verify.TextVisible!, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(verify.ElementPresent))
                ok &= state.InteractiveElements.Any(e => e.Name.Contains(verify.ElementPresent!, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(verify.UrlContains))
                ok &= state.Url.Contains(verify.UrlContains!, StringComparison.OrdinalIgnoreCase);
            if (ok) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private async Task<ActionResult> ExecuteCoreAsync(ActionSpec a, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var type = a.Type.ToLowerInvariant();
        switch (type)
        {
            case "describe_screen":
            {
                var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Screen described.", sw.ElapsedMilliseconds, DescribeState(state));
            }
            case "read_screen":
            {
                var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
                var focus = state.FocusedElement;
                var text = (focus is null ? string.Empty : $"Focused {focus.Type}: {(string.IsNullOrWhiteSpace(focus.Name) ? "(unnamed)" : focus.Name)}. ") +
                           TextUtils.TruncateChars(state.VisibleText, 1400);
                if (string.IsNullOrWhiteSpace(text)) text = "The screen appears to be empty.";
                if (a.Bool("speak")) await SpeakAsync(text, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, a.Bool("speak") ? "Screen read aloud." : "Screen read.", sw.ElapsedMilliseconds, text);
            }
            case "ask_llm":
            {
                var question = a.StrOrEmpty("question");
                var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
                string answer;
                if (_ctx.Llm.IsConfigured)
                {
                    var reply = await _ctx.Llm.CompleteAsync("You are ScreenAgent, a precise desktop assistant. Answer using the supplied screen state. Do not invent facts that are not visible.", $"SCREEN:\n{DescribeState(state)}\n\nQUESTION: {question}\nAnswer concisely.", ct).ConfigureAwait(false);
                    answer = reply?.Trim() ?? string.Empty;
                }
                else
                {
                    var sentences = TextUtils.Sentences(state.VisibleText).Take(5).ToList();
                    answer = sentences.Count > 0
                        ? "Offline extractive answer (no LLM configured): " + string.Join(" ", sentences)
                        : "No LLM is configured and no readable screen text was found.";
                }
                if (string.IsNullOrWhiteSpace(answer)) answer = "The model returned no answer.";
                if (a.Bool("speak")) await SpeakAsync(answer, ct).ConfigureAwait(false);
                _ctx.LastAnswerText = answer;
                return ActionResult.Ok(a, "LLM answered.", sw.ElapsedMilliseconds, answer);
            }
            case "agent_loop":
            {
                if (_ctx.AgentLoop is null) return ActionResult.Fail(a, "Agent loop service is not available.", sw.ElapsedMilliseconds);
                var goal = a.StrOrEmpty("goal");
                var loop = await _ctx.AgentLoop.RunAsync(goal, a.Int("maxSteps") ?? 12, a.Str("stopWhen"), ct).ConfigureAwait(false);
                var res = loop.Success ? ActionResult.Ok(a, loop.Summary, sw.ElapsedMilliseconds, loop.Summary) : ActionResult.Fail(a, loop.Summary, sw.ElapsedMilliseconds);
                return res;
            }
            case "open_url":
            case "open_tab":
            {
                var url = a.StrOrEmpty("url");
                if (type == "open_tab")
                {
                    await _ctx.Input.PressKeyAsync("CTRL+T", ct).ConfigureAwait(false);
                    await Task.Delay(150, ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(url)) return ActionResult.Ok(a, "Opened a new tab.", sw.ElapsedMilliseconds);
                }
                if (string.IsNullOrWhiteSpace(url)) return ActionResult.Fail(a, "No URL supplied.", sw.ElapsedMilliseconds);
                if (!RegexUrl(url)) url = "https://" + url;
                var ok = await _ctx.Input.LaunchAsync(url, null, false, ct).ConfigureAwait(false);
                if (ok && type == "open_tab")
                {
                    await Task.Delay(450, ct).ConfigureAwait(false);
                    await _ctx.Input.PressKeyAsync("ENTER", ct).ConfigureAwait(false);
                }
                return ok ? ActionResult.Ok(a, "Opened " + url, sw.ElapsedMilliseconds) : ActionResult.Fail(a, "Could not open " + url, sw.ElapsedMilliseconds);
            }
            case "search":
            {
                var engine = (a.Str("engine") ?? "google").ToLowerInvariant();
                var query = a.StrOrEmpty("query");
                var url = engine switch
                {
                    "youtube" => "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query),
                    "x" or "twitter" => "https://x.com/search?q=" + Uri.EscapeDataString(query) + "&f=live",
                    "amazon" => "https://www.amazon.com/s?k=" + Uri.EscapeDataString(query),
                    "bing" => "https://www.bing.com/search?q=" + Uri.EscapeDataString(query),
                    _ => "https://www.google.com/search?q=" + Uri.EscapeDataString(query)
                };
                var ok = await _ctx.Input.LaunchAsync(url, null, false, ct).ConfigureAwait(false);
                return ok ? ActionResult.Ok(a, $"Searched {engine} for '{query}'.", sw.ElapsedMilliseconds, url) : ActionResult.Fail(a, "Could not open search URL.", sw.ElapsedMilliseconds);
            }
            case "navigate":
            {
                var history = (a.Str("history") ?? "back").ToLowerInvariant();
                var keys = history == "forward" ? "ALT+RIGHT" : history == "reload" ? "CTRL+R" : "ALT+LEFT";
                await _ctx.Input.PressKeyAsync(keys, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, $"Navigated {history}.", sw.ElapsedMilliseconds);
            }
            case "close_tab":
                await _ctx.Input.PressKeyAsync("CTRL+W", ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Closed the active tab.", sw.ElapsedMilliseconds);
            case "bookmark":
                await _ctx.Input.PressKeyAsync("CTRL+D", ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Bookmark dialog opened.", sw.ElapsedMilliseconds);
            case "list_windows":
            {
                var windows = await _ctx.Input.ListWindowsAsync(ct).ConfigureAwait(false);
                var text = string.Join("\n", windows.Select(w => $"{w.ProcessName}: {w.Title}"));
                return ActionResult.Ok(a, $"{windows.Count} visible window(s).", sw.ElapsedMilliseconds, text);
            }
            case "focus_window":
            {
                var ok = await _ctx.Input.FocusWindowAsync(a.Str("titleContains"), a.Str("process"), ct).ConfigureAwait(false);
                return ok ? ActionResult.Ok(a, "Window focused.", sw.ElapsedMilliseconds) : ActionResult.Fail(a, "Matching window not found.", sw.ElapsedMilliseconds);
            }
            case "launch_app":
            {
                var ok = await _ctx.Input.LaunchAsync(a.StrOrEmpty("path"), a.Str("args"), a.Bool("waitForWindow", true), ct).ConfigureAwait(false);
                return ok ? ActionResult.Ok(a, "Launched " + a.StrOrEmpty("path"), sw.ElapsedMilliseconds) : ActionResult.Fail(a, "Launch failed for " + a.StrOrEmpty("path"), sw.ElapsedMilliseconds);
            }
            case "close_window":
                await _ctx.Input.CloseWindowAsync(a.Str("titleContains"), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Close requested.", sw.ElapsedMilliseconds);
            case "window_state":
                await _ctx.Input.WindowStateAsync(a.Str("action") ?? "restore", a.Str("titleContains"), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Window state: " + (a.Str("action") ?? "restore"), sw.ElapsedMilliseconds);
            case "switch_app":
                await _ctx.Input.SwitchAppAsync(ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Switched app.", sw.ElapsedMilliseconds);
            case "desktop":
                await _ctx.Input.ShowDesktopAsync(ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Showed desktop.", sw.ElapsedMilliseconds);
            case "move_mouse":
                await _ctx.Input.MoveMouseAsync(a.Int("x") ?? 0, a.Int("y") ?? 0, a.Bool("smooth", true), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Mouse moved.", sw.ElapsedMilliseconds);
            case "hover":
                await _ctx.Input.HoverAsync(a.Int("x") ?? 0, a.Int("y") ?? 0, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Hovering.", sw.ElapsedMilliseconds);
            case "click_at":
                await _ctx.Input.ClickAsync(a.Int("x") ?? 0, a.Int("y") ?? 0, a.Str("button") ?? "left", a.Int("count") ?? 1, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Clicked at coordinates.", sw.ElapsedMilliseconds);
            case "click_text":
                return await ClickTextAsync(a, ct, sw).ConfigureAwait(false);
            case "click_vision":
                return await ClickVisionAsync(a, ct, sw).ConfigureAwait(false);
            case "drag":
            {
                var from = a.Point("from") ?? (0, 0);
                var to = a.Point("to") ?? (0, 0);
                await _ctx.Input.DragAsync(from.Item1, from.Item2, to.Item1, to.Item2, a.Int("durationMs") ?? 500, a.Str("button") ?? "left", ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Dragged.", sw.ElapsedMilliseconds);
            }
            case "scroll":
                return await ScrollAsync(a, ct, sw).ConfigureAwait(false);
            case "type_text":
            {
                var text = a.StrOrEmpty("text");
                if (string.Equals(a.Str("into"), "elementText", StringComparison.OrdinalIgnoreCase))
                {
                    var el = await FindElementAsync(a.StrOrEmpty("elementText"), "any", 0, null, ct).ConfigureAwait(false);
                    if (el is not null) await _ctx.Input.ClickAsync(el.Bounds.CenterX, el.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
                }
                await _ctx.Input.TypeTextAsync(text, a.Bool("humanized"), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, $"Typed {text.Length} characters.", sw.ElapsedMilliseconds);
            }
            case "press_key":
            {
                var keys = a.StrList("keys");
                if (keys.Count == 0) keys = new[] { a.StrOrEmpty("keys") };
                foreach (var k in keys.Where(k => !string.IsNullOrWhiteSpace(k))) await _ctx.Input.PressKeyAsync(k, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Pressed " + string.Join(", ", keys), sw.ElapsedMilliseconds);
            }
            case "hotkey_sequence":
                await _ctx.Input.HotkeySequenceAsync(a.StrList("sequence"), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Hotkey sequence sent.", sw.ElapsedMilliseconds);
            case "select_all": await _ctx.Input.SelectAllAsync(ct).ConfigureAwait(false); return ActionResult.Ok(a, "Selected all.", sw.ElapsedMilliseconds);
            case "clear_field": await _ctx.Input.ClearFieldAsync(ct).ConfigureAwait(false); return ActionResult.Ok(a, "Cleared field.", sw.ElapsedMilliseconds);
            case "paste": await _ctx.Input.PasteAsync(ct).ConfigureAwait(false); return ActionResult.Ok(a, "Pasted.", sw.ElapsedMilliseconds);
            case "copy": await _ctx.Input.CopyAsync(ct).ConfigureAwait(false); return ActionResult.Ok(a, "Copied.", sw.ElapsedMilliseconds);
            case "cut": await _ctx.Input.CutAsync(ct).ConfigureAwait(false); return ActionResult.Ok(a, "Cut.", sw.ElapsedMilliseconds);
            case "media":
                await _ctx.Input.MediaAsync(a.Str("action") ?? "toggle", a.Int("seconds") ?? 15, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Media control sent.", sw.ElapsedMilliseconds);
            case "volume":
                await _ctx.Input.VolumeAsync(a.Str("action") ?? "set", a.Int("level"), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Volume updated.", sw.ElapsedMilliseconds);
            case "brightness":
                await _ctx.Input.BrightnessAsync(a.Int("level") ?? 70, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Brightness updated.", sw.ElapsedMilliseconds);
            case "play_local":
            case "open_file":
            {
                var path = a.StrOrEmpty("path");
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return ActionResult.Fail(a, "File not found: " + path, sw.ElapsedMilliseconds);
                var ok = await _ctx.Input.LaunchAsync(path, null, false, ct).ConfigureAwait(false);
                return ok ? ActionResult.Ok(a, "Opened " + Path.GetFileName(path), sw.ElapsedMilliseconds) : ActionResult.Fail(a, "Could not open file.", sw.ElapsedMilliseconds);
            }
            case "clipboard_set":
                await _ctx.Input.ClipboardSetAsync(a.StrOrEmpty("text"), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Clipboard updated.", sw.ElapsedMilliseconds);
            case "clipboard_get":
            {
                var text = await _ctx.Input.ClipboardGetAsync(ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Clipboard read.", sw.ElapsedMilliseconds, text);
            }
            case "file":
                return await FileOperationAsync(a, ct, sw).ConfigureAwait(false);
            case "like":
                return await LikeAsync(a, ct, sw).ConfigureAwait(false);
            case "comment":
                return await CommentAsync(a, ct, sw).ConfigureAwait(false);
            case "share":
            {
                var btn = await FindElementAsync("Share", "any", 0, null, ct).ConfigureAwait(false);
                if (btn is null) return ActionResult.Fail(a, "Share control not found.", sw.ElapsedMilliseconds);
                await _ctx.Input.ClickAsync(btn.Bounds.CenterX, btn.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Share dialog opened.", sw.ElapsedMilliseconds);
            }
            case "follow":
            case "unfollow":
            case "subscribe":
                return await ToggleFollowAsync(a, ct, sw).ConfigureAwait(false);
            case "send_message":
                return await SendMessageAsync(a, ct, sw).ConfigureAwait(false);
            case "wait":
                await Task.Delay(Math.Clamp(a.Int("ms") ?? 500, 1, 600000), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Waited.", sw.ElapsedMilliseconds);
            case "wait_for_text":
                return await WaitForAsync(a, ct, sw, state => state.AllText.Contains(a.StrOrEmpty("text"), StringComparison.OrdinalIgnoreCase), "text '" + a.StrOrEmpty("text") + "'").ConfigureAwait(false);
            case "wait_for_element":
                return await WaitForAsync(a, ct, sw, state => state.InteractiveElements.Any(e => NameMatches(e.Name, a.StrOrEmpty("text")) && RoleMatches(e, a.Str("role") ?? "any")), "element '" + a.StrOrEmpty("text") + "'").ConfigureAwait(false);
            case "wait_for_url":
                return await WaitForAsync(a, ct, sw, state => state.Url.Contains(a.StrOrEmpty("urlContains"), StringComparison.OrdinalIgnoreCase), "URL containing '" + a.StrOrEmpty("urlContains") + "'").ConfigureAwait(false);
            case "if":
                return await IfAsync(a, ct, sw).ConfigureAwait(false);
            case "loop":
                return await LoopAsync(a, ct, sw).ConfigureAwait(false);
            case "for_each_element":
                return await ForEachElementAsync(a, ct, sw).ConfigureAwait(false);
            case "try":
                return await TryAsync(a, ct, sw).ConfigureAwait(false);
            case "sequence":
                return await RunNestedListAsync(a, "actions", ct, sw).ConfigureAwait(false);
            case "parallel":
            {
                var tasks = a.Actions("actions").Select(child => ExecuteActionAsync(child, ct)).ToList();
                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                var ok = results.All(r => r.Success);
                return ok ? ActionResult.Ok(a, $"Parallel batch completed ({results.Length}).", sw.ElapsedMilliseconds, string.Join("\n", results.Select(r => r.Message)))
                          : ActionResult.Fail(a, "Parallel batch had failures: " + string.Join("; ", results.Where(r => !r.Success).Select(r => r.Message)), sw.ElapsedMilliseconds);
            }
            case "execute_script":
                return await ExecuteScriptAsync(a, ct, sw).ConfigureAwait(false);
            case "system":
                return await SystemAsync(a, ct, sw).ConfigureAwait(false);
            case "screenshot":
                return await ScreenshotAsync(a, ct, sw).ConfigureAwait(false);
            case "speak":
            {
                await SpeakAsync(a.StrOrEmpty("text"), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Spoken.", sw.ElapsedMilliseconds);
            }
            case "notify":
                _ctx.Notify(a.Str("title") ?? "ScreenAgent", a.StrOrEmpty("body"));
                return ActionResult.Ok(a, "Notification shown.", sw.ElapsedMilliseconds);
            case "log":
                _ctx.Logger.Log(a.Str("level") ?? "INFO", a.StrOrEmpty("message"));
                return ActionResult.Ok(a, "Logged.", sw.ElapsedMilliseconds);
            case "schedule":
                return await ScheduleActionAsync(a, ct, sw).ConfigureAwait(false);
            case "custom":
                return await CustomAsync(a, ct, sw).ConfigureAwait(false);
            default:
                return await ExecuteExtendedAsync(a, ct, sw).ConfigureAwait(false);
        }
    }

    // ---------- click / element helpers ----------
    private async Task<ActionResult> ClickTextAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var current = _currentElement.Value;
        if (a.Bool("useCurrentElement") && current is not null)
        {
            await _ctx.Input.ClickAsync(current.Bounds.CenterX, current.Bounds.CenterY, "left", a.Int("count") ?? 1, ct).ConfigureAwait(false);
            return ActionResult.Ok(a, $"Clicked current element '{current.Name}'.", sw.ElapsedMilliseconds);
        }
        var text = a.StrOrEmpty("text");
        var role = a.Str("role") ?? "any";
        var index = Math.Max(0, a.Int("index") ?? 0);
        ElementInfo? element = null;
        if (text.Equals("current", StringComparison.OrdinalIgnoreCase) && current is not null) element = current;
        else if (text.Equals("Search", StringComparison.OrdinalIgnoreCase) && role == "any")
        {
            // Search buttons are often exposed as buttons without a name in YouTube; prefer an explicit Search button.
            element = await FindElementAsync("Search", "button", 0, null, ct).ConfigureAwait(false);
        }
        element ??= await FindElementAsync(text, role, index, a.Obj("near") is { } near ? (ToInt(near["x"]), ToInt(near["y"])) : null, ct).ConfigureAwait(false);
        if (element is null) return ActionResult.Fail(a, $"No {role} element matching '{text}' was found on screen.", sw.ElapsedMilliseconds);
        await _ctx.Input.ClickAsync(element.Bounds.CenterX, element.Bounds.CenterY, a.Str("button") ?? "left", a.Int("count") ?? 1, ct).ConfigureAwait(false);
        return ActionResult.Ok(a, $"Clicked '{element.Name}' ({element.Type}).", sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> ClickVisionAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var description = a.StrOrEmpty("description");
        var frame = await _ctx.Screen.CaptureFrameAsync(false, ct).ConfigureAwait(false);
        if (_ctx.Llm.HasVision && !string.IsNullOrWhiteSpace(frame.ThumbnailBase64))
        {
            var prompt = $"The screenshot is {frame.Width}x{frame.Height} pixels (scaled from {frame.OriginalWidth}x{frame.OriginalHeight}). Locate: {description}. Return strict JSON only: {{\"x\": <int>, \"y\": <int>, \"confidence\": <0..1>}} in screenshot pixel coordinates.";
            var reply = await _ctx.Llm.CompleteWithImageAsync("You are a precise GUI grounding model. Return JSON only.", prompt, frame.ThumbnailBase64, ct).ConfigureAwait(false);
            var obj = LlmJson.TryParseObject(reply);
            if (obj is not null && obj["x"] is not null && obj["y"] is not null)
            {
                var sx = ToInt(obj["x"]);
                var sy = ToInt(obj["y"]);
                if (sx >= 0 && sy >= 0 && sx <= frame.Width && sy <= frame.Height)
                {
                    var x = frame.Bounds.X + (int)Math.Round(sx * (frame.OriginalWidth / (double)frame.Width));
                    var y = frame.Bounds.Y + (int)Math.Round(sy * (frame.OriginalHeight / (double)frame.Height));
                    await _ctx.Input.ClickAsync(x, y, a.Str("button") ?? "left", a.Int("count") ?? 1, ct).ConfigureAwait(false);
                    return ActionResult.Ok(a, $"Vision-located '{description}' at ({x},{y}) and clicked.", sw.ElapsedMilliseconds);
                }
            }
            _ctx.Logger.Log("WARN", "Vision grounding returned no usable coordinates; falling back to click_text.");
        }
        var fallback = Regex.Replace(description, @"\b(the|a|an|blue|red|green|left|right|top|bottom|small|large|button|icon|link|near|next to|beside)\b", " ", RegexOptions.IgnoreCase);
        fallback = Regex.Replace(fallback, @"\s+", " ").Trim();
        foreach (var candidate in new[] { description, fallback }.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct())
        {
            var el = await FindElementAsync(candidate, "any", 0, null, ct).ConfigureAwait(false);
            if (el is null) continue;
            await _ctx.Input.ClickAsync(el.Bounds.CenterX, el.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
            return ActionResult.Ok(a, $"No vision model; click_text fallback clicked '{el.Name}'.", sw.ElapsedMilliseconds);
        }
        return ActionResult.Fail(a, "Vision model unavailable and no text fallback matched: " + description, sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> ScrollAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var dir = a.Str("direction") ?? "down";
        var amount = a.Int("amount") ?? 3;
        (int X, int Y) at = (0, 0);
        if (a.Data.TryGetPropertyValue("at", out var atNode))
        {
            if (atNode is JsonArray arr && arr.Count >= 2) at = (ToInt(arr[0]), ToInt(arr[1]));
            else if (atNode is JsonObject obj) at = (ToInt(obj["x"]), ToInt(obj["y"]));
        }
        var until = a.Obj("until");
        if (until is null || (!until.ContainsKey("endOfPage") && !until.ContainsKey("text")))
        {
            await _ctx.Input.ScrollAsync(at.X, at.Y, dir, amount, ct).ConfigureAwait(false);
            return ActionResult.Ok(a, $"Scrolled {dir} {amount}.", sw.ElapsedMilliseconds);
        }
        var maxScrolls = Math.Clamp(ToInt(until["maxScrolls"]) is var m && m > 0 ? m : 50, 1, 60);
        var scrolls = 0;
        var previous = string.Empty;
        while (scrolls < maxScrolls)
        {
            ct.ThrowIfCancellationRequested();
            var before = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
            var sig = before.Signature() + "|" + before.VisibleText.Length;
            if (scrolls > 0 && sig == previous) break;
            previous = sig;
            await _ctx.Input.ScrollAsync(at.X, at.Y, dir, amount, ct).ConfigureAwait(false);
            await Task.Delay(450, ct).ConfigureAwait(false);
            scrolls++;
            var after = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
            if (until["text"] is not null && after.AllText.Contains(until["text"]!.ToString(), StringComparison.OrdinalIgnoreCase)) break;
        }
        return ActionResult.Ok(a, $"Scrolled {scrolls} time(s); end of page reached or cap hit.", sw.ElapsedMilliseconds);
    }

    private async Task<ElementInfo?> FindElementAsync(string text, string role, int index, (int X, int Y)? near, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
        var matches = state.InteractiveElements
            .Where(e => e.IsEnabled && NameMatches(e.Name, text) && RoleMatches(e, role) && (role != "like" || !e.Name.Contains("unlike", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (matches.Count == 0)
        {
            // Give ARIA-heavy apps one short re-read; DOM labels can appear a few hundred ms after navigation.
            await Task.Delay(350, ct).ConfigureAwait(false);
            state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
            matches = state.InteractiveElements.Where(e => e.IsEnabled && NameMatches(e.Name, text) && RoleMatches(e, role)).ToList();
        }
        if (matches.Count == 0) return null;
        // Prefer exact matches, then visible non-offscreen candidates.
        var ordered = matches.OrderByDescending(e => e.Name.Equals(text, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e => e.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (near.HasValue)
            ordered = ordered.OrderBy(e => Math.Pow(e.Bounds.CenterX - near.Value.X, 2) + Math.Pow(e.Bounds.CenterY - near.Value.Y, 2)).ToList();
        return ordered[Math.Min(index, ordered.Count - 1)];
    }

    private static bool NameMatches(string name, string wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted)) return false;
        if (name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return true;
        if (wanted.Equals("like", StringComparison.OrdinalIgnoreCase)) return Regex.IsMatch(name, @"\blike\b", RegexOptions.IgnoreCase);
        return name.Contains(wanted, StringComparison.OrdinalIgnoreCase);
    }

    private static bool RoleMatches(ElementInfo e, string role)
    {
        if (string.IsNullOrWhiteSpace(role) || role.Equals("any", StringComparison.OrdinalIgnoreCase)) return true;
        if (role.Equals("button", StringComparison.OrdinalIgnoreCase)) return e.Type.Equals("Button", StringComparison.OrdinalIgnoreCase) || e.Type.Equals("SplitButton", StringComparison.OrdinalIgnoreCase);
        if (role.Equals("link", StringComparison.OrdinalIgnoreCase)) return e.Type.Equals("Hyperlink", StringComparison.OrdinalIgnoreCase);
        if (role.Equals("like", StringComparison.OrdinalIgnoreCase)) return e.Type.Equals("Button", StringComparison.OrdinalIgnoreCase) || e.Type.Equals("Hyperlink", StringComparison.OrdinalIgnoreCase);
        return e.Type.Contains(role, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ActionResult> WaitForAsync(ActionSpec a, CancellationToken ct, Stopwatch sw, Func<ScreenState, bool> predicate, string what)
    {
        var timeout = Math.Clamp(a.Int("timeoutMs") ?? 10000, 100, 60000);
        var deadline = DateTime.UtcNow.AddMilliseconds(timeout);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
            if (predicate(state)) return ActionResult.Ok(a, $"Found {what}.", sw.ElapsedMilliseconds);
            if (DateTime.UtcNow >= deadline) return ActionResult.Fail(a, $"Timed out after {timeout} ms waiting for {what}.", sw.ElapsedMilliseconds);
            await Task.Delay(350, ct).ConfigureAwait(false);
        }
    }

    private async Task<ActionResult> IfAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var cond = a.Obj("condition");
        var thenActions = a.Actions("then");
        var elseActions = a.Actions("else");
        bool holds = false;
        if (cond is not null)
        {
            var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
            var checks = new List<bool>();
            if (cond["textVisible"] is not null) checks.Add(state.AllText.Contains(cond["textVisible"]!.ToString(), StringComparison.OrdinalIgnoreCase));
            if (cond["elementPresent"] is not null) checks.Add(state.InteractiveElements.Any(e => NameMatches(e.Name, cond["elementPresent"]!.ToString())));
            if (cond["urlContains"] is not null) checks.Add(state.Url.Contains(cond["urlContains"]!.ToString(), StringComparison.OrdinalIgnoreCase));
            holds = checks.Count > 0 && checks.All(x => x);
        }
        var branch = holds ? thenActions : elseActions;
        var results = new List<ActionResult>();
        foreach (var child in branch) results.Add(await ExecuteActionAsync(child, ct).ConfigureAwait(false));
        var ok = results.All(r => r.Success);
        return ok ? ActionResult.Ok(a, $"Condition {(holds ? "true" : "false")}; ran {results.Count} action(s).", sw.ElapsedMilliseconds) : ActionResult.Fail(a, "Conditional branch failed: " + results.FirstOrDefault(r => !r.Success)?.Message, sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> LoopAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var count = Math.Clamp(a.Int("count") ?? 1, 1, 50);
        var actions = a.Actions("actions");
        var done = 0;
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var child in actions)
            {
                var r = await ExecuteActionAsync(child, ct).ConfigureAwait(false);
                if (!r.Success) return ActionResult.Fail(a, $"Loop stopped at iteration {i + 1}: {r.Message}", sw.ElapsedMilliseconds);
            }
            done++;
        }
        return ActionResult.Ok(a, $"Loop completed {done} iteration(s).", sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> ForEachElementAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var role = a.Str("role") ?? "any";
        var matching = a.Str("matching") ?? string.Empty;
        var max = Math.Clamp(a.Int("max") ?? 5, 1, 50);
        var actions = a.Actions("actions");
        var processed = 0;
        for (var i = 0; i < max; i++)
        {
            ct.ThrowIfCancellationRequested();
            var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
            var candidates = state.InteractiveElements
                .Where(e => e.IsEnabled && RoleMatches(e, role) && (string.IsNullOrWhiteSpace(matching) || NameMatches(e.Name, matching)))
                .Where(e => role != "like" || !e.Name.Contains("unlike", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (i >= candidates.Count) break;
            _currentElement.Value = candidates[i];
            try
            {
                foreach (var child in actions)
                {
                    var r = await ExecuteActionAsync(child, ct).ConfigureAwait(false);
                    if (!r.Success && !string.Equals(child.OnFail, "skip", StringComparison.OrdinalIgnoreCase))
                        return ActionResult.Fail(a, $"for_each_element stopped after {processed} item(s): {r.Message}", sw.ElapsedMilliseconds);
                }
                processed++;
            }
            finally { _currentElement.Value = null; }
        }
        return ActionResult.Ok(a, $"Processed {processed} element(s).", sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> TryAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var failed = false;
        string failureMessage = string.Empty;
        foreach (var child in a.Actions("actions"))
        {
            var r = await ExecuteActionAsync(child, ct).ConfigureAwait(false);
            if (!r.Success) { failed = true; failureMessage = r.Message; break; }
        }
        if (failed)
        {
            foreach (var child in a.Actions("catch"))
            {
                var r = await ExecuteActionAsync(child, ct).ConfigureAwait(false);
                if (!r.Success) failureMessage += " | catch failed: " + r.Message;
            }
        }
        foreach (var child in a.Actions("finally")) await ExecuteActionAsync(child, ct).ConfigureAwait(false);
        return failed ? ActionResult.Fail(a, "Try block failed (catch ran): " + failureMessage, sw.ElapsedMilliseconds) : ActionResult.Ok(a, "Try block succeeded.", sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> RunNestedListAsync(ActionSpec a, string key, CancellationToken ct, Stopwatch sw)
    {
        var results = new List<ActionResult>();
        foreach (var child in a.Actions(key))
        {
            ct.ThrowIfCancellationRequested();
            var r = await ExecuteActionAsync(child, ct).ConfigureAwait(false);
            results.Add(r);
            if (!r.Success && !string.Equals(child.OnFail, "skip", StringComparison.OrdinalIgnoreCase))
                return ActionResult.Fail(a, $"Sequence stopped at {child.Type}: {r.Message}", sw.ElapsedMilliseconds);
        }
        return ActionResult.Ok(a, $"Sequence completed {results.Count} action(s).", sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> ScheduleActionAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        if (_ctx.Scheduler is null) return ActionResult.Fail(a, "Scheduler is not available.", sw.ElapsedMilliseconds);
        var spec = new ScheduleSpec
        {
            DelaySeconds = a.Int("delaySeconds"),
            AtUtc = DateTime.TryParse(a.Str("at"), out var at) ? at.ToUniversalTime() : null
        };
        if (a.Obj("repeat") is { } rep)
        {
            spec.Repeat = new RepeatSpec
            {
                EverySeconds = ToInt(rep["everySeconds"]),
                UntilUtc = DateTime.TryParse(rep["untilUtc"]?.ToString(), out var until) ? until.ToUniversalTime() : null
            };
        }
        var plan = new ActionPlan { Intent = "Scheduled action", Actions = a.Actions("actions").ToList(), Explanation = "Scheduled via schedule primitive" };
        var job = await _ctx.Scheduler.ScheduleAsync(plan, spec, ct).ConfigureAwait(false);
        return ActionResult.Ok(a, $"Scheduled job {job.Id[..8]} for {job.DueUtc.ToLocalTime():g}.", sw.ElapsedMilliseconds, job.Id);
    }

    private async Task<ActionResult> CustomAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var name = (a.Str("name") ?? string.Empty).ToLowerInvariant();
        switch (name)
        {
            case "autotype_cycle":
            {
                if (_ctx.AutoType is null) return ActionResult.Fail(a, "Auto-type service unavailable.", sw.ElapsedMilliseconds);
                var mode = await _ctx.AutoType.CycleModeAsync(ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Auto-type mode: " + AutoTypeModes.Label(mode), sw.ElapsedMilliseconds, mode);
            }
            case "stop_current":
                _ctx.Safety.Kill();
                return ActionResult.Ok(a, "Kill switch engaged.", sw.ElapsedMilliseconds);
            case "ui_open_tab":
                var tab = a.Str("tab") ?? a.Str("name") ?? string.Empty;
                _ctx.RequestTab(tab);
                return ActionResult.Ok(a, "Opened tab " + tab, sw.ElapsedMilliseconds);
        }
        var script = a.Str("script");
        if (!string.IsNullOrWhiteSpace(script))
        {
            var synthetic = ActionSpec.Create("execute_script", new { language = a.Str("language") ?? "powershell", script, timeoutMs = 30000, confirm = true });
            synthetic.Id = a.Id;
            return await ExecuteScriptAsync(synthetic, ct, sw).ConfigureAwait(false);
        }
        return ActionResult.Fail(a, $"Unknown custom handler '{name}'.", sw.ElapsedMilliseconds);
    }

    // ---------- script / system / screenshot ----------
    private async Task<ActionResult> ExecuteScriptAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var lang = (a.Str("language") ?? "powershell").ToLowerInvariant();
        var script = a.StrOrEmpty("script");
        if (string.IsNullOrWhiteSpace(script)) return ActionResult.Fail(a, "Script is empty.", sw.ElapsedMilliseconds);
        var timeout = Math.Clamp(a.Int("timeoutMs") ?? 30000, 100, 300000);
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (lang is "cmd" or "batch") { psi.FileName = "cmd.exe"; psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(script); }
        else if (lang == "python") { psi.FileName = "python"; psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(script); }
        else { psi.FileName = "powershell.exe"; psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-NonInteractive"); psi.ArgumentList.Add("-Command"); psi.ArgumentList.Add(script); }
        using var process = new Process { StartInfo = psi };
        if (!process.Start()) return ActionResult.Fail(a, "Could not start interpreter.", sw.ElapsedMilliseconds);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return ActionResult.Fail(a, $"Script timed out after {timeout} ms.", sw.ElapsedMilliseconds);
        }
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var output = (stdout + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : "\n[stderr] " + stderr)).Trim();
        return process.ExitCode == 0
            ? ActionResult.Ok(a, "Script completed (exit 0).", sw.ElapsedMilliseconds, output)
            : ActionResult.Fail(a, $"Script exited with code {process.ExitCode}: {TextUtils.TruncateChars(output, 400)}", sw.ElapsedMilliseconds);
    }

    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll", SetLastError = true)] private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    private async Task<ActionResult> SystemAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var op = (a.Str("action") ?? string.Empty).ToLowerInvariant();
        switch (op)
        {
            case "lock":
                LockWorkStation();
                return ActionResult.Ok(a, "Workstation locked.", sw.ElapsedMilliseconds);
            case "sleep":
                SetSuspendState(false, true, true);
                return ActionResult.Ok(a, "Sleep requested.", sw.ElapsedMilliseconds);
            case "shutdown":
                await RunShortAsync("shutdown.exe", "/s /t 0", ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Shutdown requested.", sw.ElapsedMilliseconds);
            case "restart":
                await RunShortAsync("shutdown.exe", "/r /t 0", ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Restart requested.", sw.ElapsedMilliseconds);
            case "logoff":
                await RunShortAsync("shutdown.exe", "/l", ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Logoff requested.", sw.ElapsedMilliseconds);
            case "screenshot":
                return await ScreenshotAsync(a, ct, sw).ConfigureAwait(false);
            default:
                return ActionResult.Fail(a, "Unknown system action: " + op, sw.ElapsedMilliseconds);
        }
    }

    private static async Task RunShortAsync(string file, string args, CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo { FileName = file, Arguments = args, UseShellExecute = false, CreateNoWindow = true });
        if (p is not null) await Task.Delay(150, ct).ConfigureAwait(false);
    }

    private async Task<ActionResult> ScreenshotAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var frame = await _ctx.Screen.CaptureFrameAsync(false, ct).ConfigureAwait(false);
        if (frame.PngBytes.Length == 0) return ActionResult.Fail(a, "Capture returned no image.", sw.ElapsedMilliseconds);
        var path = a.Str("path");
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(_ctx.Settings.Current is not null ? new AppPaths().ExportDirectory : new AppPaths().ExportDirectory, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        else if (!Path.IsPathRooted(path))
            path = Path.Combine(new AppPaths().ExportDirectory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, frame.PngBytes, ct).ConfigureAwait(false);
        return ActionResult.Ok(a, "Screenshot saved: " + path, sw.ElapsedMilliseconds, path);
    }

    private async Task SpeakAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (_ctx.Voice is not null)
        {
            try { await _ctx.Voice.SpeakAsync(text, ct).ConfigureAwait(false); return; }
            catch (Exception ex) { _ctx.Logger.Log("WARN", "TTS failed", ex); }
        }
        _ctx.Logger.Log("INFO", "TTS unavailable; text: " + TextUtils.TruncateChars(text, 240));
    }

    // ---------- social / file helpers ----------
    private async Task<ActionResult> LikeAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var target = a.Str("target") ?? "current_post";
        ElementInfo? like = null;
        if (target.Equals("current", StringComparison.OrdinalIgnoreCase) && _currentElement.Value is not null) like = _currentElement.Value;
        if (like is null)
        {
            var state = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
            like = state.InteractiveElements.Where(e => e.IsEnabled && Regex.IsMatch(e.Name, @"^(like|like post|like tweet|like video|like this)$", RegexOptions.IgnoreCase)).OrderByDescending(e => e.Name.Equals("Like", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
        }
        if (like is null)
        {
            like = await FindElementAsync("Like", "like", 0, null, ct).ConfigureAwait(false);
        }
        if (like is null) return ActionResult.Fail(a, "Like control not found (tried UIA/OCR 'Like').", sw.ElapsedMilliseconds);
        await _ctx.Input.ClickAsync(like.Bounds.CenterX, like.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
        await Task.Delay(600, ct).ConfigureAwait(false);
        var after = await _ctx.Screen.GetStateAsync(true, ct).ConfigureAwait(false);
        var verified = after.InteractiveElements.Any(e => Regex.IsMatch(e.Name, @"^(unlike|liked|remove like|unlike post)$", RegexOptions.IgnoreCase)) ||
                       after.AllText.Contains("liked", StringComparison.OrdinalIgnoreCase);
        var msg = verified ? "Liked and verified (pressed state changed)." : "Clicked Like, but the pressed state could not be verified.";
        if (_ctx.Voice is not null) { try { await _ctx.Voice.SpeakAsync(msg, ct).ConfigureAwait(false); } catch { } }
        return verified ? ActionResult.Ok(a, msg, sw.ElapsedMilliseconds) : ActionResult.Fail(a, msg, sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> CommentAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var text = a.StrOrEmpty("text");
        if (string.IsNullOrWhiteSpace(text)) return ActionResult.Fail(a, "Comment text is empty.", sw.ElapsedMilliseconds);
        var trigger = await FindElementAsync("Comment", "any", 0, null, ct).ConfigureAwait(false) ?? await FindElementAsync("Reply", "any", 0, null, ct).ConfigureAwait(false);
        if (trigger is not null)
        {
            await _ctx.Input.ClickAsync(trigger.Bounds.CenterX, trigger.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        await _ctx.Input.TypeTextAsync(text, true, ct).ConfigureAwait(false);
        await Task.Delay(250, ct).ConfigureAwait(false);
        var submit = await FindElementAsync("Post", "button", 0, null, ct).ConfigureAwait(false)
                     ?? await FindElementAsync("Reply", "button", 0, null, ct).ConfigureAwait(false)
                     ?? await FindElementAsync("Comment", "button", 0, null, ct).ConfigureAwait(false);
        if (submit is not null) await _ctx.Input.ClickAsync(submit.Bounds.CenterX, submit.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
        else await _ctx.Input.PressKeyAsync("CTRL+ENTER", ct).ConfigureAwait(false);
        return ActionResult.Ok(a, "Comment typed and submitted.", sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> ToggleFollowAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var type = a.Type.ToLowerInvariant();
        var wanted = type switch { "unfollow" => "Unfollow", "subscribe" => "Subscribe", _ => "Follow" };
        var el = await FindElementAsync(wanted, "any", 0, null, ct).ConfigureAwait(false);
        if (el is null) return ActionResult.Fail(a, $"{wanted} control not found.", sw.ElapsedMilliseconds);
        await _ctx.Input.ClickAsync(el.Bounds.CenterX, el.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
        await Task.Delay(500, ct).ConfigureAwait(false);
        var confirm = await FindElementAsync("Confirm", "any", 0, null, ct).ConfigureAwait(false) ?? await FindElementAsync(wanted, "any", 0, null, ct).ConfigureAwait(false);
        if (confirm is not null && confirm.Name.Contains("Confirm", StringComparison.OrdinalIgnoreCase))
            await _ctx.Input.ClickAsync(confirm.Bounds.CenterX, confirm.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
        return ActionResult.Ok(a, $"{wanted} clicked.", sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> SendMessageAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var app = a.Str("app") ?? string.Empty;
        var to = a.Str("to") ?? string.Empty;
        var text = a.StrOrEmpty("text");
        var process = app.ToLowerInvariant() switch
        {
            "whatsapp" => "WhatsApp",
            "telegram" => "Telegram",
            "discord" => "Discord",
            "slack" => "slack",
            "teams" => "ms-teams",
            _ => app
        };
        var focused = await _ctx.Input.FocusWindowAsync(null, process, ct).ConfigureAwait(false);
        if (!focused) return ActionResult.Fail(a, $"{app} window not found. Open {app} and try again.", sw.ElapsedMilliseconds);
        await Task.Delay(500, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(to))
        {
            var contact = await FindElementAsync(to, "any", 0, null, ct).ConfigureAwait(false);
            if (contact is not null)
            {
                await _ctx.Input.ClickAsync(contact.Bounds.CenterX, contact.Bounds.CenterY, "left", 1, ct).ConfigureAwait(false);
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        await _ctx.Input.TypeTextAsync(text, true, ct).ConfigureAwait(false);
        await Task.Delay(250, ct).ConfigureAwait(false);
        await _ctx.Input.PressKeyAsync("ENTER", ct).ConfigureAwait(false);
        return ActionResult.Ok(a, $"Message sent to {to} via {app}.", sw.ElapsedMilliseconds);
    }

    private async Task<ActionResult> FileOperationAsync(ActionSpec a, CancellationToken ct, Stopwatch sw)
    {
        var op = (a.Str("op") ?? "exists").ToLowerInvariant();
        var path = a.StrOrEmpty("path");
        var to = a.StrOrEmpty("to");
        switch (op)
        {
            case "exists":
                return ActionResult.Ok(a, File.Exists(path) ? "File exists." : "File does not exist.", sw.ElapsedMilliseconds, File.Exists(path).ToString());
            case "open":
                if (!File.Exists(path)) return ActionResult.Fail(a, "File not found: " + path, sw.ElapsedMilliseconds);
                await _ctx.Input.LaunchAsync(path, null, false, ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "Opened file.", sw.ElapsedMilliseconds);
            case "copy":
                File.Copy(path, to, overwrite: false);
                return ActionResult.Ok(a, "File copied.", sw.ElapsedMilliseconds);
            case "move":
                File.Move(path, to, overwrite: false);
                return ActionResult.Ok(a, "File moved.", sw.ElapsedMilliseconds);
            case "rename":
                File.Move(path, to, overwrite: false);
                return ActionResult.Ok(a, "File renamed.", sw.ElapsedMilliseconds);
            case "delete":
                if (!File.Exists(path)) return ActionResult.Fail(a, "File not found: " + path, sw.ElapsedMilliseconds);
                File.Delete(path);
                return ActionResult.Ok(a, "File deleted.", sw.ElapsedMilliseconds);
            case "save":
                await File.WriteAllTextAsync(path, a.StrOrEmpty("text"), ct).ConfigureAwait(false);
                return ActionResult.Ok(a, "File saved.", sw.ElapsedMilliseconds);
            default:
                return ActionResult.Fail(a, "Unknown file op: " + op, sw.ElapsedMilliseconds);
        }
    }

    private static string DescribeState(ScreenState s)
    {
        var elements = string.Join(" | ", s.InteractiveElements.Take(60).Select(e =>
            $"{e.Type}:{(string.IsNullOrWhiteSpace(e.Name) ? e.AutomationId : e.Name)}{(e.IsEditable ? "[editable]" : string.Empty)}{(e.IsPassword ? "[password]" : string.Empty)}{(e.IsChatInput ? "[chat]" : string.Empty)}{(e.IsFocused ? "[focused]" : string.Empty)}"));
        return $"Active window: {s.ActiveWindowTitle} ({s.ProcessName})\nURL: {s.Url}\nOcrError: {s.OcrError}\nUiaError: {s.UiaError}\nVisible text:\n{TextUtils.TruncateChars(s.VisibleText, 3000)}\nInteractive elements (first 60):\n{TextUtils.TruncateChars(elements, 2500)}";
    }

    private static bool RegexUrl(string url) => url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static int ToInt(JsonNode? node)
    {
        if (node is null) return 0;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        }
        return 0;
    }
}

internal static class VerificationSpecExtensions
{
    public static string VerifySummary(this VerificationSpec v)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(v.TextVisible)) parts.Add("text '" + v.TextVisible + "'");
        if (!string.IsNullOrWhiteSpace(v.ElementPresent)) parts.Add("element '" + v.ElementPresent + "'");
        if (!string.IsNullOrWhiteSpace(v.UrlContains)) parts.Add("url contains '" + v.UrlContains + "'");
        return parts.Count == 0 ? "(empty)" : string.Join(", ", parts);
    }
}
