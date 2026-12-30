using System.Windows;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using System.IO;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using ScreenAgent.Core.Infrastructure;
using Microsoft.Win32;
using ScreenAgent.Core.Automation;
using ScreenAgent.Core.Models;
using ScreenAgent.Core.Services;
using TextBox = System.Windows.Controls.TextBox;
using TabControl = System.Windows.Controls.TabControl;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using Orientation = System.Windows.Controls.Orientation;
using Grid = System.Windows.Controls.Grid;

namespace ScreenAgent.App;

public partial class MainWindow : Window
{
    private readonly AppHost _host;
    private readonly TextBox _command;
    private readonly TextBox _output;
    private readonly TextBlock _status;
    private readonly TabControl _tabs;
    private readonly System.Windows.Forms.NotifyIcon _tray;
    private readonly OverlayWindow _overlay;
    private readonly HotkeyManager _hotkeys;

    public MainWindow(AppHost host)
    {
        _host = host;
        var provider = (DelegateConfirmationProvider)_host.Confirmation;
        provider.Handler = (request, ct) =>
            System.Windows.Application.Current.Dispatcher.Invoke(async () =>
            {
                var dialog = new ConfirmWindow(request) { Owner = Application.Current.MainWindow };
                dialog.ShowDialog();
                await Task.CompletedTask;
                return dialog.Accepted;
            });
        // Confirmation provider is resolved at call time through the host's SafetyGuard wrapper below.
        Title = "ScreenAgent — Desktop Copilot"; Width = 1120; Height = 760; MinWidth = 880; MinHeight = 580;
        Background = (Brush)FindResource("Bg"); Foreground = (Brush)FindResource("Text");
        var root = new DockPanel();
        var header = new TextBlock { Text = "⚡ ScreenAgent", FontSize = 25, FontWeight = FontWeights.Bold, Margin = new Thickness(18, 14, 18, 8) };
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var commandBar = new DockPanel { Margin = new Thickness(14, 0, 14, 10) };
        _command = new TextBox { AcceptsReturn = false, Height = 42, VerticalContentAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_command, Dock.Left); commandBar.Children.Add(_command);
        _command.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) await RunCommandAsync(); };
        var run = new Button { Content = "Run", Width = 85, Margin = new Thickness(8, 0, 0, 0) }; run.Click += async (_, _) => await RunCommandAsync();
        DockPanel.SetDock(run, Dock.Right); commandBar.Children.Add(run);
        var kill = new Button { Content = "■ Kill", Width = 85, Margin = new Thickness(8, 0, 0, 0) }; kill.Click += (_, _) => _host.Safety.Kill();
        DockPanel.SetDock(kill, Dock.Right); commandBar.Children.Add(kill);
        DockPanel.SetDock(commandBar, Dock.Top); root.Children.Add(commandBar);
        _tabs = new TabControl { Margin = new Thickness(14, 0, 14, 8) }; DockPanel.SetDock(_tabs, Dock.Top); root.Children.Add(_tabs);
        AddTabs();
        _output = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(14, 0, 14, 6), Height = 115 };
        DockPanel.SetDock(_output, Dock.Bottom); root.Children.Add(_output);
        _status = new TextBlock { Text = "Ready", Margin = new Thickness(16, 3, 16, 8), Opacity = 0.75 };
        DockPanel.SetDock(_status, Dock.Bottom); root.Children.Add(_status);
        Content = root;
        _tray = new System.Windows.Forms.NotifyIcon { Text = "ScreenAgent", Visible = true, Icon = System.Drawing.SystemIcons.Application };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open ScreenAgent", null, (_, _) => { Show(); WindowState = WindowState.Normal; Activate(); });
        menu.Items.Add("Toggle overlay", null, (_, _) => { if (_overlay.IsVisible) _overlay.Hide(); else _overlay.Show(); });
        menu.Items.Add("Kill switch", null, (_, _) => _host.Safety.Kill());
        menu.Items.Add("Exit", null, (_, _) => System.Windows.Application.Current.Shutdown());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => { Show(); Activate(); };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
        Closing += (_, e) => { e.Cancel = true; Hide(); };
        _overlay = new OverlayWindow(_host);
        _hotkeys = new HotkeyManager(this);
        SourceInitialized += (_, _) =>
        {
            _hotkeys.Add(2, 0x0D, () => { _tabs.SelectedIndex = 1; _command.Focus(); });
            _hotkeys.Add(7, 0x51, () => _host.Safety.Kill());
            _hotkeys.Add(7, 0x54, () => _host.AutoType.CycleModeAsync());
            _hotkeys.Add(7, 0x5A, () => _host.AutoType.UndoAsync());
            _hotkeys.Add(7, 0x41, () => _host.Answers.AnswerAsync(new AnswerRequest { QuestionText = _host.Surfaces.ListSurfaces().FirstOrDefault()?.PendingQuestion ?? "" }));
            _hotkeys.Add(2, 0x5C, () => { if (_overlay.IsVisible) _overlay.Hide(); else _overlay.Show(); });
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook((IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == 0x0312) handled = _hotkeys.Handle(w.ToInt32());
                return IntPtr.Zero;
            });
        };
        Loaded += (_, _) => _host.AutoType.StateChanged += RefreshStatus;
        _host.Transcription.EntryAdded += _ => Dispatcher.Invoke(RefreshTranscript);
        _host.AutoAnswer.AutoAnswered += r => Dispatcher.Invoke(() => AppendOutput("Auto-answer: " + r.Answer?.Text));
        _host.Answers.AnswerProduced += r => Dispatcher.Invoke(() => { if (_tabs.SelectedIndex == 4) AppendOutput(r.Text); });
        _host.Insights.InsightAdded += i => Dispatcher.Invoke(() => { if (_tabs.SelectedIndex == 3) AppendOutput($"[{i.Kind}] {i.Text}"); });
        _host.Context.NotificationRequested += n => Dispatcher.Invoke(() => AppendOutput(n.Title + ": " + n.Body));
        RefreshStatus();
    }

    private void AddTabs()
    {
        _tabs.Items.Add(Tab("Live Screen", BuildLive()));
        _tabs.Items.Add(Tab("Command", BuildCommand()));
        _tabs.Items.Add(Tab("Scheduler", BuildScheduler()));
        _tabs.Items.Add(Tab("Meetings", BuildMeetings()));
        _tabs.Items.Add(Tab("Interview", BuildInterview()));
        _tabs.Items.Add(Tab("Profile", BuildProfile()));
        _tabs.Items.Add(Tab("Jobs", BuildJobs()));
        _tabs.Items.Add(Tab("Auto-Type", BuildAutoType()));
        _tabs.Items.Add(Tab("Knowledge Base", BuildKb()));
        _tabs.Items.Add(Tab("Settings", BuildSettings()));
    }

    private static TabItem Tab(string title, UIElement body)
    {
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return new TabItem { Header = title, Content = scroll };
    }
    private Grid Grid(int rows = 1, int cols = 1)
    {
        var g = new Grid { Margin = new Thickness(10) };
        for (var i = 1; i < rows; i++) g.RowDefinitions.Add(new RowDefinition());
        for (var i = 1; i < cols; i++) g.ColumnDefinitions.Add(new ColumnDefinition());
        return g;
    }
    private UIElement BuildLive()
    {
        var g = Grid(3);
        var read = new Button { Content = "Capture + describe screen" }; read.Click += async (_, _) => { await _host.Executor.ExecuteActionAsync(ActionSpec.Create("describe_screen")); AppendOutput(_host.Executor.Records.Last().Message); };
        var speak = new Button { Content = "Read aloud" }; speak.Click += async (_, _) => await _host.Executor.ExecuteActionAsync(ActionSpec.Create("read_screen", new { speak = true }));
        var scan = new Button { Content = "Scan question surfaces" }; scan.Click += async (_, _) => AppendOutput(JsonSerializer(_host.Surfaces.ListSurfaces()));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal }; buttons.Children.Add(read); buttons.Children.Add(speak); buttons.Children.Add(scan); System.Windows.Controls.Grid.SetRow(buttons, 0); g.Children.Add(buttons);
        var image = new Image { Stretch = Stretch.Uniform, MinHeight = 330 }; System.Windows.Controls.Grid.SetRow(image, 1); g.Children.Add(image);
        var capture = new Button { Content = "Capture thumbnail", HorizontalAlignment = HorizontalAlignment.Left }; capture.Click += async (_, _) => { var f = await _host.Screen.CaptureFrameAsync(true); if (f.PngBytes.Length > 0) { using var ms = new MemoryStream(f.PngBytes); var bmp = new System.Windows.Media.Imaging.BitmapImage(); bmp.BeginInit(); bmp.StreamSource = ms; bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.EndInit(); image.Source = bmp; } }; System.Windows.Controls.Grid.SetRow(capture, 2); g.Children.Add(capture);
        return g;
    }
    private UIElement BuildCommand()
    {
        var g = Grid(2);
        var help = new TextBlock { Text = "Enter a natural-language instruction above. ScreenAgent decomposes it into safe primitives, shows confirmations for risky actions, and never refuses without decomposing first.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) };
        var examples = new TextBlock { Text = "Examples:\n• Play lofi on YouTube and set volume to 30\n• Start an invisible meeting copilot\n• Tell me about a time you led a difficult project (STAR)\n• Find senior C# remote jobs and save the top 5\n• Auto-type this answer like a human\n• Schedule a reminder to stretch every hour", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) }; System.Windows.Controls.Grid.SetRow(examples, 1); g.Children.Add(help); g.Children.Add(examples); return g;
    }
    private UIElement BuildScheduler()
    {
        var g = Grid(2);
        var refresh = new Button { Content = "Refresh jobs" }; refresh.Click += (_, _) => AppendOutput(string.Join("\n", _host.Scheduler.GetJobs().Select(j => $"{j.Id[..8]} {j.CountdownText(DateTime.UtcNow)} {j.Status} — {j.Title}")));
        var clear = new Button { Content = "Clear finished" }; clear.Click += async (_, _) => { await _host.Scheduler.ClearFinishedAsync(); refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); };
        var panel = new StackPanel { Orientation = Orientation.Horizontal }; panel.Children.Add(refresh); panel.Children.Add(clear); g.Children.Add(panel);
        var text = new TextBlock { Text = "Schedule using commands such as “every hour remind me to stretch” or “at 5pm open my playlist”. Jobs run in-process while ScreenAgent is running and persist encrypted.", TextWrapping = TextWrapping.Wrap }; System.Windows.Controls.Grid.SetRow(text, 1); g.Children.Add(text); return g;
    }
    private UIElement BuildMeetings()
    {
        var g = Grid(4);
        var row1 = new StackPanel { Orientation = Orientation.Horizontal };
        var start = new Button { Content = "Start invisible meeting copilot" }; start.Click += async (_, _) => { await _host.Executor.ExecuteActionAsync(ActionSpec.Create("session_start", new { mode = "meeting", capture = "both" })); await _host.Executor.ExecuteActionAsync(ActionSpec.Create("transcription_start")); };
        var stop = new Button { Content = "Stop + notes" }; stop.Click += async (_, _) => { await _host.Executor.ExecuteActionAsync(ActionSpec.Create("session_stop")); await _host.Executor.ExecuteActionAsync(ActionSpec.Create("notes_generate", new { sessionId = "latest" })); };
        var auto = new Button { Content = "Toggle auto-answer (off by default)" }; auto.Click += async (_, _) => await _host.Executor.ExecuteActionAsync(ActionSpec.Create("auto_answer", new { action = _host.AutoAnswer.IsEnabled ? "disable" : "enable", aggressiveness = "medium" }));
        var say = new Button { Content = "What should I say next?" }; say.Click += async (_, _) => AppendOutput(await _host.Insights.GenerateActionAsync("what_should_i_say_next", "both"));
        foreach (var b in new[] { start, stop, auto, say }) row1.Children.Add(b); g.Children.Add(row1);
        var transcript = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 190, Name = "TranscriptBox" }; System.Windows.Controls.Grid.SetRow(transcript, 1); g.Children.Add(transcript);
        var insight = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 120, Name = "InsightBox" }; System.Windows.Controls.Grid.SetRow(insight, 2); g.Children.Add(insight);
        var export = new Button { Content = "Export latest notes (Markdown)" }; export.Click += async (_, _) => { var r = await _host.Notes.ExportAsync("latest", "md"); AppendOutput(r.Path); }; System.Windows.Controls.Grid.SetRow(export, 3); g.Children.Add(export); return g;
    }
    private UIElement BuildInterview()
    {
        var g = Grid(5);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var start = new Button { Content = "Start interview copilot" }; start.Click += async (_, _) => { await _host.Executor.ExecuteActionAsync(ActionSpec.Create("interview_start")); };
        var end = new Button { Content = "End + review" }; end.Click += async (_, _) => AppendOutput(JsonSerializer(await _host.Interview.EndAsync()));
        var variants = new Button { Content = "3 variants of last answer" }; variants.Click += async (_, _) => { var r = await _host.Answers.VariantsAsync("latest", 3); AppendOutput(string.Join("\n\n---\n\n", r.Select(v => v.Record.Text))); };
        var follow = new Button { Content = "Predict follow-ups" }; follow.Click += async (_, _) => AppendOutput(string.Join("\n", (await _host.FollowUps.PredictAsync("latest", 4)).Select(f => "• " + f.Text)));
        foreach (var b in new[] { start, end, variants, follow }) row.Children.Add(b); g.Children.Add(row);
        var q = new TextBox { Name = "InterviewQuestion", AcceptsReturn = false, Margin = new Thickness(4) }; System.Windows.Controls.Grid.SetRow(q, 1); g.Children.Add(q);
        var answer = new Button { Content = "Answer with grounded STAR / CARL" }; answer.Click += async (_, _) => { var r = await _host.Answers.AnswerAsync(new AnswerRequest { QuestionText = q.Text, SessionId = "interview" }); AppendOutput(r.Record.Text); }; System.Windows.Controls.Grid.SetRow(answer, 2); g.Children.Add(answer);
        var plan = new Button { Content = "Show why / answer plan" }; plan.Click += (_, _) => { var r = _host.Answers.GetRecord("latest"); AppendOutput(r is null ? "No answer yet." : JsonSerializer(r.Plan)); }; System.Windows.Controls.Grid.SetRow(plan, 3); g.Children.Add(plan);
        var review = new Button { Content = "Review weak areas" }; review.Click += async (_, _) => AppendOutput(JsonSerializer(await _host.Interview.ReviewAsync())); System.Windows.Controls.Grid.SetRow(review, 4); g.Children.Add(review); return g;
    }
    private UIElement BuildProfile()
    {
        var g = Grid(4);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var import = new Button { Content = "Import resume…" }; import.Click += (_, _) => { var d = new OpenFileDialog { Filter = "Resume|*.pdf;*.docx;*.txt;*.md" }; if (d.ShowDialog() == true) { _host.Profile.ImportResumeAsync(d.FileName, null).ContinueWith(t => Dispatcher.Invoke(() => AppendOutput(t.Result.DisplayName + " — " + t.Result.Headline))); } };
        var salary = new Button { Content = "Set target salary 120k–150k USD" }; salary.Click += async (_, _) => { await _host.Profile.SetSalaryAsync(null, 120000, 150000, "USD", true); AppendOutput("Salary range saved."); };
        var test = new Button { Content = "Test salary answer" }; test.Click += async (_, _) => AppendOutput((await _host.Answers.AnswerAsync(new AnswerRequest { QuestionText = "What are your salary expectations?" })).Record.Text);
        foreach (var b in new[] { import, salary, test }) row.Children.Add(b); g.Children.Add(row);
        var skills = new TextBox { Name = "SkillBox", AcceptsReturn = false }; System.Windows.Controls.Grid.SetRow(skills, 1); g.Children.Add(skills);
        var add = new Button { Content = "Add skill" }; add.Click += async (_, _) => await _host.Profile.AddSkillAsync(skills.Text, "intermediate", 2, "added by user"); System.Windows.Controls.Grid.SetRow(add, 2); g.Children.Add(add);
        var summary = new TextBlock { Name = "ProfileSummary", TextWrapping = TextWrapping.Wrap }; System.Windows.Controls.Grid.SetRow(summary, 3); g.Children.Add(summary);
        _host.Profile.Changed += p => Dispatcher.Invoke(() => summary.Text = $"{p.DisplayName} — {p.Headline}\n{p.Skills.Count} skills · {p.Stories.Count} stories · {p.Achievements.Count} achievements\nSalary: {(p.Salary.HasRange ? p.Salary.RangeText : "not set")}");
        return g;
    }
    private UIElement BuildJobs()
    {
        var g = Grid(4);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var search = new Button { Content = "Find senior C# remote jobs" }; search.Click += async (_, _) => { var o = await _host.Jobs.SearchAsync(new JobSearchQuery { Keywords = new() { "C#", "backend" }, RemoteOnly = true }); AppendOutput(string.Join("\n", o.Jobs.Select(j => $"{j.MatchScore:P0} {j.Title} @ {j.Company} — {j.Url}"))); };
        var save = new Button { Content = "Save top 5" }; save.Click += async (_, _) => AppendOutput($"Saved {(await _host.Jobs.SaveTopAsync(5)).Count} jobs.");
        var saved = new Button { Content = "List saved" }; saved.Click += (_, _) => AppendOutput(string.Join("\n", _host.Jobs.Saved.Select(j => $"{j.Title} @ {j.Company} ({j.MatchScore:P0})")));
        var compare = new Button { Content = "Compare saved" }; compare.Click += async (_, _) => AppendOutput(await _host.Jobs.CompareAsync());
        var schedule = new Button { Content = "Schedule weekday search" }; schedule.Click += async (_, _) => AppendOutput("Scheduled: " + (await _host.Jobs.ScheduleAsync("0 9 * * 1-5", 0.7)).Cron);
        foreach (var b in new[] { search, save, saved, compare, schedule }) row.Children.Add(b); g.Children.Add(row);
        var list = new TextBox { Name = "JobsList", IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 360 }; System.Windows.Controls.Grid.SetRow(list, 1); g.Children.Add(list);
        var load = new Button { Content = "Load latest saved job into JD + gaps" }; load.Click += async (_, _) => { var jd = await _host.Jobs.LoadIntoJdAsync("latest_saved"); AppendOutput(string.Join("\n", jd.SkillGaps.Select(gap => $"{(gap.HasEvidence ? "OK" : "GAP")}: {gap.Skill}"))); }; System.Windows.Controls.Grid.SetRow(load, 2); g.Children.Add(load);
        var prep = new Button { Content = "Build 3-day prep plan" }; prep.Click += async (_, _) => AppendOutput(string.Join("\n\n", await _host.Jds.PrepPlanAsync("target", 3))); System.Windows.Controls.Grid.SetRow(prep, 3); g.Children.Add(prep); return g;
    }
    private UIElement BuildAutoType()
    {
        var g = Grid(5);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var mode = new Button { Content = "Cycle mode" }; mode.Click += async (_, _) => { await _host.AutoType.CycleModeAsync(); AppendOutput(_host.AutoType.StatusPillText); };
        var scan = new Button { Content = "Scan surfaces" }; scan.Click += async (_, _) => AppendOutput(JsonSerializer((await _host.Surfaces.ScanAsync()).Surfaces));
        var watch = new Button { Content = "Toggle surface watch" }; watch.Click += (_, _) => { _host.AutoType.StartWatch(!_host.AutoType.WatchEnabled); };
        var undo = new Button { Content = "Undo last auto-type (Ctrl+Alt+Z)" }; undo.Click += async (_, _) => AppendOutput((await _host.AutoType.UndoAsync()).Message);
        var panic = new Button { Content = "PANIC — stop all auto-type" }; panic.Click += (_, _) => { _host.AutoType.Panic(); AppendOutput("Panic active; auto-type is OFF."); };
        foreach (var b in new[] { mode, scan, watch, undo, panic }) row.Children.Add(b); g.Children.Add(row);
        var q = new TextBox { Name = "AutoTypeQuestion", AcceptsReturn = false }; System.Windows.Controls.Grid.SetRow(q, 1); g.Children.Add(q);
        var prepare = new Button { Content = "Prepare answer on latest surface" }; prepare.Click += async (_, _) => { var p = await _host.AutoType.PrepareAsync("latest", q.Text); AppendOutput(p.AnswerText + "\n\n" + string.Join(" ", p.ConfirmReasons)); }; System.Windows.Controls.Grid.SetRow(prepare, 2); g.Children.Add(prepare);
        var confirm = new Button { Content = "Confirm + type draft (never sends)" }; confirm.Click += async (_, _) => { await _host.AutoType.ConfirmAsync("latest"); AppendOutput((await _host.AutoType.ExecuteAsync("latest")).Message); }; System.Windows.Controls.Grid.SetRow(confirm, 3); g.Children.Add(confirm);
        var log = new Button { Content = "Show audit log" }; log.Click += async (_, _) => AppendOutput(string.Join("\n", (await _host.AutoType.GetLogAsync()).Select(e => $"{e.AtUtc:g} {e.EventKind} {e.App} {e.Detail}"))); System.Windows.Controls.Grid.SetRow(log, 4); g.Children.Add(log); return g;
    }
    private UIElement BuildKb()
    {
        var g = Grid(3);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var ingest = new Button { Content = "Ingest TXT/MD/PDF/DOCX…" }; ingest.Click += (_, _) => { var d = new OpenFileDialog { Filter = "Documents|*.txt;*.md;*.pdf;*.docx" }; if (d.ShowDialog() == true) { _host.KnowledgeBase.IngestAsync(d.FileName, null, "general", null).ContinueWith(t => Dispatcher.Invoke(() => AppendOutput("Ingested " + t.Result.Title))); } };
        var list = new Button { Content = "List documents" }; list.Click += async (_, _) => AppendOutput(string.Join("\n", (await _host.KnowledgeBase.ListAsync()).Select(d => d.Title)));
        var reindex = new Button { Content = "Reindex embeddings" }; reindex.Click += async (_, _) => AppendOutput("Reindexed " + await _host.KnowledgeBase.ReindexAsync() + " chunks.");
        foreach (var b in new[] { ingest, list, reindex }) row.Children.Add(b); g.Children.Add(row);
        var q = new TextBox { Name = "KbQuestion" }; System.Windows.Controls.Grid.SetRow(q, 1); g.Children.Add(q);
        var ask = new Button { Content = "Ask my knowledge base" }; ask.Click += async (_, _) => AppendOutput((await _host.Answers.AnswerAsync(new AnswerRequest { QuestionText = q.Text })).Record.Text); System.Windows.Controls.Grid.SetRow(ask, 2); g.Children.Add(ask); return g;
    }
    private UIElement BuildSettings()
    {
        var g = Grid(7, 2);
        var rows = new List<(string Label, string Property, bool Secret)> { ("LLM base URL", nameof(AppSettings.LlmBaseUrl), false), ("Model", nameof(AppSettings.LlmModel), false), ("API key (DPAPI-encrypted)", nameof(AppSettings.ApiKeyProtected), true), ("Vosk model folder", nameof(AppSettings.VoskModelPath), false), ("TTS voice", nameof(AppSettings.TtsVoice), false), ("Answer language", nameof(AppSettings.AnswerLanguage), false), ("Browser bridge port", nameof(AppSettings.BrowserBridgePort), false) };
        var controls = new Dictionary<string, TextBox>();
        for (var i = 0; i < rows.Count; i++)
        {
            var (label, prop, secret) = rows[i];
            var tb = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }; System.Windows.Controls.Grid.SetRow(tb, i); System.Windows.Controls.Grid.SetColumn(tb, 0); g.Children.Add(tb);
            var box = new TextBox { Text = secret ? "" : Convert.ToString(typeof(AppSettings).GetProperty(prop)!.GetValue(_host.Settings.Current)), Margin = new Thickness(4) }; System.Windows.Controls.Grid.SetRow(box, i); System.Windows.Controls.Grid.SetColumn(box, 1); g.Children.Add(box); controls[prop] = box;
        }
        var save = new Button { Content = "Save settings (secrets are DPAPI-protected)" }; save.Click += (_, _) =>
        {
            _host.Settings.Update(s => { s.LlmBaseUrl = controls[nameof(AppSettings.LlmBaseUrl)].Text; s.LlmModel = controls[nameof(AppSettings.LlmModel)].Text; s.VoskModelPath = controls[nameof(AppSettings.VoskModelPath)].Text; s.TtsVoice = controls[nameof(AppSettings.TtsVoice)].Text; s.AnswerLanguage = controls[nameof(AppSettings.AnswerLanguage)].Text; if (int.TryParse(controls[nameof(AppSettings.BrowserBridgePort)].Text, out var p)) s.BrowserBridgePort = p; });
            var key = controls[nameof(AppSettings.ApiKeyProtected)].Text; if (!string.IsNullOrWhiteSpace(key)) _host.Settings.SetApiKey(key);
            AppendOutput("Settings saved. API key is encrypted with Windows DPAPI and never displayed.");
        }; System.Windows.Controls.Grid.SetRow(save, 7); System.Windows.Controls.Grid.SetColumnSpan(save, 2); g.Children.Add(save);
        return g;
    }

    private async Task RunCommandAsync()
    {
        var text = _command.Text.Trim(); if (text.Length == 0) return;
        _command.Clear(); _status.Text = "Planning…";
        var outcome = await _host.Enhancer.EnhanceAsync(text); var plan = outcome.Plan;
        AppendOutput($"Plan: {plan.Intent}\n{plan.Explanation}\n{plan.ToJson()}");
        var result = await _host.Executor.ExecutePlanAsync(plan);
        AppendOutput((result.Success ? "✅ " : "⚠ ") + result.Summary);
        RefreshStatus();
    }
    private void RefreshStatus() { try { _status.Text = _host.AutoType.StatusPillText + "  ·  " + _host.Safety.DryRun; } catch { } }
    private void RefreshTranscript() { if (_tabs.SelectedIndex == 3) { var box = FindName("TranscriptBox") as TextBox; if (box is not null) box.Text = _host.Transcription.CurrentTranscriptText(); } }
    private void AppendOutput(string text) { _output.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}\n"); _output.ScrollToEnd(); }
    private static string JsonSerializer(object value) => System.Text.Json.JsonSerializer.Serialize(value, JsonDefaults.Indented);
    protected override void OnClosed(EventArgs e) { _tray.Visible = false; _tray.Dispose(); _hotkeys.Dispose(); _overlay.Close(); base.OnClosed(e); }
}
