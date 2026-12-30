using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ScreenAgent.Core.Infrastructure;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    public static readonly JsonSerializerOptions Indented = new(JsonDefaults.Options) { WriteIndented = true };

    public static T? Clone<T>(T value) =>
        value is null ? default : JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options);
}

public sealed class AppPaths
{
    public string Root { get; }
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string DatabaseFile => Path.Combine(Root, "screenagent.db");
    public string LogDirectory => Path.Combine(Root, "logs");
    public string ExportDirectory => Path.Combine(Root, "exports");

    public AppPaths(string? root = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenAgent");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(ExportDirectory);
    }
}

/// <summary>Windows DPAPI (current-user scope) wrapper. Secrets are never persisted in plaintext.</summary>
public static class SecretProtector
{
    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plaintext), null, DataProtectionScope.CurrentUser);
        return "dpapi:" + Convert.ToBase64String(bytes);
    }

    public static string Unprotect(string protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return string.Empty;
        if (!protectedText.StartsWith("dpapi:", StringComparison.Ordinal)) return string.Empty;
        try
        {
            var bytes = Convert.FromBase64String(protectedText[6..]);
            var plain = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            return string.Empty;
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    public static byte[] ProtectBytes(byte[] plaintext) =>
        ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);

    public static byte[] UnprotectBytes(byte[] cipher) =>
        ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
}

public static class Hashing
{
    public static string Sha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ShortHash(string input) => Sha256Hex(input)[..16];
}

public static class TextUtils
{
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex TokenRegex = new(@"[a-z0-9][a-z0-9+#.\-]*", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static IReadOnlyList<string> Tokenize(string? text) =>
        string.IsNullOrWhiteSpace(text) ? Array.Empty<string>() : TokenRegex.Matches(text.ToLowerInvariant()).Select(m => m.Value.Trim('.', '-')).Where(t => t.Length > 1).ToList();

    public static string NormalizeWhitespace(string? text) => Spaces.Replace(text ?? string.Empty, " ").Trim();

    public static int WordCount(string? text) =>
        string.IsNullOrWhiteSpace(text) ? 0 : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    public static string TruncateWords(string? text, int maxWords)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= maxWords ? text.Trim() : string.Join(' ', words.Take(maxWords)) + "…";
    }

    public static string TruncateChars(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= maxChars ? text : text[..Math.Max(0, maxChars - 1)].TrimEnd() + "…";
    }

    public static string StripMarkdown(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var result = Regex.Replace(text, @"```[a-zA-Z]*", string.Empty);
        result = Regex.Replace(result, @"`([^`]+)`", "$1");
        result = Regex.Replace(result, @"\*\*([^*]+)\*\*", "$1");
        result = Regex.Replace(result, @"(^|\n)#{1,6}\s*", "$1");
        result = Regex.Replace(result, @"^\s*[-*]\s+", string.Empty, RegexOptions.Multiline);
        return result.Trim();
    }

    public static string FirstSentences(string? text, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var parts = Regex.Split(NormalizeWhitespace(text), @"(?<=[.!?])\s+");
        return string.Join(' ', parts.Take(count));
    }

    public static string[] Sentences(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        return Regex.Split(NormalizeWhitespace(text), @"(?<=[.!?])\s+").Where(s => s.Length > 3).ToArray();
    }

    /// <summary>Lightweight, dependency-free language hint used for mirroring checks.</summary>
    public static string DetectLanguageHint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "en";
        if (Regex.IsMatch(text, @"[\u4e00-\u9fff]")) return "zh";
        if (Regex.IsMatch(text, @"[\u3040-\u30ff]")) return "ja";
        if (Regex.IsMatch(text, @"[\uac00-\ud7af]")) return "ko";
        if (Regex.IsMatch(text, @"[\u0400-\u04ff]")) return "ru";
        if (Regex.IsMatch(text, @"[\u0600-\u06ff]")) return "ar";
        if (Regex.IsMatch(text, @"[\u0900-\u097f]")) return "hi";
        if (Regex.IsMatch(text, @"[ñ¿¡]")) return "es";
        if (Regex.IsMatch(text, @"[ãõç]")) return "pt";
        if (Regex.IsMatch(text, @"[àâçéèêëîïôùûüÿœ]")) return "fr";
        if (Regex.IsMatch(text, @"[äöüß]")) return "de";
        return "en";
    }

    public static double Cosine(float[] a, float[] b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        var n = Math.Min(a.Length, b.Length);
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < n; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    public static double TokenOverlap(IEnumerable<string> required, IEnumerable<string> available)
    {
        var set = new HashSet<string>(available, StringComparer.OrdinalIgnoreCase);
        var req = required.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return req.Count == 0 ? 0 : req.Count(set.Contains) / (double)req.Count;
    }
}

public static class Guard
{
    public static string NotNullOrEmpty(string? value, string name, string fallback = "") =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    public static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));
    public static double Clamp(double value, double min, double max) => Math.Min(max, Math.Max(min, value));
}
