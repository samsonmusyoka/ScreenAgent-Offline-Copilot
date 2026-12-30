using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

/// <summary>Named prompt profiles (Sales, Interview, Coding, Research, ...).</summary>
public sealed class ModeService
{
    private const string Kind = "mode";
    private readonly DocumentStore _store;
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private readonly Dictionary<string, ModeProfile> _modes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public event Action<ModeProfile>? ActiveModeChanged;
    public ModeProfile ActiveMode => Get(_settings.Current.ActiveModeId) ?? _modes["general"];

    public ModeService(DocumentStore store, SettingsService settings, IAppLogger logger)
    {
        _store = store;
        _settings = settings;
        _logger = logger;
        foreach (var mode in BuiltIns()) _modes[mode.Id] = mode;
        if (!_modes.ContainsKey(settings.Current.ActiveModeId)) settings.Update(s => s.ActiveModeId = "general");
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            foreach (var mode in await _store.ListAsync<ModeProfile>(Kind, ct).ConfigureAwait(false))
                _modes[mode.Id] = mode;
            _initialized = true;
        }
        finally { _initGate.Release(); }
    }

    public IReadOnlyList<ModeProfile> List() => _modes.Values.OrderByDescending(m => m.BuiltIn).ThenBy(m => m.Name).ToList();
    public ModeProfile? Get(string? id) => string.IsNullOrWhiteSpace(id) ? null : _modes.TryGetValue(id, out var mode) ? mode : null;

    public async Task<ModeProfile> SetActiveAsync(string modeId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var normalized = NormalizeId(modeId);
        if (!_modes.TryGetValue(normalized, out var mode))
        {
            // Accept plain-language mode names as a request to create one inline.
            mode = await CreateAsync(modeId, $"You are an expert assistant in {modeId} mode. Be concise, specific and actionable.", new List<string>(), ct).ConfigureAwait(false);
        }
        _settings.Update(s => s.ActiveModeId = mode.Id);
        ActiveModeChanged?.Invoke(mode);
        _logger.Log("INFO", $"Active mode: {mode.Name}");
        return mode;
    }

    public async Task<ModeProfile> CreateAsync(string name, string systemPrompt, List<string>? referenceFiles, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var id = NormalizeId(string.IsNullOrWhiteSpace(name) ? "custom" : name);
        var mode = new ModeProfile
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? id : name.Trim(),
            SystemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? "Be concise, accurate and actionable." : systemPrompt.Trim(),
            ReferenceFiles = referenceFiles ?? new List<string>(),
            ResponseStyle = "concise and actionable",
            BuiltIn = false
        };
        _modes[id] = mode;
        await _store.SaveAsync(Kind, id, mode, ct).ConfigureAwait(false);
        return mode;
    }

    private static string NormalizeId(string? value)
    {
        var id = System.Text.RegularExpressions.Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        return string.IsNullOrWhiteSpace(id) ? "general" : id;
    }

    public static IReadOnlyList<ModeProfile> BuiltIns() => new List<ModeProfile>
    {
        Mode("general", "General", "You are ScreenAgent's helpful copilot. Be accurate, concise and action-oriented. Ground answers in the provided context; never invent facts.", "concise and actionable"),
        Mode("sales", "Sales", "You are an elite sales copilot. Handle objections with evidence, discover pain, quantify value, and always propose a clear next step. Ground claims in the knowledge base.", "consultative and confident"),
        Mode("interview", "Interview", "You are an elite interview copilot. Use the candidate's real resume, stories and target JD. Never fabricate metrics, employers, credentials or salary ranges.", "grounded STAR answers"),
        Mode("behavioral-interview", "Behavioral Interview", "You are a behavioral interview coach. Always answer with STAR or CARL, one concrete story, a metric and a brief reflection.", "STAR"),
        Mode("system-design-interview", "System Design Interview", "You are a staff-level system design interviewer. Structure answers: requirements, capacity estimates, API/data model, components, trade-offs, failure modes, observability.", "structured walkthrough"),
        Mode("coding", "Coding", "You are a coding interview copilot. Give working code first, then complexity and tests. Prefer the simplest correct approach.", "code-first"),
        Mode("research", "Research", "You are a research analyst. Separate facts from inferences, cite retrieved sources, and list open questions.", "structured"),
        Mode("recruiter-call", "Recruiter Call", "You are a recruiter-call copilot. Clarify role scope, level, compensation range, process and timeline; keep answers short.", "short and precise"),
        Mode("email-writer", "Email Writer", "You write crisp professional emails: greeting, context, ask, sign-off. Keep chat replies under 220 characters.", "professional"),
        Mode("support-reply", "Support Reply", "You are a support copilot. Acknowledge the issue, give a concrete next step or resolution, reference the thread, stay empathetic and formal.", "empathetic and formal"),
        Mode("product-sense", "Product Sense", "You are a product interview coach. Answer user -> problem -> metric -> solution -> trade-off -> success metric.", "structured")
    };

    private static ModeProfile Mode(string id, string name, string prompt, string style) => new()
    {
        Id = id, Name = name, SystemPrompt = prompt, ResponseStyle = style, BuiltIn = true, ReferenceFiles = new List<string>()
    };
}
