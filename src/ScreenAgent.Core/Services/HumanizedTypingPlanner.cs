using System.Text;

namespace ScreenAgent.Core.Services;

public sealed class TypingEvent
{
    public string Kind { get; set; } = "char"; // char | backspace | key | rest
    public string Text { get; set; } = string.Empty;
    public string VirtualKey { get; set; } = string.Empty;
    public int DelayBeforeMs { get; set; }
}

public sealed class TypingPlan
{
    public List<TypingEvent> Events { get; set; } = new();
    public string TargetText { get; set; } = string.Empty;
    public int TypoCount { get; set; }
    public int BurstCount { get; set; }
    public int TotalDelayMs => Events.Sum(e => e.DelayBeforeMs);
}

/// <summary>
/// Humanized keystroke planner: log-normal dwell/inter-key gaps (30-135 ms core), slower on symbols and
/// capitals, 9-22 character bursts with rests, pause after Enter, and rare self-corrected typos.
/// Pure and deterministic for a given seed, which keeps it unit-testable without sending input.
/// </summary>
public static class HumanizedTypingPlanner
{
    public static TypingPlan Build(string text, int wpm = 60, double typoRate = 0.008, bool tapToType = false, int? seed = null)
    {
        var rng = seed.HasValue ? new Random(seed.Value) : new Random();
        var plan = new TypingPlan { TargetText = text ?? string.Empty };
        if (string.IsNullOrEmpty(text)) return plan;

        wpm = Math.Clamp(wpm, 15, 220);
        typoRate = Math.Clamp(typoRate, 0, 0.25);
        var baseGap = 60000.0 / (wpm * 5.0); // conventional 5 chars per word

        if (tapToType)
        {
            foreach (var ch in text)
            {
                if (ch is '\n' or '\r')
                {
                    plan.Events.Add(new TypingEvent { Kind = "key", VirtualKey = "ENTER", DelayBeforeMs = 280 + rng.Next(0, 160) });
                    continue;
                }
                plan.Events.Add(new TypingEvent { Kind = "char", Text = ch.ToString(), DelayBeforeMs = 300 + rng.Next(0, 220) });
            }
            return plan;
        }

        var burstLeft = rng.Next(9, 23);
        var first = true;
        foreach (var ch in text)
        {
            if (ch is '\n' or '\r')
            {
                plan.Events.Add(new TypingEvent { Kind = "key", VirtualKey = "ENTER", DelayBeforeMs = 110 + rng.Next(0, 120) });
                // A short "typing…" pause after Enter, as a person would take before continuing.
                plan.Events.Add(new TypingEvent { Kind = "rest", DelayBeforeMs = 520 + rng.Next(0, 380) });
                burstLeft = rng.Next(9, 23);
                first = false;
                continue;
            }

            var gap = Math.Clamp(LogNormal(rng, baseGap * 0.45, 0.36), 24, 260);
            if (char.IsUpper(ch)) gap *= 1.22;
            if (IsSymbol(ch)) gap *= 1.55;
            if (first) { gap += 180; first = false; }

            if (char.IsLetter(ch) && typoRate > 0 && rng.NextDouble() < typoRate)
            {
                var wrong = (char)('a' + ((char.ToLowerInvariant(ch) - 'a' + 1 + rng.Next(0, 25)) % 26));
                if (char.IsUpper(ch)) wrong = char.ToUpperInvariant(wrong);
                plan.Events.Add(new TypingEvent { Kind = "char", Text = wrong.ToString(), DelayBeforeMs = (int)Math.Round(gap) });
                plan.Events.Add(new TypingEvent { Kind = "backspace", VirtualKey = "BACK", DelayBeforeMs = 70 + rng.Next(0, 65) });
                plan.Events.Add(new TypingEvent { Kind = "char", Text = ch.ToString(), DelayBeforeMs = 55 + rng.Next(0, 45) });
                plan.TypoCount++;
            }
            else
            {
                plan.Events.Add(new TypingEvent { Kind = "char", Text = ch.ToString(), DelayBeforeMs = (int)Math.Round(gap) });
            }

            burstLeft--;
            if (burstLeft <= 0)
            {
                plan.BurstCount++;
                var rest = Math.Clamp((int)(baseGap * (2.0 + rng.NextDouble() * 3.0)), 140, 900);
                plan.Events.Add(new TypingEvent { Kind = "rest", DelayBeforeMs = rest });
                burstLeft = rng.Next(9, 23);
            }
        }
        return plan;
    }

    /// <summary>Replays a plan against a virtual text buffer; used by tests to prove typos are corrected.</summary>
    public static string Reconstruct(TypingPlan plan)
    {
        var sb = new StringBuilder();
        foreach (var ev in plan.Events)
        {
            switch (ev.Kind)
            {
                case "char": sb.Append(ev.Text); break;
                case "backspace": if (sb.Length > 0) sb.Length--; break;
                case "key" when ev.VirtualKey == "ENTER": sb.Append('\n'); break;
            }
        }
        return sb.ToString();
    }

    private static bool IsSymbol(char ch) => !char.IsLetterOrDigit(ch);

    private static double LogNormal(Random rng, double median, double sigma)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = 1.0 - rng.NextDouble();
        var normal = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        return median * Math.Exp(sigma * normal);
    }
}
