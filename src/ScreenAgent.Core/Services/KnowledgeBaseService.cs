using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>RAG knowledge base: ingest TXT/MD/PDF/DOCX, chunk, embed, brute-force cosine top-K in SQLite-backed encrypted storage.</summary>
public sealed class KnowledgeBaseService
{
    private const string Kind = "kb_bundle";
    private readonly DocumentStore _store;
    private readonly IEmbeddingService _embedder;
    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, KbBundle> _bundles = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public string EmbedderName => _embedder.Name;

    public KnowledgeBaseService(DocumentStore store, IEmbeddingService embedder, IAppLogger logger)
    {
        _store = store;
        _embedder = embedder;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            foreach (var bundle in await _store.ListAsync<KbBundle>(Kind, ct).ConfigureAwait(false))
                _bundles[bundle.Document.Id] = bundle;
            _initialized = true;
        }
        finally { _initGate.Release(); }
    }

    public async Task<KnowledgeDocument> IngestAsync(string path, string? type, string? modeId, List<string>? tags, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (!File.Exists(path)) throw new FileNotFoundException("Document not found.", path);
        var ext = string.IsNullOrWhiteSpace(type) ? DocumentTextExtractor.ExtensionOf(path) : type!.Trim().ToLowerInvariant().TrimStart('.');
        var text = await DocumentTextExtractor.ExtractAsync(path, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("No extractable text in " + Path.GetFileName(path));
        return await IngestTextAsync(Path.GetFileName(path), text, modeId, tags, ext, path, ct).ConfigureAwait(false);
    }

    public async Task<KnowledgeDocument> IngestTextAsync(string title, string text, string? modeId, List<string>? tags, string type = "txt", string sourcePath = "", CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var doc = new KnowledgeDocument
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled" : title.Trim(),
            SourcePath = sourcePath,
            Type = type,
            ModeId = string.IsNullOrWhiteSpace(modeId) ? "general" : modeId!.Trim().ToLowerInvariant(),
            Tags = tags?.ToList() ?? new List<string>(),
            IngestedAtUtc = DateTime.UtcNow
        };
        var pieces = ChunkText(text, 250, 40);
        var chunks = new List<KnowledgeChunk>();
        for (var i = 0; i < pieces.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            chunks.Add(new KnowledgeChunk
            {
                DocumentId = doc.Id,
                DocumentTitle = doc.Title,
                ModeId = doc.ModeId,
                Index = i,
                Text = pieces[i],
                Embedding = await _embedder.EmbedAsync(pieces[i], ct).ConfigureAwait(false),
                Tags = doc.Tags.ToList()
            });
        }
        doc.ChunkCount = chunks.Count;
        var bundle = new KbBundle { Document = doc, Chunks = chunks };
        lock (_gate) _bundles[doc.Id] = bundle;
        await _store.SaveAsync(Kind, doc.Id, bundle, ct).ConfigureAwait(false);
        _logger.Log("INFO", $"KB ingested '{doc.Title}' ({chunks.Count} chunks, mode {doc.ModeId})");
        return doc;
    }

    public async Task<IReadOnlyList<ReferenceChunk>> QueryAsync(string question, int topK = 5, string? modeId = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(question)) return Array.Empty<ReferenceChunk>();
        var queryVector = await _embedder.EmbedAsync(question, ct).ConfigureAwait(false);
        var queryTokens = TextUtils.Tokenize(question).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<KbBundle> bundles;
        lock (_gate) bundles = _bundles.Values.ToList();
        var scored = new List<ReferenceChunk>();
        foreach (var bundle in bundles)
        {
            foreach (var chunk in bundle.Chunks)
            {
                ct.ThrowIfCancellationRequested();
                var cosine = TextUtils.Cosine(queryVector, chunk.Embedding);
                var tokens = TextUtils.Tokenize(chunk.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var lexical = queryTokens.Count == 0 ? 0 : queryTokens.Count(tokens.Contains) / (double)queryTokens.Count;
                var score = cosine * 0.65 + lexical * 0.35;
                if (modeId is not null && chunk.ModeId.Equals(modeId, StringComparison.OrdinalIgnoreCase)) score += 0.06;
                if (score > 0.02)
                    scored.Add(new ReferenceChunk { DocumentId = chunk.DocumentId, Title = chunk.DocumentTitle, Text = chunk.Text, Score = Math.Round(Math.Min(1.0, score), 4), ModeId = chunk.ModeId });
            }
        }
        return scored.OrderByDescending(c => c.Score).Take(Math.Clamp(topK <= 0 ? 5 : topK, 1, 50)).ToList();
    }

    public async Task<IReadOnlyList<KnowledgeDocument>> ListAsync(string? modeId = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        lock (_gate)
            return _bundles.Values.Select(b => b.Document)
                .Where(d => string.IsNullOrWhiteSpace(modeId) || d.ModeId.Equals(modeId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.IngestedAtUtc).ToList();
    }

    public async Task<bool> DeleteAsync(string documentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        bool removed;
        lock (_gate) removed = _bundles.Remove(documentId);
        if (removed) await _store.DeleteAsync(Kind, documentId, ct).ConfigureAwait(false);
        return removed;
    }

    public async Task<int> DeleteByTagAsync(string tag, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        List<KbBundle> targets;
        lock (_gate) targets = _bundles.Values.Where(b => b.Document.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)).ToList();
        foreach (var bundle in targets)
        {
            lock (_gate) _bundles.Remove(bundle.Document.Id);
            await _store.DeleteAsync(Kind, bundle.Document.Id, ct).ConfigureAwait(false);
        }
        return targets.Count;
    }

    public async Task<int> ReindexAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        List<KbBundle> bundles;
        lock (_gate) bundles = _bundles.Values.ToList();
        var count = 0;
        foreach (var bundle in bundles)
        {
            foreach (var chunk in bundle.Chunks)
            {
                ct.ThrowIfCancellationRequested();
                chunk.Embedding = await _embedder.EmbedAsync(chunk.Text, ct).ConfigureAwait(false);
                chunk.DocumentTitle = bundle.Document.Title;
                chunk.ModeId = bundle.Document.ModeId;
                count++;
            }
            await _store.SaveAsync(Kind, bundle.Document.Id, bundle, ct).ConfigureAwait(false);
        }
        return count;
    }

    public static List<string> ChunkText(string text, int wordsPerChunk = 250, int overlap = 40)
    {
        var words = (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var chunks = new List<string>();
        if (words.Length == 0) return chunks;
        wordsPerChunk = Math.Max(40, wordsPerChunk);
        overlap = Math.Clamp(overlap, 0, wordsPerChunk / 2);
        var start = 0;
        while (start < words.Length)
        {
            var take = Math.Min(wordsPerChunk, words.Length - start);
            chunks.Add(string.Join(' ', words.Skip(start).Take(take)));
            if (start + take >= words.Length) break;
            start += wordsPerChunk - overlap;
        }
        return chunks;
    }

    private sealed class KbBundle
    {
        public KnowledgeDocument Document { get; set; } = new();
        public List<KnowledgeChunk> Chunks { get; set; } = new();
    }
}
