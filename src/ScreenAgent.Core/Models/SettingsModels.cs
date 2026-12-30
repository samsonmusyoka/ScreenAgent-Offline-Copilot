using ScreenAgent.Core.Infrastructure;

namespace ScreenAgent.Core.Models;

public static class AutoTypeModes
{
    public const string Off = "off";
    public const string Suggest = "suggest";
    public const string Confirm = "confirm";
    public const string AutoDraft = "auto_draft";
    public const string AutoSend = "auto_send";
    public static readonly string[] All = { Off, Suggest, Confirm, AutoDraft, AutoSend };
    public static readonly string[] ActiveModes = { Suggest, Confirm, AutoDraft, AutoSend };

    public static string Normalize(string? mode)
    {
        var value = (mode ?? string.Empty).Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
        return value switch
        {
            "auto-draft" or "autodraft" or "draft" => AutoDraft,
            "auto-send" or "autosend" or "send" => AutoSend,
            "suggest" or "suggestion" or "suggest_only" => Suggest,
            "confirm" or "confirmation" => Confirm,
            "off" or "disabled" or "panic" => Off,
            _ => value is "" ? Off : value
        };
    }

    public static bool IsValid(string? mode) => All.Contains(Normalize(mode));

    public static string Label(string? mode) => Normalize(mode) switch
    {
        Off => "Off",
        Suggest => "Suggest",
        Confirm => "Confirm",
        AutoDraft => "Auto-draft (never sends)",
        AutoSend => "Auto-send (explicit opt-in)",
        _ => "Unknown"
    };

    public static string Cycle(string? current)
    {
        var idx = Array.IndexOf(All, Normalize(current));
        return All[(idx + 1 + All.Length) % All.Length];
    }
}

public sealed class AppSettings
{
    public string LlmBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string LlmModel { get; set; } = "gpt-4o-mini";
    public string VisionModel { get; set; } = "gpt-4o-mini";
    public double Temperature { get; set; } = 0.4;
    public string ApiKeyProtected { get; set; } = string.Empty;

    public string EmbeddingProvider { get; set; } = "local";
    public string OllamaUrl { get; set; } = "http://localhost:11434";
    public string OllamaEmbeddingModel { get; set; } = "nomic-embed-text";

    public string SttProvider { get; set; } = "vosk";
    public string SttApiKeyProtected { get; set; } = string.Empty;
    public string VoskModelPath { get; set; } = string.Empty;
    public string SttLanguage { get; set; } = "en";
    public string TtsVoice { get; set; } = string.Empty;
    public int TtsRate { get; set; } = 0;
    public int TtsVolume { get; set; } = 100;
    public bool TtsEnabled { get; set; } = true;

    public int CaptureIntervalMs { get; set; } = 2000;
    public bool OcrEnabled { get; set; } = true;
    public int CaptureMaxWidth { get; set; } = 1280;
    public bool DryRun { get; set; }
    public bool ConfirmationEnabled { get; set; } = true;
    public bool StartMinimizedToTray { get; set; }
    public bool NoTelemetry { get; set; } = true;
    public string ActiveModeId { get; set; } = "general";
    public string AnswerLanguage { get; set; } = "en";

    public RateLimitSettings RateLimits { get; set; } = new();
    public OverlaySettings Overlay { get; set; } = new();
    public StealthSettings Stealth { get; set; } = new();
    public InterviewSettings Interview { get; set; } = new();
    public AutoTypeSettings AutoType { get; set; } = new();
    public Dictionary<string, string> Hotkeys { get; set; } = DefaultHotkeys();
    public Dictionary<string, string> JobProviderKeysProtected { get; set; } = new();
    public string UsaJobsEmail { get; set; } = string.Empty;
    public string AdzunaAppId { get; set; } = string.Empty;
    public int BrowserBridgePort { get; set; } = 17373;
    public string BrowserBridgeToken { get; set; } = string.Empty;

    public static Dictionary<string, string> DefaultHotkeys() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["ask_ai"] = "CTRL+ENTER",
        ["get_answer"] = "CTRL+SHIFT+ENTER",
        ["hide_command_bar"] = "CTRL+\\",
        ["clear_context"] = "CTRL+R",
        ["move_left"] = "CTRL+LEFT",
        ["move_right"] = "CTRL+RIGHT",
        ["push_to_talk"] = "CTRL+ALT+SPACE",
        ["kill_switch"] = "CTRL+ALT+Q",
        ["top_insight"] = "TAB",
        ["answer_question"] = "CTRL+ALT+A",
        ["followups"] = "CTRL+ALT+F",
        ["open_jobs"] = "CTRL+ALT+J",
        ["open_profile"] = "CTRL+ALT+P",
        ["cycle_autotype"] = "CTRL+ALT+T",
        ["revert_autotype"] = "CTRL+ALT+Z",
        ["autotype_panic"] = "CTRL+ALT+SHIFT+T"
    };
}

public sealed class RateLimitSettings
{
    public int TotalPerMinute { get; set; } = 30;
    public int ClicksPerMinute { get; set; } = 20;
    public int LikesPerMinute { get; set; } = 3;
    public int TypedCharsPerMinute { get; set; } = 400;
    public int ScriptsPerMinute { get; set; } = 2;
    public int AutoTypePerMinute { get; set; } = 3;
    public int AutoTypePerHour { get; set; } = 20;
    public int AutoSendsPerHour { get; set; } = 3;
}

public sealed class OverlaySettings
{
    public double Opacity { get; set; } = 0.94;
    public bool ClickThrough { get; set; }
    public bool CaptureExcluded { get; set; } = true;
    public bool StartHidden { get; set; }
    public bool OpaqueMode { get; set; }
    public bool ShowRecordingIndicator { get; set; } = true;
    public bool ScreenShareAutoHide { get; set; } = true;
    public string BenignTitle { get; set; } = "System Monitor";
    public string DisguiseClassSuffix { get; set; } = "Host";
    public string ProcessDisguise { get; set; } = string.Empty;
    public double Left { get; set; } = 60;
    public double Top { get; set; } = 80;
    public double Width { get; set; } = 430;
    public double Height { get; set; } = 620;
}

public sealed class StealthSettings
{
    public bool HumanizedTyping { get; set; } = true;
    public double TypoRate { get; set; } = 0.008;
    public int Wpm { get; set; } = 60;
    public bool TapToTypeExperimental { get; set; }
    public bool AutoHideOnScreenShare { get; set; } = true;
}

public sealed class InterviewSettings
{
    public double ClassifierStrictness { get; set; } = 0.6;
    public string DefaultFormat { get; set; } = "STAR";
    public int FollowupCount { get; set; } = 4;
    public string Persona { get; set; } = "hiring_manager";
}

public sealed class AutoTypeSettings
{
    public string GlobalMode { get; set; } = AutoTypeModes.AutoDraft;
    public bool SurfaceWatchEnabled { get; set; }
    public int CadenceMs { get; set; } = 800;
    public int DebounceMs { get; set; } = 800;
    public bool SendAfterTypeDefault { get; set; }
    public int Wpm { get; set; } = 60;
    public double TypoRate { get; set; } = 0.008;
    public string ExistingContent { get; set; } = "append";
    public int ConfirmCountdownSeconds { get; set; } = 3;
    public bool VoiceConfirm { get; set; }
    public bool QuickConfirm { get; set; }
    public bool TapToType { get; set; }
    public Dictionary<string, AutoTypeAppPolicy> PerAppPolicies { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Allowlist { get; set; } = new();
    public List<string> Denylist { get; set; } = new();
    public List<string> UnattendedAcknowledgedApps { get; set; } = new();
    public int PerMinute { get; set; } = 3;
    public int PerHour { get; set; } = 20;
    public int AutoSendsPerHour { get; set; } = 3;
    public bool Panic { get; set; }
}

public sealed class AutoTypeAppPolicy
{
    public string App { get; set; } = string.Empty;
    public string Mode { get; set; } = AutoTypeModes.AutoDraft;
    public bool SendAfterType { get; set; }
    public int Wpm { get; set; } = 60;
    public double TypoRate { get; set; } = 0.008;
    public bool AllowCodeAutoType { get; set; }
    public bool UnattendedAcknowledged { get; set; }
    public bool FirstSendConfirmed { get; set; }
}

public sealed class LlmConnection
{
    public string BaseUrl { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string VisionModel { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public double Temperature { get; init; } = 0.4;
    public bool IsLocal => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
                           (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
    public bool IsUsable => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Model) &&
                            (!string.IsNullOrWhiteSpace(ApiKey) || IsLocal);
}

public sealed class HotkeyBinding
{
    public string Action { get; set; } = string.Empty;
    public string Gesture { get; set; } = string.Empty;
    public bool Registered { get; set; }
    public string? Conflict { get; set; }
}
