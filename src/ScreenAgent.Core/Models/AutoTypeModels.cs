namespace ScreenAgent.Core.Models;

public sealed class QuestionSurface
{
    public string SurfaceId { get; set; } = string.Empty;
    public string App { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string WindowTitle { get; set; } = string.Empty;
    public string SurfaceType { get; set; } = "unknown"; // chat_input | email_compose | form_field | code_editor | terminal | ticket_reply | comment_box | dm | search_box | unknown
    public string FieldId { get; set; } = string.Empty;
    public RectI Bounds { get; set; }
    public bool IsEditable { get; set; } = true;
    public bool IsPassword { get; set; }
    public bool IsMultiline { get; set; }
    public string Placeholder { get; set; } = string.Empty;
    public string CurrentValue { get; set; } = string.Empty;
    public SelectionRange? Selection { get; set; }
    public List<string>? Labels { get; set; }
    public string ConversationContext { get; set; } = string.Empty;
    public string PendingQuestion { get; set; } = string.Empty;
    public string PendingQuestionSource { get; set; } = "thread"; // bubble | thread | form_label | tooltip
    public double Confidence { get; set; }
    public bool AlreadyAnswered { get; set; }
    public string LastTypedSignature { get; set; } = string.Empty;
    public bool IsHardBlocked { get; set; }
    public string HardBlockReason { get; set; } = string.Empty;
    public bool IsTerminal { get; set; }
    public bool IsCodeEditor { get; set; }
    public bool IsCommentContext { get; set; }
    public string Recipient { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public bool HasSendControl { get; set; }
    public string SendControlLabel { get; set; } = string.Empty;
    public RectI? SendControlBounds { get; set; }
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public double LastConfidence { get; set; }

    public string Signature => Infrastructure.Hashing.ShortHash($"{App}|{SurfaceType}|{FieldId}|{PendingQuestion}");
    public string QuestionSignature => Infrastructure.Hashing.ShortHash($"{SurfaceId}|{PendingQuestion}");
}

public sealed class SelectionRange
{
    public int Start { get; set; }
    public int End { get; set; }
}

public static class SurfaceTypes
{
    public const string ChatInput = "chat_input";
    public const string EmailCompose = "email_compose";
    public const string FormField = "form_field";
    public const string CodeEditor = "code_editor";
    public const string Terminal = "terminal";
    public const string TicketReply = "ticket_reply";
    public const string CommentBox = "comment_box";
    public const string Dm = "dm";
    public const string SearchBox = "search_box";
    public const string Unknown = "unknown";

    public static readonly string[] All =
    {
        ChatInput, EmailCompose, FormField, CodeEditor, Terminal, TicketReply, CommentBox, Dm, SearchBox, Unknown
    };
}

public sealed class SurfaceStateRecord
{
    public string SurfaceId { get; set; } = string.Empty;
    public string LastQuestionSignature { get; set; } = string.Empty;
    public string LastTypedSignature { get; set; } = string.Empty;
    public string LastTypedAnswer { get; set; } = string.Empty;
    public bool AlreadyAnswered { get; set; }
    public DateTime LastDetectedUtc { get; set; }
    public DateTime? LastTypedUtc { get; set; }
    public List<SurfaceTurn> Turns { get; set; } = new();
}

public sealed class SurfaceTurn
{
    public string Question { get; set; } = string.Empty;
    public string Answer { get; set; } = string.Empty;
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PreparedAnswer
{
    public string UndoToken { get; set; } = Guid.NewGuid().ToString("N");
    public string SurfaceId { get; set; } = string.Empty;
    public string App { get; set; } = string.Empty;
    public string SurfaceType { get; set; } = string.Empty;
    public string QuestionText { get; set; } = string.Empty;
    public string AnswerText { get; set; } = string.Empty;
    public string Strategy { get; set; } = string.Empty;
    public AnswerPlan Plan { get; set; } = new();
    public QuestionClassification Classification { get; set; } = new();
    public string TargetFieldLabel { get; set; } = string.Empty;
    public string TargetFieldId { get; set; } = string.Empty;
    public int LengthWords { get; set; }
    public string SendMode { get; set; } = "draft"; // draft | send_requires_confirm | send_blocked
    public bool NeedsConfirm { get; set; }
    public List<string> ConfirmReasons { get; set; } = new();
    public string Preview { get; set; } = string.Empty;
    public string ExistingContent { get; set; } = "append";
    public string Subject { get; set; } = string.Empty;
    public double SurfaceConfidence { get; set; }
    public bool LowConfidenceSurface { get; set; }
    public string FallbackReason { get; set; } = string.Empty;
    public string PendingTypingMode { get; set; } = "human";
    public int Wpm { get; set; } = 60;
    public double TypoRate { get; set; } = 0.008;
    public bool Blocked { get; set; }
    public string BlockedReason { get; set; } = string.Empty;
    public bool NeedsProfileImport { get; set; }
    public bool ContainsSensitiveData { get; set; }
    public string AnswerSignature { get; set; } = string.Empty;
    public bool Confirmed { get; set; }
    public bool Executed { get; set; }
    public bool Sent { get; set; }
    public bool Cancelled { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ConfirmedAtUtc { get; set; }
    public DateTime? ExecutedAtUtc { get; set; }
    public string PolicyMode { get; set; } = AutoTypeModes.AutoDraft;
    public string Variation { get; set; } = string.Empty;
    public string ConversationContextUsed { get; set; } = string.Empty;
    public string? ParentUndoToken { get; set; }
}

public sealed class AutoTypeConfirmationStrip
{
    public string UndoToken { get; set; } = string.Empty;
    public string App { get; set; } = string.Empty;
    public string SurfaceType { get; set; } = string.Empty;
    public string FieldLabel { get; set; } = string.Empty;
    public string AnswerPreview { get; set; } = string.Empty;
    public int CountdownSeconds { get; set; }
    public bool ShowType { get; set; } = true;
    public bool ShowEdit { get; set; } = true;
    public bool ShowSkip { get; set; } = true;
    public bool ShowSend { get; set; }
    public bool ShowNeverForApp { get; set; } = true;
    public string Headline { get; set; } = string.Empty;
    public string SendModeLabel { get; set; } = "Draft only";

    public bool HasRequiredFields() =>
        !string.IsNullOrWhiteSpace(App) && !string.IsNullOrWhiteSpace(SurfaceType) &&
        !string.IsNullOrWhiteSpace(FieldLabel) && !string.IsNullOrWhiteSpace(AnswerPreview) &&
        ShowType && ShowEdit && ShowSkip;
}

public sealed class AutoTypeSnapshot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string UndoToken { get; set; } = string.Empty;
    public string SurfaceId { get; set; } = string.Empty;
    public string App { get; set; } = string.Empty;
    public string FieldId { get; set; } = string.Empty;
    public string FieldLabel { get; set; } = string.Empty;
    public string PreTypeValue { get; set; } = string.Empty;
    public string SelectionText { get; set; } = string.Empty;
    public SelectionRange? Selection { get; set; }
    public string TypedValue { get; set; } = string.Empty;
    public string AnswerSignature { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public bool Restored { get; set; }
    public DateTime? RestoredAtUtc { get; set; }
}

public sealed class AutoTypeLogEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public string UndoToken { get; set; } = string.Empty;
    public string EventKind { get; set; } = "prepare"; // prepare | confirm | execute | send | undo | cancel | block | retry | panic | revert
    public string SurfaceId { get; set; } = string.Empty;
    public string App { get; set; } = string.Empty;
    public string SurfaceType { get; set; } = string.Empty;
    public string FieldLabel { get; set; } = string.Empty;
    public string AnswerSignature { get; set; } = string.Empty;
    public int AnswerLength { get; set; }
    public string Mode { get; set; } = string.Empty;
    public bool Sent { get; set; }
    public string UserDecision { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public bool UndoAvailable { get; set; }
    public string SnapshotId { get; set; } = string.Empty;
}

public sealed class AutoTypeLogFilter
{
    public string? App { get; set; }
    public string? Mode { get; set; }
    public bool? Sent { get; set; }
    public string? EventKind { get; set; }
    public DateTime? SinceUtc { get; set; }
    public string? Since { get; set; }
    public int Limit { get; set; } = 200;
}

public sealed class AutoTypePolicyResolution
{
    public string EffectiveMode { get; set; } = AutoTypeModes.Off;
    public bool AllowedToType { get; set; }
    public bool SendAfterType { get; set; }
    public bool SendAllowed { get; set; }
    public bool HardBlocked { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string Source { get; set; } = "global"; // hard_block | denylist | allowlist | app | global
    public AutoTypeAppPolicy Policy { get; set; } = new();
    public bool RequiresFirstSendConfirm { get; set; }
}

public sealed class AutoTypeUndoResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string UndoToken { get; set; } = string.Empty;
    public string SurfaceId { get; set; } = string.Empty;
    public string RestoredValue { get; set; } = string.Empty;
}

public sealed class SurfaceScanResult
{
    public List<QuestionSurface> Surfaces { get; set; } = new();
    public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
    public bool UsedOcrFallback { get; set; }
}

public sealed class AutoTypePreparedEvent
{
    public PreparedAnswer Prepared { get; set; } = new();
    public AutoTypeConfirmationStrip? Strip { get; set; }
}
