using System.Text.Json.Serialization;

namespace ScreenAgent.Core.Models;

public struct RectI
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    [JsonIgnore] public int Right => X + Width;
    [JsonIgnore] public int Bottom => Y + Height;
    [JsonIgnore] public int CenterX => X + Width / 2;
    [JsonIgnore] public int CenterY => Y + Height / 2;
    [JsonIgnore] public bool IsEmpty => Width <= 0 || Height <= 0;

    public RectI() { }
    public RectI(int x, int y, int width, int height) { X = x; Y = y; Width = width; Height = height; }
    public override string ToString() => $"{X},{Y} {Width}x{Height}";
}

public sealed class ElementInfo
{
    public string RuntimeId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public RectI Bounds { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool IsEditable { get; set; }
    public bool IsPassword { get; set; }
    public bool IsChatInput { get; set; }
    public bool IsMultiline { get; set; }
    public bool IsFocused { get; set; }
    public string Placeholder { get; set; } = string.Empty;
    public string CurrentValue { get; set; } = string.Empty;
    public string AutomationId { get; set; } = string.Empty;
    public string HelpText { get; set; } = string.Empty;
    public bool IsOffscreen { get; set; }
}

public sealed class ScreenState
{
    public string ActiveWindowTitle { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public string Url { get; set; } = string.Empty;
    public string VisibleText { get; set; } = string.Empty;
    public string OcrText { get; set; } = string.Empty;
    public string UiaText { get; set; } = string.Empty;
    public List<ElementInfo> InteractiveElements { get; set; } = new();
    public ElementInfo? FocusedElement { get; set; }
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public RectI ScreenBounds { get; set; }
    public RectI WindowBounds { get; set; }
    public string CaptureError { get; set; } = string.Empty;
    public string UiaError { get; set; } = string.Empty;
    public string OcrError { get; set; } = string.Empty;

    public string AllText => string.Join("\n", new[] { UiaText, VisibleText, OcrText }
        .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct());

    public string Signature()
    {
        var text = AllText;
        return Infrastructure.Hashing.ShortHash($"{ActiveWindowTitle}|{Url}|{text.Length}|{text.GetHashCode()}");
    }
}

public sealed class CapturedFrame
{
    public byte[] PngBytes { get; set; } = Array.Empty<byte>();
    public string ThumbnailBase64 { get; set; } = string.Empty;
    public int OriginalWidth { get; set; }
    public int OriginalHeight { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public RectI Bounds { get; set; }
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public string OcrText { get; set; } = string.Empty;
    public string OcrError { get; set; } = string.Empty;
    public double DurationMs { get; set; }
}

public sealed class CaptureSnapshot
{
    public CapturedFrame? Frame { get; set; }
    public ScreenState? Screen { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class WindowInfo
{
    public IntPtr Handle { get; set; }
    public string Title { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public RectI Bounds { get; set; }
    public bool IsVisible { get; set; }
    public bool IsForeground { get; set; }
}

public sealed class TranscriptionEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; set; } = string.Empty;
    public string Speaker { get; set; } = "them"; // "you" | "them"
    public string Text { get; set; } = string.Empty;
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public double Confidence { get; set; } = 1.0;
    public bool IsFinal { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AnswerRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; set; } = string.Empty;
    public string EntryId { get; set; } = string.Empty;
    public string Question { get; set; } = string.Empty;
    public QuestionClassification Classification { get; set; } = new();
    public AnswerPlan Plan { get; set; } = new();
    public string Text { get; set; } = string.Empty;
    public bool FromLlm { get; set; }
    public string StrategyBadge => string.IsNullOrWhiteSpace(Plan.Style) ? "General" : Plan.Style;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class FollowUp
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ParentEntryId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public double Rank { get; set; }
    public string QuestionType { get; set; } = "open_ended";
}

public sealed class MeetingNotes
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string MeetingType { get; set; } = "general";
    public string Summary { get; set; } = string.Empty;
    public List<string> ActionItems { get; set; } = new();
    public List<string> Decisions { get; set; } = new();
    public List<string> OpenQuestions { get; set; } = new();
    public List<string> Topics { get; set; } = new();
    public List<string> MissedOpportunities { get; set; } = new();
    public string FollowUpEmail { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class MeetingSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Meeting";
    public string Mode { get; set; } = "meeting";
    public string CaptureSource { get; set; } = "both";
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }
    public bool IsActive { get; set; } = true;
    public List<string> Warnings { get; set; } = new();
    public string JdId { get; set; } = string.Empty;
    public string Persona { get; set; } = string.Empty;
}

public sealed class DynamicInsight
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "keyword"; // question | keyword | objection | term | followup
    public string Text { get; set; } = string.Empty;
    public double Score { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class NotesExportResult
{
    public string Path { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
}

public sealed class NotificationItem
{
    public string Title { get; set; } = "ScreenAgent";
    public string Body { get; set; } = string.Empty;
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
}
