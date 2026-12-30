using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ScreenAgent.Core.Infrastructure;

public interface IEmbeddingService
{
    string Name { get; }
    Task<float[]> EmbedAsync(string text, CancellationToken ct = default);
}

/// <summary>Offline deterministic embedder using signed feature hashing (word + character trigram features).</summary>
public sealed class HashingEmbedder : IEmbeddingService
{
    public const int Dimensions = 384;
    public string Name => "local-hash-v1";

    public Task<float[]> EmbedAsync(string text, CancellationToken ct = default) => Task.FromResult(Embed(text));

    public static float[] Embed(string? text)
    {
        var vector = new float[Dimensions];
        if (string.IsNullOrWhiteSpace(text)) return vector;
        var tokens = TextUtils.Tokenize(text);
        foreach (var token in tokens)
        {
            Add(vector, "w:" + token, 1.0f);
            var padded = "#" + token + "#";
            for (var i = 0; i + 2 < padded.Length && i < 24; i++)
                Add(vector, "c:" + padded.Substring(i, 3), 0.35f);
        }
        double norm = 0;
        foreach (var v in vector) norm += v * v;
        if (norm > 0)
        {
            var inv = (float)(1.0 / Math.Sqrt(norm));
            for (var i = 0; i < vector.Length; i++) vector[i] *= inv;
        }
        return vector;
    }

    private static void Add(float[] vector, string feature, float weight)
    {
        var hash = Fnv1a(feature);
        var index = (int)(hash % Dimensions);
        var sign = (hash & 0x80000000) == 0 ? 1f : -1f;
        vector[index] += sign * weight;
    }

    private static uint Fnv1a(string value)
    {
        uint hash = 2166136261;
        foreach (var c in value)
        {
            hash ^= c;
            hash *= 16777619;
        }
        return hash;
    }
}

/// <summary>Ollama embeddings (/api/embeddings) with automatic fallback to the offline embedder.</summary>
public sealed class OllamaEmbeddingService : IEmbeddingService
{
    private readonly HttpClient _http;
    private readonly Func<string> _baseUrl;
    private readonly Func<string> _model;
    private readonly HashingEmbedder _fallback;
    private readonly IAppLogger? _logger;

    public OllamaEmbeddingService(HttpClient http, Func<string> baseUrl, Func<string> model, HashingEmbedder? fallback = null, IAppLogger? logger = null)
    {
        _http = http;
        _baseUrl = baseUrl;
        _model = model;
        _fallback = fallback ?? new HashingEmbedder();
        _logger = logger;
    }

    public string Name => "ollama:" + _model();

    public async Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        try
        {
            var url = _baseUrl().TrimEnd('/') + "/api/embeddings";
            var response = await _http.PostAsJsonAsync(url, new { model = _model(), prompt = text }, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return await _fallback.EmbedAsync(text, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("embedding", out var embedding) && embedding.ValueKind == JsonValueKind.Array)
                return embedding.EnumerateArray().Select(e => e.GetSingle()).ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger?.Log("WARN", "Ollama embedding failed; using offline embedder", ex);
        }
        return await _fallback.EmbedAsync(text, ct).ConfigureAwait(false);
    }
}
