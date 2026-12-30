using System.Globalization;
using System.Speech.Synthesis;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>Text-to-speech via System.Speech. Speech is queued (one utterance at a time) and cancellable by the kill switch.</summary>
public sealed class VoiceService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _synthGate = new();
    private SpeechSynthesizer? _active;
    private volatile bool _speaking;

    public bool IsSpeaking => _speaking;
    public event Action<bool>? SpeakingChanged;

    public VoiceService(SettingsService settings, IAppLogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public static IReadOnlyList<string> InstalledVoices()
    {
        try
        {
            return StaRunner.Run(() =>
            {
                using var synth = new SpeechSynthesizer();
                return (IReadOnlyList<string>)synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).ToList();
            });
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        var s = _settings.Current;
        if (!s.TtsEnabled || string.IsNullOrWhiteSpace(text)) return;
        var clean = TextUtils.TruncateChars(TextUtils.StripMarkdown(text), 3500);
        if (string.IsNullOrWhiteSpace(clean)) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        _speaking = true;
        SpeakingChanged?.Invoke(true);
        try
        {
            await Task.Run(() =>
            {
                StaRunner.Run(() =>
                {
                    using var synth = new SpeechSynthesizer();
                    try
                    {
                        synth.Rate = Math.Clamp(s.TtsRate, -10, 10);
                        synth.Volume = Math.Clamp(s.TtsVolume, 0, 100);
                        SelectVoice(synth, s.TtsVoice, s.SttLanguage);
                        lock (_synthGate) _active = synth;
                        using var reg = ct.Register(() => { try { synth.SpeakAsyncCancelAll(); } catch { } });
                        ct.ThrowIfCancellationRequested();
                        synth.Speak(clean);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        _logger.Log("WARN", "TTS failed: " + ex.Message);
                    }
                    finally
                    {
                        lock (_synthGate) _active = null;
                    }
                });
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            StopInternal();
        }
        catch (Exception ex)
        {
            _logger.Log("WARN", "TTS failed", ex);
        }
        finally
        {
            _speaking = false;
            SpeakingChanged?.Invoke(false);
            _gate.Release();
        }
    }

    private static void SelectVoice(SpeechSynthesizer synth, string? preferred, string? language)
    {
        try
        {
            var voices = synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo).ToList();
            if (voices.Count == 0) return;
            SpeechSynthesizerOptions.SetVoice(synth, voices, preferred, language);
        }
        catch { }
    }

    /// <summary>Stops the current utterance (used by barge-in and the kill switch).</summary>
    public void StopSpeaking()
    {
        StopInternal();
    }

    private void StopInternal()
    {
        lock (_synthGate)
        {
            try { _active?.SpeakAsyncCancelAll(); } catch { }
        }
    }

    public void Dispose()
    {
        StopInternal();
        _gate.Dispose();
    }
}

internal static class SpeechSynthesizerOptions
{
    public static void SetVoice(SpeechSynthesizer synth, List<VoiceInfo> voices, string? preferred, string? language)
    {
        VoiceInfo? chosen = null;
        if (!string.IsNullOrWhiteSpace(preferred))
            chosen = voices.FirstOrDefault(v => v.Name.Equals(preferred, StringComparison.OrdinalIgnoreCase))
                     ?? voices.FirstOrDefault(v => v.Name.Contains(preferred!, StringComparison.OrdinalIgnoreCase));
        if (chosen is null && !string.IsNullOrWhiteSpace(language))
            chosen = voices.FirstOrDefault(v => v.Culture.TwoLetterISOLanguageName.Equals(language, StringComparison.OrdinalIgnoreCase))
                     ?? voices.FirstOrDefault(v => v.Culture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase));
        chosen ??= voices[0];
        synth.SelectVoice(chosen.Name);
    }
}
