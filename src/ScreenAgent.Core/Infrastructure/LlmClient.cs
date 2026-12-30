using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Infrastructure;

public interface ILlmClient
{
    bool IsConfigured { get; }
    bool HasVision { get; }
    Task<string?> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct = default);
    Task<string?> CompleteWithImageAsync(string systemPrompt, string userPrompt, string pngBase64, CancellationToken ct = default);
}

/// <summary>OpenAI-compatible chat-completions client (OpenAI, OpenRouter, Groq, Ollama, ...).</summary>
public sealed class OpenAiCompatibleLlmClient : ILlmClient
{
    private readonly HttpClient _http;
    private readonly Func<LlmConnection> _connection;
    private readonly IAppLogger _logger;

    public OpenAiCompatibleLlmClient(HttpClient http, Func<LlmConnection> connection, IAppLogger logger)
    {
        _http = http;
        _connection = connection;
        _logger = logger;
    }

    public bool IsConfigured => _connection().IsUsable;
    public bool HasVision => IsConfigured && !string.IsNullOrWhiteSpace(_connection().VisionModel);

    public Task<string?> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        SendAsync(systemPrompt, userPrompt, null, _connection().Model, ct);

    public Task<string?> CompleteWithImageAsync(string systemPrompt, string userPrompt, string pngBase64, CancellationToken ct = default) =>
        SendAsync(systemPrompt, userPrompt, pngBase64, _connection().VisionModel, ct);

    private async Task<string?> SendAsync(string systemPrompt, string userPrompt, string? imageBase64, string model, CancellationToken ct)
    {
        var conn = _connection();
        if (!conn.IsUsable || string.IsNullOrWhiteSpace(model)) return null;
        try
        {
            var url = conn.BaseUrl.TrimEnd('/') + "/chat/completions";
            var body = new JsonObject
            {
                ["model"] = model,
                ["temperature"] = conn.Temperature,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                    BuildUserMessage(userPrompt, imageBase64)
                }
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(conn.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", conn.ApiKey);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.Log("WARN", $"LLM HTTP {(int)response.StatusCode}; falling back to offline logic");
                return null;
            }
            using var doc = JsonDocument.Parse(payload);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) return null;
            var message = choices[0].GetProperty("message");
            if (!message.TryGetProperty("content", out var content)) return null;
            if (content.ValueKind == JsonValueKind.String) return content.GetString();
            if (content.ValueKind == JsonValueKind.Array)
                return string.Concat(content.EnumerateArray().Select(part =>
                    part.TryGetProperty("text", out var text) ? text.GetString() ?? string.Empty : string.Empty));
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Log("WARN", "LLM request failed; offline fallback engaged", ex);
            return null;
        }
    }

    private static JsonObject BuildUserMessage(string prompt, string? imageBase64)
    {
        if (string.IsNullOrWhiteSpace(imageBase64))
            return new JsonObject { ["role"] = "user", ["content"] = prompt };
        return new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = prompt },
                new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64," + imageBase64 }
                }
            }
        };
    }
}

public static class LlmJson
{
    /// <summary>Extracts the first balanced JSON object from an LLM reply (handles code fences and prose).</summary>
    public static string? ExtractObject(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return null;
        var text = reply.Trim();
        var fence = text.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            var start = text.IndexOf('\n', fence);
            var end = start >= 0 ? text.IndexOf("```", start, StringComparison.Ordinal) : -1;
            if (start >= 0 && end > start) text = text[(start + 1)..end].Trim();
        }
        var first = text.IndexOf('{');
        if (first < 0) return null;
        var depth = 0;
        var inString = false;
        var escape = false;
        for (var i = first; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') inString = true;
            else if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return text[first..(i + 1)];
            }
        }
        return null;
    }

    public static JsonObject? TryParseObject(string? reply)
    {
        var json = ExtractObject(reply);
        if (json is null) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }
}
