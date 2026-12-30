using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Hard-coded answer style rules. The LLM receives these rules in its prompt, but tests and the
/// pipeline enforce them locally so a model can never override the expected format per question type.
/// </summary>
public static class AnswerStrategyRules
{
    public static AnswerPlan BuildPlan(string questionType, string expectedFormat, string? forceStrategy, UserProfile? profile, JobDescription? jd, int? maxWords, string? tone, string? variation)
    {
        var type = QuestionTypes.IsValid(questionType) ? questionType : QuestionTypes.General;
        var forced = NormalizeForce(forceStrategy, ref type, ref expectedFormat);
        var plan = new AnswerPlan
        {
            QuestionType = type,
            ExpectedFormat = expectedFormat,
            GroundedInProfile = profile?.HasResume == true,
            StrategyHardCoded = true
        };

        switch (type)
        {
            case QuestionTypes.BehavioralStar:
                plan.Style = forced is "CARL" ? "CARL" : "STAR";
                plan.Structure = forced is "CARL"
                    ? "Context → Action → Result → Learning (CARL)"
                    : "Situation/Task → Action → Result (STAR) with one quantified metric";
                plan.LengthWords = 180;
                plan.Tone = "confident, specific, reflective";
                plan.MustInclude.AddRange(new[] { "one concrete real story", "your specific actions", "a quantified result or metric", "a short reflection or learning" });
                plan.MustAvoid.Add("hypothetical answers with no real example");
                plan.FollowupHooks.AddRange(new[] { "What would you do differently?", "How did you measure the impact?" });
                break;
            case QuestionTypes.BehavioralNonStar:
                plan.Style = "concise-bullet";
                plan.Structure = "3 short bullets: who you are → relevant proof → why this role";
                plan.LengthWords = 120;
                plan.Tone = "warm, confident, concise";
                plan.MustInclude.AddRange(new[] { "current role/headline", "two proof points from the resume", "link to the target role" });
                plan.MustAvoid.Add("life story or unrelated hobbies");
                plan.FollowupHooks.Add("Why this role, specifically?");
                break;
            case QuestionTypes.TechnicalCoding:
                plan.Style = "code-plus-explanation";
                plan.Structure = "Clarify → code first → walk through → time/space complexity → edge cases and tests";
                plan.LengthWords = 240;
                plan.Tone = "precise, calm, technical";
                plan.MustInclude.AddRange(new[] { "working code first", "complexity in Big-O", "edge cases and a quick test" });
                plan.MustAvoid.Add("prose-only answers with no code");
                plan.FollowupHooks.AddRange(new[] { "What's the runtime and why?", "How would you test it?" });
                break;
            case QuestionTypes.TechnicalSystemDesign:
                plan.Style = "walkthrough";
                plan.Structure = "Requirements → capacity estimates → API/data model → components → trade-offs → failure modes → observability";
                plan.LengthWords = 280;
                plan.Tone = "structured, pragmatic, senior";
                plan.MustInclude.AddRange(new[] { "functional and non-functional requirements", "capacity estimates", "components and data flow", "trade-offs", "failure modes" });
                plan.MustAvoid.Add("jumping to technology before requirements");
                plan.FollowupHooks.AddRange(new[] { "What breaks first at 10x?", "How would you monitor it?" });
                break;
            case QuestionTypes.TechnicalConceptual:
                plan.Style = "structured-answer";
                plan.Structure = "Definition → why it matters → concrete example (180 words max)";
                plan.LengthWords = 170;
                plan.Tone = "clear and precise";
                plan.MustInclude.AddRange(new[] { "a one-sentence definition", "why it matters", "a concrete example" });
                plan.MustAvoid.Add("exceeding 180 words");
                plan.FollowupHooks.Add("What trade-off does that introduce?");
                break;
            case QuestionTypes.Situational:
                plan.Style = "if-then framework";
                plan.Structure = "If this happens → then I would (step 1 → step 2 → step 3) → how I'd confirm the outcome (NOT STAR)";
                plan.LengthWords = 150;
                plan.Tone = "calm, decisive, collaborative";
                plan.MustInclude.AddRange(new[] { "if-then framing", "first action", "stakeholder communication", "how you verify the result" });
                plan.MustAvoid.Add("a past-tense STAR story");
                plan.FollowupHooks.Add("What would you do if the other person escalates?");
                break;
            case QuestionTypes.CaseStudy:
                plan.Style = "structured-answer";
                plan.Structure = "Assumptions → approach → reasoning → recommendation";
                plan.LengthWords = 240;
                plan.Tone = "consultative, hypothesis-driven";
                plan.MustInclude.AddRange(new[] { "explicit assumptions", "a clear approach", "reasoning with numbers/segments", "a recommendation" });
                plan.MustAvoid.Add("guessing facts without labeling them as assumptions");
                plan.FollowupHooks.Add("What data would you ask for first?");
                break;
            case QuestionTypes.Competency:
                plan.Style = "STAR";
                plan.Structure = "STAR + quantified metric + a growth note";
                plan.LengthWords = 180;
                plan.Tone = "confident, evidence-led, reflective";
                plan.MustInclude.AddRange(new[] { "STAR story", "quantified metric", "a growth note (what you do better now)" });
                plan.MustAvoid.Add("generic claims with no evidence");
                plan.FollowupHooks.Add("What did you learn from that?");
                break;
            case QuestionTypes.CultureFit:
                plan.Style = "structured-answer";
                plan.Structure = "Short personal story (60–120 words) → shared value → how it shows up on the team";
                plan.LengthWords = 110;
                plan.Tone = "warm, authentic, specific";
                plan.MustInclude.AddRange(new[] { "a short personal story", "a shared value", "how you'd live it in this team" });
                plan.MustAvoid.Add("generic corporate buzzwords");
                plan.FollowupHooks.Add("Tell me about a time you lived that value.");
                break;
            case QuestionTypes.SalaryNegotiation:
                plan.Style = "structured-answer";
                plan.Structure = "Anchor high with a range → grounded rationale → flexibility on structure";
                plan.LengthWords = 90;
                plan.Tone = "calm, collaborative, confident";
                plan.MustInclude.Add("anchored target range at the top of your band");
                plan.MustInclude.Add("rationale tied to seniority, scope and location");
                plan.MustAvoid.Add("inventing a number when profile salary is empty");
                plan.FollowupHooks.AddRange(new[] { "Base or total comp?", "How flexible are you on the range?" });
                break;
            case QuestionTypes.Logistics:
                plan.Style = "one-liner";
                plan.Structure = "One sentence answer + confirm the next step";
                plan.LengthWords = 25;
                plan.Tone = "direct and helpful";
                plan.MustInclude.Add("a direct answer or an honest confirmation to follow up");
                plan.MustAvoid.Add("long explanations");
                break;
            case QuestionTypes.Brainteaser:
                plan.Style = "structured-answer";
                plan.Structure = "Assumptions → ballpark estimate → sanity check → refine";
                plan.LengthWords = 150;
                plan.Tone = "playful, structured, transparent";
                plan.MustInclude.AddRange(new[] { "stated assumptions", "a round-number ballpark", "a sanity check" });
                plan.MustAvoid.Add("pretending an estimate is exact");
                plan.FollowupHooks.Add("What assumption moves the number most?");
                break;
            case QuestionTypes.ProductSense:
                plan.Style = "structured-answer";
                plan.Structure = "User → problem → metric → solution → trade-off → success measure";
                plan.LengthWords = 210;
                plan.Tone = "user-centric, structured, pragmatic";
                plan.MustInclude.AddRange(new[] { "target user", "problem", "success metric", "solution", "trade-off" });
                plan.MustAvoid.Add("jumping to features before defining the user and problem");
                plan.FollowupHooks.Add("What would you cut from v1?");
                break;
            case QuestionTypes.DataAnalysis:
                plan.Style = "structured-answer";
                plan.Structure = "Clarify the metric → analysis plan → SQL/pandas outline → insight and recommendation";
                plan.LengthWords = 210;
                plan.Tone = "rigorous, curious, concise";
                plan.MustInclude.AddRange(new[] { "clarifying question about the metric", "analysis plan", "SQL or pandas outline", "insight and next step" });
                plan.MustAvoid.Add("a confident conclusion without defining the metric");
                plan.FollowupHooks.Add("How would you validate that the effect isn't noise?");
                break;
            case QuestionTypes.Clarifying:
                plan.Style = "structured-answer";
                plan.Structure = "Echo what you heard → one precise clarifying question";
                plan.LengthWords = 50;
                plan.Tone = "curious and concise";
                plan.MustInclude.AddRange(new[] { "a short echo of the question", "one clarifying question" });
                plan.MustAvoid.Add("guessing the answer before clarifying");
                break;
            case QuestionTypes.OpenEnded:
                plan.Style = "structured-answer";
                plan.Structure = "Three clear points → hand the conversation back with a question";
                plan.LengthWords = 130;
                plan.Tone = "thoughtful and concise";
                plan.MustInclude.Add("three clear points");
                plan.MustInclude.Add("a closing question to hand back");
                plan.MustAvoid.Add("rambling past three points");
                plan.FollowupHooks.Add("Would you like me to go deeper on any point?");
                break;
            default:
                plan.Style = "structured-answer";
                plan.Structure = "Direct answer → one supporting detail";
                plan.LengthWords = 100;
                plan.Tone = "clear and concise";
                break;
        }

        // Forced styles (tests cover STAR-forced behavioural and code-first coding).
        if (!string.IsNullOrWhiteSpace(forced))
        {
            if (forced.Equals("STAR", StringComparison.OrdinalIgnoreCase)) { plan.Style = "STAR"; plan.Structure = "Situation/Task → Action → Result (STAR) with one quantified metric"; plan.MustInclude.Insert(0, "STAR structure"); }
            else if (forced.Equals("CARL", StringComparison.OrdinalIgnoreCase)) { plan.Style = "CARL"; plan.Structure = "Context → Action → Result → Learning (CARL)"; }
            else if (forced.Equals("concise-bullet", StringComparison.OrdinalIgnoreCase)) { plan.Style = "concise-bullet"; plan.LengthWords = Math.Min(plan.LengthWords, 110); }
            else if (forced.Equals("code-plus-explanation", StringComparison.OrdinalIgnoreCase)) { plan.Style = "code-plus-explanation"; plan.Structure = "Code first → explanation → complexity → tests"; plan.MustInclude.Insert(0, "code first"); }
        }

        // Target-JD keywords must appear where natural.
        if (jd is not null)
        {
            foreach (var keyword in jd.Parsed.Keywords.Take(3))
                if (!plan.MustInclude.Contains(keyword, StringComparer.OrdinalIgnoreCase)) plan.MustInclude.Add(keyword);
        }

        plan.MustAvoid.AddRange(new[] { "fabricated metrics, employers, credentials or links", "generic filler", "invented facts not present in the profile or references" });

        // Variation constraints.
        switch ((variation ?? string.Empty).ToLowerInvariant().Replace("-", "_"))
        {
            case "shorter": plan.LengthWords = Math.Max(30, (int)(plan.LengthWords * 0.6)); break;
            case "longer": plan.LengthWords = Math.Min(420, (int)(plan.LengthWords * 1.3)); break;
            case "warmer": plan.Tone = "warm, human and conversational"; break;
            case "more_formal": plan.Tone = "formal and precise"; break;
            case "code_first": plan.Style = "code-plus-explanation"; plan.Structure = "Code first → explanation → complexity → tests"; plan.MustInclude.Insert(0, "code first"); break;
            case "star_strict": plan.Style = "STAR"; plan.Structure = "Situation/Task → Action → Result (STAR) with one quantified metric"; if (!plan.MustInclude.Contains("STAR structure")) plan.MustInclude.Insert(0, "STAR structure"); break;
        }
        if (!string.IsNullOrWhiteSpace(tone)) plan.Tone = tone!;
        if (maxWords is > 0) plan.LengthWords = Math.Min(plan.LengthWords, maxWords.Value);
        plan.LengthWords = Math.Clamp(plan.LengthWords, 12, 500);
        return plan;
    }

    public static string? NormalizeForce(string? force, ref string type, ref string expectedFormat)
    {
        if (string.IsNullOrWhiteSpace(force)) return null;
        var f = force.Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-");
        switch (f)
        {
            case "star": return "STAR";
            case "carl": return "CARL";
            case "star-strict": return "STAR";
            case "concise-bullet": case "concise": case "bullets": return "concise-bullet";
            case "code-plus-explanation": case "code-first": case "code": return "code-plus-explanation";
            case "salary": case "salary-negotiation": type = QuestionTypes.SalaryNegotiation; return null;
            case "behavioral": case "behavioral-star": type = QuestionTypes.BehavioralStar; return "STAR";
            case "system-design": case "walkthrough": type = QuestionTypes.TechnicalSystemDesign; return null;
            case "coding": case "technical-coding": type = QuestionTypes.TechnicalCoding; return "code-plus-explanation";
            case "conceptual": case "technical-conceptual": type = QuestionTypes.TechnicalConceptual; return null;
            case "situational": type = QuestionTypes.Situational; return null;
            case "case-study": type = QuestionTypes.CaseStudy; return null;
            case "culture-fit": type = QuestionTypes.CultureFit; return null;
            case "brainteaser": type = QuestionTypes.Brainteaser; return null;
            case "product-sense": type = QuestionTypes.ProductSense; return null;
            case "data-analysis": type = QuestionTypes.DataAnalysis; return null;
            case "clarifying": type = QuestionTypes.Clarifying; return null;
            case "logistics": type = QuestionTypes.Logistics; return null;
            case "open-ended": type = QuestionTypes.OpenEnded; return null;
            case "story": return "story";
            default: return null;
        }
    }
}
