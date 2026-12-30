using System.Text.Json;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Infrastructure;

public sealed class SettingsService
{
    private readonly AppPaths _paths;
    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private AppSettings _settings;

    public event Action<AppSettings>? SettingsChanged;
    public AppSettings Current { get { lock (_gate) return _settings; } }

    public SettingsService(AppPaths paths, IAppLogger? logger = null)
    {
        _paths = paths;
        _logger = logger ?? new FileLogger(paths.LogDirectory);
        _settings = Load();
        _settings = Normalize(_settings);
    }

    private AppSettings Load()
    {
        try
        {
            if (!File.Exists(_paths.SettingsFile)) return new AppSettings();
            var json = File.ReadAllText(_paths.SettingsFile);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonDefaults.Indented) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            _logger.Log("WARN", "settings.json could not be read; defaults are used", ex);
            try { File.Copy(_paths.SettingsFile, _paths.SettingsFile + ".corrupt", overwrite: true); } catch { }
            return new AppSettings();
        }
    }

    private static AppSettings Normalize(AppSettings s)
    {
        s.RateLimits ??= new RateLimitSettings();
        s.Overlay ??= new OverlaySettings();
        s.Stealth ??= new StealthSettings();
        s.Interview ??= new InterviewSettings();
        s.AutoType ??= new AutoTypeSettings();
        s.AutoType.PerAppPolicies ??= new Dictionary<string, AutoTypeAppPolicy>(StringComparer.OrdinalIgnoreCase);
        s.AutoType.Allowlist ??= new List<string>();
        s.AutoType.Denylist ??= new List<string>();
        s.AutoType.UnattendedAcknowledgedApps ??= new List<string>();
        s.Hotkeys ??= AppSettings.DefaultHotkeys();
        foreach (var kv in AppSettings.DefaultHotkeys())
            if (!s.Hotkeys.ContainsKey(kv.Key)) s.Hotkeys[kv.Key] = kv.Value;
        s.JobProviderKeysProtected ??= new Dictionary<string, string>();
        s.AutoType.GlobalMode = AutoTypeModes.Normalize(s.AutoType.GlobalMode);
        if (!AutoTypeModes.IsValid(s.AutoType.GlobalMode)) s.AutoType.GlobalMode = AutoTypeModes.AutoDraft;
        s.CaptureIntervalMs = Guard.Clamp(s.CaptureIntervalMs, 250, 60000);
        s.CaptureMaxWidth = Guard.Clamp(s.CaptureMaxWidth, 320, 3840);
        s.Temperature = Guard.Clamp(s.Temperature, 0, 2);
        s.AutoType.CadenceMs = Guard.Clamp(s.AutoType.CadenceMs, 300, 5000);
        s.AutoType.DebounceMs = Guard.Clamp(s.AutoType.DebounceMs, 0, 5000);
        s.AutoType.ConfirmCountdownSeconds = Guard.Clamp(s.AutoType.ConfirmCountdownSeconds, 0, 30);
        s.NoTelemetry = true; // telemetry is never sent; the flag documents the product guarantee.
        return s;
    }

    public void Save()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_paths.Root);
            var tmp = _paths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_settings, JsonDefaults.Indented));
            File.Move(tmp, _paths.SettingsFile, overwrite: true);
        }
        SettingsChanged?.Invoke(Current);
    }

    public void Update(Action<AppSettings> mutate)
    {
        lock (_gate) mutate(_settings);
        Save();
    }

    public LlmConnection GetLlmConnection()
    {
        var s = Current;
        return new LlmConnection
        {
            BaseUrl = s.LlmBaseUrl,
            Model = s.LlmModel,
            VisionModel = string.IsNullOrWhiteSpace(s.VisionModel) ? s.LlmModel : s.VisionModel,
            ApiKey = SecretProtector.Unprotect(s.ApiKeyProtected),
            Temperature = s.Temperature
        };
    }

    public void SetApiKey(string apiKey) => Update(s => s.ApiKeyProtected = SecretProtector.Protect(apiKey.Trim()));
    public string GetApiKey() => SecretProtector.Unprotect(Current.ApiKeyProtected);
    public bool HasApiKey() => !string.IsNullOrWhiteSpace(GetApiKey());

    public void SetSttApiKey(string apiKey) => Update(s => s.SttApiKeyProtected = SecretProtector.Protect(apiKey.Trim()));
    public string GetSttApiKey() => SecretProtector.Unprotect(Current.SttApiKeyProtected);

    public void SetJobProviderKey(string provider, string key) => Update(s =>
    {
        var normalized = provider.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(key)) s.JobProviderKeysProtected.Remove(normalized);
        else s.JobProviderKeysProtected[normalized] = SecretProtector.Protect(key.Trim());
    });

    public string GetJobProviderKey(string provider)
    {
        var normalized = provider.Trim().ToLowerInvariant();
        return Current.JobProviderKeysProtected.TryGetValue(normalized, out var p) ? SecretProtector.Unprotect(p) : string.Empty;
    }

    public string EnsureBrowserBridgeToken()
    {
        if (!string.IsNullOrWhiteSpace(Current.BrowserBridgeToken)) return Current.BrowserBridgeToken;
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Update(s => s.BrowserBridgeToken = token);
        return token;
    }
}
