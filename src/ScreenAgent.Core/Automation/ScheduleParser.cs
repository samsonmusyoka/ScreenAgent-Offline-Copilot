using System.Globalization;
using System.Text.RegularExpressions;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Automation;

public sealed class ScheduleParseResult
{
    public ScheduleSpec? Spec { get; set; }
    public string CleanedText { get; set; } = string.Empty;
    public string? ReminderText { get; set; }
}

/// <summary>Deterministic natural-language schedule extraction for relative, absolute and recurring phrases.</summary>
public static class ScheduleParser
{
    private static readonly Regex Relative = new(@"\b(?:in|after)\s+(\d+)\s*(seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HalfHour = new(@"\b(?:in|after)\s+half\s+an\s+hour\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Absolute = new(@"\b(?:at|by)\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Recurring = new(@"^(?:every|each)\s+(\d+)\s*(seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h|days?|d)\b(?:\s*,?\s*(.*))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Remind = new(@"^remind\s+me\s+(?:to\s+)?(.+?)(?=\s+(?:in|after)\s+\d+|\s+at\s+\d|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    public static ScheduleParseResult Extract(string input, DateTime nowUtc)
    {
        var result = new ScheduleParseResult { CleanedText = (input ?? string.Empty).Trim() };
        if (string.IsNullOrWhiteSpace(result.CleanedText)) return result;
        var text = result.CleanedText;

        var remind = Remind.Match(text);
        if (remind.Success && Regex.IsMatch(text, @"\b(?:in|after)\s+\d+|\bat\s+\d", RegexOptions.IgnoreCase))
            result.ReminderText = remind.Groups[1].Value.Trim();

        // "every 20 minutes do X" — only when it leads the sentence, so "one every 20 seconds" stays a loop.
        var rec = Recurring.Match(text);
        if (rec.Success)
        {
            var seconds = ToSeconds(int.Parse(rec.Groups[1].Value, CultureInfo.InvariantCulture), rec.Groups[2].Value);
            result.Spec = new ScheduleSpec { DelaySeconds = seconds, Repeat = new RepeatSpec { EverySeconds = seconds } };
            result.ReminderText ??= null;
            result.CleanedText = CleanRemainder(rec.Groups[3].Value);
            return result;
        }

        var half = HalfHour.Match(text);
        if (half.Success)
        {
            result.Spec = new ScheduleSpec { DelaySeconds = 1800 };
            result.CleanedText = CleanRemainder(Remove(text, half));
            return result;
        }

        // Absolute clock time only triggers when there is no explicit relative delay and the phrase is schedule-like.
        var relative = Relative.Match(text);
        if (relative.Success)
        {
            var seconds = ToSeconds(int.Parse(relative.Groups[1].Value, CultureInfo.InvariantCulture), relative.Groups[2].Value);
            result.Spec = new ScheduleSpec { DelaySeconds = seconds };
            // Handle "every N minutes" trailing a reminder, e.g. "remind me every 5 minutes to stretch".
            result.CleanedText = CleanRemainder(Remove(text, relative));
            return result;
        }

        var absolute = Absolute.Match(text);
        var looksScheduling = Regex.IsMatch(text, @"\b(schedule|remind|tomorrow|tonight|today|lock|shutdown|shut down|sleep|restart|open|play|send)\b", RegexOptions.IgnoreCase);
        if (absolute.Success && looksScheduling && !Regex.IsMatch(text, @"\b(?:in|after)\s+\d+", RegexOptions.IgnoreCase))
        {
            var hour = int.Parse(absolute.Groups[1].Value, CultureInfo.InvariantCulture);
            var minute = absolute.Groups[2].Success ? int.Parse(absolute.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var ampm = absolute.Groups[3].Value.ToLowerInvariant();
            if (ampm == "pm" && hour < 12) hour += 12;
            if (ampm == "am" && hour == 12) hour = 0;
            if (hour is >= 0 and <= 23 && minute is >= 0 and <= 59)
            {
                var localNow = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).ToLocalTime();
                var local = new DateTime(localNow.Year, localNow.Month, localNow.Day, hour, minute, 0, DateTimeKind.Local);
                if (Regex.IsMatch(text, @"\btomorrow\b", RegexOptions.IgnoreCase)) local = local.AddDays(1);
                if (local <= localNow) local = local.AddDays(1);
                result.Spec = new ScheduleSpec { AtUtc = local.ToUniversalTime() };
                result.CleanedText = CleanRemainder(Remove(text, absolute).Replace("tomorrow", string.Empty, StringComparison.OrdinalIgnoreCase));
                return result;
            }
        }
        return result;
    }

    private static int ToSeconds(int value, string unit)
    {
        var u = unit.ToLowerInvariant();
        if (u.StartsWith("h")) return value * 3600;
        if (u.StartsWith("d")) return value * 86400;
        if (u.StartsWith("m")) return value * 60;
        return value;
    }

    private static string Remove(string text, Match match) => (text[..match.Index] + " " + text[(match.Index + match.Length)..]);

    private static string CleanRemainder(string text)
    {
        var t = Whitespace.Replace(text ?? string.Empty, " ").Trim();
        t = Regex.Replace(t, @"^(?:and|then|,|to)\s+", string.Empty, RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s+(?:and|then|,)\s*$", string.Empty, RegexOptions.IgnoreCase);
        return t.Trim(' ', ',', '.', ';', ':', '-');
    }
}
