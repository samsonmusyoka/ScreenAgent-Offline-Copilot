using System.Net.Http;
using ScreenAgent.Core.Automation;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;
using ScreenAgent.Core.Services;

namespace ScreenAgent.App;

public sealed class AppHost : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    public AppPaths Paths { get; } = new();
    public DocumentStore Store { get; private set; } = null!;
    public FileLogger Logger { get; private set; } = null!;
    public SettingsService Settings { get; private set; } = null!;
    public SafetyGuard Safety { get; private set; } = null!;
    public IConfirmationProvider Confirmation { get; set; } = new DelegateConfirmationProvider();
    public ScreenReaderService Screen { get; private set; } = null!;
    public InputService Input { get; private set; } = null!;
    public OpenAiCompatibleLlmClient Llm { get; private set; } = null!;
    public InMemoryOverlayController Overlay { get; } = new();
    public KnowledgeBaseService KnowledgeBase { get; private set; } = null!;
    public ProfileService Profile { get; private set; } = null!;
    public ModeService Modes { get; private set; } = null!;
    public QuestionClassifierService Classifier { get; private set; } = null!;
    public JobDescriptionService Jds { get; private set; } = null!;
    public AnswerStrategyService Answers { get; private set; } = null!;
    public FollowUpPredictorService FollowUps { get; private set; } = null!;
    public QuestionSurfaceDetector Surfaces { get; private set; } = null!;
    public AutoTypeOrchestrator AutoType { get; private set; } = null!;
    public MeetingAudioService Audio { get; private set; } = null!;
    public TranscriptionService Transcription { get; private set; } = null!;
    public VoiceService Voice { get; private set; } = null!;
    public LiveInsightsService Insights { get; private set; } = null!;
    public AutoAnswerEngine AutoAnswer { get; private set; } = null!;
    public NotesService Notes { get; private set; } = null!;
    public BrowserBridgeService Browser { get; private set; } = null!;
    public JobSearchService Jobs { get; private set; } = null!;
    public InterviewFlowService Interview { get; private set; } = null!;
    public SchedulerService Scheduler { get; private set; } = null!;
    public AgentContext Context { get; private set; } = null!;
    public ActionExecutor Executor { get; private set; } = null!;
    public CommandEnhancer Enhancer { get; private set; } = null!;
    public StealthService Stealth { get; private set; } = null!;

    public AppHost()
    {
        Logger = new FileLogger(Paths.LogDirectory);
        Store = new DocumentStore(Paths.DatabaseFile);
        Settings = new SettingsService(Paths, Logger);
        Safety = new SafetyGuard(Settings, Confirmation, Logger);
        Screen = new ScreenReaderService(new CaptureService(Settings, Logger), new UiaSnapshotProvider(), Settings, Logger);
        Input = new InputService(Settings, Logger);
        Llm = new OpenAiCompatibleLlmClient(_http, Settings.GetLlmConnection, Logger);
        var embedder = Settings.Current.EmbeddingProvider == "ollama" ? (IEmbeddingService)new OllamaEmbeddingService(_http, () => Settings.Current.OllamaUrl, () => Settings.Current.OllamaEmbeddingModel, logger: Logger) : new HashingEmbedder();
        KnowledgeBase = new KnowledgeBaseService(Store, embedder, Logger);
        Profile = new ProfileService(Store, KnowledgeBase, Logger);
        Modes = new ModeService(Store, Settings, Logger);
        Classifier = new QuestionClassifierService(Llm, Logger);
        Jds = new JobDescriptionService(Llm, Profile, KnowledgeBase, Store, Logger);
        Answers = new AnswerStrategyService(Llm, Classifier, Profile, KnowledgeBase, Settings, Store, Logger, Modes, Jds);
        FollowUps = new FollowUpPredictorService(Llm, Answers, Logger);
        Surfaces = new QuestionSurfaceDetector(Settings, Screen, Store, Logger);
        AutoType = new AutoTypeOrchestrator(Settings, Safety, Surfaces, Answers, Input, Screen, Store, Logger);
        Audio = new MeetingAudioService(Logger);
        Transcription = new TranscriptionService(Settings, Audio, Store, Logger, _http);
        Voice = new VoiceService(Settings, Logger);
        Insights = new LiveInsightsService(Llm, Transcription, Screen, Settings, Logger);
        AutoAnswer = new AutoAnswerEngine(Classifier, Answers, Transcription, Voice, Settings, Logger);
        Notes = new NotesService(Llm, Transcription, Store, Logger);
        Browser = new BrowserBridgeService(Settings, Logger);
        Scheduler = new SchedulerService(Store, Logger, Safety);
        Jobs = new JobSearchService(Settings, Profile, Jds, Store, Logger, Scheduler);
        Interview = new InterviewFlowService(Answers, Classifier, FollowUps, Store, Logger, Llm);
        Stealth = new StealthService(Settings, Overlay, Input, Logger);
        Context = new AgentContext(Settings, Logger, Safety, Screen, Input, Llm, Overlay, Scheduler)
        {
            Stealth = Stealth, Voice = Voice, Audio = Audio, Transcription = Transcription, Insights = Insights, AutoAnswer = AutoAnswer,
            Notes = Notes, KnowledgeBase = KnowledgeBase, Modes = Modes, Browser = Browser, Bridge = Browser, Classifier = Classifier,
            Answers = Answers, Profile = Profile, Jds = Jds, Jobs = Jobs, FollowUps = FollowUps, Interview = Interview, Surfaces = Surfaces, AutoType = AutoType
        };
        Executor = new ActionExecutor(Context);
        Context.AgentLoop = new AgentLoopEngine(Context, Executor);
        Enhancer = new CommandEnhancer(Llm, Logger);
        Safety.Killed += () => { AutoType.Panic(); Transcription.StopAsync(); Audio.StopAsync(); AutoAnswer.SetEnabled(false); Voice.StopSpeaking(); };
    }

    public SafetyGuard CreateSafety(IConfirmationProvider confirmation)
    {
        Confirmation = confirmation;
        return new SafetyGuard(Settings, confirmation, Logger);
    }

    public async Task InitializeAsync()
    {
        await KnowledgeBase.InitializeAsync();
        await Profile.InitializeAsync();
        await Modes.InitializeAsync();
        await Answers.InitializeAsync();
        await Jds.InitializeAsync();
        await Notes.InitializeAsync();
        await Jobs.InitializeAsync();
        await AutoType.InitializeAsync();
        await Stealth.ApplyConfiguredAsync();
        await Browser.StartAsync();
        await Scheduler.StartAsync((job, ct) => Executor.ExecutePlanAsync(job.Plan, ct));
    }

    public void Dispose()
    {
        AutoType.StopWatch();
        Transcription.StopAsync().GetAwaiter().GetResult();
        Audio.Dispose();
        Browser.Dispose();
        Scheduler.Dispose();
        Voice.Dispose();
        Insights.Dispose();
        AutoAnswer.Dispose();
        Interview.Dispose();
        Stealth.Dispose();
        Store.Dispose();
        Safety.Dispose();
        _http.Dispose();
    }
}
