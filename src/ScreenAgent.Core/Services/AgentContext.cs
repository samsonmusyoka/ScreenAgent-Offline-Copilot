using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;
using ScreenAgent.Core.Automation;

namespace ScreenAgent.Core.Services;

/// <summary>Wiring container shared by the action executor, agent loop and application host.</summary>
public sealed class AgentContext
{
    public SettingsService Settings { get; }
    public IAppLogger Logger { get; }
    public SafetyGuard Safety { get; }
    public IScreenCaptureService Screen { get; }
    public IInputSimulator Input { get; }
    public ILlmClient Llm { get; }
    public IOverlayController Overlay { get; }
    public SchedulerService? Scheduler { get; set; }

    public StealthService? Stealth { get; set; }
    public VoiceService? Voice { get; set; }
    public MeetingAudioService? Audio { get; set; }
    public TranscriptionService? Transcription { get; set; }
    public LiveInsightsService? Insights { get; set; }
    public AutoAnswerEngine? AutoAnswer { get; set; }
    public NotesService? Notes { get; set; }
    public KnowledgeBaseService? KnowledgeBase { get; set; }
    public ModeService? Modes { get; set; }
    public BrowserBridgeService? Browser { get; set; }
    public QuestionClassifierService? Classifier { get; set; }
    public AnswerStrategyService? Answers { get; set; }
    public ProfileService? Profile { get; set; }
    public JobDescriptionService? Jds { get; set; }
    public JobSearchService? Jobs { get; set; }
    public FollowUpPredictorService? FollowUps { get; set; }
    public InterviewFlowService? Interview { get; set; }
    public QuestionSurfaceDetector? Surfaces { get; set; }
    public AutoTypeOrchestrator? AutoType { get; set; }
    public AgentLoopEngine? AgentLoop { get; set; }
    public BrowserBridgeService? Bridge { get; set; }

    /// <summary>Raised when a custom primitive asks the UI to switch tabs (e.g. Jobs, Auto-Type).</summary>
    public event Action<string>? UiTabRequested;
    /// <summary>Raised for notify/speak-style UI feedback that is not tied to a specific service.</summary>
    public event Action<NotificationItem>? NotificationRequested;

    public AgentContext(SettingsService settings, IAppLogger logger, SafetyGuard safety, IScreenCaptureService screen, IInputSimulator input, ILlmClient llm, IOverlayController overlay, SchedulerService? scheduler = null)
    {
        Settings = settings;
        Logger = logger;
        Safety = safety;
        Screen = screen;
        Input = input;
        Llm = llm;
        Overlay = overlay;
        Scheduler = scheduler;
    }

    public void RequestTab(string tab) => UiTabRequested?.Invoke(tab);
    public void Notify(string title, string body) => NotificationRequested?.Invoke(new NotificationItem { Title = title, Body = body });
    public string? LastAnswerText { get; set; }
}
