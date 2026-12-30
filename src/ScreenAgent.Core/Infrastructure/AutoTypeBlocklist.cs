using System.Reflection;
using System.Text.Json;

namespace ScreenAgent.Core.Infrastructure;

public static class SystemPrompts
{
    public const string CommandEnhancerFile = "system_prompt_command_enhancer.txt";
    public const string QuestionClassifierFile = "question_classifier_system_prompt.txt";
    public const string AnswerStrategyFile = "answer_strategy_system_prompt.txt";
    public const string BlocklistFile = "autotype_safety_blocklist.json";

    public static string Load(string fileName)
    {
        var asm = Assembly.GetExecutingAssembly();
        var resource = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
        if (resource is null) return string.Empty;
        using var stream = asm.GetManifestResourceStream(resource);
        if (stream is null) return string.Empty;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string CommandEnhancer => Load(CommandEnhancerFile);
    public static string QuestionClassifier => Load(QuestionClassifierFile);
    public static string AnswerStrategy => Load(AnswerStrategyFile);
}

public sealed class AutoTypeBlocklistDocument
{
    public int Version { get; set; } = 1;
    public bool Immutable { get; set; } = true;
    public List<string> FieldNamePatterns { get; set; } = new();
    public List<string> SurfacePatterns { get; set; } = new();
    public List<string> ProcessPatterns { get; set; } = new();
    public List<string> WindowPatterns { get; set; } = new();
}

/// <summary>
/// HARD-CODED auto-type blocklist (defence in depth). It is loaded from an embedded manifest and
/// intentionally exposes no mutators; no setting, environment variable or LLM response can change it.
/// </summary>
public static class AutoTypeBlocklist
{
    private static readonly AutoTypeBlocklistDocument Document = LoadDocument();
    private static readonly string[] NonAsciiSafeTokens = { "社会" };

    public static AutoTypeBlocklistDocument Snapshot => new()
    {
        Version = Document.Version,
        Immutable = true,
        FieldNamePatterns = Document.FieldNamePatterns.ToList(),
        SurfacePatterns = Document.SurfacePatterns.ToList(),
        ProcessPatterns = Document.ProcessPatterns.ToList(),
        WindowPatterns = Document.WindowPatterns.ToList()
    };

    private static AutoTypeBlocklistDocument LoadDocument()
    {
        var json = SystemPrompts.Load(SystemPrompts.BlocklistFile);
        var doc = string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<AutoTypeBlocklistDocument>(json, JsonDefaults.Options);
        doc ??= new AutoTypeBlocklistDocument();
        if (doc.FieldNamePatterns.Count == 0)
            doc.FieldNamePatterns = new List<string> { "password", "passcode", "pin", "cvv", "cvc", "card", "ssn", "otp", "verification code", "seed phrase", "banking" };
        if (doc.SurfacePatterns.Count == 0)
            doc.SurfacePatterns = new List<string> { "banking", "brokerage", "payment", "checkout", "crypto wallet", "paypal" };
        if (doc.ProcessPatterns.Count == 0)
            doc.ProcessPatterns = new List<string> { "consent.exe", "logonui.exe", "credentialui.exe" };
        if (doc.WindowPatterns.Count == 0)
            doc.WindowPatterns = new List<string> { "user account control", "windows security", "credentials" };
        return doc;
    }

    /// <summary>Returns a non-empty reason when a field label/name/placeholder is on the hard blocklist.</summary>
    public static string? MatchField(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var pattern in Document.FieldNamePatterns)
        {
            if (Matches(pattern, text)) return $"hard block: protected field '{pattern}'";
        }
        return null;
    }

    public static string? MatchSurface(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var pattern in Document.SurfacePatterns)
        {
            if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase)) return $"hard block: protected surface '{pattern}'";
        }
        return null;
    }

    public static string? MatchProcess(string? processName, string? windowTitle)
    {
        foreach (var pattern in Document.ProcessPatterns)
        {
            if (!string.IsNullOrWhiteSpace(processName) && (processName.Equals(pattern, StringComparison.OrdinalIgnoreCase) || processName.Contains(pattern.Replace(".exe", string.Empty), StringComparison.OrdinalIgnoreCase)))
                return $"hard block: protected process '{pattern}'";
        }
        foreach (var pattern in Document.WindowPatterns)
        {
            if (!string.IsNullOrWhiteSpace(windowTitle) && windowTitle.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return $"hard block: protected window '{pattern}'";
        }
        return null;
    }

    private static bool Matches(string pattern, string text)
    {
        if (NonAsciiSafeTokens.Any(t => pattern.Contains(t))) return text.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        // Word-ish boundary for short tokens (PIN, OTP, CVV) so "typing"/"desktop"/"shipping" do not false-positive.
        var escaped = System.Text.RegularExpressions.Regex.Escape(pattern);
        var regex = $@"(?<![a-z0-9]){escaped}(?![a-z0-9])";
        return System.Text.RegularExpressions.Regex.IsMatch(text, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}
