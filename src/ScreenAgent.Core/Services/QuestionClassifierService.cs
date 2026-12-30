using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Classifies interview/screen questions into the exact 17-type enum with an expected format.
/// Local rules run first (deterministic, offline); the LLM is consulted only when confidence &lt; 0.6.
/// </summary>
public sealed class QuestionClassifierService
{
    private readonly ILlmClient _llm;
    private readonly IAppLogger _logger;

    public QuestionClassifierService(ILlmClient llm, IAppLogger logger)
    {
        _llm = llm;
        _logger = logger;
    }

    public static readonly string[] AllQuestionTypes = QuestionTypes.All;
    public static readonly string[] AllExpectedFormats = ExpectedFormats.All;

    public async Task<QuestionClassification> ClassifyAsync(string text, string context = "transcript", CancellationToken ct = default)
    {
        var classification = Classify(text, context);
        if (classification.Confidence >= 0.6 || !_llm.IsConfigured || !classification.IsQuestion) return classification;
        try
        {
            var prompt = $"TEXT: {text}\nCONTEXT: {context}\nReturn the JSON classification.";
            var reply = await _llm.CompleteAsync(SystemPrompts.QuestionClassifier, prompt, ct).ConfigureAwait(false);
            var obj = LlmJson.TryParseObject(reply);
            if (obj is null) return classification;
            var type = obj["questionType"]?.ToString() ?? string.Empty;
            var format = obj["expectedFormat"]?.ToString() ?? string.Empty;
            if (!QuestionTypes.IsValid(type) || !ExpectedFormats.All.Contains(format)) return classification;
            var llm = new QuestionClassification
            {
                IsQuestion = obj["isQuestion"] is null || bool.TryParse(obj["isQuestion"]!.ToString(), out var iq) && iq,
                AddressedToUser = obj["addressedToUser"] is null || (bool.TryParse(obj["addressedToUser"]!.ToString(), out var at) && at),
                QuestionType = type,
                ExpectedFormat = format,
                TopicTags = obj["topicTags"] is System.Text.Json.Nodes.JsonArray arr ? arr.Select(x => x?.ToString() ?? string.Empty).Where(x => x.Length > 0).Take(6).ToList() : classification.TopicTags,
                Difficulty = obj["difficulty"] is not null && int.TryParse(obj["difficulty"]!.ToString(), out var d) ? Math.Clamp(d, 1, 5) : classification.Difficulty,
                Confidence = obj["confidence"] is not null && double.TryParse(obj["confidence"]!.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var c) ? Math.Clamp(c, 0, 1) : 0.7,
                Rationale = "LLM fallback classification.",
                ClassifiedByLlm = true
            };
            if (!llm.IsQuestion) llm.QuestionType = QuestionTypes.General;
            return llm;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.Log("WARN", "LLM question classification failed; rule result retained", ex);
            return classification;
        }
    }

    public static QuestionClassification Classify(string? rawText, string context = "transcript")
    {
        var text = TextUtils.NormalizeWhitespace(rawText);
        var lower = text.ToLowerInvariant();
        var result = new QuestionClassification { TopicTags = ExtractTags(text) };
        if (string.IsNullOrWhiteSpace(text))
        {
            result.QuestionType = QuestionTypes.General;
            result.Confidence = 0.95;
            return result;
        }

        var hasQuestionMark = text.Contains('?');
        var questionLead = Regex.IsMatch(lower, @"^(tell me|walk me through|describe|explain|give me|share|talk (me )?through|how (would|do|does|did|can|should)|what('s| is| are| was| were| would| do| should)|why\b|when\b|where\b|who\b|which\b|can you|could you|would you|do you|did you|have you|are you|is there|any questions|design a|design an|estimate|implement|write|code|solve|find the|reverse a|given an|suppose|imagine|let's say|sell me|convince me|what if|tell us|pitch)");
        result.IsQuestion = hasQuestionMark || questionLead;
        if (!result.IsQuestion)
        {
            result.QuestionType = QuestionTypes.General;
            result.ExpectedFormat = ExpectedFormats.StructuredAnswer;
            result.Confidence = 0.9;
            result.Rationale = "No question form detected.";
            result.AddressedToUser = false;
            return result;
        }

        // Addressed to the user: screen questions are always for the user; transcript heuristics avoid group chatter.
        if (string.Equals(context, "screen", StringComparison.OrdinalIgnoreCase)) result.AddressedToUser = true;
        else
        {
            var direct = Regex.IsMatch(lower, @"\byou(r|'re|rself)?\b|\byourself\b|\bany questions for (me|us)\b|\btell (me|us) about (a time|yourself|when|a situation)\b");
            var thirdParty = Regex.IsMatch(lower, @"\b(he|she|they|we|let'?s|i think|i will|i'?ll|i'?m going to|someone|somebody|can we|should we)\b") && !direct;
            result.AddressedToUser = direct || !thirdParty;
            if (Regex.IsMatch(lower, @"\b(can|could|would) (someone|somebody|anyone|he|she|they)\b")) result.AddressedToUser = false;
            if (Regex.IsMatch(lower, @"\b(we|let'?s) (should|need to|have to|are going to|will)\b") && !direct) result.AddressedToUser = false;
        }

        QuestionClassification Set(string type, string format, double confidence, int difficulty, string rationale)
        {
            result.QuestionType = type;
            result.ExpectedFormat = format;
            result.Confidence = confidence;
            result.Difficulty = difficulty;
            result.Rationale = rationale;
            return result;
        }

        // 1. Invitations for candidate questions
        if (Regex.IsMatch(lower, @"\b(any questions for (me|us)|do you have (any )?questions|what questions do you have|questions for (me|us))\b"))
            return Set(QuestionTypes.Clarifying, ExpectedFormats.StructuredAnswer, 0.93, 1, "Invitation to ask clarifying questions.");

        // 2. Salary
        if (Regex.IsMatch(lower, @"\b(salary|compensation|expected (pay|ctc|salary|comp)|pay expectation|how much (do you expect|are you looking for|would you need)|expected ctc|day rate|hourly rate|total comp|base pay)\b"))
            return Set(QuestionTypes.SalaryNegotiation, ExpectedFormats.StructuredAnswer, 0.93, 2, "Compensation question.");

        // 3. Logistics
        if (Regex.IsMatch(lower, @"\b(when can you start|start date|notice period|work authorization|authori[sz]ed to work|visa|sponsorship|relocat|where are you based|time ?zone|availability|next steps|interview process|background check|references|benefits|equity|pto|vacation policy|hybrid schedule|on[- ]?site schedule)\b"))
            return Set(QuestionTypes.Logistics, ExpectedFormats.OneLiner, 0.9, 1, "Logistics question.");
        if (Regex.IsMatch(lower, @"\bwhat (does|do) (the )?(next steps?|interview process|hiring process) (look like|involve)\b"))
            return Set(QuestionTypes.Logistics, ExpectedFormats.ConciseBullet, 0.86, 1, "Process/logistics question.");

        // 4. Explicit clarifying
        if (Regex.IsMatch(lower, @"\b(what do you mean|can you clarify|could you clarify|just to clarify|are you asking|which (part|one) do you|do you want me to|can you repeat|sorry,? (what|which))\b"))
            return Set(QuestionTypes.Clarifying, ExpectedFormats.StructuredAnswer, 0.86, 1, "Clarifying question.");

        // 5. Behavioral STAR
        if (Regex.IsMatch(lower, @"\b(tell me about a time|tell me about when|give me an example of (a time|when)|describe a (time|situation) (when|where|in which)|share an example (of|when)|walk me through a time|tell me about (a|the) (challenging|difficult|complex|successful|proud|hardest|biggest|toughest)|talk me through a time|have you ever had to)\b"))
            return Set(QuestionTypes.BehavioralStar, ExpectedFormats.Star, 0.94, 3, "Classic STAR behavioral prompt.");

        // 6. Product sense (before case study, feature/product wording)
        if (Regex.IsMatch(lower, @"\b(product sense|favorite product|improve (our|the|this) (product|app|feature|onboarding|experience|checkout)|design (a|an) (new )?feature|what would you build|how would you make .* (better|more engaging|faster)|prioriti[sz]e (features|the roadmap)|how would you measure (success|the impact)|drop[- ]?off (rate)?|activation rate)\b"))
            return Set(QuestionTypes.ProductSense, ExpectedFormats.StructuredAnswer, 0.86, 4, "Product sense prompt.");

        // 7. Data analysis (before generic technical coding when data/SQL/metrics are involved)
        if (Regex.IsMatch(lower, @"\b(analy[sz]e (this|the) data|sql query|write a (sql )?query|metric (dropped|declined|decreased|increased)|conversion (rate )?(dropped|fell)|how would you (analy[sz]e|investigate|measure)|a/b test|experiment (shows|results|was)|cohort analysis|funnel (conversion|analysis)|dashboard|write a pandas|pandas (code|query)|data (shows|is|table))\b"))
            return Set(QuestionTypes.DataAnalysis, ExpectedFormats.StructuredAnswer, 0.85, 4, "Data analysis prompt.");

        // 8. System design
        if (Regex.IsMatch(lower, @"\b(design (a|an|the) (system|url shortener|rate limiter|chat|news feed|notification|search|payment|distributed|scalable|api|microservice|service|platform)|system design|architect (a|an) |how would you (design|architect|scale) |design .* at scale|scale .* to \d+|distributed cache|message queue design|high[- ]availability)\b"))
            return Set(QuestionTypes.TechnicalSystemDesign, ExpectedFormats.Walkthrough, 0.9, 5, "System design prompt.");

        // 9. Coding
        if (Regex.IsMatch(lower, @"\b(write (a|an|the) (function|program|code|algorithm|method|class)|implement (a|an|the|function|class|algorithm|method)|code (a|an|the)|solve (this|the) (problem|question|coding)|reverse (a|the) (string|linked list|array|list)|find the (first|longest|kth|duplicate|missing|maximum|minimum)|given an (array|string|integer|tree|graph)|time complexity|space complexity|leetcode|two sum|fizzbuzz|binary search|sorting algorithm|bug in (this|the) code|fix (this|the) (code|bug|function)|parse .* string|return the index|dynamic programming)\b"))
            return Set(QuestionTypes.TechnicalCoding, ExpectedFormats.CodePlusExplanation, 0.89, 4, "Coding prompt.");

        // 10. Brainteaser / estimation
        if (Regex.IsMatch(lower, @"\b(how many .* (fit|in a|are there|would you need|golf balls|tennis balls|bricks|cars)|estimate (the number|how many|the weight)|how heavy|how much would .* weigh|weighs?|puzzle|probability (that|of)|birthday problem|manhole cover|ferry (problem|boats)|chessboard|grain of rice)\b"))
            return Set(QuestionTypes.Brainteaser, ExpectedFormats.StructuredAnswer, 0.85, 3, "Estimation/brainteaser prompt.");

        // 11. Technical conceptual
        if (Regex.IsMatch(lower, @"\b(difference between|what('s| is| are) (a |an |the )?(difference|acid|cap|http|https|tcp|udp|process|thread|index|database|normalization|race condition|deadlock|rest|graphql|polymorphism|interface|abstract|garbage collection|cache|load balancer|mutex|semaphore|eventual consistency|strong consistency|microservice|monolith|virtual memory|closure|promise|async|await|dependency injection|solid|oop)|explain (the difference|how|what|why|the concept)|how does .* work|why (is|does|do|would|should) |when (should|would) you use|compare .* and|what happens (when|if)|pros and cons of|trade[- ]?offs? (between|of)|what is .* used for)\b"))
            return Set(QuestionTypes.TechnicalConceptual, ExpectedFormats.StructuredAnswer, 0.84, 3, "Technical concept prompt.");

        // 12. Situational
        if (Regex.IsMatch(lower, @"\b(what would you do if|how would you (handle|deal with|respond|approach|prioriti[sz]e|resolve|manage) (a|an|the|this)? ?(situation|conflict|disagreement|deadline|angry|difficult|teammate|manager|missed|production|outage|escalation|risk|low[- ]performing)?|imagine (you|a situation)|suppose (you|your)|your (manager|teammate|client) (asks|tells|wants|disagrees)|if you (found|discovered|were asked|had to)|a colleague|a teammate (is|pushes back)|you disagree with)\b"))
            return Set(QuestionTypes.Situational, ExpectedFormats.StructuredAnswer, 0.85, 3, "Situational if-then prompt.");

        // 13. Competency (how do you ...)
        if (Regex.IsMatch(lower, @"\b(how do you (handle|approach|prioriti[sz]e|manage|balance|stay|keep|ensure|deal with|organi[sz]e)|what('s| is) your approach to|describe your (approach|process|style)|what does (great|good) .* look like to you|how do you define)\b"))
            return Set(QuestionTypes.Competency, ExpectedFormats.Star, 0.8, 3, "Competency prompt (STAR + metric + growth note).");

        // 14. Case study
        if (Regex.IsMatch(lower, @"\b(case study|case (interview|question)|our (sales|revenue|churn|conversion|profit|margin) (is|has) (dropped|fallen|declined|decreased)|market entry|should we (acquire|launch|enter|invest)|estimate the market|size the market|market size|profitability (has|is)|business (problem|case)|client (wants|is losing)|declining (sales|revenue|profits)|turnaround)\b"))
            return Set(QuestionTypes.CaseStudy, ExpectedFormats.StructuredAnswer, 0.85, 5, "Case study prompt.");

        // 15. Culture fit
        if (Regex.IsMatch(lower, @"\b(culture|values|work environment|team dynamic|what kind of (company|team)|why do you want to work (here|for us|with us)|why (this|our) (role|company|team)|what do you value|collaboration style|what makes you a good fit)\b"))
            return Set(QuestionTypes.CultureFit, ExpectedFormats.StructuredAnswer, 0.84, 2, "Culture-fit prompt.");

        // 16. Behavioral non-STAR / motivational
        if (Regex.IsMatch(lower, @"\b(tell me about yourself|walk me through your (resume|background|experience|career)|what('s| is) your story|what are your (greatest )?(strengths|weaknesses)|where do you see yourself|what motivates you|why should we hire you|why (are you|do you want)|what are you looking for|tell me about your (experience|background)|what interests you about)\b"))
            return Set(QuestionTypes.BehavioralNonStar, ExpectedFormats.ConciseBullet, 0.82, 2, "Motivational / non-STAR behavioral prompt.");

        // 17. Open-ended fallback
        return Set(QuestionTypes.OpenEnded, ExpectedFormats.StructuredAnswer, 0.45, 2, "Open-ended question (low confidence; LLM fallback may refine).");
    }

    private static List<string> ExtractTags(string text)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the","and","for","with","that","this","from","have","has","had","you","your","yourself","are","was","were","what","when","where","which","who","whom","how","why","would","could","should","can","will","did","does","do","about","into","over","under","they","them","their","our","ours","we","us","me","my","i","a","an","to","of","in","on","at","as","by","or","not","but","if","then","than","so","be","been","being","is","it","its","tell","describe","explain","give","example","time","walk","through","design","write","implement","estimate","many","much","some","any","there","here","just","like","more","most","very","also","after","before","during","using","use","used","make","made","does","work","works","working"
        };
        return TextUtils.Tokenize(text).Where(t => t.Length > 2 && !stop.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).Take(7).ToList();
    }
}
