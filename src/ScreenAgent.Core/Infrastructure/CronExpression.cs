namespace ScreenAgent.Core.Infrastructure;

/// <summary>Small five-field cron evaluator (minute hour day-of-month month day-of-week). Local time input, UTC result.</summary>
public static class CronExpression
{
    public static DateTime? GetNextOccurrence(string cron, DateTime fromUtc)
    {
        var fields = (cron ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5) throw new FormatException("Cron must have five fields: minute hour day-of-month month day-of-week.");
        var minutes = ParseField(fields[0], 0, 59);
        var hours = ParseField(fields[1], 0, 23);
        var days = ParseField(fields[2], 1, 31);
        var months = ParseField(fields[3], 1, 12);
        var weekDays = ParseField(fields[4], 0, 7).Select(d => d == 7 ? 0 : d).ToHashSet();
        var local = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc).ToLocalTime();
        var candidate = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Local).AddMinutes(1);
        var limit = candidate.AddYears(2);
        while (candidate < limit)
        {
            if (!months.Contains(candidate.Month)) { candidate = new DateTime(candidate.Year, candidate.Month, 1, 0, 0, 0, DateTimeKind.Local).AddMonths(1); continue; }
            if (!days.Contains(candidate.Day) || !weekDays.Contains((int)candidate.DayOfWeek)) { candidate = candidate.Date.AddDays(1); continue; }
            if (!hours.Contains(candidate.Hour)) { candidate = candidate.Date.AddHours(candidate.Hour + 1); continue; }
            if (!minutes.Contains(candidate.Minute)) { candidate = candidate.AddMinutes(1); continue; }
            return candidate.ToUniversalTime();
        }
        return null;
    }

    public static bool IsValid(string cron)
    {
        try { return GetNextOccurrence(cron, DateTime.UtcNow).HasValue; }
        catch (FormatException) { return false; }
        catch (ArgumentException) { return false; }
        catch (OverflowException) { return false; }
    }

    private static HashSet<int> ParseField(string field, int min, int max)
    {
        var values = new HashSet<int>();
        foreach (var part in field.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var step = 1;
            var token = part;
            var slash = token.IndexOf('/');
            if (slash >= 0)
            {
                step = int.Parse(token[(slash + 1)..]);
                token = token[..slash];
            }
            int start, end;
            if (token == "*") { start = min; end = max; }
            else if (token.Contains('-'))
            {
                var range = token.Split('-');
                start = int.Parse(range[0]);
                end = int.Parse(range[1]);
            }
            else
            {
                start = int.Parse(token);
                end = slash >= 0 ? max : start;
            }
            if (step <= 0) throw new FormatException("Cron step must be positive.");
            for (var v = start; v <= end; v += step) values.Add(v);
        }
        return values;
    }
}
