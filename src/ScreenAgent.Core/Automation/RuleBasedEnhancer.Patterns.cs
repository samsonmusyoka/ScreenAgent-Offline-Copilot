using System.Globalization;
using System.Text.RegularExpressions;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Automation;

public sealed partial class RuleBasedEnhancer
{
    private static readonly (string Name, string[] Aliases)[] KnownApps =
    {
        ("Slack", new[] { "slack" }), ("Gmail", new[] { "gmail" }), ("Outlook", new[] { "outlook" }),
        ("Microsoft Teams", new[] { "teams", "microsoft teams" }), ("WhatsApp", new[] { "whatsapp" }),
        ("Telegram", new[] { "telegram" }), ("Discord", new[] { "discord" }), ("Intercom", new[] { "intercom" }),
        ("Zendesk", new[] { "zendesk" }), ("GitHub", new[] { "github" }), ("VS Code", new[] { "vs code", "vscode" }),
        ("Windows Terminal", new[] { "windows terminal", "terminal", "powershell", "command prompt" }),
        ("Chrome", new[] { "chrome" }), ("Edge", new[] { "edge", "msedge" }), ("LinkedIn", new[] { "linkedin" })
    };

    private static string DetectApp(string text, string fallback = "unknown")
    {
        foreach (var (name, aliases) in KnownApps)
            if (aliases.Any(a => Regex.IsMatch(text, $@"(?<![a-z]){Regex.Escape(a)}(?![a-z])", RegexOptions.IgnoreCase))) return name;
        return fallback;
    }

    private static string MapProcess(string target)
    {
        var t = target.Trim().ToLowerInvariant();
        if (t.Contains("spotify")) return "Spotify";
        if (t.Contains("chrome")) return "chrome";
        if (t.Contains("edge")) return "msedge";
        if (t.Contains("firefox")) return "firefox";
        if (t.Contains("code") || t.Contains("vs code")) return "Code";
        if (t.Contains("terminal")) return "WindowsTerminal";
        if (t.Contains("notepad")) return "notepad";
        if (t.Contains("slack")) return "slack";
        if (t.Contains("discord")) return "Discord";
        if (t.Contains("teams")) return "ms-teams";
        return target.Trim();
    }

    private static string MapLaunch(string target)
    {
        var t = target.Trim().ToLowerInvariant();
        if (t == "calculator" || t == "calc") return "calc.exe";
        if (t == "notepad") return "notepad.exe";
        if (t == "paint") return "mspaint.exe";
        if (t is "cmd" or "command prompt") return "cmd.exe";
        if (t is "explorer" or "file explorer" or "files") return "explorer.exe";
        if (t == "settings" || t == "windows settings") return "ms-settings:";
        if (t.Contains("spotify")) return "spotify:";
        if (t.Contains("whatsapp")) return "whatsapp:";
        if (t.Contains("telegram")) return "tg:";
        if (t == "chrome" || t == "google chrome") return "chrome.exe";
        if (t == "edge" || t == "microsoft edge") return "msedge.exe";
        if (t == "word" || t == "microsoft word") return "winword.exe";
        if (t == "excel" || t == "microsoft excel") return "excel.exe";
        return target.Trim();
    }

    private static string SiteUrl(string target)
    {
        var t = target.Trim().ToLowerInvariant();
        if (Regex.IsMatch(t, @"^https?://")) return target.Trim();
        if (Regex.IsMatch(t, @"^[\w-]+(\.[\w-]+)+(/.*)?$")) return "https://" + target.Trim();
        if (t.Contains("youtube")) return "https://www.youtube.com";
        if (t.Contains("gmail")) return "https://mail.google.com";
        if (t.Contains("google")) return "https://www.google.com";
        if (t.Contains("github")) return "https://github.com";
        if (t == "x" || t.Contains("twitter")) return "https://x.com";
        if (t.Contains("spotify")) return "https://open.spotify.com";
        if (t.Contains("linkedin")) return "https://www.linkedin.com";
        if (t.Contains("reddit")) return "https://www.reddit.com";
        if (t.Contains("netflix")) return "https://www.netflix.com";
        if (t.Contains("amazon")) return "https://www.amazon.com";
        if (t.Contains("whatsapp")) return "https://web.whatsapp.com";
        if (t.Contains("chatgpt")) return "https://chatgpt.com";
        if (t.Contains("outlook")) return "https://outlook.office.com/mail";
        if (t.Contains("remotive")) return "https://remotive.com";
        return "https://www.google.com/search?q=" + Uri.EscapeDataString(target.Trim());
    }

    private static bool IsWebTarget(string target)
    {
        var t = target.Trim().ToLowerInvariant();
        if (Regex.IsMatch(t, @"^(https?://|www\.)")) return true;
        if (Regex.IsMatch(t, @"^[\w-]+(\.[\w-]+)+")) return true;
        return Regex.IsMatch(t, @"\b(youtube|google|gmail|github|x\.com|twitter|spotify\.com|linkedin|reddit|netflix|amazon|whatsapp web|chatgpt|outlook)\b") && !t.Contains(" app");
    }

    // ======================= AUTO-TYPE =======================
    private ActionPlan? MatchAutoType(string lower, string text)
    {
        if (Regex.IsMatch(lower, @"\b(show|list|view)\b.*\b(auto[- ]?type )?log\b|\bauto[- ]?type log\b|\bwhat did you type\b"))
        {
            var since = lower.Contains("today") ? "today" : null;
            return Plan("Auto-type log", "Returns the searchable auto-type log.", A("autotype_log_get", new { filter = new { since, limit = 200 } }));
        }
        if (Regex.IsMatch(lower, @"\bnever touch my terminal\b|\b(?:add|put)\b.*\bdeny ?list\b.*\bterminal\b|\bblock\b.*\bterminal\b.*\bauto[- ]?type\b"))
            return Plan("Deny Windows Terminal", "Adds Windows Terminal to the auto-type denylist and clears pending surfaces. The hard blocklist still applies independently.", A("autotype_denylist_add", new { app = "Windows Terminal" }), A("surface_clear", new { surfaceId = "*" }));
        var allowDeny = Regex.Match(text, @"\b(allowlist|allow list|denylist|deny list)\s+(add|remove)?\s*(.+)$", RegexOptions.IgnoreCase);
        if (allowDeny.Success)
        {
            var isAllow = allowDeny.Groups[1].Value.ToLowerInvariant().StartsWith("allow");
            var remove = allowDeny.Groups[2].Value.Equals("remove", StringComparison.OrdinalIgnoreCase);
            var app = allowDeny.Groups[3].Value.Trim().Trim('"', '“', '”').TrimEnd('.');
            var type = isAllow ? (remove ? "autotype_allowlist_remove" : "autotype_allowlist_add") : (remove ? "autotype_denylist_remove" : "autotype_denylist_add");
            return Plan("Update auto-type list", $"{(remove ? "Removes" : "Adds")} '{app}' {(isAllow ? "allowlist" : "denylist")}.", A(type, new { app }));
        }
        if (Regex.IsMatch(lower, @"\bauto[- ]?send\b.*\b(?:in|for|on)\s+(slack|gmail|outlook|teams|whatsapp|discord|telegram)\b"))
        {
            var app = DetectApp(text);
            return Plan($"Auto-send in {app}", $"Opts {app} into auto-send for a specific conversation; first send and unattended use still require explicit acknowledgement.", A("autotype_app_policy", new { app, mode = "auto_send", sendAfterType = true, allowCodeAutoType = false }));
        }
        if (Regex.IsMatch(lower, @"\bturn off\b.*\bauto[- ]?send\b"))
            return Plan("Disable auto-send", "Disables send-after-type globally; drafting remains available.", A("autotype_app_policy", new { app = "*", mode = AutoTypeModes.AutoDraft, sendAfterType = false }));

        if (Regex.IsMatch(lower, @"\bauto[- ]?answer questions in gmail") || Regex.IsMatch(lower, @"\b(?:draft|answer).*gmail.*\bnever send\b"))
        {
            return Plan("Gmail confirm-only drafting", "Sets auto-type to confirm, configures Gmail to draft-only and watches Gmail surfaces.",
                A("autotype_mode_set", new { mode = AutoTypeModes.Confirm }),
                A("autotype_app_policy", new { app = "Gmail", mode = AutoTypeModes.Confirm, sendAfterType = false, allowCodeAutoType = false }),
                A("surface_watch", new { enabled = true, cadenceMs = 800, allowlist = new[] { "Gmail" } }));
        }
        if (Regex.IsMatch(lower, @"\b(auto[- ]?type|type|enter|put)\b.*\b(?:into|in)\s+(?:my\s+)?terminal\b") && !lower.Contains("never touch"))
        {
            var command = ExtractAfterColonOrQuote(text);
            if (string.IsNullOrWhiteSpace(command))
                command = Regex.Replace(text, @"^(?:please\s+)?(?:auto[- ]?type|type|enter|put)\s+(?:this\s+)?(?:command\s+)?(?:into|in)\s+(?:my\s+)?terminal\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            return Plan("Prepare terminal command", "Detects the terminal surface, prepares the command and requires confirmation. Enter is never pressed automatically.",
                A("surface_scan", new { includeScreenOcr = true, minConfidence = 0.5 }),
                A("autotype_prepare", new { surfaceId = "latest:terminal", surfaceType = "terminal", questionText = command }),
                A("autotype_preview", new { undoToken = "latest" }));
        }
        if (Regex.IsMatch(lower, @"\bauto[- ]?type code\b|\bcode into a scratch file\b"))
        {
            return Plan("Code auto-type policy", "Allows confirmed code typing in VS Code while keeping browser surfaces suggest-only.",
                A("autotype_app_policy", new { app = "VS Code", mode = AutoTypeModes.Confirm, allowCodeAutoType = true, sendAfterType = false }),
                A("autotype_app_policy", new { app = "Chrome", mode = AutoTypeModes.Suggest, allowCodeAutoType = false, sendAfterType = false }));
        }
        if (Regex.IsMatch(lower, @"\b(undo that|revert that|that was wrong|try again)\b") && Regex.IsMatch(lower, @"\b(warmer|shorter|longer|more formal|code[- ]first|star|undo|revert)\b"))
        {
            var variation = Regex.IsMatch(lower, @"warmer") ? "warmer" : Regex.IsMatch(lower, @"shorter") ? "shorter" : Regex.IsMatch(lower, @"longer") ? "longer" :
                Regex.IsMatch(lower, @"more formal|formal") ? "more_formal" : Regex.IsMatch(lower, @"code[- ]first|code") ? "code_first" : Regex.IsMatch(lower, @"star") ? "star_strict" : "shorter";
            return Plan("Undo and retry auto-type", $"Reverts the last auto-type and regenerates it ({variation}).", A("autotype_undo", new { undoToken = "latest" }), A("autotype_retry", new { undoToken = "latest", variation }));
        }
        if (Regex.IsMatch(lower, @"^(?:turn|switch|set)\s+auto[- ]?type(?:\s+mode)?\s+(?:to\s+)?(off|on|suggest|confirm|auto[- ]?draft|auto[- ]?send|draft)$"))
        {
            var word = Regex.Match(lower, @"(off|on|suggest|confirm|auto[- ]?draft|auto[- ]?send|draft)$").Groups[1].Value;
            var mode = word == "on" ? AutoTypeModes.AutoDraft : AutoTypeModes.Normalize(word);
            var actions = new List<ActionSpec> { A("autotype_mode_set", new { mode }) };
            if (mode == AutoTypeModes.Off) actions.Add(A("autotype_panic", new { on = true }));
            else actions.Add(A("autotype_panic", new { on = false }));
            actions.Add(A("surface_watch", new { enabled = mode != AutoTypeModes.Off, cadenceMs = 800 }));
            return Plan($"Auto-type mode {mode}", $"Sets global auto-type mode to {mode}.", actions.ToArray());
        }
        if (Regex.IsMatch(lower, @"\bcycle\b.*\bauto[- ]?type\b|\bauto[- ]?type\b.*\bcycle\b"))
            return Plan("Cycle auto-type mode", "Cycles OFF → SUGGEST → CONFIRM → AUTO-DRAFT → AUTO-SEND.", A("custom", new { name = "autotype_cycle" }));
        if (Regex.IsMatch(lower, @"\bauto[- ]?type\s+(status|mode)\b|\bwhat(?:'s| is) (?:the )?auto[- ]?type\b"))
            return Plan("Auto-type status", "Returns the global mode, per-app policies and send policy.", A("autotype_mode_get"));
        if (Regex.IsMatch(lower, @"\b(auto[- ]?type )?panic\b|\bemergency stop\b"))
            return Plan("Auto-type panic", "Turns auto-type off globally and clears pending confirmations.", A("autotype_panic", new { on = true }));

        if (Regex.IsMatch(lower, @"\banswer this (support )?ticket and send it\b|\banswer this (?:ticket|email|message) and send\b"))
        {
            var email = lower.Contains("email");
            var q = ExtractAfterColonOrQuote(text);
            return Plan("Auto-answer ticket/email and send", "Detects the surface, prepares a grounded reply, types it with humanized cadence and sends after verified confirmation.",
                A("surface_scan", new { includeScreenOcr = true, minConfidence = 0.5 }),
                A("surface_focus", new { surfaceId = "latest", surfaceType = email ? SurfaceTypes.EmailCompose : SurfaceTypes.TicketReply }),
                A("autotype_prepare", new { surfaceId = "latest", questionText = q }),
                A("autotype_confirm", new { undoToken = "latest", method = "click" }),
                A("autotype_execute", new { undoToken = "latest", typing = new { mode = "human", wpm = 60, typoRate = 0.008 }, existingContent = "append" }),
                A("autotype_send", new { undoToken = "latest", confirm = true }));
        }
        if (Regex.IsMatch(lower, @"\b(reply|respond|draft)\b") && Regex.IsMatch(lower, @"\b(reply to|draft a reply|respond to|message from|in\s+(slack|gmail|outlook|teams|whatsapp|discord|telegram|intercom|zendesk))\b"))
        {
            var app = DetectApp(text);
            var wantsSend = Regex.IsMatch(lower, @"\b(send it|and send|then send)\b") && !Regex.IsMatch(lower, @"\b(don'?t|do not|never) send\b");
            var allow = app == "unknown" ? null : new[] { app };
            var actions = new List<ActionSpec>
            {
                A("surface_watch", new { enabled = true, cadenceMs = 800, allowlist = allow }),
                A("surface_scan", new { apps = allow, includeScreenOcr = true, minConfidence = 0.5 }),
                A("surface_focus", new { surfaceId = app == "unknown" ? "latest" : "latest:" + app }),
                A("autotype_prepare", new { surfaceId = app == "unknown" ? "latest" : "latest:" + app, questionText = ExtractAfterColonOrQuote(text) }),
                A("autotype_preview", new { undoToken = "latest" })
            };
            if (wantsSend)
            {
                actions.Add(A("autotype_confirm", new { undoToken = "latest", method = "click" }));
                actions.Add(A("autotype_execute", new { undoToken = "latest", typing = new { mode = "human", wpm = 60, typoRate = 0.008 }, existingContent = "append" }));
                actions.Add(A("autotype_send", new { undoToken = "latest", confirm = true }));
            }
            return Plan("Draft a reply", $"Detects the question surface{(app == "unknown" ? string.Empty : " in " + app)}, composes an answer and {(wantsSend ? "sends after confirmation" : "drafts it without sending")}.", actions.ToArray());
        }
        if (Regex.IsMatch(lower, @"\btype (?:this|that|it) (?:answer )?like a human\b|\bstealth[- ]?typing\b"))
        {
            var payload = ExtractAfterColonOrQuote(text) ?? Regex.Replace(text, @"^.*?\b(?:like a human|stealth[- ]?typing)\b[:\s]*", string.Empty, RegexOptions.IgnoreCase).Trim();
            return Plan("Humanized stealth typing", "Types the supplied text with humanized cadence.", A("stealth_typing", new { text = payload, mode = "auto", wpm = 60, typoRate = 0.008 }));
        }
        if (Regex.IsMatch(lower, @"^(?:auto[- ]?type|autotype)\b"))
        {
            var payload = ExtractAfterColonOrQuote(text) ?? Regex.Replace(text, @"^(?:auto[- ]?type|autotype)\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            return Plan("Auto-type draft", "Scans surfaces, prepares a grounded draft and shows the confirmation strip.",
                A("surface_scan", new { includeScreenOcr = true, minConfidence = 0.5 }),
                A("autotype_prepare", new { surfaceId = "latest", questionText = payload }),
                A("autotype_preview", new { undoToken = "latest" }));
        }
        return null;
    }

    // ======================= INTERVIEW =======================
    private ActionPlan? MatchInterview(string lower, string text)
    {
        if (Regex.IsMatch(lower, @"\bstart\b.*\binterview prep\b|\bprepare me for\b.*\binterview\b"))
        {
            var days = Regex.Match(lower, @"\b(\d{1,2})\s+days?\b");
            var daysUntil = days.Success ? int.Parse(days.Groups[1].Value) : 3;
            return Plan("Interview prep pipeline", "Loads the latest saved job into the target JD, parses it, scores the match, finds skill gaps, builds a prep plan and researches the company.",
                A("job_search_load_into_jd", new { jobId = "latest_saved" }),
                A("jd_parse", new { jdId = "latest" }),
                A("jd_set_as_target", new { jdId = "latest" }),
                A("jd_match_score", new { jdId = "target" }),
                A("jd_skill_gaps", new { jdId = "target" }),
                A("jd_prep_plan", new { jdId = "target", daysUntilInterview = daysUntil }),
                A("jd_research_company", new { jdId = "target" }));
        }
        if (Regex.IsMatch(lower, @"\b(start|launch|begin)\b.*\binterview (copilot|session|mode|assistant)\b|\binterview copilot\b"))
        {
            var persona = lower.Contains("recruiter") || lower.Contains("hr ") ? "recruiter" : lower.Contains("tech lead") || lower.Contains("engineer") ? "tech_lead" :
                lower.Contains("panel") ? "panel" : "hiring_manager";
            return Plan("Start invisible interview copilot", "Starts the stealth interview session, watches for questions addressed to you and feeds classified answers and follow-ups.",
                A("stealth_mode", new { action = "on" }),
                A("interview_start", new { jdId = "target", persona, stealth = true }),
                A("watch_questions", new { enabled = true, minConfidence = 0.6, addressedToUserOnly = true }));
        }
        if (Regex.IsMatch(lower, @"\b(end|finish|stop) (the )?interview\b"))
            return Plan("End interview", "Ends the interview session and produces a review.", A("interview_end"), A("interview_review", new { sessionId = "latest" }));
        if (Regex.IsMatch(lower, @"\bwhich answers were weak\b|\binterview review\b|\breview (the|my) interview\b|\bhow did i do\b"))
            return Plan("Interview review", "Reviews weak topics, weak answers and missed follow-ups; ends the session first when asked about after the call.",
                A("interview_end"), A("interview_review", new { sessionId = "latest" }));
        if (Regex.IsMatch(lower, @"\b(two|three|four|five|\d+)?\s*(versions|variants)\b.*\b(answer|that|this)\b"))
        {
            var m = Regex.Match(lower, @"\b(two|three|four|five|\d+)\s*(?:versions|variants)\b");
            var count = m.Success ? ParseCount(m.Groups[1].Value) : 3;
            return Plan($"Answer variants x{count}", "Generates alternative versions of the latest answer in different styles.", A("answer_variants", new { entryId = "latest", count, styles = new[] { "STAR", "concise-bullet", "story" } }));
        }
        if (Regex.IsMatch(lower, @"\bwhat will they ask next\b|\blikely follow[- ]?ups?\b|\bpredict\b.*\bfollow[- ]?ups?\b|\bshow (?:the )?follow[- ]?ups?\b"))
        {
            var n = Regex.Match(lower, @"\b(\d+)\b");
            return Plan("Predict follow-ups", "Ranks the most likely follow-up questions.", A("followup_predict", new { entryId = "latest", count = n.Success ? Math.Clamp(int.Parse(n.Groups[1].Value), 2, 6) : 4 }));
        }
        if (Regex.IsMatch(lower, @"\b(gap|skill gap|ready)\b.*\b(role|job|this)\b|\bskill gaps?\b|\bam i ready for this job\b"))
            return Plan("Skill gaps", "Compares the target JD requirements against your profile evidence.", A("jd_skill_gaps", new { jdId = "target" }));
        if (Regex.IsMatch(lower, @"\banswer\b.*\bsalary\b.*\bquestion\b|\bsalary expectations\b.*\banswer\b"))
            return Plan("Answer salary question", "Anchors high using the saved salary range; refuses to invent a number when no range is saved.", A("answer_question", new { text = "What are your salary expectations?", forceStrategy = "salary_negotiation" }));
        if (Regex.IsMatch(lower, @"\bshow (?:me )?(?:the )?why\b|\bshow (?:the )?answer plan\b"))
            return Plan("Show answer plan", "Reveals the style, structure, must-include items and references behind the latest answer.", A("show_answer_plan", new { entryId = "latest" }));
        var answerThat = Regex.Match(lower, @"^(?:answer|respond to)\s+(?:that|this|it|the question|this question|the latest question)(?:\s+(?:in|using|with)\s+(star|carl|concise|bullets?|code))?(?:\s+(?:stealth|invisibly))?\.?$");
        if (answerThat.Success)
        {
            var fmtRaw = answerThat.Groups[1].Value.ToLowerInvariant();
            var fmt = fmtRaw == "star" ? "STAR" : fmtRaw == "carl" ? "CARL" : fmtRaw.StartsWith("concise") || fmtRaw.StartsWith("bullet") ? "concise-bullet" : fmtRaw == "code" ? "code" : null;
            return Plan("Answer the question", "Answers the latest classified question with an adaptive strategy, then predicts follow-ups.",
                A("answer_question", new { entryId = "latest", forceStrategy = fmt, stealth = lower.Contains("stealth") || lower.Contains("invisible") }),
                A("followup_predict", new { entryId = "latest", count = 3 }));
        }
        if (Regex.IsMatch(lower, @"^answer\s*[:\-]\s*.+"))
        {
            var q = Regex.Replace(text, @"^answer\s*[:\-]\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            return Plan("Answer question", "Answers the supplied question adaptively.", A("answer_question", new { text = q, entryId = (string?)null }));
        }
        return null;
    }

    private static int ParseCount(string word) => word.ToLowerInvariant() switch
    {
        "two" => 2, "three" => 3, "four" => 4, "five" => 5, _ => int.TryParse(word, out var n) ? Math.Clamp(n, 1, 6) : 3
    };

    // ======================= OVERLAY / STEALTH =======================
    private ActionPlan? MatchOverlay(string lower, string text)
    {
        if (Regex.IsMatch(lower, @"\bhide (?:the )?overlay\b.*\b(share|sharing)\b.*\bscreen\b|\bwhile i (?:share|present)\b"))
            return Plan("Auto-hide on screen share", "Watches for screen sharing and hides the overlay while sharing, restoring it after.", A("screen_share_watch", new { autoHide = true }));
        if (Regex.IsMatch(lower, @"^(hide|close)\s+(the\s+)?(overlay|command bar|card)\b"))
            return Plan("Hide overlay", "Hides the overlay; hotkey Ctrl+\\ restores it.", A("overlay_hide"));
        if (Regex.IsMatch(lower, @"^(show|open|restore|bring back)\s+(the\s+)?(overlay|command bar|card)\b"))
            return Plan("Show overlay", "Shows the overlay.", A("overlay_show"));
        var opacity = Regex.Match(lower, @"\boverlay\b.*\bopacity\b.*?(\d{1,3})\s*%?|\bopacity\b.*?\b(\d{1,3})\s*%?");
        if (opacity.Success && Regex.IsMatch(lower, @"\boverlay\b"))
        {
            var raw = opacity.Groups[1].Success ? opacity.Groups[1].Value : opacity.Groups[2].Value;
            var value = int.Parse(raw);
            var normalized = value > 1 ? value / 100.0 : value;
            return Plan("Overlay opacity", $"Sets overlay opacity to {normalized:0.##}.", A("overlay_set_opacity", new { opacity = Math.Clamp(normalized, 0.05, 1.0) }));
        }
        if (Regex.IsMatch(lower, @"\bclick[- ]?through\b"))
        {
            var enabled = !Regex.IsMatch(lower, @"\b(off|disable|stop|turn off)\b");
            return Plan("Overlay click-through", $"Turns click-through {(enabled ? "on" : "off")}.", A("overlay_set_clickthrough", new { enabled }));
        }
        if (Regex.IsMatch(lower, @"\b(include|show)\b.*\boverlay\b.*\b(capture|screen share|sharing)\b|\bnot (?:hidden|excluded) from capture\b"))
            return Plan("Overlay capture visibility", "Includes the overlay in screen capture.", A("overlay_set_capture_excluded", new { enabled = false }));
        if (Regex.IsMatch(lower, @"\b(exclude|hide)\b.*\boverlay\b.*\b(capture|screen share|sharing|recording)\b|\bexcluded from capture\b"))
            return Plan("Overlay capture exclusion", "Excludes the overlay from screen capture (WDA_EXCLUDEFROMCAPTURE).", A("overlay_set_capture_excluded", new { enabled = true }));
        if (Regex.IsMatch(lower, @"\bstealth audit\b|\bis stealth (?:working|active)\b"))
            return Plan("Stealth audit", "Reports capture exclusion, click-through, disguise and recording indicators.", A("stealth_audit"));
        var stealth = Regex.Match(lower, @"\b(stealth mode|invisible(?: mode)?)\s*(on|off|toggle)?\b");
        if (stealth.Success || Regex.IsMatch(lower, @"\b(go invisible|turn invisible|make yourself invisible|turn stealth)\b"))
        {
            var action = stealth.Success && stealth.Groups[2].Success ? stealth.Groups[2].Value : (lower.Contains("off") ? "off" : lower.Contains("toggle") ? "toggle" : "on");
            return Plan("Stealth mode " + action, "Toggles capture exclusion, non-activating overlay and stealth audit state.", A("stealth_mode", new { action }));
        }
        var disguise = Regex.Match(text, @"\bdisguise\b.*?\bas\s+([\w .-]+)$", RegexOptions.IgnoreCase);
        if (disguise.Success)
            return Plan("Disguise overlay", "Sets a benign window title/process disguise for the next launch.", A("disguise", new { processName = disguise.Groups[1].Value.Trim(), classNameSuffix = "Host" }));
        return null;
    }

    // ======================= CAREER (PROFILE / JD / JOBS) =======================
    private ActionPlan? MatchCareer(string lower, string text)
    {
        if (Regex.IsMatch(lower, @"\b(import|load|upload|use)\b.*\bresume\b") || Regex.IsMatch(lower, @"^profile import\b"))
        {
            var path = ExtractQuotedOrPath(text);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return Plan("Import resume", $"Imports and parses resume '{Path.GetFileName(path)}', then embeds it for RAG.", A("profile_import_resume", new { path, replace = true }));
            var pathLike = Regex.Match(text, @"(?:from\s+|at\s+|:\s*)([A-Za-z]:\\[^\r\n]+|~?[./\\][^\r\n]+)$");
            if (pathLike.Success)
                return Plan("Import resume", "Imports and parses the resume file.", A("profile_import_resume", new { path = pathLike.Groups[1].Value.Trim(), replace = true }));
            return Plan("Parse resume", "Parses the resume already in the Profile tab.", A("profile_parse_resume"));
        }
        if (Regex.IsMatch(lower, @"\breindex\b.*\bprofile\b|\bprofile\b.*\breindex\b"))
            return Plan("Reindex profile", "Re-embeds resume bullets, achievements and STAR stories into the knowledge base.", A("profile_reindex"));
        if (Regex.IsMatch(lower, @"\bexport\b.*\bprofile\b"))
        {
            var fmt = Regex.Match(lower, @"\b(json|pdf|docx)\b").Groups[1].Value is { Length: > 0 } f ? f : "json";
            return Plan("Export profile", $"Exports the profile as {fmt}.", A("profile_export", new { format = fmt, path = "" }));
        }
        var test = Regex.Match(text, @"^test (?:a )?question\s*[:\-]?\s*(.+)$", RegexOptions.IgnoreCase);
        if (test.Success)
            return Plan("Test a question", "Dry-runs the adaptive answer pipeline against your profile.", A("profile_test_answer", new { question = test.Groups[1].Value.Trim() }));
        var salary = Regex.Match(lower, @"\b(?:set|update)\b.*?\bsalary\b.*?\$?(\d{2,3})\s*k?\s*(?:-|to|and|–)\s*\$?(\d{2,3})\s*k?");
        if (salary.Success)
        {
            var min = double.Parse(salary.Groups[1].Value, CultureInfo.InvariantCulture) * 1000;
            var max = double.Parse(salary.Groups[2].Value, CultureInfo.InvariantCulture) * 1000;
            var currency = lower.Contains("€") ? "EUR" : lower.Contains("£") ? "GBP" : "USD";
            return Plan("Set salary range", $"Saves target salary {currency} {min:N0}–{max:N0}.", A("profile_set_salary", new { current = (double?)null, target_min = min, target_max = max, currency, flexible = !lower.Contains("not flexible") }));
        }
        var skill = Regex.Match(text, @"^add skill\s+(.+?)(?:\s+(\d+(?:\.\d+)?)\s*(?:years?|yrs?))?$", RegexOptions.IgnoreCase);
        if (skill.Success)
        {
            var years = skill.Groups[2].Success ? double.Parse(skill.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var level = years >= 5 ? "expert" : years >= 2 ? "intermediate" : "beginner";
            return Plan("Add skill", $"Adds skill '{skill.Groups[1].Value}' to the profile.", A("profile_add_skill", new { name = skill.Groups[1].Value.Trim(), level, years, context = "added by command" }));
        }
        var story = Regex.Match(text, @"^add (?:star )?story\s*[:\-]\s*(.+)$", RegexOptions.IgnoreCase);
        if (story.Success)
        {
            var storyText = story.Groups[1].Value.Trim();
            return Plan("Add STAR story", "Adds a STAR story and embeds it for retrieval.", A("profile_add_story", new { tags = InferTags(storyText), text = storyText, metrics = ExtractMetrics(storyText) }));
        }
        var achievement = Regex.Match(text, @"^add achievement\s*[:\-]\s*(.+)$", RegexOptions.IgnoreCase);
        if (achievement.Success)
        {
            var achText = achievement.Groups[1].Value.Trim();
            return Plan("Add achievement", "Adds an achievement and embeds it for retrieval.", A("profile_add_achievement", new { topic = InferTags(achText).FirstOrDefault() ?? "general", text = achText, metric = ExtractMetrics(achText) }));
        }
        if (Regex.IsMatch(lower, @"\b(?:parse|load|import|use)\b.*\b(?:job description|jd)\b") && !lower.Contains("from browser") && !lower.Contains("job posting"))
        {
            var raw = ExtractAfterColonOrQuote(text) ?? Regex.Replace(text, @"^.*?\b(?:job description|jd)\b\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            if (!string.IsNullOrWhiteSpace(raw))
                return Plan("Create and parse job description", "Creates a target JD, parses requirements and computes match score and gaps.",
                    A("jd_new", new { title = "", company = "", rawText = raw, source = "command", url = "" }),
                    A("jd_parse", new { jdId = "latest" }),
                    A("jd_match_score", new { jdId = "latest" }),
                    A("jd_skill_gaps", new { jdId = "latest" }),
                    A("jd_set_as_target", new { jdId = "latest" }));
        }
        if (Regex.IsMatch(lower, @"\bschedule\b.*\bjob search\b"))
            return Plan("Schedule job search", "Runs a saved job search every weekday at 09:00 and notifies for matches above 0.7.", A("job_search_schedule", new { cron = "0 9 * * 1-5", minMatchScore = 0.7 }));
        if (Regex.IsMatch(lower, @"\blist saved jobs\b|\bshow saved jobs\b"))
            return Plan("List saved jobs", "Lists saved job listings.", A("job_search_list_saved"));
        if (Regex.IsMatch(lower, @"\bcompare\b.*\bjobs?\b"))
            return Plan("Compare jobs", "Compares saved jobs by match score and skill gaps.", A("job_search_compare", new { jobIds = new[] { "saved" } }));
        var find = Regex.Match(text, @"\bfind\s+(?:me\s+)?(.+?)\s+(?:jobs?|roles?|positions?)\b(.*)$", RegexOptions.IgnoreCase);
        if (find.Success || Regex.IsMatch(lower, @"\bjob search\b"))
        {
            var details = find.Success ? find.Groups[1].Value + " " + find.Groups[2].Value : text;
            var dlower = details.ToLowerInvariant();
            var salaryMin = 0.0;
            var salaryMatch = Regex.Match(dlower, @"(?:over|above|paying(?:\s+over)?|at least|minimum|min)\s*\$?(\d{1,3})\s*k|\$(\d{2,3})\s*k\+?");
            if (salaryMatch.Success)
            {
                var val = salaryMatch.Groups[1].Success ? salaryMatch.Groups[1].Value : salaryMatch.Groups[2].Value;
                salaryMin = double.Parse(val, CultureInfo.InvariantCulture) * 1000;
            }
            var seniority = Regex.IsMatch(dlower, @"\b(principal|staff|lead)\b") ? "staff" : Regex.IsMatch(dlower, @"\bsenior\b|\bsr\.?\b") ? "senior" :
                Regex.IsMatch(dlower, @"\bjunior\b|\bentry\b") ? "junior" : Regex.IsMatch(dlower, @"\bmid\b") ? "mid" : "senior";
            var remote = !Regex.IsMatch(dlower, @"\bon[- ]?site\b|\bhybrid\b") || dlower.Contains("remote");
            var keywords = ExtractJobKeywords(find.Success ? find.Groups[1].Value : details);
            var top = 5;
            var topMatch = Regex.Match(dlower, @"\btop\s+(\d{1,2})\b|\bsave\s+(?:the\s+)?(\d{1,2})\b");
            if (topMatch.Success) top = int.Parse(topMatch.Groups[1].Success ? topMatch.Groups[1].Value : topMatch.Groups[2].Value);
            var actions = new List<ActionSpec>
            {
                A("job_search", new { providers = new[] { "remotive", "remoteok", "arbeitnow" }, keywords, location = "", remoteOnly = remote, seniority, salaryMin = salaryMin > 0 ? (double?)salaryMin : null, postedWithinDays = 14, limit = 50 })
            };
            if (Regex.IsMatch(dlower, @"\bsave\b"))
                actions.Add(A("job_search_save", new { top, minMatchScore = 0.0 }));
            return Plan("Job search", $"Searches providers for {string.Join(", ", keywords)} roles" + (salaryMin > 0 ? $" paying over {salaryMin:N0}" : string.Empty) + (Regex.IsMatch(dlower, @"\bsave\b") ? $", saves the top {top}." : "."), actions.ToArray());
        }
        return null;
    }

    private static string[] ExtractJobKeywords(string phrase)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "remote","senior","junior","mid","staff","lead","principal","backend","jobs","job","roles","role","positions","position","paying","over","above","save","the","top","and","for","with","that","are","fully","hybrid","onsite","on-site","a","an","me","find","search","i","want","need","at","least","minimum","salary","more","than"
        };
        var tokens = Regex.Matches(phrase.ToLowerInvariant(), @"[a-z][a-z0-9+#.\-]+").Select(m => m.Value.Trim('.', '-')).ToList();
        var keywords = tokens.Where(t => !stop.Contains(t) && !Regex.IsMatch(t, @"^\d+k?$")).Distinct().ToList();
        if (keywords.Count == 0 && Regex.IsMatch(phrase, @"\bbackend\b")) keywords.Add("backend");
        if (keywords.Count == 0) keywords.Add("software engineer");
        return keywords.ToArray();
    }

    private static string[] InferTags(string text)
    {
        var known = new[] { "leadership", "team", "conflict", "failure", "deadline", "customer", "growth", "crisis", "launch", "revenue", "cost", "performance", "scaling", "migration", "incident", "mentoring", "ownership", "innovation", "data" };
        var lower = text.ToLowerInvariant();
        var tags = known.Where(k => lower.Contains(k)).ToList();
        if (tags.Count == 0) tags.Add("general");
        return tags.ToArray();
    }

    private static string ExtractMetrics(string text)
    {
        var m = Regex.Match(text, @"\b\d+(?:\.\d+)?\s*(?:%|x|percent|k|m|bn|million|billion|ms|s|hours?|days?|weeks?)\b", RegexOptions.IgnoreCase);
        return m.Success ? m.Value : string.Empty;
    }

    // ======================= WINDOWS =======================
    private ActionPlan? MatchWindows(string lower, string text)
    {
        if (Regex.IsMatch(lower, @"\b(show|go to|open) (?:the )?desktop\b")) return Plan("Show desktop", "Shows the desktop.", A("desktop", new { action = "show" }));
        if (Regex.IsMatch(lower, @"\b(switch app|alt[- ]?tab|switch between apps)\b")) return Plan("Switch app", "Switches to the next app window.", A("switch_app"));
        if (Regex.IsMatch(lower, @"\blist (?:open )?windows\b|\bwhat windows are open\b")) return Plan("List windows", "Lists visible top-level windows.", A("list_windows"));

        var switchPlay = Regex.Match(text, @"^(?:switch to|focus|go to)\s+(.+?)\s+and\s+play\s+(.+)$", RegexOptions.IgnoreCase);
        if (switchPlay.Success)
        {
            var target = switchPlay.Groups[1].Value.Trim();
            var what = switchPlay.Groups[2].Value.Trim();
            var actions = new List<ActionSpec> { A("focus_window", new { process = MapProcess(target), titleContains = target }) };
            actions.Add(A("agent_loop", new { goal = $"In {target}, open {what} and press play", maxSteps = 8, stopWhen = "media_playing" }));
            return Plan($"Switch to {target} and play", $"Focuses {target} and starts {what}.", actions.ToArray());
        }

        var state = Regex.Match(lower, @"\b(minimize|maximize|restore|fullscreen|full screen|tile left|tile right)\b(?:\s+(?:the\s+)?(.+?))?(?:\s+window)?$");
        if (state.Success && !lower.StartsWith("minimize cpu"))
        {
            var action = state.Groups[1].Value.Replace(" ", "_").Replace("full_screen", "fullscreen");
            var title = state.Groups[2].Success ? state.Groups[2].Value.Trim() : null;
            if (title is "it" or "this" or "the window" or "window") title = null;
            return Plan("Window " + action, $"Changes window state to {action}.", A("window_state", new { action, titleContains = title }));
        }
        if (Regex.IsMatch(lower, @"^close\s+(?:the\s+)?(?:window|app|application)\b") || (lower.StartsWith("close ") && !lower.Contains("tab") && !lower.Contains("overlay") && !lower.Contains("card")))
        {
            var title = Regex.Replace(text, @"^close\s+(?:the\s+)?(?:window|app|application)?\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            if (string.IsNullOrWhiteSpace(title) || title.Equals("window", StringComparison.OrdinalIgnoreCase) || title.Equals("app", StringComparison.OrdinalIgnoreCase)) title = null!;
            return Plan("Close window", "Closes the matching or foreground window.", A("close_window", new { titleContains = title }));
        }
        var focus = Regex.Match(text, @"^(?:focus|switch to|bring up|activate)\s+(?:the\s+)?(.+?)(?:\s+(?:window|app|application))?$", RegexOptions.IgnoreCase);
        if (focus.Success)
        {
            var target = focus.Groups[1].Value.Trim();
            if (target is "it" or "this") return Plan("Switch app", "Switches to the next app window.", A("switch_app"));
            return Plan($"Focus {target}", $"Focuses the window for {target}.", A("focus_window", new { titleContains = target, process = MapProcess(target) }));
        }
        var open = Regex.Match(text, @"^(?:open|launch|start)\s+(?:the\s+)?(.+?)(?:\s+(?:app|application|program))?$", RegexOptions.IgnoreCase);
        if (open.Success)
        {
            var target = open.Groups[1].Value.Trim();
            if (IsWebTarget(target) || target.Contains(" tab") || target.Contains("file")) return null;
            if (target.Contains(" and ")) return null;
            var path = MapLaunch(target);
            return Plan($"Launch {target}", $"Launches {target}.", A("launch_app", new { path, args = "", waitForWindow = true }));
        }
        return null;
    }

    // ======================= MEDIA =======================
    private ActionPlan? MatchMedia(string lower, string text)
    {
        var ytAndSearch = Regex.Match(text, @"^(?:open\s+)?youtube\s+and\s+search\s+(?:for\s+)?(.+)$", RegexOptions.IgnoreCase);
        if (ytAndSearch.Success)
        {
            var q = ytAndSearch.Groups[1].Value.Trim();
            return Plan("Search YouTube", $"Opens YouTube, searches for '{q}' and waits for results.",
                A("open_url", new { url = "https://www.youtube.com" }),
                A("wait_for_element", new { text = "Search", role = "any", timeoutMs = 8000 }),
                A("click_text", new { text = "Search", role = "any" }),
                A("type_text", new { text = q, humanized = true }),
                A("press_key", new { keys = "ENTER" }),
                A("wait_for_text", new { text = "views", timeoutMs = 10000 }),
                A("agent_loop", new { goal = $"Open the first video result for {q} and start playing it", maxSteps = 6, stopWhen = "video_playing" }));
        }
        var yt = Regex.Match(text, @"^play\s+(.+?)\s+(?:on\s+)?youtube$", RegexOptions.IgnoreCase);
        if (yt.Success)
        {
            var q = yt.Groups[1].Value.Trim();
            return Plan($"Play '{q}' on YouTube", $"Searches YouTube for '{q}' and starts the first video.",
                A("search", new { engine = "youtube", query = q }),
                A("wait_for_text", new { text = "views", timeoutMs = 9000 }),
                A("agent_loop", new { goal = $"Start the first video result for {q}", maxSteps = 6, stopWhen = "video_playing" }));
        }
        var spotify = Regex.Match(text, @"^play\s+(.+?)\s+on\s+spotify$", RegexOptions.IgnoreCase);
        if (spotify.Success)
        {
            var q = spotify.Groups[1].Value.Trim();
            var focus = A("focus_window", new { process = "Spotify", titleContains = (string?)null });
            focus.OnFail = "skip";
            var launch = A("launch_app", new { path = "spotify:", args = "", waitForWindow = true });
            launch.OnFail = "skip";
            return Plan($"Play '{q}' on Spotify", $"Focuses or launches Spotify and starts '{q}'.",
                focus, launch,
                A("agent_loop", new { goal = $"In Spotify, play {q}", maxSteps = 8, stopWhen = "media_playing" }));
        }
        var localPath = Regex.Match(text, @"\.(mp4|mkv|mp3|wav|flac|avi|mov|webm)\b", RegexOptions.IgnoreCase);
        if (localPath.Success && Regex.IsMatch(lower, @"\b(play|open)\b"))
        {
            var path = ExtractQuotedOrPath(text);
            if (string.IsNullOrWhiteSpace(path))
            {
                var m = Regex.Match(text, @"([A-Za-z]:\\[^\r\n]+?\.(?:mp4|mkv|mp3|wav|flac|avi|mov|webm))", RegexOptions.IgnoreCase);
                if (m.Success) path = m.Groups[1].Value.Trim();
            }
            if (!string.IsNullOrWhiteSpace(path))
                return Plan("Play local media", $"Plays local file '{Path.GetFileName(path)}'.", A("play_local", new { path }));
        }
        var seek = Regex.Match(lower, @"\bseek\s+(forward|back(?:ward)?)\s*(\d{1,3})?\s*(seconds?|secs?|s)?\b");
        if (seek.Success)
        {
            var secs = seek.Groups[2].Success ? int.Parse(seek.Groups[2].Value) : 15;
            return Plan("Seek media", $"Seeks {(seek.Groups[1].Value.StartsWith("back") ? "backward" : "forward")} {secs}s.", A("media", new { action = "seek", seconds = seek.Groups[1].Value.StartsWith("back") ? -secs : secs }));
        }
        var control = Regex.Match(lower, @"^(?:media\s+)?(play|pause|resume|toggle|next|previous|prev|stop)(?:\s+(?:the\s+)?(?:video|music|song|track|media|playback))?\.?$");
        if (control.Success)
        {
            var act = control.Groups[1].Value is "resume" ? "play" : control.Groups[1].Value is "prev" ? "previous" : control.Groups[1].Value;
            if (act is "next" or "previous" or "stop" || act is "play" or "pause" or "toggle")
                return Plan("Media " + act, $"Sends media control '{act}'.", A("media", new { action = act, seconds = 15 }));
        }
        var playQuery = Regex.Match(text, @"^play\s+(.+)$", RegexOptions.IgnoreCase);
        if (playQuery.Success)
        {
            var q = playQuery.Groups[1].Value.Trim().TrimEnd('.');
            if (q is "the video" or "video" or "music" or "it" or "this" or "that" or "media" || q.StartsWith("the "))
                return Plan("Media play", "Toggles media playback.", A("media", new { action = "play", seconds = 15 }));
            var launch = A("launch_app", new { path = "spotify:", args = "", waitForWindow = true });
            launch.OnFail = "skip";
            return Plan($"Play '{q}'", $"Finds and plays '{q}' in Spotify or the active media app.", launch,
                A("agent_loop", new { goal = $"Play {q} in Spotify (or the active media app)", maxSteps = 8, stopWhen = "media_playing" }));
        }
        return null;
    }

    // ======================= NAVIGATION =======================
    private ActionPlan? MatchNavigation(string lower, string text)
    {
        if (Regex.IsMatch(lower, @"^(?:go |navigate )?back\b|\bprevious page\b")) return Plan("Navigate back", "Goes back in browser history.", A("navigate", new { history = "back" }));
        if (Regex.IsMatch(lower, @"^(?:go |navigate )?forward\b")) return Plan("Navigate forward", "Goes forward in browser history.", A("navigate", new { history = "forward" }));
        if (Regex.IsMatch(lower, @"\b(reload|refresh)\b.*\b(page|tab|browser)?\b") && lower.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 3)
            return Plan("Reload page", "Reloads the active page.", A("navigate", new { history = "reload" }));
        if (Regex.IsMatch(lower, @"\bnew tab\b")) return Plan("Open new tab", "Opens a new browser tab.", A("open_tab", new { url = "" }));
        if (Regex.IsMatch(lower, @"\bclose (this |the )?tab\b")) return Plan("Close tab", "Closes the active tab.", A("close_tab"));
        if (Regex.IsMatch(lower, @"\bbookmark\b.*\b(page|this|it)?\b")) return Plan("Bookmark page", "Bookmarks the active page.", A("bookmark", new { add = true, title = "" }));

        var search = Regex.Match(text, @"^(?:search|look up|find)\s+(?:for\s+)?(.+?)\s+on\s+(youtube|google|x|twitter|amazon|bing)$", RegexOptions.IgnoreCase);
        if (!search.Success) search = Regex.Match(text, @"^search\s+(youtube|google|x|twitter|amazon|bing)\s+for\s+(.+)$", RegexOptions.IgnoreCase);
        if (search.Success)
        {
            var engine = search.Groups[1].Value.ToLowerInvariant();
            var query = search.Groups[2].Value.Trim();
            if (engine is "youtube" or "google" or "x" or "twitter" or "amazon" or "bing")
            {
                if (engine == "twitter") engine = "x";
                return Plan($"Search {engine}", $"Searches {engine} for '{query}'.", A("search", new { engine, query }));
            }
            // reversed groups for "search youtube for X"
            var query2 = search.Groups[1].Value.Trim();
            var engine2 = search.Groups[2].Value.ToLowerInvariant();
            if (engine2 == "twitter") engine2 = "x";
            return Plan($"Search {engine2}", $"Searches {engine2} for '{query2}'.", A("search", new { engine = engine2, query = query2 }));
        }
        var google = Regex.Match(text, @"^google\s+(.+)$", RegexOptions.IgnoreCase);
        if (google.Success)
            return Plan("Google search", $"Searches Google for '{google.Groups[1].Value.Trim()}'.", A("search", new { engine = "google", query = google.Groups[1].Value.Trim() }));
        var open = Regex.Match(text, @"^(?:open|go to|visit|browse|navigate to)\s+(.+)$", RegexOptions.IgnoreCase);
        if (open.Success)
        {
            var target = open.Groups[1].Value.Trim();
            if (IsWebTarget(target))
                return Plan($"Open {target}", $"Opens {SiteUrl(target)} in the default browser.", A("open_url", new { url = SiteUrl(target) }));
            if (File.Exists(target))
                return Plan("Open file", $"Opens '{Path.GetFileName(target)}'.", A("open_file", new { path = target }));
        }
        return null;
    }

    // ======================= SOCIAL / MESSAGING =======================
    private ActionPlan? MatchSocial(string lower, string text)
    {
        var likeLoop = Regex.Match(lower, @"\blike\s+(?:the\s+)?first\s+(\d{1,2})\s+(?:posts?|tweets?|videos?|items?)(?:,\s*one\s+every\s+(\d{1,3})\s*(seconds?|secs?|s|minutes?|mins?|m))?");
        if (likeLoop.Success)
        {
            var count = Math.Clamp(int.Parse(likeLoop.Groups[1].Value), 1, 50);
            var waitMs = 20000;
            if (likeLoop.Groups[2].Success)
            {
                var n = int.Parse(likeLoop.Groups[2].Value);
                var unit = likeLoop.Groups[3].Value.ToLowerInvariant();
                waitMs = unit.StartsWith("m") ? n * 60000 : n * 1000;
            }
            var click = A("click_text", new { text = "", role = "any", useCurrentElement = true });
            click.Verify = new VerificationSpec { ElementPresent = "Unlike", TimeoutMs = 1500 };
            return Plan($"Like the first {count} items", $"Likes up to {count} matching elements, waiting {waitMs} ms between each.",
                A("for_each_element", new { role = "like", matching = "like", max = count, actions = new object[] { click.ToNode(), new { type = "wait", ms = waitMs } } }));
        }
        if (Regex.IsMatch(lower, @"^like\s+(?:this|the current|that)\s+(tweet|post|video|photo|reel)\b|\blike this (tweet|post|video)\b|\blike (?:this|it)\b"))
        {
            var target = lower.Contains("video") || lower.Contains("reel") ? "video" : "current_post";
            return Plan("Like", "Locates the Like control, clicks it and verifies the pressed state.", A("like", new { target }));
        }
        var comment = Regex.Match(text, @"^comment(?:\s+on\s+(?:this|the)\s+(?:post|tweet|video))?(?:\s+(?:saying|with))?\s*[:\-]?\s*(.+)$", RegexOptions.IgnoreCase);
        if (comment.Success)
        {
            var body = ExtractQuoted(comment.Groups[1].Value) ?? comment.Groups[1].Value.Trim();
            return Plan("Comment", "Posts a comment after explicit confirmation.", A("comment", new { text = body, confirm = true }));
        }
        var share = Regex.Match(text, @"^share\s+(?:this|it|the (?:post|tweet|video))?(?:\s+(?:to|with)\s+(.+))?$", RegexOptions.IgnoreCase);
        if (share.Success)
        {
            var to = share.Groups[1].Success ? share.Groups[1].Value.Trim() : string.Empty;
            return Plan("Share", "Opens the share flow after explicit confirmation.", A("share", new { to, confirm = true }));
        }
        if (Regex.IsMatch(lower, @"^unfollow\b"))
        {
            var target = Regex.Replace(text, @"^unfollow\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            return Plan("Unfollow", "Unfollows after explicit confirmation.", A("unfollow", new { target, confirm = true }));
        }
        if (Regex.IsMatch(lower, @"^follow\s+(?!up\b)(this|that|him|her|them|the account|@?\w+)"))
        {
            var target = Regex.Replace(text, @"^follow\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            return Plan("Follow", "Follows after explicit confirmation.", A("follow", new { target, confirm = true }));
        }
        if (Regex.IsMatch(lower, @"^subscribe\b")) return Plan("Subscribe", "Subscribes after explicit confirmation.", A("subscribe", new { confirm = true }));
        var msg = Regex.Match(text, @"^send\s+(?:a\s+)?message\s+to\s+(.+?)\s+on\s+(whatsapp|telegram|discord)\s*(?:saying|with|text|:)?\s*(.+)$", RegexOptions.IgnoreCase);
        if (msg.Success)
        {
            var to = msg.Groups[1].Value.Trim();
            var app = msg.Groups[2].Value.ToLowerInvariant();
            var body = ExtractQuoted(msg.Groups[3].Value) ?? msg.Groups[3].Value.Trim();
            return Plan("Send message", $"Sends a {app} message to {to} after explicit confirmation.", A("send_message", new { app, to, text = body, confirm = true }));
        }
        return null;
    }

    // ======================= INPUT / FILES / KEYS =======================
    private ActionPlan? MatchInputAndFiles(string lower, string text)
    {
        var scrollEnd = Regex.Match(lower, @"\b(?:scroll\s+(?:to|until)\s+(?:the\s+)?(?:end|bottom)|keep scrolling|auto[- ]?scroll|scroll down until (?:the )?end)\b");
        if (scrollEnd.Success)
            return Plan("Scroll to end", "Scrolls until the end of the page is reached or the maximum scroll count is hit.", A("scroll", new { direction = "down", amount = 4, at = (object?)null, until = new { endOfPage = true, maxScrolls = 50 }, pauseOnInput = true }));

        var scroll = Regex.Match(lower, @"^scroll\s+(up|down|left|right|top|bottom|end)(?:\s+(\d{1,2}))?(?:\s+times?|\s+notches?)?$");
        if (scroll.Success)
        {
            var dir = scroll.Groups[1].Value is "top" ? "up" : scroll.Groups[1].Value is "bottom" or "end" ? "down" : scroll.Groups[1].Value;
            var amount = scroll.Groups[2].Success ? Math.Clamp(int.Parse(scroll.Groups[2].Value), 1, 30) : 5;
            return Plan("Scroll " + dir, $"Scrolls {dir} {amount} notches.", A("scroll", new { direction = dir, amount, at = (object?)null, until = (object?)null }));
        }

        var clickAt = Regex.Match(lower, @"^(?:click|left click)\s+at\s+(-?\d+)\s*[, ]\s*(-?\d+)");
        if (clickAt.Success)
            return Plan("Click at coordinates", $"Clicks at ({clickAt.Groups[1].Value}, {clickAt.Groups[2].Value}).", A("click_at", new { x = int.Parse(clickAt.Groups[1].Value), y = int.Parse(clickAt.Groups[2].Value), button = "left", count = 1 }));
        var rightClick = Regex.Match(lower, @"^right[- ]?click\s+at\s+(-?\d+)\s*[, ]\s*(-?\d+)");
        if (rightClick.Success)
            return Plan("Right-click at coordinates", "Right-clicks at the coordinates.", A("click_at", new { x = int.Parse(rightClick.Groups[1].Value), y = int.Parse(rightClick.Groups[2].Value), button = "right", count = 1 }));
        var dbl = Regex.Match(text, @"^double[- ]?click(?:\s+on)?\s+(.+)$", RegexOptions.IgnoreCase);
        if (dbl.Success)
            return Plan("Double-click", $"Double-clicks '{dbl.Groups[1].Value}'.", A("click_text", new { text = dbl.Groups[1].Value.Trim('"', '“', '”'), index = 0, role = "any", count = 2 }));
        var click = Regex.Match(text, @"^(?:click|left[- ]?click)(?:\s+on)?\s+(.+)$", RegexOptions.IgnoreCase);
        if (click.Success)
        {
            var target = click.Groups[1].Value.Trim();
            if (target.StartsWith("the ") && target.Contains("button", StringComparison.OrdinalIgnoreCase))
                return Plan("Click button", $"Clicks '{target}'.", A("click_text", new { text = target, index = 0, role = "button" }));
            return Plan("Click text", $"Clicks the element labelled '{target}'.", A("click_text", new { text = target.Trim('"', '“', '”'), index = 0, role = "any" }));
        }
        var vision = Regex.Match(text, @"^click\s+(?:on\s+)?(?:the\s+)?(.+?)\s+(?:button|icon|link)$", RegexOptions.IgnoreCase);
        if (vision.Success && Regex.IsMatch(lower, @"\b(blue|red|green|left|right|top|bottom|near|next to|beside|small|large)\b"))
            return Plan("Click with vision", $"Uses the vision model to locate '{vision.Groups[1].Value}' and clicks it.", A("click_vision", new { description = text.Trim() }));

        var drag = Regex.Match(lower, @"^drag\s+(?:from\s+)?(-?\d+)\s*[, ]\s*(-?\d+)\s+to\s+(-?\d+)\s*[, ]\s*(-?\d+)(?:\s+in\s+(\d+)\s*ms)?");
        if (drag.Success)
            return Plan("Drag", "Drags between two points.", A("drag", new { from = new { x = int.Parse(drag.Groups[1].Value), y = int.Parse(drag.Groups[2].Value) }, to = new { x = int.Parse(drag.Groups[3].Value), y = int.Parse(drag.Groups[4].Value) }, durationMs = drag.Groups[5].Success ? int.Parse(drag.Groups[5].Value) : 500, button = "left" }));
        var move = Regex.Match(lower, @"^(?:move (?:the )?mouse(?: to)?|hover(?: at)?)\s+(-?\d+)\s*[, ]\s*(-?\d+)");
        if (move.Success)
            return Plan("Move mouse", "Moves the pointer.", A("move_mouse", new { x = int.Parse(move.Groups[1].Value), y = int.Parse(move.Groups[2].Value), smooth = true }));

        if (Regex.IsMatch(lower, @"^(select all|select everything)$")) return Plan("Select all", "Selects all text.", A("select_all"));
        if (Regex.IsMatch(lower, @"^(clear|empty) (the )?(field|text box|input)$")) return Plan("Clear field", "Clears the focused field.", A("clear_field"));
        if (Regex.IsMatch(lower, @"^paste\b")) return Plan("Paste", "Pastes the clipboard.", A("paste"));
        if (Regex.IsMatch(lower, @"^(copy|cut)$") || Regex.IsMatch(lower, @"^(copy|cut) (the )?(selected|selection)\b")) return Plan("Copy/Cut", "Copies or cuts the selection.", A(lower.Contains("cut") ? "cut" : "copy"));
        var clipSet = Regex.Match(text, @"^(?:copy|put|set clipboard to)\s+(.+?)\s+to (?:the )?clipboard$|^set clipboard to\s+(.+)$", RegexOptions.IgnoreCase);
        if (clipSet.Success)
        {
            var value = clipSet.Groups[1].Success ? clipSet.Groups[1].Value : clipSet.Groups[2].Value;
            return Plan("Set clipboard", "Places text on the clipboard.", A("clipboard_set", new { text = ExtractQuoted(value) ?? value.Trim() }));
        }
        if (Regex.IsMatch(lower, @"\b(what(?:'s| is) on (?:my )?clipboard|get (?:the )?clipboard|read (?:the )?clipboard)\b"))
            return Plan("Get clipboard", "Reads the clipboard text.", A("clipboard_get"));

        var hotSeq = Regex.Match(text, @"^press\s+(?:the\s+)?(.+?)\s+then\s+(.+)$", RegexOptions.IgnoreCase);
        if (hotSeq.Success)
        {
            var seq = new[] { NormalizeKeys(hotSeq.Groups[1].Value), "wait:250", NormalizeKeys(hotSeq.Groups[2].Value) };
            return Plan("Hotkey sequence", "Presses a sequence of hotkeys with a short pause.", A("hotkey_sequence", new { sequence = seq }));
        }
        var press = Regex.Match(text, @"^press(?:\s+the)?\s+(.+?)(?:\s+key)?$", RegexOptions.IgnoreCase);
        if (press.Success)
            return Plan("Press key", $"Presses {NormalizeKeys(press.Groups[1].Value)}.", A("press_key", new { keys = NormalizeKeys(press.Groups[1].Value) }));

        if (Regex.IsMatch(lower, @"^type\b"))
        {
            var payload = ExtractAfterColonOrQuote(text);
            if (string.IsNullOrWhiteSpace(payload))
                payload = Regex.Replace(text, @"^type(?:\s+(?:this|the following))?\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            if (!string.IsNullOrWhiteSpace(payload))
                return Plan("Type text", "Types the supplied text into the focused field.", A("type_text", new { text = payload, into = "focused", humanized = lower.Contains("human") || lower.Contains("natural") }));
        }

        var openFile = Regex.Match(text, @"^(?:open|play) file\s*[:\-]?\s*(.+)$", RegexOptions.IgnoreCase);
        if (openFile.Success)
            return Plan("Open file", "Opens the file with its default application.", A("open_file", new { path = openFile.Groups[1].Value.Trim().Trim('"') }));

        var delete = Regex.Match(text, @"^(?:delete|remove) (?:the )?file\s*[:\-]?\s*(.+)$", RegexOptions.IgnoreCase);
        if (delete.Success)
            return Plan("Delete file", "Deletes the file after explicit confirmation.", A("file", new { op = "delete", path = delete.Groups[1].Value.Trim().Trim('"'), confirm = true }));
        var exists = Regex.Match(text, @"^does (?:the )?file\s+(.+?)\s+exist\??$", RegexOptions.IgnoreCase);
        if (exists.Success)
            return Plan("File exists", "Checks whether the file exists.", A("file", new { op = "exists", path = exists.Groups[1].Value.Trim().Trim('"') }));

        var notify = Regex.Match(text, @"^(?:notify|notification)\s*[:\-]\s*(.+)$", RegexOptions.IgnoreCase);
        if (notify.Success)
            return Plan("Notify", "Shows a notification.", A("notify", new { title = "ScreenAgent", body = notify.Groups[1].Value.Trim() }));
        var log = Regex.Match(text, @"^(?:log|remember)\s*[:\-]\s*(.+)$", RegexOptions.IgnoreCase);
        if (log.Success)
            return Plan("Log message", "Writes a message to the log.", A("log", new { level = "INFO", message = log.Groups[1].Value.Trim() }));
        return null;
    }

    private static string NormalizeKeys(string raw)
    {
        var t = raw.Trim().TrimEnd('.');
        t = Regex.Replace(t, @"\s+plus\s+", "+", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s+key$", string.Empty, RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s+", string.Empty);
        return t.ToUpperInvariant();
    }
}
