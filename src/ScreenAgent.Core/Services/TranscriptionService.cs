using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;
using Vosk;

namespace ScreenAgent.Core.Services;

/// <summary>
/// Offline-first speech-to-text. Vosk is the default provider (16 kHz mono PCM from the dual audio
/// service); an OpenAI-compatible cloud transcription endpoint is used only when explicitly selected
/// and a key is configured. Transcripts are persisted encrypted per session.
/// </summary>
public sealed class TranscriptionService : IDisposable
{
    private const string Kind = "transcript";
    private readonly SettingsService _settings;
    private readonly MeetingAudioService _audio;
    private readonly DocumentStore _store;
    private readonly IAppLogger _logger;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private readonly List<TranscriptionEntry> _entries = new();
    private readonly Dictionary<string, VoskRecognizer> _recognizers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MemoryStream> _cloudBuffers = new(StringComparer.OrdinalIgnoreCase);
    private Model? _model;
    private string _modelPath = string.Empty;
    private bool _attached;
    private bool _useCloud;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _sessionStartMs;

    public event Action<TranscriptionEntry>? EntryAdded;
    public event Action<string, string, string>? PartialTranscript;
    public event Action? StateChanged;

    public bool IsRunning { get; private set; }
    public string ActiveSessionId { get; private set; } = string.Empty;
    public string LatestSessionId { get; private set; } = string.Empty;
    public string Status { get; private set; } = "Idle";
    public string ProviderInUse { get; private set; } = "none";
    public int EntryCount { get { lock (_gate) return _entries.Count; } }

    public IReadOnlyList<TranscriptionEntry> CurrentEntries { get { lock (_gate) return _entries.ToList(); } }

    public TranscriptionService(SettingsService settings, MeetingAudioService audio, DocumentStore store, IAppLogger logger, HttpClient? http = null)
    {
        _settings = settings;
        _audio = audio;
        _store = store;
        _logger = logger;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
    }

    public async Task<string> StartAsync(string? sessionId = null, CancellationToken ct = default)
    {
        if (IsRunning) await StopAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _entries.Clear();
            _recognizers.Clear();
            _cloudBuffers.Clear();
            ActiveSessionId = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId!;
            _sessionStartMs = _clock.ElapsedMilliseconds;
        }
        var s = _settings.Current;
        var provider = (s.SttProvider ?? "vosk").Trim().ToLowerInvariant();
        _useCloud = false;
        if (provider is "cloud" or "openai" or "whisper" or "api")
        {
            if (!string.IsNullOrWhiteSpace(_settings.GetSttApiKey()))
            {
                _useCloud = true;
                ProviderInUse = "cloud";
                Status = "Listening (cloud STT)";
            }
            else
            {
                ProviderInUse = "none";
                Status = "STT unavailable: cloud provider selected but no STT API key is configured. Falling back to Vosk if a model path is set.";
                TryInitVoskLocked(s);
            }
        }
        else
        {
            TryInitVoskLocked(s);
        }
        if (!_attached)
        {
            _audio.AudioChunk += OnAudioChunk;
            _attached = true;
        }
        IsRunning = true;
        StateChanged?.Invoke();
        _logger.Log("INFO", $"Transcription started for session {ActiveSessionId[..Math.Min(8, ActiveSessionId.Length)]} ({ProviderInUse}). {Status}");
        await Task.CompletedTask.ConfigureAwait(false);
        return ActiveSessionId;
    }

    private void TryInitVoskLocked(AppSettings s)
    {
        if (_model is not null && _modelPath == s.VoskModelPath) { ProviderInUse = "vosk"; Status = "Listening (Vosk offline)"; return; }
        var path = (s.VoskModelPath ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            ProviderInUse = "none";
            Status = "STT unavailable: set the Vosk model folder in Settings (or configure a cloud STT key). Transcript capture will stay empty until then.";
            _logger.Log("WARN", Status);
            return;
        }
        try
        {
            _model = new Model(path);
            _modelPath = path;
            foreach (var speaker in new[] { "you", "them" }) _recognizers[speaker] = new VoskRecognizer(_model, MeetingAudioService.TargetSampleRate);
            ProviderInUse = "vosk";
            Status = "Listening (Vosk offline)";
        }
        catch (Exception ex)
        {
            _model = null;
            ProviderInUse = "none";
            Status = "Vosk model could not be loaded: " + ex.Message;
            _logger.Log("ERROR", "Vosk model failed to load", ex);
        }
    }

    public async Task StopAsync()
    {
        if (!IsRunning)
        {
            FlushFinalResults();
            return;
        }
        FlushFinalResults();
        if (_attached)
        {
            _audio.AudioChunk -= OnAudioChunk;
            _attached = false;
        }
        IsRunning = false;
        List<TranscriptionEntry> snapshot;
        lock (_gate) snapshot = _entries.ToList();
        if (!string.IsNullOrWhiteSpace(ActiveSessionId))
        {
            try { await _store.SaveAsync(Kind, ActiveSessionId, snapshot).ConfigureAwait(false); }
            catch (Exception ex) { _logger.Log("WARN", "Transcript could not be persisted", ex); }
            LatestSessionId = ActiveSessionId;
        }
        Status = "Idle";
        StateChanged?.Invoke();
        _logger.Log("INFO", $"Transcription stopped ({snapshot.Count} entries).");
    }

    private void FlushFinalResults()
    {
        lock (_gate)
        {
            foreach (var speaker in _recognizers.Keys.ToList())
            {
                try
                {
                    var json = _recognizers[speaker].FinalResult();
                    var text = ExtractVoskText(json, "text");
                    if (!string.IsNullOrWhiteSpace(text)) AddEntryLocked(speaker, text!, 0.9, final: true);
                }
                catch { }
            }
        }
    }

    private void OnAudioChunk(string speaker, byte[] pcm)
    {
        if (!IsRunning || pcm.Length == 0) return;
        try
        {
            if (_useCloud)
            {
                lock (_gate)
                {
                    if (!_cloudBuffers.TryGetValue(speaker, out var ms)) _cloudBuffers[speaker] = ms = new MemoryStream();
                    ms.Write(pcm, 0, pcm.Length);
                }
                if ((_cloudBuffers.TryGetValue(speaker, out var buf) ? buf.Length : 0) >= MeetingAudioService.TargetSampleRate * 2 * 5)
                    _ = FlushCloudAsync(speaker);
                return;
            }
            string? partial = null;
            string? final = null;
            lock (_gate)
            {
                if (!_recognizers.TryGetValue(speaker, out var recognizer)) return;
                if (recognizer.AcceptWaveform(pcm, pcm.Length))
                {
                    final = ExtractVoskText(recognizer.Result(), "text");
                    if (!string.IsNullOrWhiteSpace(final)) AddEntryLocked(speaker, final!, 0.9, final: true);
                }
                else
                {
                    partial = ExtractVoskText(recognizer.PartialResult(), "partial");
                }
            }
            if (!string.IsNullOrWhiteSpace(partial)) PartialTranscript?.Invoke(ActiveSessionId, speaker, partial!);
        }
        catch (Exception ex)
        {
            _logger.Log("DEBUG", "Transcription chunk failed: " + ex.Message);
        }
    }

    private async Task FlushCloudAsync(string speaker)
    {
        byte[] pcm;
        lock (_gate)
        {
            if (!_cloudBuffers.TryGetValue(speaker, out var ms) || ms.Length == 0) return;
            pcm = ms.ToArray();
            ms.SetLength(0);
        }
        try
        {
            var key = _settings.GetSttApiKey();
            var baseUrl = (_settings.Current.LlmBaseUrl ?? "https://api.openai.com/v1").TrimEnd('/');
            using var form = new MultipartFormDataContent();
            var wav = MeetingAudioService.BuildWav(pcm);
            var audioContent = new ByteArrayContent(wav);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(audioContent, "file", "chunk.wav");
            form.Add(new StringContent("whisper-1"), "model");
            if (!string.IsNullOrWhiteSpace(_settings.Current.SttLanguage)) form.Add(new StringContent(_settings.Current.SttLanguage), "language");
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/audio/transcriptions") { Content = form };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return;
            var payload = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var obj = JsonNode.Parse(payload) as JsonObject;
            var text = obj?["text"]?.ToString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                TranscriptionEntry entry;
                lock (_gate) entry = AddEntryLocked(speaker, text!.Trim(), 0.85, final: true)!;
                EntryAdded?.Invoke(entry);
            }
        }
        catch (Exception ex)
        {
            _logger.Log("DEBUG", "Cloud transcription failed: " + ex.Message);
        }
    }

    private TranscriptionEntry? AddEntryLocked(string speaker, string text, double confidence, bool final)
    {
        text = TextUtils.NormalizeWhitespace(text);
        if (string.IsNullOrWhiteSpace(text)) return null;
        var elapsed = _clock.ElapsedMilliseconds - _sessionStartMs;
        var entry = new TranscriptionEntry
        {
            SessionId = ActiveSessionId,
            Speaker = speaker == "you" ? "you" : "them",
            Text = text,
            StartMs = Math.Max(0, elapsed - 1500),
            EndMs = Math.Max(0, elapsed),
            Confidence = confidence,
            IsFinal = final
        };
        _entries.Add(entry);
        return entry;
    }

    /// <summary>Manual final-text ingestion (push-to-talk, tests, accessibility caption fallback).</summary>
    public async Task<TranscriptionEntry> AddFinalEntryAsync(string speaker, string text, string? sessionId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) && string.IsNullOrWhiteSpace(ActiveSessionId))
            ActiveSessionId = Guid.NewGuid().ToString("N");
        TranscriptionEntry? entry;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(sessionId)) ActiveSessionId = sessionId!;
            entry = AddEntryLocked(speaker, text, 1.0, final: true);
            if (entry is null) entry = new TranscriptionEntry { SessionId = ActiveSessionId, Speaker = speaker, Text = text ?? string.Empty, IsFinal = true };
        }
        try { EntryAdded?.Invoke(entry); } catch { }
        await Task.CompletedTask.ConfigureAwait(false);
        return entry;
    }

    private void AddEntryAndNotify(string speaker, string text, double confidence)
    {
        TranscriptionEntry? entry;
        lock (_gate) entry = AddEntryLocked(speaker, text, confidence, final: true);
        if (entry is not null) { try { EntryAdded?.Invoke(entry); } catch { } }
    }

    public static string? ExtractVoskText(string? json, string property)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var node = JsonNode.Parse(json);
            var value = node?[property]?.ToString();
            return string.IsNullOrWhiteSpace(value) ? null : TextUtils.NormalizeWhitespace(value);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<TranscriptionEntry>> GetEntriesAsync(string? sessionId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Equals("latest", StringComparison.OrdinalIgnoreCase) || sessionId.Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            if (IsRunning && _entries.Count > 0) lock (_gate) return _entries.ToList();
            sessionId = !string.IsNullOrWhiteSpace(LatestSessionId) ? LatestSessionId : ActiveSessionId;
        }
        if (string.IsNullOrWhiteSpace(sessionId)) return Array.Empty<TranscriptionEntry>();
        var stored = await _store.LoadAsync<List<TranscriptionEntry>>(Kind, sessionId, ct).ConfigureAwait(false);
        if (stored is not null) return stored;
        lock (_gate) return _entries.Where(e => e.SessionId == sessionId).ToList();
    }

    public async Task<IReadOnlyList<string>> ListSessionIdsAsync(CancellationToken ct = default)
    {
        var all = await _store.ListAsync<List<TranscriptionEntry>>(Kind, ct).ConfigureAwait(false);
        var ids = new List<string>();
        if (!string.IsNullOrWhiteSpace(LatestSessionId)) ids.Add(LatestSessionId);
        if (!string.IsNullOrWhiteSpace(ActiveSessionId) && !ids.Contains(ActiveSessionId)) ids.Add(ActiveSessionId);
        foreach (var e in all.SelectMany(x => x ?? new List<TranscriptionEntry>()).OrderByDescending(e => e.CreatedAtUtc))
            if (!string.IsNullOrWhiteSpace(e.SessionId) && !ids.Contains(e.SessionId)) ids.Add(e.SessionId);
        return ids;
    }

    public string BuildTranscriptText(IEnumerable<TranscriptionEntry> entries) =>
        string.Join("\n", entries.Select(e => $"{(e.Speaker == "you" ? "You" : "Them")}: {e.Text}"));

    public string CurrentTranscriptText() => BuildTranscriptText(CurrentEntries);

    public void ClearCurrent()
    {
        lock (_gate) _entries.Clear();
        StateChanged?.Invoke();
    }

    public void ResetRecognizers()
    {
        lock (_gate)
        {
            if (_model is null) return;
            foreach (var speaker in new[] { "you", "them" }) _recognizers[speaker] = new VoskRecognizer(_model, MeetingAudioService.TargetSampleRate);
        }
    }

    public void Dispose()
    {
        if (_attached)
        {
            _audio.AudioChunk -= OnAudioChunk;
            _attached = false;
        }
    }
}
