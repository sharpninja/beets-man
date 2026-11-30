using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the desktop resume option and the Appearance override and inheritance route.</summary>
/// <remarks>2026-11-26: Cover STB07, FR-SETTINGS-001#ac-precedence and FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class SettingsScreenTests
{
    private static readonly Guid WindowId = Guid.Parse("ce100000-0000-0000-0000-000000000001");
    private static readonly Guid SessionId = Guid.Parse("ce100000-0000-0000-0000-000000000002");

    /// <summary>Verifies scoped writes, the wait cursor, and staged theme preview separately from accepted values.</summary>
    /// <remarks>2026-11-26: Reject a different preference key, a premature toggle, and an applied value changed merely by preview.</remarks>
    /// <remarks>2026-11-27: Verify the preview and shared-default labels in STB07-3 and STB07-4 for FR-SETTINGS-001#ac-precedence.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong key", "only the desktop restart flag")]
    [InlineData("optimistic", "stay off until it is accepted")]
    [InlineData("applied preview", "the applied theme until Apply")]
    [InlineData("unmarked preview", "name the source still applied")]
    [InlineData("hidden shared theme", "show the preserved shared theme")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task SettingsDrivesTheLocalResumeAndThemeRevisions(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new SettingsPort();
            var dispatcher = new RequestDispatcher.Builder()
                .RegisterCommand<NavigateWorkspace, ShellState>(port)
                .RegisterQuery<GetPreferenceCategory, PreferenceCategorySnapshot>(port)
                .RegisterCommand<SetLocalPreferences, PreferenceCategorySnapshot>(port)
                .RegisterCommand<SetLocalOverride, EffectivePreference>(port)
                .RegisterCommand<ClearLocalOverride, EffectivePreference>(port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            using var model = new SettingsViewModel(services, Guid.NewGuid());
            using var shell = new ShellViewModel(services, WindowId, SettingsPort.InitialShell);
            var playback = new PlaybackPresentation(SessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var view = fixture == "production" ? BindProduction(model, shell, library, draft) : BindMock(fixture, model, shell);
            var window = new Window { Width = 1050, Height = 650, Content = view.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Check() => ObserveAsync(view, model, shell, port, client, headers, deadline, token, fixture == "production" ? window : null);
                try
                {
                    if (rejected is null)
                        await Check();
                    else
                    {
                        var failure = await Assert.ThrowsAnyAsync<XunitException>(Check);
                        Assert.Contains(rejected, failure.Message, StringComparison.Ordinal);
                    }
                }
                finally
                {
                    port.Release.TrySetResult();
                    if (model.ApplyLocalDefaultsCommand.ExecutionTask is { } pending)
                        await pending.WaitAsync(token);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Observes the actual route, toggle, and window appearance through the production view.</summary>
    /// <remarks>2026-11-26: Bind the STB07 mock observations to the actual Settings and main window control states.</remarks>
    private static Driver BindProduction(SettingsViewModel model, ShellViewModel shell, LibraryViewModel library, PlaylistDraftViewModel draft)
    {
        var view = new LibraryView(library, draft, shell: shell, settings: model);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), element => AutomationProperties.GetAutomationId(element) == id);
        }
        SettingsView Settings() => Find<SettingsView>("Settings.Workspace");
        string ReadText(string id) => Find<TextBlock>(id).Text!;
        return new(view, () => Settings().IsEffectivelyVisible, () => Find<ToggleSwitch>("Settings.Playback.Resume").IsChecked == true,
            () => ReadText("Settings.Playback.ResumeSource"), () => ReadText("Settings.Playback.ResumeScope") != "This desktop only",
            () => Settings().Cursor?.ToString() == nameof(StandardCursorType.Wait), () => Find<ComboBox>("Settings.Appearance.Theme").SelectedIndex = 1,
            () => ReadText("Settings.Appearance.Preview"), () =>
            {
                var label = ReadText("Settings.Appearance.Effective");
                var window = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(view));
                Assert.Equal(label == "Dark" ? ThemeVariant.Dark : ThemeVariant.Default, window.RequestedThemeVariant);
                return label;
            }, () => ReadText("Settings.Appearance.Source"));
    }

    /// <summary>Compares the visible and handler-observable state across both screen bindings.</summary>
    /// <remarks>2026-11-27: Capture the actual inherited, preview, and effective appearance states for TEST-SETTINGS-002.</remarks>
    private static async Task ObserveAsync(Driver view, SettingsViewModel model, ShellViewModel shell, SettingsPort port,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token, Window? capture)
    {
        void Capture(string fileName)
        {
            if (capture is not null)
                RemoteControlIntegrationTests.CaptureEvidence(capture, fileName);
        }

        static async Task Resize(Window window, double width)
        {
            window.Width = width;
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }

        async Task Click(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var node = Assert.Single(tree.Nodes.Where(node => node.IsEnabled && node.IsVisible).Select(node => (node.AutomationId, node.Id)),
                entry => entry.AutomationId == id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }
        await Click("Workspace.Settings");
        await Assert.IsAssignableFrom<Task>(shell.NavigateCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new NavigateWorkspace(WindowId, new(Workspace.Settings)), Assert.Single(port.Navigation));
        if (capture?.Content is LibraryView workspace)
        {
            foreach (var id in new[] { "Workspace.Library", "Workspace.Settings" })
            {
                var destination = Assert.Single(workspace.GetVisualDescendants().OfType<Button>(),
                    button => AutomationProperties.GetAutomationId(button) == id);
                Assert.True(destination.IsEffectivelyVisible, $"Primary destination {id} is hidden in Settings.");
            }
        }
        Assert.True(view.SettingsOpen());
        ToggleButton? categoryToggle = null;
        Button? playbackDestination = null;
        if (capture is { Content: LibraryView settingsWorkspace })
        {
            await Resize(capture, 1008);
            var navigation = Assert.Single(settingsWorkspace.GetVisualDescendants().OfType<Grid>(),
                grid => AutomationProperties.GetAutomationId(grid) == "Workspace.Navigation");
            playbackDestination = Assert.Single(navigation.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetAutomationId(button) == "Settings.Playback");
            categoryToggle = Assert.Single(navigation.GetVisualDescendants().OfType<ToggleButton>(),
                button => AutomationProperties.GetAutomationId(button) == "Settings.Categories");
            Assert.True(playbackDestination.IsEffectivelyVisible);
            Assert.False(categoryToggle.IsEffectivelyVisible);

            await Resize(capture, 1007);
            Assert.True(categoryToggle.IsEffectivelyVisible);
            Assert.False(playbackDestination.IsEffectivelyVisible);
            await Click("Settings.Categories");
            Assert.True(playbackDestination.IsEffectivelyVisible);
            Capture("settings-categories-narrow-open.png");
        }
        await Click("Settings.Playback");
        await Assert.IsAssignableFrom<Task>(model.OpenCategoryCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(PlaybackPreferences.Category, port.Reads.Last().CategoryId);
        if (capture is not null && categoryToggle is not null && playbackDestination is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(playbackDestination.IsEffectivelyVisible);
            Assert.True(categoryToggle.IsEffectivelyVisible);
            var heading = Assert.IsType<TextBlock>(capture.FocusManager?.GetFocusedElement());
            Assert.Equal("Settings.Heading", AutomationProperties.GetAutomationId(heading));
            Assert.Equal("Playback", heading.Text);
            Capture("settings-categories-narrow-playback.png");
            await Resize(capture, 1008);
            Assert.False(categoryToggle.IsEffectivelyVisible);
            Assert.True(playbackDestination.IsEffectivelyVisible);
            Assert.Equal("Playback", heading.Text);
            Assert.Equal("Selected", AutomationProperties.GetItemStatus(playbackDestination));
            Capture("settings-categories-wide-playback.png");
            var resumeCard = Assert.Single(capture.GetVisualDescendants().OfType<Border>(),
                card => AutomationProperties.GetAutomationId(card) == "Settings.Playback.ResumeCard");
            var resumeSwitch = Assert.Single(resumeCard.GetVisualDescendants().OfType<ToggleSwitch>(),
                control => AutomationProperties.GetAutomationId(control) == "Settings.Playback.Resume");
            Assert.Equal(0, Grid.GetRow(resumeSwitch));
            Assert.Equal(1, Grid.GetColumn(resumeSwitch));
            await Resize(capture, 700);
            Assert.Equal(1, Grid.GetRow(resumeSwitch));
            Assert.Equal(0, Grid.GetColumn(resumeSwitch));
            Capture("settings-playback-minimum-width.png");
            await Resize(capture, 1008);
        }
        Assert.False(view.ResumeOn());
        Assert.Equal("Built-in default", view.ResumeSource());
        Assert.False(view.ResumeShares());

        await Click("Settings.Playback.Resume");
        await port.WriteStarted.Task.WaitAsync(token);
        var resume = Assert.Single(port.Saves);
        Assert.True(resume is { CategoryId: PlaybackPreferences.Category, ExpectedRevision: 9 } && resume.Changes.Count == 1 &&
            resume.Changes.GetValueOrDefault(PlaybackPreferences.ResumeAfterRestart) is PreferenceValue.Flag { Value: true },
            "The switch must write only the desktop restart flag at the displayed revision.");
        Assert.True(!view.ResumeOn(), "The switch must stay off until it is accepted.");
        Assert.True(view.Waiting());
        port.Release.TrySetResult();
        await model.ApplyLocalDefaultsCommand.ExecutionTask!.WaitAsync(token);
        Assert.True(view.ResumeOn());
        Assert.Equal("Local override", view.ResumeSource());
        Assert.False(view.Waiting());
        await Click("Settings.Playback.Resume");
        await model.ApplyLocalDefaultsCommand.ExecutionTask!.WaitAsync(token);
        Assert.Equal(2, port.Saves.Count);
        Assert.Equal(10, port.Saves[1].ExpectedRevision);
        Assert.Equal(new PreferenceValue.Flag(false), port.Saves[1].Changes[PlaybackPreferences.ResumeAfterRestart]);
        Assert.False(view.ResumeOn());

        await Click("Settings.Appearance");
        await model.OpenCategoryCommand.ExecutionTask!.WaitAsync(token);
        Assert.Equal(AppearancePreferences.Category, port.Reads.Last().CategoryId);
        if (capture?.Content is LibraryView appearanceWorkspace)
        {
            var cards = appearanceWorkspace.GetVisualDescendants().OfType<Border>().Where(card => card.IsEffectivelyVisible).ToArray();
            foreach (var (id, control) in new[]
            {
                ("Settings.Appearance.ThemeCard", "Settings.Appearance.Theme"),
                ("Settings.Appearance.WhitespaceCard", "Settings.Appearance.Whitespace")
            })
            {
                var card = Assert.Single(cards, item => AutomationProperties.GetAutomationId(item) == id);
                Assert.Contains(card.GetVisualDescendants().OfType<ComboBox>(),
                    combo => AutomationProperties.GetAutomationId(combo) == control);
            }
        }
        Assert.Equal("Follow system", view.EffectiveTheme());
        Assert.Equal("Shared default", view.ThemeSource());
        Capture("stb07-02-theme-inherited.png");
        view.PreviewDark();
        Assert.Equal("Dark", view.ThemePreview());
        Assert.True(view.EffectiveTheme() == "Follow system", "Preview must preserve the applied theme until Apply.");
        Assert.True(view.ThemeSource() == "Draft · Shared default currently applied", "Preview must name the source still applied.");
        Assert.Null(port.Applied);
        Capture("stb07-03-theme-draft.png");
        await Click("SCR28.C01");
        await Assert.IsAssignableFrom<Task>(model.ApplyAppearanceCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new SetLocalOverride(AppearancePreferences.Theme, new PreferenceValue.Text("dark"), 19), port.Applied);
        Assert.Equal("Dark", view.EffectiveTheme());
        Assert.True(view.ThemeSource() == "Local override · Shared default is Follow system", "The override must show the preserved shared theme.");
        Capture("stb07-04-theme-local-override.png");
        await Click("SCR28.C02");
        await Assert.IsAssignableFrom<Task>(model.InheritAppearanceCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new ClearLocalOverride(AppearancePreferences.Theme, 20), port.Inherited);
        Assert.Equal("Follow system", view.EffectiveTheme());
        Assert.Equal("Shared default", view.ThemeSource());
        Capture("stb07-05-theme-inherited-again.png");

        await Click(capture?.Content is LibraryView ? "Workspace.Library" : "Settings.Back");
        await shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
        Assert.Equal(new NavigateWorkspace(WindowId, new(Workspace.Library)), port.Navigation.Last());
        Assert.False(view.SettingsOpen());
    }

    /// <summary>Provides deterministic mock controls and deliberately changed bindings without borrowing the rendered UI.</summary>
    /// <remarks>2026-11-27: Model missing draft and shared-source captions for the FR-SETTINGS-001#ac-precedence negative controls.</remarks>
    private static Driver BindMock(string fixture, SettingsViewModel model, ShellViewModel shell)
    {
        Button Action(string id, Func<Task> action)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await action();
            return button;
        }
        var attempted = false;
        var root = new StackPanel { Children =
            {
                Action("Workspace.Settings", () => shell.NavigateCommand.ExecuteAsync(new(Workspace.Settings))),
                Action("Settings.Back", () => shell.NavigateCommand.ExecuteAsync(new(Workspace.Library))),
                Action("Settings.Playback", () => model.OpenCategoryCommand.ExecuteAsync(PlaybackPreferences.Category)),
                Action("Settings.Appearance", () => model.OpenCategoryCommand.ExecuteAsync(AppearancePreferences.Category)),
                Action("Settings.Playback.Resume", () =>
                {
                    attempted = true;
                    var key = fixture == "wrong key" ? PlaybackPreferences.AutomaticFadeDuration : PlaybackPreferences.ResumeAfterRestart;
                    var next = Resume().Value is not PreferenceValue.Flag { Value: true };
                    return model.ApplyLocalDefaultsCommand.ExecuteAsync(new(PlaybackPreferences.Category,
                        ImmutableDictionary<string, PreferenceValue>.Empty.Add(key, new PreferenceValue.Flag(next)), model.Category!.Revision));
                }),
                Action("SCR28.C01", () => model.ApplyAppearanceCommand.ExecuteAsync(null)),
                Action("SCR28.C02", () => model.InheritAppearanceCommand.ExecuteAsync(null))
            } };
        EffectivePreference Resume() => model.Category!.Preferences.Single(item => item.Key == PlaybackPreferences.ResumeAfterRestart);
        string Applied() => ((PreferenceValue.Text)model.EffectiveAppearance!.Value).Value == "dark" ? "Dark" : "Follow system";
        string Source()
        {
            if (model.AppearanceDraft is not null && fixture != "unmarked preview")
                return "Draft · Shared default currently applied";
            if (model.EffectiveAppearance!.Source != PreferenceSource.LocalOverride)
                return "Shared default";
            return fixture == "hidden shared theme" ? "Local override" : "Local override · Shared default is Follow system";
        }
        return new(root, () => shell.State?.Route.Workspace == Workspace.Settings,
            () => Resume().Value is PreferenceValue.Flag { Value: true } || (fixture == "optimistic" && attempted),
            () => Resume().Source == PreferenceSource.LocalOverride ? "Local override" : "Built-in default", () => Resume().CanEditShared,
            () => model.IsWriting, () => model.StageAppearanceCommand.Execute("dark"),
            () => model.AppearanceDraft is null ? Applied() : "Dark",
            () => fixture == "applied preview" && model.AppearanceDraft is not null ? "Dark" : Applied(),
            Source);
    }

    /// <summary>Probes visible settings without synthetic OS key or pointer input.</summary>
    private sealed record Driver(Control Root, Func<bool> SettingsOpen, Func<bool> ResumeOn, Func<string> ResumeSource,
        Func<bool> ResumeShares, Func<bool> Waiting, Action PreviewDark, Func<string> ThemePreview, Func<string> EffectiveTheme, Func<string> ThemeSource);

    /// <summary>Returns typed acknowledged settings and tracks the exact scoped requests.</summary>
    private sealed class SettingsPort : IQueryHandler<GetPreferenceCategory, PreferenceCategorySnapshot>, ICommandHandler<NavigateWorkspace, ShellState>,
        ICommandHandler<SetLocalPreferences, PreferenceCategorySnapshot>, ICommandHandler<SetLocalOverride, EffectivePreference>,
        ICommandHandler<ClearLocalOverride, EffectivePreference>
    {
        internal static ShellState InitialShell { get; } = new(WindowId, 1, new(Workspace.Library),
            PresentationMode.Normal, PresentationMode.Normal, SessionId, []);
        internal List<NavigateWorkspace> Navigation { get; } = [];
        internal List<GetPreferenceCategory> Reads { get; } = [];
        internal List<SetLocalPreferences> Saves { get; } = [];
        internal SetLocalOverride? Applied { get; private set; }
        internal ClearLocalOverride? Inherited { get; private set; }
        internal TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private PreferenceCategorySnapshot playback = Playback(false, 9);

        public Task<Outcome<ShellState>> HandleAsync(NavigateWorkspace command, CommandContext context, CancellationToken token)
        {
            Navigation.Add(command);
            return Good(InitialShell with { Route = command.Route, Revision = 1 + Navigation.Count });
        }

        public Task<Outcome<PreferenceCategorySnapshot>> HandleAsync(GetPreferenceCategory query, RequestContext context, CancellationToken token)
        {
            Reads.Add(query);
            return Good(query.CategoryId == PlaybackPreferences.Category ? playback :
                new PreferenceCategorySnapshot(AppearancePreferences.Category, 19, 4, [Theme(false, 19)]));
        }

        public async Task<Outcome<PreferenceCategorySnapshot>> HandleAsync(SetLocalPreferences command, CommandContext context, CancellationToken token)
        {
            Saves.Add(command);
            WriteStarted.TrySetResult();
            await Release.Task.WaitAsync(token);
            playback = Playback(command.Changes.GetValueOrDefault(PlaybackPreferences.ResumeAfterRestart) is PreferenceValue.Flag { Value: true },
                playback.Revision + 1);
            return new Outcome<PreferenceCategorySnapshot>.Success(playback);
        }

        public Task<Outcome<EffectivePreference>> HandleAsync(SetLocalOverride command, CommandContext context, CancellationToken token)
        {
            Applied = command;
            return Good(Theme(true, 20));
        }

        public Task<Outcome<EffectivePreference>> HandleAsync(ClearLocalOverride command, CommandContext context, CancellationToken token)
        {
            Inherited = command;
            return Good(Theme(false, 21));
        }

        private static PreferenceCategorySnapshot Playback(bool applied, long revision) => new(PlaybackPreferences.Category, revision, 1,
            [new(PlaybackPreferences.ResumeAfterRestart, new PreferenceValue.Flag(applied), revision > 9 ? PreferenceSource.LocalOverride : PreferenceSource.BuiltIn,
                revision, true, false), new(PlaybackPreferences.AutomaticFadeDuration, new PreferenceValue.Duration(TimeSpan.Zero),
                PreferenceSource.BuiltIn, revision, true, false)]);

        private static EffectivePreference Theme(bool applied, long version) => new(AppearancePreferences.Theme,
            new PreferenceValue.Text(applied ? "dark" : "system"), applied ? PreferenceSource.LocalOverride : PreferenceSource.HostDefault,
            version, true, false) { SharedDefault = new PreferenceValue.Text("system") };

        private static Task<Outcome<T>> Good<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
