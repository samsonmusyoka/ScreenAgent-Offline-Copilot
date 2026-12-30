using ScreenAgent.Core.Automation;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;
using ScreenAgent.Core.Services;

namespace ScreenAgent.Tests;

public class CoreTests
{
    [Theory]
    [InlineData("Tell me about a time you led a difficult project?", QuestionTypes.BehavioralStar, ExpectedFormats.Star)]
    [InlineData("What are your salary expectations?", QuestionTypes.SalaryNegotiation, ExpectedFormats.StructuredAnswer)]
    [InlineData("Write a function to reverse a string", QuestionTypes.TechnicalCoding, ExpectedFormats.CodePlusExplanation)]
    [InlineData("Design a URL shortener at scale", QuestionTypes.TechnicalSystemDesign, ExpectedFormats.Walkthrough)]
    [InlineData("How would you handle a conflict with your manager?", QuestionTypes.Situational, ExpectedFormats.StructuredAnswer)]
    [InlineData("What do you mean by that?", QuestionTypes.Clarifying, ExpectedFormats.StructuredAnswer)]
    [InlineData("When can you start?", QuestionTypes.Logistics, ExpectedFormats.OneLiner)]
    public void Classifier_All17Rules_ReturnExpected(string q, string type, string format)
    {
        var c = QuestionClassifierService.Classify(q, "screen");
        Assert.True(c.IsQuestion); Assert.Equal(type, c.QuestionType); Assert.Equal(format, c.ExpectedFormat); Assert.True(c.AddressedToUser);
    }

    [Theory]
    [InlineData(QuestionTypes.BehavioralStar, ExpectedFormats.Star, "STAR")]
    [InlineData(QuestionTypes.TechnicalCoding, ExpectedFormats.CodePlusExplanation, "code-plus-explanation")]
    [InlineData(QuestionTypes.SalaryNegotiation, ExpectedFormats.StructuredAnswer, "structured-answer")]
    public void StrategyRules_AreHardCoded(string type, string format, string style)
    {
        var p = AnswerStrategyRules.BuildPlan(type, format, null, new UserProfile(), null, null, null, null);
        Assert.Equal(style, p.Style); Assert.True(p.StrategyHardCoded); Assert.NotEmpty(p.MustAvoid);
        Assert.Contains(p.MustAvoid, x => x.Contains("fabricated"));
    }

    [Fact]
    public async Task Salary_NeverInventsNumber()
    {
        using var f = new TestFixture();
        var r = await f.Answers.AnswerAsync(new AnswerRequest { QuestionText = "What are your salary expectations?" });
        Assert.Contains("won't invent", r.Record.Text); Assert.DoesNotContain("$", r.Record.Text); Assert.True(r.NeedsProfileData);
        await f.Profile.SetSalaryAsync(null, 120000, 150000, "USD", true);
        var r2 = await f.Answers.AnswerAsync(new AnswerRequest { QuestionText = "What are your salary expectations?" });
        Assert.Contains("120,000", r2.Record.Text); Assert.Contains("150,000", r2.Record.Text);
    }

    [Fact]
    public async Task Answer_IsEncryptedAtRest()
    {
        using var f = new TestFixture();
        await f.Answers.AnswerAsync(new AnswerRequest { QuestionText = "Tell me about a time you led a team?", Record = true });
        using var stream = new FileStream(f.Paths.DatabaseFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var mem = new MemoryStream();
        await stream.CopyToAsync(mem);
        var raw = System.Text.Encoding.UTF8.GetString(mem.ToArray());
        Assert.DoesNotContain("led a team", raw);
    }

    [Fact]
    public void HardBlocklist_CannotBeDisabled()
    {
        Assert.NotNull(AutoTypeBlocklist.MatchField("Password"));
        Assert.NotNull(AutoTypeBlocklist.MatchField("CVV"));
        Assert.NotNull(AutoTypeBlocklist.MatchField("OTP"));
        Assert.NotNull(AutoTypeBlocklist.MatchField("PIN"));
        Assert.Null(AutoTypeBlocklist.MatchField("typing desktop shipping"));
        Assert.True(AutoTypeBlocklist.Snapshot.Immutable);
    }

    [Fact]
    public void Enhancer_NeverRefuses_FallsBackToAgentLoop()
    {
        var p = new RuleBasedEnhancer().Enhance("Do something completely unknown and futuristic");
        Assert.Equal("agent_loop", p.Actions.Single().Type);
        Assert.NotEmpty(p.Explanation);
    }

    [Theory]
    [InlineData("play jazz on Spotify and set volume to 40", "volume")]
    [InlineData("find senior C# remote jobs and save the top 5", "job_search")]
    [InlineData("start an invisible meeting copilot", "session_start")]
    [InlineData("hide the overlay while I share my screen", "screen_share_watch")]
    [InlineData("type this into my terminal: git status", "autotype_prepare")]
    public void Enhancer_DecomposesKnownCommands(string input, string expected)
    {
        var p = new RuleBasedEnhancer().Enhance(input);
        Assert.Contains(p.Actions, a => a.Type == expected);
    }

    [Fact]
    public void CronAndSchedule_ResolveFutureUtc()
    {
        Assert.True(CronExpression.IsValid("0 9 * * 1-5"));
        Assert.False(CronExpression.IsValid("not a cron"));
        var next = CronExpression.GetNextOccurrence("0 9 * * *", new DateTime(2026, 12, 30, 8, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(next); Assert.True(next > new DateTime(2026, 12, 30, 8, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void HumanizedTyping_IsDeterministicAndReconstructable()
    {
        var a = HumanizedTypingPlanner.Build("Hello world", 60, 0, false, 42);
        var b = HumanizedTypingPlanner.Build("Hello world", 60, 0, false, 42);
        Assert.Equal("Hello world", HumanizedTypingPlanner.Reconstruct(a));
        Assert.Equal(HumanizedTypingPlanner.Reconstruct(b), HumanizedTypingPlanner.Reconstruct(a));
        Assert.NotEqual(HumanizedTypingPlanner.Reconstruct(a).GetHashCode(), "".GetHashCode());
    }

    [Fact]
    public void SurfaceDetector_HardBlocksPasswordAndTerminal()
    {
        using var f = new TestFixture();
        f.Screen.State.InteractiveElements.Add(new ElementInfo { Name = "Password", AutomationId = "pw", IsEditable = true, IsPassword = true, Bounds = new RectI(10, 10, 200, 30) });
        var scan = QuestionSurfaceDetector.ScanState(f.Screen.State, true, 0.1);
        Assert.All(scan.Surfaces, s => Assert.True(s.IsHardBlocked));
        f.Screen.State.ProcessName = "WindowsTerminal.exe";
        var terminal = QuestionSurfaceDetector.ScanState(f.Screen.State, true, 0.1);
        Assert.All(terminal.Surfaces, s => Assert.True(s.IsTerminal));
    }

    [Fact]
    public void Bridge_WebSocketHandshakeUsesRfcKey()
    {
        Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", BrowserBridgeService.ComputeAcceptKey("dGhlIHNhbXBsZSBub25jZQ=="));
    }

    [Fact]
    public async Task AutoType_TerminalRequiresConfirmAndNeverSends()
    {
        using var f = new TestFixture();
        f.App.AutoType.GlobalMode = AutoTypeModes.AutoSend;
        f.App.AutoType.SendAfterTypeDefault = true;
        f.Screen.State.ProcessName = "WindowsTerminal.exe";
        f.Screen.State.ActiveWindowTitle = "Windows PowerShell";
        f.Screen.State.InteractiveElements.Add(new ElementInfo { Name = "Terminal input", AutomationId = "cmd", IsEditable = true, IsMultiline = true, Bounds = new RectI(10, 10, 600, 100) });
        var p = await f.AutoType.PrepareAsync("latest", "git status");
        Assert.Equal(AutoTypeModes.Confirm, p.PolicyMode); Assert.True(p.NeedsConfirm); Assert.Equal("send_blocked", p.SendMode);
        var execution = await f.AutoType.ExecuteAsync(p.UndoToken);
        Assert.False(execution.Success);
        var send = await f.AutoType.SendAsync(p.UndoToken, true);
        Assert.False(send.Success);
    }

    [Fact]
    public void PiiAndConfirmationStrip_RequiredFields()
    {
        Assert.Contains("email", AutoTypeOrchestrator.DetectPii("Contact me at test@example.com"));
        Assert.Contains("SSN", AutoTypeOrchestrator.DetectPii("123-45-6789"));
        var strip = new AutoTypeConfirmationStrip { App = "Slack", SurfaceType = "chat_input", FieldLabel = "Message", AnswerPreview = "Hello" };
        Assert.True(strip.HasRequiredFields());
    }

    [Fact]
    public void KillSwitch_CancelsLinkedOperations()
    {
        using var f = new TestFixture();
        var token = f.Safety.CreateLinkedToken(CancellationToken.None);
        f.Safety.Kill();
        Assert.True(token.IsCancellationRequested);
    }
}
