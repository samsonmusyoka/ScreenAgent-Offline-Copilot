using System.Text;
using System.Text.Json.Nodes;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Predicts the most likely follow-up questions for an answer. Deterministic per-question-type rules
/// run first; the LLM (when configured) adds context-specific follow-ups that are merged and ranked.
/// </summary>
public sealed class FollowUpPredictorService
{
    private readonly ILlmClient _llm;
    private readonly AnswerStrategyService _answers;
    private readonly IAppLogger _logger;

    public FollowUpPredictorService(ILlmClient llm, AnswerStrategyService answers, IAppLogger logger)
    {
        _llm = llm;
        _answers = answers;
        _logger = logger;
    }

    public static IReadOnlyList<(string Text, string Reason)> RulesFor(string? questionType)
    {
        switch (questionType)
        {
            case QuestionTypes.BehavioralStar:
                return new[]
                {
                    ("What would you do differently if you faced that situation again?", "Reflection check — interviewers probe learning."),
                    ("How did you measure the impact of what you did?", "Metrics verification."),
                    ("What was your specific contribution versus the team's?", "Ownership clarity."),
                    ("What was the hardest part, and how did you handle it?", "Depth on the action section."),
                    ("Why did you choose that approach over alternatives?", "Decision quality.")
                };
            case QuestionTypes.BehavioralNonStar:
                return new[]
                {
                    ("Why this role, and why now?", "Motivation and fit."),
                    ("What are your greatest strengths and weaknesses?", "Classic follow-up."),
                    ("Where do you see yourself in three to five years?", "Career direction."),
                    ("What are you looking for in your next role?", "Alignment check.")
                };
            case QuestionTypes.TechnicalCoding:
                return new[]
                {
                    ("What's the time and space complexity of your solution?", "Complexity analysis."),
                    ("Can you optimise it further?", "Optimisation probe."),
                    ("What edge cases would break this?", "Test thinking."),
                    ("How would you test your code?", "Test plan."),
                    ("What if the input doesn't fit in memory?", "Scale follow-up.")
                };
            case QuestionTypes.TechnicalSystemDesign:
                return new[]
                {
                    ("What breaks first at 10x scale, and how would you fix it?", "Scaling bottleneck."),
                    ("How would you monitor and alert on this system?", "Observability."),
                    ("How do you handle a regional outage?", "Failure modes."),
                    ("What's the consistency model, and why did you choose it?", "Trade-off depth."),
                    ("How would you estimate capacity and costs?", "Estimation rigor.")
                };
            case QuestionTypes.TechnicalConceptual:
                return new[]
                {
                    ("Can you give a concrete example from your work?", "Evidence probe."),
                    ("What trade-off does that introduce?", "Trade-off depth."),
                    ("When would you not use this approach?", "Boundary conditions."),
                    ("How does that compare to the alternative?", "Comparison.")
                };
            case QuestionTypes.Situational:
                return new[]
                {
                    ("What would you do if the other person escalates?", "Escalation handling."),
                    ("What if your manager disagreed with your approach?", "Stakeholder handling."),
                    ("How would you know it worked?", "Outcome verification."),
                    ("What would you do differently if there were a deadline tomorrow?", "Prioritisation.")
                };
            case QuestionTypes.CaseStudy:
                return new[]
                {
                    ("What data would you ask for first?", "Hypothesis-driven data needs."),
                    ("How confident are you in that assumption?", "Assumption challenge."),
                    ("What would you recommend if you had only one week?", "Prioritisation."),
                    ("What are the risks of your recommendation?", "Risk analysis.")
                };
            case QuestionTypes.Competency:
                return new[]
                {
                    ("What did you learn from that?", "Reflection."),
                    ("Can you give a specific example?", "Evidence check."),
                    ("How do you measure success for yourself?", "Self-measurement."),
                    ("What would your manager say about how you handle this?", "External validation.")
                };
            case QuestionTypes.CultureFit:
                return new[]
                {
                    ("Tell me about a time you lived that value.", "Behavioral evidence."),
                    ("What kind of team environment helps you do your best work?", "Environment fit."),
                    ("How do you handle disagreement with a teammate?", "Conflict style."),
                    ("Why do you want to work here specifically?", "Motivation.")
                };
            case QuestionTypes.SalaryNegotiation:
                return new[]
                {
                    ("Is that base or total compensation?", "Structure of the number."),
                    ("How flexible are you on the range?", "Negotiation flexibility."),
                    ("What's your current compensation?", "Anchor check."),
                    ("What would make you accept quickly?", "Close signal.")
                };
            case QuestionTypes.Logistics:
                return new[]
                {
                    ("What's your availability for the next round?", "Timeline."),
                    ("Do you have any other offers in progress?", "Urgency/competing processes."),
                    ("Any questions about benefits or the process?", "Candidate questions.")
                };
            case QuestionTypes.Brainteaser:
                return new[]
                {
                    ("What assumption moves the number most?", "Sensitivity."),
                    ("How would you sanity-check that estimate?", "Sanity checks."),
                    ("What if the population were twice as large?", "Scale sensitivity.")
                };
            case QuestionTypes.ProductSense:
                return new[]
                {
                    ("What would you cut from v1?", "Scoping."),
                    ("How would you measure success?", "Metrics."),
                    ("What's the biggest risk, and how would you test it?", "Risk and experiments."),
                    ("Who is the target user, and how would you reach them?", "User focus.")
                };
            case QuestionTypes.DataAnalysis:
                return new[]
                {
                    ("How would you validate that the effect isn't noise?", "Statistical rigor."),
                    ("What query would you write?", "SQL depth."),
                    ("What confounders could explain this?", "Causal reasoning."),
                    ("What would you recommend based on the data?", "Actionability.")
                };
            case QuestionTypes.Clarifying:
                return new[]
                {
                    ("What are you looking for from me first?", "Clarify expectations."),
                    ("Would you like me to walk through the technical approach or the impact?", "Scope.")
                };
            case QuestionTypes.OpenEnded:
                return new[]
                {
                    ("Could you go deeper on that point?", "Detail probe."),
                    ("Can you give a concrete example?", "Evidence."),
                    ("How would you apply that here?", "Relevance.")
                };
            default:
                return new[]
                {
                    ("Can you give a concrete example?", "Evidence check."),
                    ("Could you go a bit deeper on that?", "Detail probe."),
                    ("How would that apply to this role?", "Relevance.")
                };
        }
    }

    public async Task<IReadOnlyList<FollowUp>> PredictAsync(string? entryId = null, int count = 4, CancellationToken ct = default)
    {
        count = Math.Clamp(count <= 0 ? 4 : count, 2, 8);
        var record = ResolveRecord(entryId);
        var type = record?.Classification.QuestionType ?? record?.Plan.QuestionType ?? QuestionTypes.General;
        var results = new List<FollowUp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string text, string reason, double rank)
        {
            text = TextUtils.NormalizeWhitespace(text);
            if (text.Length < 6 || !seen.Add(text)) return;
            results.Add(new FollowUp { ParentEntryId = record?.Id ?? string.Empty, Text = text, Reason = reason, Rank = Math.Round(rank, 3), QuestionType = type });
        }

        var rules = RulesFor(type).ToList();
        for (var i = 0; i < rules.Count; i++) Add(rules[i].Text, rules[i].Reason, 0.78 - i * 0.05);
        if (record?.Plan.FollowupHooks is { Count: > 0 })
            foreach (var hook in record.Plan.FollowupHooks) Add(hook, "Planned follow-up hook for this answer style.", 0.8);

        if (_llm.IsConfigured && record is not null)
        {
            try
            {
                var user = new StringBuilder();
                user.AppendLine($"QUESTION ({type}, style {record.Plan.Style}): {record.Question}");
                user.AppendLine("ANSWER GIVEN: " + TextUtils.TruncateChars(record.Text, 1500));
                user.AppendLine($"Return strict JSON: {{\"followUps\": [{{\"text\": \"...\", \"reason\": \"...\"}}]}} with up to {count + 2} likely next questions a real interviewer would ask.");
                var reply = await _llm.CompleteAsync("You are an experienced interviewer. Predict the most likely follow-up questions, grounded in the question and answer. Return JSON only.", user.ToString(), ct).ConfigureAwait(false);
                var obj = LlmJson.TryParseObject(reply);
                if (obj?["followUps"] is JsonArray arr)
                {
                    var rank = 0.92;
                    foreach (var item in arr)
                    {
                        var text = item is JsonObject o ? o["text"]?.ToString() : item?.ToString();
                        var reason = item is JsonObject o2 ? o2["reason"]?.ToString() : null;
                        if (!string.IsNullOrWhiteSpace(text)) Add(text!, reason ?? "LLM-predicted follow-up.", rank);
                        rank -= 0.03;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logger.Log("WARN", "LLM follow-up prediction failed; rule-based list kept", ex); }
        }

        return results.OrderByDescending(f => f.Rank).Take(count).ToList();
    }

    private AnswerRecord? ResolveRecord(string? entryId) => _answers.GetRecord(entryId);
}
