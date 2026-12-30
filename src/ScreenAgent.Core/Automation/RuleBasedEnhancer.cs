using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Automation;

/// <summary>
/// Deterministic, offline command parser. It decomposes any instruction into Section 5 primitives.
/// The fallback is ALWAYS agent_loop — it never refuses an instruction without decomposing it first.
/// </summary>
public sealed partial class RuleBasedEnhancer
{
    public ActionPlan Enhance(string rawInput, DateTime? nowUtc = null)
    {
        var raw = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return Fallback("(empty instruction)");

        var schedule = ScheduleParser.Extract(raw, nowUtc ?? DateTime.UtcNow);
        if (schedule.Spec is not null)
        {
            ActionPlan inner;
            if (!string.IsNullOrWhiteSpace(schedule.ReminderText) || string.IsNullOrWhiteSpace(schedule.CleanedText))
            {
                var body = !string.IsNullOrWhiteSpace(schedule.ReminderText) ? schedule.ReminderText! : raw;
                inner = Plan("Remind: " + TextUtils.TruncateChars(body, 60), "A scheduled reminder will be shown and spoken.",
                    ActionSpec.Create("notify", new { title = "ScreenAgent reminder", body }),
                    ActionSpec.Create("speak", new { text = "Reminder: " + body }));
            }
            else
            {
                inner = EnhanceCore(schedule.CleanedText);
            }
            inner.Schedule = schedule.Spec;
            inner.Intent = "Scheduled: " + inner.Intent;
            inner.Explanation = $"Scheduled for {schedule.Spec.ResolveDueUtc(nowUtc ?? DateTime.UtcNow):u}. " + inner.Explanation;
            inner.SourceText = raw;
            return inner;
        }
        return EnhanceCore(raw);
    }

    private ActionPlan EnhanceCore(string input)
    {
        var text = input.Trim();
        var lower = text.ToLowerInvariant();

        // Compound sentences: "..., and set volume to 40" / "dim the screen to 40 and play jazz".
        var prefix = new List<ActionSpec>();
        var working = text;
        if (TryStripVolume(working, out var volume, out var rest) && !string.IsNullOrWhiteSpace(rest))
        {
            prefix.Add(volume);
            working = rest;
        }
        if (TryStripBrightness(working, out var brightness, out rest) && !string.IsNullOrWhiteSpace(rest))
        {
            prefix.Add(brightness);
            working = rest;
        }
        if (prefix.Count > 0)
        {
            var inner = EnhanceCore(working);
            var combined = Plan(inner.Intent, "Compound command: " + inner.Explanation, prefix.Concat(inner.Actions).ToArray());
            combined.SourceText = input;
            return combined;
        }

        var matched = MatchSpecial(lower, text);
        if (matched is not null)
        {
            matched.SourceText = input;
            return matched;
        }
        return Fallback(input);
    }

    private ActionPlan? MatchSpecial(string lower, string text)
    {
        // --- knowledge / modes ---
        if (Regex.IsMatch(lower, @"^(help|what can you do|show commands|commands)\b")) return HelpPlan();
        if (Regex.IsMatch(lower, @"^(?:list|show)\s+(?:my\s+)?modes\b")) return Plan("List modes", "Lists prompt modes.", A("mode_list"));
        if (Regex.IsMatch(lower, @"^(?:switch to|use|activate)\s+(?:the\s+)?(.+?)\s+mode$"))
        {
            var mode = Regex.Match(lower, @"^(?:switch to|use|activate)\s+(?:the\s+)?(.+?)\s+mode$").Groups[1].Value.Trim().Replace(" ", "-");
            return Plan($"Switch to {mode} mode", $"Activates prompt mode '{mode}'.", A("mode_set", new { modeId = mode }));
        }
        if (Regex.IsMatch(text, @"\.(pdf|docx|txt|md)\b", RegexOptions.IgnoreCase) && Regex.IsMatch(lower, @"\b(ingest|load|add|import|index)\b") && !lower.Contains("resume"))
        {
            var path = ExtractQuotedOrPath(text);
            var mode = Regex.Match(lower, @"\binto\s+(?:the\s+)?([\w -]+?)(?:\s+mode|\s+knowledge base|$)") is { Success: true } mm ? mm.Groups[1].Value.Trim().Replace(" ", "-") : "general";
            if (!string.IsNullOrWhiteSpace(path))
                return Plan("Ingest document", $"Ingests '{path}' into mode '{mode}' and embeds it.", A("kb_ingest", new { path, modeId = mode }));
        }
        if (Regex.IsMatch(lower, @"^(?:ask|query|search)\s+(?:my\s+)?(?:knowledge base|kb|docs|documents)\s+(?:for|about)?\s*(.+)$"))
        {
            var q = Regex.Match(text, @"^(?:ask|query|search)\s+(?:my\s+)?(?:knowledge base|kb|docs|documents)\s+(?:for|about)?\s*(.+)$", RegexOptions.IgnoreCase).Groups[1].Value.Trim();
            return Plan("Query knowledge base", "Retrieves grounded chunks and answers with citations.", A("kb_query", new { question = q, topK = 5 }));
        }
        if (Regex.IsMatch(lower, @"^(?:list|show)\s+(?:my\s+)?(?:knowledge base|kb)\s*(?:documents|files)?$"))
            return Plan("List knowledge base", "Lists ingested documents.", A("kb_list"));
        if (Regex.IsMatch(lower, @"^load\s+(?:my\s+)?(.+?)\s+(?:playbook|handbook|guide)\b"))
        {
            var name = Regex.Match(text, @"^load\s+(?:my\s+)?(.+?)\s+(?:playbook|handbook|guide)\b", RegexOptions.IgnoreCase).Groups[1].Value.Trim().Replace(" ", "-").ToLowerInvariant();
            return Plan($"Use {name} playbook", $"Switches to mode '{name}' and queries it.", A("mode_set", new { modeId = name }), A("kb_query", new { question = "Summarise the key points of my " + name + " playbook.", topK = 5, modeId = name }));
        }
        if (Regex.IsMatch(lower, @"\b(sync|refresh)\b.*\bcalendar\b"))
            return Plan("Sync calendar", "Pulls upcoming events for pre-call briefs.", A("calendar_sync", new { provider = lower.Contains("google") ? "google" : "outlook", windowDays = 7 }));
        if (Regex.IsMatch(lower, @"\bpre[- ]call brief\b|\bbrief me on my next meeting\b"))
            return Plan("Pre-call brief", "Builds a brief from calendar, contacts and the knowledge base.", A("pre_call_brief", new { eventId = "next" }));

        // --- auto-type (must run before interview "answer that" and generic typing) ---
        var autoType = MatchAutoType(lower, text);
        if (autoType is not null) return autoType;

        // --- screen questions ---
        if (Regex.IsMatch(lower, @"\b(?:answer|solve)\b.*\bon my screen\b|\banswer this question\b.*\bwithout typing\b|\bwhat(?:'s| is) (?:this|on my screen)\b|\banswer this coding question\b"))
        {
            var sticky = !lower.Contains("mode") || lower.Contains("without typing");
            return Plan("Answer screen question", "Captures the screen, classifies the visible question and answers in stealth mode.", A("ask_screen", new { question = text, stealth = sticky }));
        }

        // --- interview ---
        var interview = MatchInterview(lower, text);
        if (interview is not null) return interview;

        // --- notes / meeting ---
        if (Regex.IsMatch(lower, @"\b(generate|create|write|make)\b.*\bnotes\b.*\b(follow[- ]?up|email)\b|\bnotes\b.*\bfollow[- ]?up email\b"))
            return Plan("Notes + follow-up email", "Stops the session, generates structured notes, extracts action items and drafts the follow-up email.", A("session_stop"), A("notes_generate", new { sessionId = "latest" }), A("action_items_extract", new { sessionId = "latest" }), A("followup_email_draft", new { sessionId = "latest", openInMailClient = true }));
        if (Regex.IsMatch(lower, @"\b(?:generate|create|make|write|show)\b.*\b(?:meeting\s+)?notes\b"))
            return Plan("Generate notes", "Generates structured meeting notes.", A("notes_generate", new { sessionId = "latest" }));
        if (Regex.IsMatch(lower, @"\bexport\b.*\bnotes\b"))
        {
            var fmt = Regex.Match(lower, @"\b(md|markdown|txt|text|docx|pdf)\b").Groups[1].Value is { Length: > 0 } f ? (f == "markdown" ? "md" : f == "text" ? "txt" : f) : "md";
            return Plan("Export notes", $"Exports the latest notes as {fmt}.", A("notes_export", new { sessionId = "latest", format = fmt, path = "" }));
        }
        if (Regex.IsMatch(lower, @"^start\b.*\b(meeting copilot|copilot|meeting|recording)\b|\bstart my meeting copilot\b"))
        {
            var stealth = lower.Contains("invisible") || lower.Contains("stealth") || !lower.Contains("visible");
            var capture = lower.Contains("mic only") ? "mic" : lower.Contains("system only") ? "system" : "both";
            var actions = new List<ActionSpec>();
            if (stealth) actions.Add(A("stealth_mode", new { action = "on" }));
            actions.Add(A("session_start", new { mode = "meeting", capture }));
            actions.Add(A("transcription_start"));
            if (Regex.IsMatch(lower, @"auto[- ]?answer"))
                actions.Add(A("auto_answer", new { action = "enable", aggressiveness = "medium", speakAloud = false }));
            return Plan("Start meeting copilot", "Starts an invisible meeting copilot session with dual audio, live transcription and optional auto-answer.", actions.ToArray());
        }
        if (Regex.IsMatch(lower, @"^(?:stop|end)\b.*\b(session|meeting|copilot|recording)\b"))
            return Plan("Stop session", "Stops the session, audio capture and transcription.", A("session_stop"));
        if (Regex.IsMatch(lower, @"^session status\b|\bsession status\b"))
            return Plan("Session status", "Reports active session, audio readiness and counters.", A("session_status"));
        if (Regex.IsMatch(lower, @"\b(start|enable|resume)\s+(?:listening|audio|recording)\b|\blisten to (?:both )?audio\b"))
            return Plan("Enable audio", "Enables microphone and system-audio capture.", A("audio_toggle", new { enabled = true }));
        if (Regex.IsMatch(lower, @"\b(stop|disable|pause|mute)\s+(?:listening|audio capture)\b"))
            return Plan("Disable audio", "Stops audio capture.", A("audio_toggle", new { enabled = false }));
        if (Regex.IsMatch(lower, @"\bwhat should i say next\b|\bwhat do i say next\b"))
            return Plan("What to say next", "Generates a suggested next response and speaks it.", A("live_insight", new { action = "what_should_i_say_next", context = "both", speak = true }));
        if (Regex.IsMatch(lower, @"\b(?:follow[- ]?up questions|what (?:should|can) i ask)\b"))
            return Plan("Follow-up questions", "Suggests questions to ask next.", A("live_insight", new { action = "follow_up_questions", context = "both", speak = false }));
        if (Regex.IsMatch(lower, @"\bfact[- ]?check\b"))
            return Plan("Fact check", "Fact-checks the latest claim.", A("live_insight", new { action = "fact_check", context = "transcript", speak = false }));
        if (Regex.IsMatch(lower, @"\bwho am i talking to\b|\bwho is this\b"))
            return Plan("Who am I talking to", "Identifies the other party from transcript, screen and bridge.", A("live_insight", new { action = "who_am_i_talking_to", context = "both", speak = true }));
        if (Regex.IsMatch(lower, @"^(recap|give me a recap|summarise the meeting|summarize the meeting)\b"))
            return Plan("Recap", "Recaps the meeting so far.", A("live_insight", new { action = "recap", context = "transcript", speak = false }));
        if (Regex.IsMatch(lower, @"\bauto[- ]?answer\b"))
        {
            if (Regex.IsMatch(lower, @"\b(disable|off|stop|turn off)\b")) return Plan("Disable auto-answer", "Turns auto-answer off.", A("auto_answer", new { action = "disable" }));
            if (Regex.IsMatch(lower, @"\b(status|state)\b")) return Plan("Auto-answer status", "Reports auto-answer configuration.", A("auto_answer", new { action = "status" }));
            return Plan("Enable auto-answer", "Enables question-gated auto-answer (silent when no question is aimed at you).", A("auto_answer", new { action = "enable", aggressiveness = lower.Contains("high") ? "high" : lower.Contains("low") ? "low" : "medium", speakAloud = lower.Contains("speak") }));
        }
        if (Regex.IsMatch(lower, @"\b(enable|turn on|use)\b.*\bsmart mode\b"))
        {
            var on = !Regex.IsMatch(lower, @"\b(disable|turn off|stop)\b");
            return Plan("Smart mode", "Toggles Smart Mode coding insights.", A("smart_mode", new { enabled = on }));
        }
        if (Regex.IsMatch(lower, @"\b(clear|forget|reset)\b.*\b(session )?context\b|\bclear session context\b"))
            return Plan("Clear session context", "Clears in-memory conversation context.", A("session_context_clear"));

        // --- overlay / stealth ---
        var overlay = MatchOverlay(lower, text);
        if (overlay is not null) return overlay;

        // --- browser bridge ---
        if (Regex.IsMatch(lower, @"\b(what page am i on|get (?:the )?(?:current )?url)\b"))
            return Plan("Browser URL", "Asks the browser extension for the active URL.", A("browser_command", new { action = "get_url" }));
        if (Regex.IsMatch(lower, @"\b(summarise|summarize|read)\s+(?:this|the)\s+(?:page|website|tab)\b"))
            return Plan("Summarise page", "Reads the DOM text through the browser bridge and summarises it.", A("browser_command", new { action = "get_dom_text", summarize = true }));
        if (Regex.IsMatch(lower, @"\b(import|grab|load)\b.*\bjob (?:posting|description|ad)\b.*\b(?:page|browser|extension)\b|\bimport this job posting\b"))
            return Plan("Import job posting from browser", "Reads the job posting DOM and creates a target JD.", A("jd_import", new { fromBrowserExtension = true }));

        // --- profile / JD / jobs ---
        var career = MatchCareer(lower, text);
        if (career is not null) return career;

        // --- system / shell ---
        if (Regex.IsMatch(lower, @"^(?:run|execute)\b.*\b(?:powershell|pwsh|cmd|python|script)\b"))
        {
            var lang = lower.Contains("python") ? "python" : lower.Contains("cmd") ? "cmd" : "powershell";
            var script = ExtractAfterColonOrQuote(text) ?? Regex.Replace(text, @"^(?:please\s+)?(?:run|execute)\s+(?:this\s+|the\s+)?(?:powershell|pwsh|cmd|python|script)\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            return Plan("Run script", $"Runs a {lang} script after confirmation.", A("execute_script", new { language = lang, script, timeoutMs = 30000, confirm = true }));
        }
        if (Regex.IsMatch(lower, @"\b(lock|sleep|shutdown|shut down|restart|reboot|log off|logoff|sign out)\b"))
        {
            var op = lower.Contains("shutdown") || lower.Contains("shut down") ? "shutdown" : lower.Contains("restart") || lower.Contains("reboot") ? "restart" : lower.Contains("log off") || lower.Contains("logoff") || lower.Contains("sign out") ? "logoff" : lower.Contains("sleep") ? "sleep" : "lock";
            return Plan($"System {op}", $"Performs system '{op}' after explicit confirmation.", A("system", new { action = op, confirm = true }));
        }
        if (Regex.IsMatch(lower, @"\b(?:take\s+a\s+)?screenshot\b|\bcapture\s+(?:the\s+)?screen\b"))
            return Plan("Take screenshot", "Saves a screenshot of the current screen/window.", A("screenshot", new { path = "", region = (object?)null }));

        // --- window management ---
        var windowPlan = MatchWindows(lower, text);
        if (windowPlan is not null) return windowPlan;

        // --- media / playback ---
        var media = MatchMedia(lower, text);
        if (media is not null) return media;

        // --- volume / brightness (standalone) ---
        if (Regex.IsMatch(lower, @"\b(vol(ume)?|mute|unmute)\b"))
        {
            var vol = BuildVolume(lower);
            if (vol is not null) return Plan("Volume control", "Changes system volume or mute state.", vol);
        }
        if (Regex.IsMatch(lower, @"\b(brightness|dim the screen|dim screen|screen brightness)\b"))
        {
            var number = Regex.Match(lower, @"\b(\d{1,3})\b");
            var level = number.Success ? int.Parse(number.Groups[1].Value) : (lower.Contains("dim") ? 35 : 70);
            return Plan("Brightness control", $"Sets display brightness to {level}%.", A("brightness", new { level = Math.Clamp(level, 0, 100) }));
        }

        // --- navigation / web ---
        var nav = MatchNavigation(lower, text);
        if (nav is not null) return nav;

        // --- social / messaging ---
        var social = MatchSocial(lower, text);
        if (social is not null) return social;

        // --- mouse / keyboard / clipboard / files ---
        var io = MatchInputAndFiles(lower, text);
        if (io is not null) return io;

        return null;
    }

    private static ActionSpec A(string type, object? fields = null) => ActionSpec.Create(type, fields);

    private static ActionPlan Plan(string intent, string explanation, params ActionSpec[] actions) => new()
    {
        Intent = intent,
        Explanation = explanation,
        Actions = actions.ToList(),
        RuleBased = true,
        RequiresConfirmation = actions.Any(a => a.Type is "system" or "execute_script")
    };

    private static ActionPlan Fallback(string input) => Plan(
        "Agent loop: " + TextUtils.TruncateChars(input, 60),
        "No deterministic rule matched; the perceiving agent loop decomposes the goal step by step.",
        A("agent_loop", new { goal = input, maxSteps = 12, stopWhen = "" }));

    private static ActionPlan HelpPlan() => Plan("Help", "Explains what ScreenAgent can do.",
        A("speak", new { text = "I can read your screen, click, type, scroll, open apps and sites, play media, schedule tasks, run the invisible meeting and interview copilot, and auto-type drafts. Say or type any instruction and I will decompose it." }));

    private static string? ExtractQuoted(string text)
    {
        var m = Regex.Match(text, @"[""“](.+?)[""”]|'(.+?)'", RegexOptions.Singleline);
        if (!m.Success) return null;
        return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
    }

    private static string? ExtractAfterColonOrQuote(string text)
    {
        var colon = text.IndexOf(':');
        if (colon >= 0 && colon < text.Length - 1) return text[(colon + 1)..].Trim().Trim('"', '“', '”');
        return ExtractQuoted(text);
    }

    private static string ExtractQuotedOrPath(string text)
    {
        var quoted = ExtractQuoted(text);
        if (!string.IsNullOrWhiteSpace(quoted)) return quoted!.Trim();
        var m = Regex.Match(text, @"([A-Za-z]:\\[^""“”\r\n]+?\.(?:pdf|docx|txt|md)|[~./\\][^\s""“”]+?\.(?:pdf|docx|txt|md))", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
    }

    private static bool TryStripVolume(string text, out ActionSpec action, out string remaining)
    {
        action = null!;
        remaining = text;
        var m = Regex.Match(text, @"\b(?:set\s+)?(?:the\s+)?volume\s+(?:to\s+)?(\d{1,3})\b|\bset\s+(?:the\s+)?volume\s+to\s+(\d{1,3})\b", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        var value = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        var level = Math.Clamp(int.Parse(value), 0, 100);
        action = A("volume", new { action = "set", level });
        remaining = CleanCompound(text.Remove(m.Index, m.Length));
        return true;
    }

    private static bool TryStripBrightness(string text, out ActionSpec action, out string remaining)
    {
        action = null!;
        remaining = text;
        var m = Regex.Match(text, @"\b(?:dim\s+(?:the\s+)?screen(?:\s+to)?|set\s+(?:the\s+)?brightness\s+(?:to)?|brightness)\s+(\d{1,3})\b", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        var level = Math.Clamp(int.Parse(m.Groups[1].Value), 0, 100);
        action = A("brightness", new { level });
        remaining = CleanCompound(text.Remove(m.Index, m.Length));
        return true;
    }

    private static string CleanCompound(string text)
    {
        var t = Regex.Replace(text, @"\s+", " ").Trim();
        t = Regex.Replace(t, @"^(?:and|then|,)\s+", string.Empty, RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s+(?:and|then|,)\s*$", string.Empty, RegexOptions.IgnoreCase);
        return t.Trim(' ', ',', '.', ';', '-');
    }

    private static ActionSpec? BuildVolume(string lower)
    {
        if (Regex.IsMatch(lower, @"\bunmute\b")) return A("volume", new { action = "unmute" });
        if (Regex.IsMatch(lower, @"\bmute\b")) return A("volume", new { action = "mute" });
        if (Regex.IsMatch(lower, @"\b(volume\s+)?up\b|\blouder\b|\bturn (?:it )?up\b")) return A("volume", new { action = "up" });
        if (Regex.IsMatch(lower, @"\b(volume\s+)?down\b|\bquieter\b|\bturn (?:it )?down\b")) return A("volume", new { action = "down" });
        var set = Regex.Match(lower, @"\b(?:volume|vol)\s*(?:to|=)?\s*(\d{1,3})\b");
        if (set.Success) return A("volume", new { action = "set", level = Math.Clamp(int.Parse(set.Groups[1].Value), 0, 100) });
        return null;
    }
}
