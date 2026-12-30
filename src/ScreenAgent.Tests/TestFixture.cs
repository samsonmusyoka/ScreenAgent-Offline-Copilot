using System.Text.Json.Nodes;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;
using ScreenAgent.Core.Services;

namespace ScreenAgent.Tests;

public sealed class FakeLlm : ILlmClient
{
    public bool IsConfigured => false;
    public bool HasVision => false;
    public Task<string?> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct = default) => Task.FromResult<string?>(null);
    public Task<string?> CompleteWithImageAsync(string systemPrompt, string userPrompt, string pngBase64, CancellationToken ct = default) => Task.FromResult<string?>(null);
}

public sealed class FakeScreen : IScreenCaptureService
{
    public ScreenState State { get; set; } = new();
    public ScreenState? LastState => State;
    public CapturedFrame? LastFrame => null;
    public Task<CapturedFrame> CaptureFrameAsync(bool includeOcr, CancellationToken ct = default) => Task.FromResult(new CapturedFrame());
    public Task<ScreenState> GetStateAsync(bool refresh = true, CancellationToken ct = default) => Task.FromResult(State);
}

public sealed class TestFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "ScreenAgentTests-" + Guid.NewGuid().ToString("N"));
    public AppPaths Paths { get; }
    public FileLogger Logger { get; }
    public SettingsService Settings { get; }
    public DocumentStore Store { get; }
    public SafetyGuard Safety { get; }
    public FakeScreen Screen { get; } = new();
    public TextInputRecorder Input { get; } = new();
    public FakeLlm Llm { get; } = new();
    public KnowledgeBaseService Kb { get; }
    public ProfileService Profile { get; }
    public QuestionClassifierService Classifier { get; }
    public AnswerStrategyService Answers { get; }
    public QuestionSurfaceDetector Detector { get; }
    public AutoTypeOrchestrator AutoType { get; }
    public AppSettings App => Settings.Current;

    public TestFixture()
    {
        Paths = new AppPaths(Root);
        Logger = new FileLogger(Paths.LogDirectory);
        Store = new DocumentStore(Paths.DatabaseFile);
        Settings = new SettingsService(Paths, Logger);
        Safety = new SafetyGuard(Settings, new AutoConfirmProvider(), Logger);
        Kb = new KnowledgeBaseService(Store, new HashingEmbedder(), Logger);
        Profile = new ProfileService(Store, Kb, Logger);
        Classifier = new QuestionClassifierService(Llm, Logger);
        Answers = new AnswerStrategyService(Llm, Classifier, Profile, Kb, Settings, Store, Logger);
        Detector = new QuestionSurfaceDetector(Settings, Screen, Store, Logger);
        AutoType = new AutoTypeOrchestrator(Settings, Safety, Detector, Answers, Input, Screen, Store, Logger);
    }
    public void Dispose() { AutoType.Dispose(); Store.Dispose(); Safety.Dispose(); Directory.Delete(Root, true); }
}
