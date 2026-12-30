using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenAgent.Core.Infrastructure;

namespace ScreenAgent.Core.Models;

public sealed class RetrySpec
{
    public int MaxAttempts { get; set; } = 1;
    public int BackoffMs { get; set; } = 400;
}

public sealed class VerificationSpec
{
    public string? TextVisible { get; set; }
    public string? ElementPresent { get; set; }
    public string? UrlContains { get; set; }
    public int TimeoutMs { get; set; } = 2500;
}

/// <summary>
/// A composable action. All primitive-specific fields live in <see cref="Data"/>, which is kept as a
/// JSON object so unknown future primitives survive parsing, logging and dry-run output untouched.
/// </summary>
public sealed class ActionSpec
{
    public string Type { get; set; } = string.Empty;
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public JsonObject Data { get; set; } = new();
    public RetrySpec? Retry { get; set; }
    public VerificationSpec? Verify { get; set; }
    public string OnFail { get; set; } = "abort";
    public bool Stealth { get; set; }

    public static ActionSpec Create(string type, object? fields = null, string? id = null)
    {
        var node = fields is null ? new JsonObject() : JsonSerializer.SerializeToNode(fields, JsonDefaults.Options) as JsonObject ?? new JsonObject();
        var spec = FromNode(type, node);
        if (!string.IsNullOrWhiteSpace(id)) spec.Id = id!;
        return spec;
    }

    public static ActionSpec FromNode(string type, JsonObject node)
    {
        var spec = new ActionSpec { Type = type };
        if (node.TryGetPropertyValue("id", out var idNode) && idNode is not null) spec.Id = idNode.ToString();
        if (node.TryGetPropertyValue("retry", out var retryNode) && retryNode is not null)
            spec.Retry = retryNode.Deserialize<RetrySpec>(JsonDefaults.Options);
        if (node.TryGetPropertyValue("verify", out var verifyNode) && verifyNode is not null)
            spec.Verify = verifyNode.Deserialize<VerificationSpec>(JsonDefaults.Options);
        if (node.TryGetPropertyValue("onFail", out var onFailNode) && onFailNode is not null) spec.OnFail = onFailNode.ToString();
        if (node.TryGetPropertyValue("stealth", out var stealthNode) && stealthNode is not null && bool.TryParse(stealthNode.ToString(), out var st)) spec.Stealth = st;
        foreach (var kv in node)
        {
            if (kv.Key is "type" or "id" or "retry" or "verify" or "onFail" or "stealth") continue;
            spec.Data[kv.Key] = kv.Value?.DeepClone();
        }
        return spec;
    }

    public static ActionSpec? FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return FromElement(doc.RootElement);
    }

    public static ActionSpec? FromElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        var node = JsonNode.Parse(element.GetRawText()) as JsonObject;
        if (node is null) return null;
        var type = GetString(node, "type");
        if (string.IsNullOrWhiteSpace(type))
        {
            if (node.TryGetPropertyValue("action", out var actionNode) && actionNode is not null)
                type = actionNode.ToString();
            else return null;
        }
        return FromNode(type!, node);
    }

    private static string? GetString(JsonObject node, string name) =>
        node.TryGetPropertyValue(name, out var n) && n is not null ? n.ToString() : null;

    public bool Has(string name) => Data.ContainsKey(name);

    public string? Str(string name, string? fallback = null)
    {
        if (!Data.TryGetPropertyValue(name, out var node) || node is null) return fallback;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var s)) return s;
            return value.ToString();
        }
        return node.ToJsonString();
    }

    public string StrOrEmpty(string name) => Str(name) ?? string.Empty;

    public int? Int(string name)
    {
        if (!Data.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<long>(out var l)) return (int)l;
            if (value.TryGetValue<double>(out var d)) return (int)Math.Round(d);
            if (value.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
        }
        return null;
    }

    public double? Double(string name)
    {
        if (!Data.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var d)) return d;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return null;
    }

    public bool Bool(string name, bool fallback = false)
    {
        if (!Data.TryGetPropertyValue(name, out var node) || node is null) return fallback;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
        }
        return fallback;
    }

    public JsonObject? Obj(string name) => Data.TryGetPropertyValue(name, out var node) ? node as JsonObject : null;

    public IReadOnlyList<string> StrList(string name)
    {
        if (!Data.TryGetPropertyValue(name, out var node) || node is null) return Array.Empty<string>();
        if (node is JsonArray arr)
        {
            var list = new List<string>();
            foreach (var item in arr)
            {
                if (item is null) continue;
                if (item is JsonValue v && v.TryGetValue<string>(out var s)) list.Add(s);
                else list.Add(item.ToJsonString());
            }
            return list;
        }
        var single = Str(name);
        return string.IsNullOrWhiteSpace(single) ? Array.Empty<string>() : new[] { single! };
    }

    public IReadOnlyList<ActionSpec> Actions(string name = "actions")
    {
        var list = new List<ActionSpec>();
        if (!Data.TryGetPropertyValue(name, out var node) || node is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            var type = GetString(obj, "type");
            if (!string.IsNullOrWhiteSpace(type)) list.Add(FromNode(type!, obj));
        }
        return list;
    }

    public ActionSpec? Action(string name) => Actions(name).FirstOrDefault();

    public (int X, int Y)? Point(string name = "from")
    {
        var obj = Obj(name);
        if (obj is null) return null;
        return (ToInt(obj["x"]), ToInt(obj["y"]));
    }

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

    public JsonObject ToNode()
    {
        var node = (JsonObject)Data.DeepClone();
        node["type"] = Type;
        node["id"] = Id;
        if (Retry is not null) node["retry"] = JsonSerializer.SerializeToNode(Retry, JsonDefaults.Options);
        if (Verify is not null) node["verify"] = JsonSerializer.SerializeToNode(Verify, JsonDefaults.Options);
        if (!string.Equals(OnFail, "abort", StringComparison.OrdinalIgnoreCase)) node["onFail"] = OnFail;
        if (Stealth) node["stealth"] = true;
        return node;
    }

    public string ToJson(bool indented = false) => ToNode().ToJsonString(indented ? JsonDefaults.Indented : null);
    public override string ToString() => $"{Type}#{Id}";
}

public sealed class RepeatSpec
{
    public int EverySeconds { get; set; }
    public DateTime? UntilUtc { get; set; }
}

public sealed class ScheduleSpec
{
    public DateTime? AtUtc { get; set; }
    public DateTime? At { get; set; }
    public int? DelaySeconds { get; set; }
    public RepeatSpec? Repeat { get; set; }
    public string? Cron { get; set; }

    public DateTime ResolveDueUtc(DateTime nowUtc)
    {
        if (!string.IsNullOrWhiteSpace(Cron)) return CronExpression.GetNextOccurrence(Cron!, nowUtc) ?? nowUtc.AddMinutes(1);
        var at = AtUtc ?? At;
        if (at.HasValue) return at.Value.Kind == DateTimeKind.Utc ? at.Value : at.Value.ToUniversalTime();
        return nowUtc.AddSeconds(Math.Max(0, DelaySeconds ?? 0));
    }
}

public sealed class ActionPlan
{
    public string Intent { get; set; } = string.Empty;
    public ScheduleSpec? Schedule { get; set; }
    public bool RequiresConfirmation { get; set; }
    public string Explanation { get; set; } = string.Empty;
    public List<ActionSpec> Actions { get; set; } = new();
    public bool RuleBased { get; set; }
    public string RawJson { get; set; } = string.Empty;
    public string? SourceText { get; set; }

    public string ToJson(bool indented = true) => JsonSerializer.Serialize(new
    {
        intent = Intent,
        schedule = Schedule,
        requiresConfirmation = RequiresConfirmation,
        explanation = Explanation,
        actions = Actions.Select(a => a.ToNode()).ToList()
    }, indented ? JsonDefaults.Indented : JsonDefaults.Options).Replace("\\u0022", "\"");
}

public sealed class ActionResult
{
    public string ActionId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public bool Success { get; set; }
    public bool Skipped { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Output { get; set; }
    public long DurationMs { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; } = 1;

    public static ActionResult Ok(ActionSpec a, string message, long ms = 0, string? output = null) =>
        new() { ActionId = a.Id, Type = a.Type, Success = true, Message = message, DurationMs = ms, Output = output };

    public static ActionResult Fail(ActionSpec a, string message, long ms = 0) =>
        new() { ActionId = a.Id, Type = a.Type, Success = false, Message = message, DurationMs = ms };

    public static ActionResult Skip(ActionSpec a, string message) =>
        new() { ActionId = a.Id, Type = a.Type, Success = true, Skipped = true, Message = message };
}

public sealed class ActionExecutionRecord
{
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public string ActionId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public int Attempts { get; set; }
    public bool DryRun { get; set; }
}

public sealed class PlannedExecutionResult
{
    public bool Success { get; set; }
    public bool DryRun { get; set; }
    public bool Cancelled { get; set; }
    public bool RequiresConfirmation { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<ActionResult> Results { get; set; } = new();
}

public sealed class CommandEnhancementOutcome
{
    public ActionPlan Plan { get; set; } = new();
    public bool UsedLlm { get; set; }
    public string? Warning { get; set; }
    public string RawInput { get; set; } = string.Empty;
}

public static class PrimitiveTypes
{
    public static readonly HashSet<string> All = new(StringComparer.OrdinalIgnoreCase)
    {
        "describe_screen", "read_screen", "ask_llm", "agent_loop",
        "open_url", "search", "navigate", "open_tab", "close_tab", "bookmark",
        "list_windows", "focus_window", "launch_app", "close_window", "window_state", "switch_app", "desktop",
        "move_mouse", "click_at", "click_text", "click_vision", "drag", "hover", "scroll",
        "type_text", "press_key", "hotkey_sequence", "select_all", "clear_field", "paste", "copy", "cut",
        "media", "volume", "brightness", "play_local",
        "clipboard_set", "clipboard_get", "file", "open_file",
        "like", "comment", "share", "follow", "unfollow", "subscribe", "send_message",
        "wait", "wait_for_text", "wait_for_element", "wait_for_url", "if", "loop", "for_each_element", "try", "sequence", "parallel",
        "execute_script", "system", "screenshot",
        "speak", "notify", "log", "schedule",
        "custom",
        "overlay_show", "overlay_hide", "overlay_set_opacity", "overlay_set_clickthrough", "overlay_set_capture_excluded",
        "overlay_move", "overlay_set_size", "overlay_start_hidden", "stealth_mode", "stealth_audit", "stealth_typing",
        "screen_share_watch", "disguise",
        "session_start", "session_stop", "session_status", "audio_toggle", "audio_source", "audio_device_list", "audio_device_select",
        "transcription_start", "transcription_stop", "transcription_get", "vad_config",
        "live_insight", "ask_screen", "dynamic_insights_get", "smart_mode", "auto_answer", "answers_get", "answer_stream_control",
        "session_context_clear", "speak_answer",
        "notes_generate", "notes_list", "notes_get", "notes_export", "action_items_extract", "followup_email_draft",
        "kb_ingest", "kb_query", "kb_list", "kb_delete", "kb_reindex", "mode_set", "mode_list", "mode_create", "calendar_sync", "pre_call_brief",
        "browser_command", "browser_extension_status",
        "classify_question", "watch_questions", "question_history", "question_reclassify",
        "answer_question", "show_answer_plan", "answer_variants", "answer_refine", "answer_translate",
        "profile_get", "profile_import_resume", "profile_parse_resume", "profile_add_skill", "profile_add_story", "profile_add_achievement",
        "profile_set_salary", "profile_set_preferences", "profile_reindex", "profile_test_answer", "profile_export",
        "jd_new", "jd_import", "jd_parse", "jd_match_score", "jd_skill_gaps", "jd_prep_plan", "jd_set_as_target", "jd_research_company", "jd_delete",
        "job_search", "job_search_save", "job_search_dismiss", "job_search_mark_applied", "job_search_load_into_jd", "job_search_compare",
        "job_search_schedule", "job_search_list_saved", "followup_predict", "followup_answer", "interview_start", "interview_end", "interview_review",
        "surface_scan", "surface_watch", "surface_list", "surface_focus", "surface_get", "surface_snapshot", "surface_clear",
        "autotype_prepare", "autotype_confirm", "autotype_execute", "autotype_send", "autotype_cancel", "autotype_undo", "autotype_retry", "autotype_preview",
        "autotype_mode_get", "autotype_mode_set", "autotype_app_policy", "autotype_allowlist_add", "autotype_allowlist_remove",
        "autotype_denylist_add", "autotype_denylist_remove", "autotype_confirm_settings", "autotype_rate_settings", "autotype_log_get",
        "autotype_log_revert", "autotype_panic"
    };

    public static readonly HashSet<string> HardConfirm = new(StringComparer.OrdinalIgnoreCase)
    {
        "execute_script", "send_message", "comment", "share", "follow", "unfollow", "autotype_send", "autotype_confirm"
    };

    public static string TargetSummary(ActionSpec action)
    {
        foreach (var key in new[] { "text", "url", "path", "titleContains", "process", "app", "goal", "question", "to", "name", "action", "surfaceId", "undoToken", "sessionId", "jdId", "jobId", "entryId", "jobIds", "mode" })
        {
            if (action.Has(key))
            {
                var value = action.Str(key) ?? string.Join(",", action.StrList(key));
                if (!string.IsNullOrWhiteSpace(value)) return $"{key}={TextUtils.TruncateChars(value, 70)}";
            }
        }
        return action.Type;
    }
}
