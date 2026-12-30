using System.Text.Json.Nodes;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Automation;

/// <summary>Enhances raw text/voice into a validated ActionPlan using an LLM when configured, otherwise rules.</summary>
public sealed class CommandEnhancer
{
    private readonly ILlmClient _llm;
    private readonly IAppLogger _logger;
    private readonly RuleBasedEnhancer _rules = new();

    public CommandEnhancer(ILlmClient llm, IAppLogger logger)
    {
        _llm = llm;
        _logger = logger;
    }

    public async Task<CommandEnhancementOutcome> EnhanceAsync(string rawInput, CancellationToken ct = default)
    {
        var input = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(input)) return new CommandEnhancementOutcome { Plan = _rules.Enhance(input), RawInput = input };

        if (_llm.IsConfigured)
        {
            try
            {
                var nowLocal = DateTime.Now;
                var userPrompt = $"Current local time: {nowLocal:yyyy-MM-dd HH:mm:ss} ({TimeZoneInfo.Local.Id}). Current UTC time: {DateTime.UtcNow:O}.\nUser instruction: {input}\nReturn strict JSON only.";
                var reply = await _llm.CompleteAsync(SystemPrompts.CommandEnhancer, userPrompt, ct).ConfigureAwait(false);
                var plan = ParsePlan(reply, input, ruleBased: false);
                if (plan is not null)
                    return new CommandEnhancementOutcome { Plan = plan, UsedLlm = true, RawInput = input };
                var warning = "LLM returned an invalid or incomplete action plan; deterministic parser used.";
                _logger.Log("WARN", warning);
                var fallback = _rules.Enhance(input);
                fallback.RawJson = fallback.ToJson();
                return new CommandEnhancementOutcome { Plan = fallback, UsedLlm = false, Warning = warning, RawInput = input };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.Log("WARN", "LLM enhancement failed; deterministic parser used", ex);
            }
        }

        var planRules = _rules.Enhance(input);
        planRules.RawJson = planRules.ToJson();
        return new CommandEnhancementOutcome { Plan = planRules, UsedLlm = false, RawInput = input };
    }

    public static ActionPlan? ParsePlan(string? reply, string sourceText, bool ruleBased = false)
    {
        var obj = LlmJson.TryParseObject(reply);
        if (obj is null) return null;
        try
        {
            var plan = ParsePlanObject(obj);
            plan.RuleBased = ruleBased;
            plan.SourceText = sourceText;
            plan.RawJson = plan.ToJson();
            return plan;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static ActionPlan ParsePlanObject(JsonObject obj)
    {
        var intent = obj["intent"]?.ToString() ?? string.Empty;
        var explanation = obj["explanation"]?.ToString() ?? string.Empty;
        var requiresConfirmation = obj["requiresConfirmation"]?.GetValue<bool>() ?? false;
        if (obj.TryGetPropertyValue("requiresConfirmation", out var rc) && rc is not null && bool.TryParse(rc.ToString(), out var parsedRc)) requiresConfirmation = parsedRc;

        ScheduleSpec? schedule = null;
        if (obj.TryGetPropertyValue("schedule", out var scheduleNode) && scheduleNode is not null && scheduleNode is not JsonValue)
            schedule = scheduleNode.Deserialize<ScheduleSpec>(JsonDefaults.Options);
        if (schedule is not null && !schedule.AtUtc.HasValue && !schedule.At.HasValue && !schedule.DelaySeconds.HasValue && string.IsNullOrWhiteSpace(schedule.Cron))
            schedule = null;

        var actions = new List<ActionSpec>();
        if (obj.TryGetPropertyValue("actions", out var actionsNode) && actionsNode is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject actionObj) throw new FormatException("Each action must be a JSON object.");
                var action = ParseAndValidateAction(actionObj);
                actions.Add(action);
            }
        }
        if (actions.Count == 0) throw new FormatException("Plan has no actions.");
        foreach (var action in actions) ValidateNested(action);

        return new ActionPlan
        {
            Intent = string.IsNullOrWhiteSpace(intent) ? "Enhanced plan" : intent,
            Explanation = explanation,
            RequiresConfirmation = requiresConfirmation,
            Schedule = schedule,
            Actions = actions,
            RawJson = obj.ToJsonString()
        };
    }

    private static ActionSpec ParseAndValidateAction(JsonObject obj)
    {
        var type = obj["type"]?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(type)) throw new FormatException("Action is missing 'type'.");
        if (!PrimitiveTypes.All.Contains(type!)) throw new FormatException($"Unknown primitive '{type}'.");
        return ActionSpec.FromNode(type!, obj);
    }

    private static void ValidateNested(ActionSpec action)
    {
        foreach (var key in new[] { "actions", "then", "else", "catch", "finally" })
        {
            if (!action.Has(key)) continue;
            var children = action.Actions(key);
            if (children.Count == 0 && key is "then" or "else" or "catch" or "finally" && action.Data[key] is JsonArray arr && arr.Count > 0)
                throw new FormatException($"Nested actions in '{key}' are invalid.");
            foreach (var child in children) ValidateNested(child);
        }
    }
}
