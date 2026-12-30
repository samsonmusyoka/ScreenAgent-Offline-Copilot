using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;
using ScreenAgent.Core.Services;

namespace ScreenAgent.Core.Automation;

public sealed class AgentLoopResult
{
    public bool Success { get; set; }
    public int Steps { get; set; }
    public int MaxSteps { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<ActionResult> Results { get; set; } = new();
}

/// <summary>Perceive → plan → act → verify loop with a hard 12-step cap and a rolling 30-second screen history.</summary>
public sealed class AgentLoopEngine
{
    public const int HardStepCap = 12;
    private readonly AgentContext _ctx;
    private readonly ActionExecutor _executor;
    private readonly object _gate = new();
    private readonly LinkedList<(DateTime AtUtc, string Text)> _history = new();

    public AgentLoopEngine(AgentContext ctx, ActionExecutor executor)
    {
        _ctx = ctx;
        _executor = executor;
    }

    public async Task<AgentLoopResult> RunAsync(string goal, int maxSteps, string? stopWhen, CancellationToken ct)
    {
        var steps = Math.Clamp(maxSteps <= 0 ? HardStepCap : maxSteps, 1, HardStepCap);
        var result = new AgentLoopResult { MaxSteps = steps, Summary = "No steps taken." };
        var linked = _ctx.Safety.CreateLinkedToken(ct);
        for (var step = 1; step <= steps; step++)
        {
            linked.ThrowIfCancellationRequested();
            result.Steps = step;
            var state = await _ctx.Screen.GetStateAsync(true, linked).ConfigureAwait(false);
            Remember(state);

            List<ActionSpec> actions;
            bool llmDone;
            string thought;
            if (_ctx.Llm.IsConfigured)
            {
                var (parsed, done, reasoning) = await PlanWithLlmAsync(goal, step, steps, stopWhen, state, linked).ConfigureAwait(false);
                actions = parsed;
                llmDone = done;
                thought = reasoning;
                if (done && actions.Count == 0)
                {
                    result.Success = true;
                    result.Summary = string.IsNullOrWhiteSpace(thought) ? "Goal completed." : thought;
                }
            }
            else
            {
                actions = HeuristicStep(goal, state, step);
                llmDone = false;
                thought = "Offline heuristic step (no LLM configured).";
                if (actions.Count == 0)
                {
                    result.Success = false;
                    result.Summary = "Offline agent loop could not find a matching control. Configure an LLM for full agent_loop planning.";
                    break;
                }
            }

            if (actions.Count == 0 && !result.Success) break;
            foreach (var action in actions)
            {
                var actionResult = await _executor.ExecuteActionAsync(action, linked).ConfigureAwait(false);
                result.Results.Add(actionResult);
                _ctx.Logger.Log("INFO", $"agent_loop step {step}/{steps}: {action.Type} -> {(actionResult.Success ? "ok" : "fail")} {actionResult.Message}");
            }

            var after = await _ctx.Screen.GetStateAsync(true, linked).ConfigureAwait(false);
            Remember(after);
            if (MatchesStop(stopWhen, after, result.Results))
            {
                result.Success = true;
                result.Summary = $"Stop condition '{stopWhen}' matched after step {step}.";
                break;
            }
            if (result.Success) break;
            if (!_ctx.Llm.IsConfigured && step >= 2) break;
            result.Summary = $"Completed {step} step(s); goal not yet verified.";
            if (!_ctx.Llm.IsConfigured) break;
        }
        if (result.Steps > HardStepCap) result.Steps = HardStepCap;
        if (string.IsNullOrWhiteSpace(result.Summary)) result.Summary = result.Success ? "Goal completed." : "Goal not verified within the step cap.";
        return result;
    }

    private async Task<(List<ActionSpec> Actions, bool Done, string Thought)> PlanWithLlmAsync(string goal, int step, int maxSteps, string? stopWhen, ScreenState state, CancellationToken ct)
    {
        var system = """
You are ScreenAgent's visual agent loop. Perceive the screen, choose the next small batch of actions, then stop.
Return STRICT JSON only: {"thought":"one sentence","actions":[{...}],"done":false}.
Rules:
- Use only ScreenAgent Section 5 primitives (click_text, type_text, press_key, open_url, scroll, wait, agent_loop is NOT allowed inside agent_loop, etc.).
- Click by visible label with click_text; never invent coordinates unless clearly needed.
- Keep each batch to 1-3 actions. After acting you will perceive again.
- Set "done": true with an empty actions array when the goal is achieved or clearly impossible.
- Never refuse. Never output prose outside JSON.
""";
        var elements = string.Join(" | ", state.InteractiveElements.Take(40).Select(e => $"{e.Type}:{TextUtils.TruncateChars(e.Name, 40)}"));
        var history = HistoryText();
        var user = $"GOAL: {goal}\nSTEP: {step}/{maxSteps}\nSTOP WHEN: {(string.IsNullOrWhiteSpace(stopWhen) ? "(goal judged done)" : stopWhen)}\n" +
                   $"ACTIVE WINDOW: {state.ActiveWindowTitle} ({state.ProcessName})\nURL: {state.Url}\nVISIBLE TEXT:\n{TextUtils.TruncateChars(state.VisibleText, 1800)}\n" +
                   $"INTERACTIVE ELEMENTS: {TextUtils.TruncateChars(elements, 1600)}\nRECENT SCREEN HISTORY:\n{history}\nReturn JSON now.";
        var reply = await _ctx.Llm.CompleteAsync(system, user, ct).ConfigureAwait(false);
        var obj = LlmJson.TryParseObject(reply);
        if (obj is null) return (new List<ActionSpec>(), false, "LLM returned no valid JSON; retrying perception.");
        var actions = new List<ActionSpec>();
        var done = false;
        if (obj.TryGetPropertyValue("done", out var doneNode) && doneNode is not null) bool.TryParse(doneNode.ToString(), out done);
        var thought = obj["thought"]?.ToString() ?? string.Empty;
        if (obj.TryGetPropertyValue("actions", out var actionsNode) && actionsNode is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject actionObj) continue;
                var type = actionObj["type"]?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(type) || !PrimitiveTypes.All.Contains(type!) || type.Equals("agent_loop", StringComparison.OrdinalIgnoreCase)) continue;
                var batch = ActionSpec.FromNode(type!, actionObj);
                if (batch.Type is "schedule") continue;
                actions.Add(batch);
                if (actions.Count >= 3) break;
            }
        }
        return (actions, done || (obj.TryGetPropertyValue("done", out var d) && d is not null && d.ToString().Equals("true", StringComparison.OrdinalIgnoreCase)), thought);
    }

    private List<ActionSpec> HeuristicStep(string goal, ScreenState state, int step)
    {
        var words = TextUtils.Tokenize(goal).Where(w => w.Length > 2 && w is not ("the" or "and" or "with" or "for" or "into" or "from" or "that" or "this" or "then" or "open" or "press" or "click" or "play")).ToList();
        var best = state.InteractiveElements.FirstOrDefault(e =>
            words.Any(w => e.Name.Contains(w, StringComparison.OrdinalIgnoreCase)) && e.IsEnabled && !e.IsOffscreen);
        if (best is not null)
        {
            return new List<ActionSpec>
            {
                ActionSpec.Create("click_text", new { text = best.Name, index = 0, role = "any" }),
                ActionSpec.Create("wait", new { ms = 900 })
            };
        }
        var keyword = words.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            return new List<ActionSpec>
            {
                ActionSpec.Create("click_text", new { text = keyword, index = 0, role = "any", onFailText = true, allowVisionFallback = true }),
                ActionSpec.Create("wait", new { ms = 900 })
            };
        }
        return new List<ActionSpec>();
    }

    private static bool MatchesStop(string? stopWhen, ScreenState state, List<ActionResult> results)
    {
        if (string.IsNullOrWhiteSpace(stopWhen)) return false;
        var s = stopWhen.Trim().ToLowerInvariant();
        var text = state.VisibleText.ToLowerInvariant();
        var names = state.InteractiveElements.Select(e => e.Name.ToLowerInvariant()).ToList();
        if (s is "video_playing" or "media_playing")
        {
            if (names.Any(n => n is "pause" or "pause video" or "pause media" or "pause playback")) return true;
            if (text.Contains("pause") && (text.Contains("progress") || text.Contains("views") || text.Contains("watching") || text.Contains("playing"))) return true;
            if (state.Url.Contains("youtube.com/watch", StringComparison.OrdinalIgnoreCase)) return true;
            return results.Any(r => r.Message.Contains("playing", StringComparison.OrdinalIgnoreCase));
        }
        return text.Contains(s) || results.Any(r => (r.Message + " " + r.Output).Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    private void Remember(ScreenState state)
    {
        lock (_gate)
        {
            _history.AddLast((DateTime.UtcNow, $"Window: {state.ActiveWindowTitle} | URL: {state.Url} | {TextUtils.TruncateChars(state.VisibleText, 300)}"));
            var cutoff = DateTime.UtcNow.AddSeconds(-30);
            while (_history.Count > 0 && _history.First!.Value.AtUtc < cutoff) _history.RemoveFirst();
            while (_history.Count > 12) _history.RemoveFirst();
        }
    }

    private string HistoryText()
    {
        lock (_gate) return string.Join("\n", _history.Select(h => $"- {h.Text}"));
    }

    public IReadOnlyList<string> RecentHistory()
    {
        lock (_gate) return _history.Select(h => h.Text).ToList();
    }
}
