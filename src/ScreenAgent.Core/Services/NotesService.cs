using System.Text;
using System.Text.RegularExpressions;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Meeting sessions plus structured notes: summary, action items, decisions, open questions, topics,
/// missed opportunities and a follow-up email draft. Notes and sessions are encrypted at rest.
/// </summary>
public sealed class NotesService
{
    private const string SessionKind = "session";
    private const string NotesKind = "meeting_notes";
    private readonly ILlmClient _llm;
    private readonly TranscriptionService _transcription;
    private readonly DocumentStore _store;
    private readonly IAppLogger _logger;
    private readonly List<MeetingSession> _sessions = new();
    private readonly List<MeetingNotes> _notes = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public event Action<MeetingSession>? SessionChanged;
    public event Action<MeetingNotes>? NotesChanged;

    public MeetingSession? ActiveSession { get; private set; }
    public string LatestSessionId { get; private set; } = string.Empty;
    public IReadOnlyList<MeetingSession> Sessions => _sessions.OrderByDescending(s => s.StartedAtUtc).ToList();
    public IReadOnlyList<MeetingNotes> Notes => _notes.OrderByDescending(n => n.CreatedAtUtc).ToList();

    public NotesService(ILlmClient llm, TranscriptionService transcription, DocumentStore store, IAppLogger logger)
    {
        _llm = llm;
        _transcription = transcription;
        _store = store;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            _sessions.AddRange((await _store.ListAsync<MeetingSession>(SessionKind, ct).ConfigureAwait(false)).OrderBy(s => s.StartedAtUtc));
            _notes.AddRange((await _store.ListAsync<MeetingNotes>(NotesKind, ct).ConfigureAwait(false)).OrderBy(n => n.CreatedAtUtc));
            // Close any session left open by a crash so "latest" is consistent.
            foreach (var stale in _sessions.Where(s => s.IsActive))
            {
                stale.IsActive = false;
                stale.EndedAtUtc ??= stale.StartedAtUtc;
                await _store.SaveAsync(SessionKind, stale.Id, stale, ct).ConfigureAwait(false);
            }
            LatestSessionId = _sessions.OrderByDescending(s => s.StartedAtUtc).FirstOrDefault()?.Id ?? string.Empty;
            _initialized = true;
        }
        finally { _initGate.Release(); }
    }

    public async Task<MeetingSession> StartSessionAsync(string mode = "meeting", string captureSource = "both", string title = "", string jdId = "", CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (ActiveSession is { IsActive: true }) await StopSessionAsync(ct).ConfigureAwait(false);
        var session = new MeetingSession
        {
            Title = string.IsNullOrWhiteSpace(title) ? $"{(string.IsNullOrWhiteSpace(mode) ? "meeting" : mode)} {DateTime.Now:MMM d, HH:mm}" : title,
            Mode = string.IsNullOrWhiteSpace(mode) ? "meeting" : mode,
            CaptureSource = captureSource,
            JdId = jdId ?? string.Empty,
            StartedAtUtc = DateTime.UtcNow,
            IsActive = true
        };
        ActiveSession = session;
        LatestSessionId = session.Id;
        _sessions.Add(session);
        await _store.SaveAsync(SessionKind, session.Id, session, ct).ConfigureAwait(false);
        SessionChanged?.Invoke(session);
        return session;
    }

    public async Task<MeetingSession?> StopSessionAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (ActiveSession is null) return null;
        var session = ActiveSession;
        session.IsActive = false;
        session.EndedAtUtc = DateTime.UtcNow;
        ActiveSession = null;
        LatestSessionId = session.Id;
        await _store.SaveAsync(SessionKind, session.Id, session, ct).ConfigureAwait(false);
        SessionChanged?.Invoke(session);
        _logger.Log("INFO", $"Session stopped: {session.Title} ({session.Id[..8]}).");
        return session;
    }

    public string ResolveSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Equals("latest", StringComparison.OrdinalIgnoreCase) || sessionId.Equals("current", StringComparison.OrdinalIgnoreCase))
            return ActiveSession?.Id ?? (!string.IsNullOrWhiteSpace(LatestSessionId) ? LatestSessionId : _transcription.LatestSessionId);
        return sessionId!;
    }

    private async Task<IReadOnlyList<TranscriptionEntry>> EntriesAsync(string sessionId, CancellationToken ct)
    {
        var entries = await _transcription.GetEntriesAsync(sessionId, ct).ConfigureAwait(false);
        if (entries.Count > 0) return entries;
        return await _transcription.GetEntriesAsync("latest", ct).ConfigureAwait(false);
    }

    public async Task<MeetingNotes> GenerateAsync(string? sessionId = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var sid = ResolveSessionId(sessionId);
        var entries = await EntriesAsync(sid, ct).ConfigureAwait(false);
        var session = _sessions.FirstOrDefault(s => s.Id == sid) ?? ActiveSession;
        var transcript = _transcription.BuildTranscriptText(entries);
        var notes = new MeetingNotes
        {
            SessionId = sid,
            Title = session?.Title ?? "Meeting notes",
            MeetingType = session?.Mode ?? "meeting"
        };
        if (string.IsNullOrWhiteSpace(transcript))
        {
            notes.Summary = "No transcript was captured for this session. Start the copilot, enable audio capture and check the transcription status in the Meetings tab.";
            await SaveNotesAsync(notes, ct).ConfigureAwait(false);
            return notes;
        }

        var usedLlm = false;
        if (_llm.IsConfigured)
        {
            try
            {
                const string system = "You are an expert meeting note-taker. Using ONLY the transcript, return strict JSON with keys: summary (string, 3-6 sentences), topics (string[]), decisions (string[]), openQuestions (string[]), actionItems (string[] with owner if stated), missedOpportunities (string[], concise coaching notes), followUpEmail (string, ready to send, professional, references concrete points and next steps). Never invent facts, names or commitments.";
                var reply = await _llm.CompleteAsync(system, "TRANSCRIPT:\n" + TextUtils.TruncateChars(transcript, 9000) + "\n\nReturn the JSON object only.", ct).ConfigureAwait(false);
                var obj = LlmJson.TryParseObject(reply);
                if (obj is not null)
                {
                    notes.Summary = obj["summary"]?.ToString() ?? string.Empty;
                    notes.Topics = ReadList(obj["topics"]);
                    notes.Decisions = ReadList(obj["decisions"]);
                    notes.OpenQuestions = ReadList(obj["openQuestions"]);
                    notes.ActionItems = ReadList(obj["actionItems"]);
                    notes.MissedOpportunities = ReadList(obj["missedOpportunities"]);
                    notes.FollowUpEmail = obj["followUpEmail"]?.ToString() ?? string.Empty;
                    usedLlm = !string.IsNullOrWhiteSpace(notes.Summary);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logger.Log("WARN", "LLM notes generation failed; using heuristics", ex); }
        }

        if (!usedLlm) FillHeuristically(notes, entries, transcript);
        if (string.IsNullOrWhiteSpace(notes.FollowUpEmail)) notes.FollowUpEmail = BuildFollowUpEmail(notes);
        await SaveNotesAsync(notes, ct).ConfigureAwait(false);
        _logger.Log("INFO", $"Notes generated for session {sid[..Math.Min(8, sid.Length)]} ({(usedLlm ? "LLM" : "heuristic")}, {notes.ActionItems.Count} action items).");
        return notes;
    }

    private static List<string> ReadList(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonArray arr)
            return arr.Select(x => TextUtils.NormalizeWhitespace(x?.ToString())).Where(x => x.Length > 0).Distinct().Take(15).ToList();
        return new List<string>();
    }

    private void FillHeuristically(MeetingNotes notes, IReadOnlyList<TranscriptionEntry> entries, string transcript)
    {
        var sentences = entries.SelectMany(e => TextUtils.Sentences(e.Text).Select(s => (Entry: e, Sentence: s))).ToList();
        var all = sentences.Select(s => s.Sentence).ToList();

        notes.Summary = BuildExtractiveSummary(entries, transcript);
        notes.ActionItems = all.Where(s => Regex.IsMatch(s, @"\b(i'?ll|we'?ll|need to|needs to|have to|has to|action item|to-?do|follow up|send (over|you|the)|share the|schedule|set up|prepare|circulate|by (monday|tuesday|wednesday|thursday|friday|tomorrow|next week|eod))\b", RegexOptions.IgnoreCase))
            .Select(s => TextUtils.TruncateChars(s, 220)).Distinct().Take(8).ToList();
        notes.Decisions = all.Where(s => Regex.IsMatch(s, @"\b(decided|agreed|we'?ll go with|going with|approved|settled|confirmed|final decision|let'?s go with)\b", RegexOptions.IgnoreCase))
            .Select(s => TextUtils.TruncateChars(s, 200)).Distinct().Take(6).ToList();
        notes.OpenQuestions = all.Where(s => s.TrimEnd().EndsWith("?", StringComparison.Ordinal)).Select(s => TextUtils.TruncateChars(s, 200)).Distinct().Take(8).ToList();
        notes.Topics = TextUtils.Tokenize(transcript).Where(t => t.Length > 3).GroupBy(t => t).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(8).ToList();
        notes.MissedOpportunities = BuildMissedOpportunities(entries);
    }

    private static string BuildExtractiveSummary(IReadOnlyList<TranscriptionEntry> entries, string transcript)
    {
        var sb = new StringBuilder();
        var them = entries.Where(e => e.Speaker == "them").ToList();
        var you = entries.Where(e => e.Speaker == "you").ToList();
        sb.Append($"The conversation covered {TextUtils.TruncateChars(TextUtils.FirstSentences(string.Join(". ", entries.Select(e => e.Text)), 2), 320)} ");
        if (them.Count > 0) sb.Append($"The other party raised {them.Count} point(s), including: \"{TextUtils.TruncateChars(them[0].Text, 140)}\". ");
        if (you.Count > 0) sb.Append($"You responded with {you.Count} point(s), including: \"{TextUtils.TruncateChars(you[0].Text, 140)}\". ");
        sb.Append("Configure an LLM in Settings to generate a richer narrative summary.");
        return sb.ToString().Trim();
    }

    private static List<string> BuildMissedOpportunities(IReadOnlyList<TranscriptionEntry> entries)
    {
        var list = new List<string>();
        var text = string.Join(" ", entries.Select(e => e.Text));
        if (Regex.IsMatch(text, @"\b(price|pricing|cost|budget|expensive)\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(text, @"\b(roi|value|invest|return|saving|payback)\b", RegexOptions.IgnoreCase))
            list.Add("Pricing came up without tying it back to ROI or quantified value. Anchor cost against the outcome next time.");
        if (entries.Any(e => e.Speaker == "them" && e.Text.TrimEnd().EndsWith("?")) && !Regex.IsMatch(text, @"\b(next step|next steps|schedule|follow[- ]?up|send you|proposal)\b", RegexOptions.IgnoreCase))
            list.Add("Several questions were asked but no concrete next step was agreed. Close with an owner, a deliverable and a date.");
        if (!Regex.IsMatch(text, @"\b(who else|decision|stakeholder|timeline|when)\b", RegexOptions.IgnoreCase))
            list.Add("Decision process and timeline were not explored. Ask who signs off and by when.");
        return list;
    }

    private async Task SaveNotesAsync(MeetingNotes notes, CancellationToken ct)
    {
        notes.UpdatedAtUtc = DateTime.UtcNow;
        var existing = _notes.FindIndex(n => n.Id == notes.Id);
        if (existing >= 0) _notes[existing] = notes; else _notes.Add(notes);
        await _store.SaveAsync(NotesKind, notes.Id, notes, ct).ConfigureAwait(false);
        NotesChanged?.Invoke(notes);
    }

    public MeetingNotes? GetNotes(string? notesId)
    {
        if (string.IsNullOrWhiteSpace(notesId) || notesId.Equals("latest", StringComparison.OrdinalIgnoreCase)) return _notes.OrderByDescending(n => n.CreatedAtUtc).FirstOrDefault();
        return _notes.FirstOrDefault(n => n.Id == notesId || n.SessionId == notesId);
    }

    public async Task<IReadOnlyList<string>> ExtractActionItemsAsync(string? sessionId = null, CancellationToken ct = default)
    {
        var sid = ResolveSessionId(sessionId);
        var notes = _notes.Where(n => n.SessionId == sid).OrderByDescending(n => n.CreatedAtUtc).FirstOrDefault();
        if (notes is null || notes.ActionItems.Count == 0) notes = await GenerateAsync(sid, ct).ConfigureAwait(false);
        return notes.ActionItems;
    }

    public async Task<string> DraftFollowUpEmailAsync(string? sessionId = null, CancellationToken ct = default)
    {
        var sid = ResolveSessionId(sessionId);
        var notes = _notes.Where(n => n.SessionId == sid).OrderByDescending(n => n.CreatedAtUtc).FirstOrDefault();
        if (notes is null) notes = await GenerateAsync(sid, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(notes.FollowUpEmail)) notes.FollowUpEmail = BuildFollowUpEmail(notes);
        return notes.FollowUpEmail;
    }

    public static string BuildFollowUpEmail(MeetingNotes notes)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Subject: " + (string.IsNullOrWhiteSpace(notes.Title) ? "Follow-up" : "Follow-up: " + notes.Title));
        sb.AppendLine();
        sb.AppendLine("Hi,");
        sb.AppendLine();
        sb.AppendLine("Thanks for the conversation. Here is a short recap of what we covered and the next steps.");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(notes.Summary)) { sb.AppendLine("Summary:"); sb.AppendLine(notes.Summary.Trim()); sb.AppendLine(); }
        if (notes.Decisions.Count > 0)
        {
            sb.AppendLine("Decisions:");
            foreach (var d in notes.Decisions) sb.AppendLine("- " + d);
            sb.AppendLine();
        }
        if (notes.ActionItems.Count > 0)
        {
            sb.AppendLine("Action items:");
            foreach (var a in notes.ActionItems) sb.AppendLine("- " + a);
            sb.AppendLine();
        }
        if (notes.OpenQuestions.Count > 0)
        {
            sb.AppendLine("Open questions:");
            foreach (var q in notes.OpenQuestions) sb.AppendLine("- " + q);
            sb.AppendLine();
        }
        sb.AppendLine("Please let me know if anything above needs correcting. I look forward to the next step.");
        sb.AppendLine();
        sb.AppendLine("Best regards,");
        return sb.ToString().Trim();
    }

    public async Task<NotesExportResult> ExportAsync(string? notesId, string format = "md", string path = "", CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var notes = GetNotes(notesId) ?? await GenerateAsync(notesId, ct).ConfigureAwait(false);
        var fmt = NormalizeFormat(format);
        var dir = new AppPaths().ExportDirectory;
        var target = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(dir, $"notes-{DocumentTextExtractor.SafeFileName(notes.Title, "meeting")}-{DateTime.Now:yyyyMMdd-HHmmss}.{fmt}")
            : (Path.IsPathRooted(path) ? path : Path.Combine(dir, path));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (fmt == "docx") DocumentTextExtractor.WriteDocx(target, notes.Title, Lines(notes));
        else if (fmt == "pdf") SimplePdfWriter.Write(target, notes.Title, Lines(notes));
        else if (fmt == "txt") await File.WriteAllTextAsync(target, string.Join("\n", Lines(notes)), ct).ConfigureAwait(false);
        else await File.WriteAllTextAsync(target, Markdown(notes), ct).ConfigureAwait(false);
        return new NotesExportResult { Path = target, Format = fmt };
    }

    public static string NormalizeFormat(string? format)
    {
        var f = (format ?? "md").Trim().ToLowerInvariant();
        return f switch { "markdown" => "md", "text" => "txt", "word" => "docx", _ => f is "md" or "txt" or "docx" or "pdf" ? f : "md" };
    }

    private static List<string> Lines(MeetingNotes n)
    {
        var lines = new List<string> { n.Title, $"Generated {n.CreatedAtUtc.ToLocalTime():g} · type: {n.MeetingType}", string.Empty, "SUMMARY" };
        lines.AddRange(TextUtils.Sentences(n.Summary).DefaultIfEmpty(n.Summary));
        lines.Add(string.Empty); lines.Add("TOPICS"); lines.AddRange(n.Topics.Select(t => "- " + t));
        lines.Add(string.Empty); lines.Add("ACTION ITEMS"); lines.AddRange(n.ActionItems.Select(a => "- " + a));
        lines.Add(string.Empty); lines.Add("DECISIONS"); lines.AddRange(n.Decisions.Select(d => "- " + d));
        lines.Add(string.Empty); lines.Add("OPEN QUESTIONS"); lines.AddRange(n.OpenQuestions.Select(q => "- " + q));
        lines.Add(string.Empty); lines.Add("MISSED OPPORTUNITIES"); lines.AddRange(n.MissedOpportunities.Select(m => "- " + m));
        lines.Add(string.Empty); lines.Add("FOLLOW-UP EMAIL"); lines.AddRange(n.FollowUpEmail.Split('\n'));
        return lines;
    }

    public static string Markdown(MeetingNotes n)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# " + n.Title).AppendLine();
        sb.AppendLine($"*Generated {n.CreatedAtUtc.ToLocalTime():g} · type: {n.MeetingType}*").AppendLine();
        sb.AppendLine("## Summary").AppendLine().AppendLine(n.Summary).AppendLine();
        if (n.Topics.Count > 0) { sb.AppendLine("## Topics").AppendLine().AppendLine(string.Join(", ", n.Topics)).AppendLine(); }
        sb.AppendLine("## Action items").AppendLine();
        foreach (var a in n.ActionItems) sb.AppendLine("- [ ] " + a);
        if (n.ActionItems.Count == 0) sb.AppendLine("_None captured._");
        sb.AppendLine().AppendLine("## Decisions").AppendLine();
        foreach (var d in n.Decisions) sb.AppendLine("- " + d);
        if (n.Decisions.Count == 0) sb.AppendLine("_None captured._");
        sb.AppendLine().AppendLine("## Open questions").AppendLine();
        foreach (var q in n.OpenQuestions) sb.AppendLine("- " + q);
        if (n.OpenQuestions.Count == 0) sb.AppendLine("_None captured._");
        sb.AppendLine().AppendLine("## Missed opportunities").AppendLine();
        foreach (var m in n.MissedOpportunities) sb.AppendLine("- " + m);
        if (n.MissedOpportunities.Count == 0) sb.AppendLine("_None._");
        sb.AppendLine().AppendLine("## Follow-up email").AppendLine().AppendLine("```").AppendLine(n.FollowUpEmail).AppendLine("```");
        return sb.ToString();
    }
}
