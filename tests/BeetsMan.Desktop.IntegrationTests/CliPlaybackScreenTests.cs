using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the visible engine selection, CLI profile editor and typed confirmation flow.</summary>
/// <remarks>2026-11-26: Exercise SCR19–SCR21 and the STB05/STB15 paths for TEST-CLI-001.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class CliPlaybackScreenTests
{
    private static readonly Guid Session = Guid.Parse("19000000-0000-0000-0000-000000000019");
    private static readonly Guid Profile = Guid.Parse("20000000-0000-0000-0000-000000000020");
    private static readonly Guid Proposal = Guid.Parse("21000000-0000-0000-0000-000000000021");
    private static readonly Guid Track = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Entry = Guid.Parse("20000000-0000-0000-0000-000000000002");

    /// <summary>Proves the named controls retain argv and queue identity, require confirmation and can dismiss a failed switch.</summary>
    [Theory]
    [InlineData("correct", false, null)]
    [InlineData("correct", true, null)]
    [InlineData("flat argv", false, "preserve separate argument tokens")]
    [InlineData("missing loss", false, "show the unavailable controls")]
    [InlineData("production", false, null)]
    [InlineData("production", true, null)]
    [Trait("Category", "Integration")]
    public async Task EditsProfileAndReviewsTheSwitch(string fixture, bool fails, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new CliPort(fails);
            var services = new PresentationServices(port.Register(), new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Session);
            using var player = new PlaybackViewModel(services, playback);
            using var model = new CliPlaybackViewModel(services, Guid.NewGuid(), playback);
            using var settings = new SettingsViewModel(services, Guid.NewGuid());
            var windowId = Guid.NewGuid();
            using var shell = new ShellViewModel(services, windowId, new(windowId, 0, new(Workspace.Settings),
                PresentationMode.Normal, PresentationMode.Normal, Session, []));
            await player.ReceiveAsync(CliPort.Initial);
            var production = fixture == "production";
            if (!production)
                await model.LoadProfilesCommand.ExecuteAsync(null);
            var root = production
                ? new SettingsView(settings, shell, model, player, id => id == Track ? new(Track, "Harbor Lights", [Track]) : null)
                : MockControls(model, fixture);
            var window = new Window { Content = root, Width = 1020, Height = 710 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(response.Succeeded, response.Message);
                }

                async Task Check()
                {
                    Assert.Equal("SoundFlow", Find<TextBlock>("Cli.ActiveEngine").Text);
                    await Click("SCR19.C02");
                    await model.EditProfileCommand.ExecutionTask!.WaitAsync(token);
                    // 2026-11-26: Let the SCR20 view open and lay out before entering tokens for FR-CLI-001#ac-profiles.
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    Find<TextBox>("Cli.Arguments").Text = """["--session","value with space"]""";
                    await Click("SCR20.C01");
                    await model.ValidateProfileCommand.ExecutionTask!.WaitAsync(token);
                    Assert.True(port.Validated?.Arguments.SequenceEqual(["--session", "value with space"]) == true,
                        "The form must preserve separate argument tokens.");
                    Assert.Contains("Transport", Find<TextBlock>("Cli.ProfileStatus").Text, StringComparison.Ordinal);
                    await Click("SCR20.C02");
                    await model.SaveProfileCommand.ExecutionTask!.WaitAsync(token);
                    Assert.Equal((Profile, 3L), (port.Saved!.ProfileDraft.ProfileId, port.Saved.ExpectedRevision));
                    Assert.Equal(4, model.Saved!.Revision);

                    await Click("SCR19.C01");
                    await model.ChooseEngineCommand.ExecutionTask!.WaitAsync(token);
                    Assert.Equal(new GetPlaybackStrategyProposal(Session, PlaybackStrategyIds.Cli, Profile), port.Chosen);
                    var review = Find<Panel>("Cli.Review");
                    Assert.True(review.IsEffectivelyVisible);
                    Assert.True(Find<TextBlock>("Cli.Losses").Text?.Contains("Master equalizer", StringComparison.Ordinal) == true &&
                        Find<TextBlock>("Cli.Losses").Text?.Contains("Visualization", StringComparison.Ordinal) == true,
                        "The switch review must show the unavailable controls.");
                    Assert.Contains("Harbor Lights", Find<TextBlock>("Cli.Retained").Text, StringComparison.Ordinal);
                    Assert.Empty(port.Switches);
                    await Click("SCR21.C02");
                    Assert.False(review.IsEffectivelyVisible);
                    Assert.Equal(Entry, player.State!.ActiveQueueEntryId);
                    Assert.Empty(port.Switches);

                    await Click("SCR19.C01");
                    await model.ChooseEngineCommand.ExecutionTask!.WaitAsync(token);
                    await Click("SCR21.C01");
                    await port.Started.Task.WaitAsync(token);
                    Assert.False(Find<Button>("SCR21.C01").IsEffectivelyEnabled);
                    Assert.Equal(nameof(StandardCursorType.Wait), review.Cursor?.ToString());
                    Assert.Equal(new ChangePlaybackStrategy(Session, Proposal, 12), Assert.Single(port.Switches));
                    port.Release.TrySetResult();
                    await model.SwitchCommand.ExecutionTask!.WaitAsync(token);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Entry, player.State!.ActiveQueueEntryId);
                    Assert.Equal(Track, player.State.ActiveTrackId);
                    Assert.Equal(CliPort.Initial.Queue, player.State.Queue);
                    Assert.Null(review.Cursor);
                    if (fails)
                    {
                        Assert.True(review.IsEffectivelyVisible);
                        Assert.Contains("could not switch", Find<TextBlock>("Cli.ReviewStatus").Text, StringComparison.OrdinalIgnoreCase);
                        await Click("SCR21.C02");
                    }
                    Assert.False(review.IsEffectivelyVisible);
                    Assert.Equal(fails ? "SoundFlow" : "Studio CLI", Find<TextBlock>("Cli.ActiveEngine").Text);
                    Assert.Equal(fails ? TransportStatus.Playing : TransportStatus.Stopped, player.State.Status);
                }

                try
                {
                    if (production)
                    {
                        await Click("Settings.Playback");
                        await settings.OpenCategoryCommand.ExecutionTask!.WaitAsync(token);
                        await model.LoadProfilesCommand.ExecutionTask!.WaitAsync(token);
                        Assert.Contains("Studio CLI", Find<ComboBox>("Cli.EngineChoice").SelectedItem?.ToString(), StringComparison.Ordinal);
                        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var details = Assert.Single(tree.Nodes, node => node.AutomationId == "Cli.EngineDetails" && node.IsVisible && node.IsEnabled);
                        Assert.False(Find<Expander>("Cli.EngineDetails").IsExpanded);
                        Assert.DoesNotContain(tree.Nodes, node => node.AutomationId == "SCR19.C02" && node.IsVisible);
                        Assert.Contains(tree.Nodes, node => node.AutomationId == "SCR19.C01" && node.IsVisible && node.IsEnabled);
                        if (!fails)
                            RemoteControlIntegrationTests.CaptureEvidence(window, "settings-playback-engine-collapsed.png");
                        var expand = await client.SetPropertyAsync(new SetPropertyRequest
                        {
                            NodeId = details.Id, PropertyName = nameof(Expander.IsExpanded), Value = "True"
                        }, headers, deadline, token);
                        Assert.True(expand.Succeeded, expand.Message);
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                        Assert.True(Find<Expander>("Cli.EngineDetails").IsExpanded);
                        if (!fails)
                            RemoteControlIntegrationTests.CaptureEvidence(window, "settings-playback-engine-expanded.png");
                        foreach (var id in new[] { "SCR19.C01", "SCR19.C02", "SCR20.C01", "SCR20.C02", "SCR21.C01", "SCR21.C02" })
                            Assert.IsType<PathIcon>(Find<Button>(id).Content);
                    }
                    if (rejected is null)
                        await Check();
                    else
                        Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }
                finally
                {
                    port.Release.TrySetResult();
                    if (model.SwitchCommand.ExecutionTask is { } pending)
                        await pending.WaitAsync(token);
                }
            }, token, [nameof(Expander.IsExpanded)]);
            return true;
        }, token);
    }

    /// <summary>Supplies independent controls driven by the mock command outcomes.</summary>
    /// <remarks>2026-11-27: Project the validation receipt when it changes so TEST-CLI-001 observes the same acknowledgement as the production editor.</remarks>
    private static Control MockControls(CliPlaybackViewModel model, string fixture)
    {
        var active = Named(new TextBlock { Text = "SoundFlow" }, "Cli.ActiveEngine");
        var arguments = Named(new TextBox(), "Cli.Arguments");
        var validation = Named(new TextBlock(), "Cli.ProfileStatus");
        var edit = new StackPanel { IsVisible = false, Children = { arguments, validation } };
        var review = Named(new StackPanel { IsVisible = false }, "Cli.Review");
        var status = Named(new TextBlock(), "Cli.ReviewStatus");
        review.Children.Add(Named(new TextBlock { Text = fixture == "missing loss" ? "Transport" : "Master equalizer, Visualization" }, "Cli.Losses"));
        review.Children.Add(Named(new TextBlock { Text = "Harbor Lights stays selected." }, "Cli.Retained"));
        review.Children.Add(status);
        review.Children.Add(Named(new Button { Content = "Cancel", Command = model.DismissSwitchCommand }, "SCR21.C02"));
        review.Children.Add(Action("SCR21.C01", "Switch", async () =>
        {
            using var busy = new Cursor(StandardCursorType.Wait);
            review.Cursor = busy;
            try
            {
                await model.SwitchCommand.ExecuteAsync(null);
                if (model.Failure is null)
                    active.Text = "Studio CLI";
                else
                    status.Text = "Beets Man could not switch.";
            }
            finally { review.Cursor = null; }
        }, model.SwitchCommand));
        edit.Children.Add(Action("SCR20.C01", "Validate", async () =>
        {
            model.Profile = model.Profile! with
            {
                Arguments = fixture == "flat argv" ? ["--session value with space"] : ["--session", "value with space"]
            };
            await model.ValidateProfileCommand.ExecuteAsync(null);
        }));
        edit.Children.Add(Action("SCR20.C02", "Save", async () => { await model.SaveProfileCommand.ExecuteAsync(null); edit.IsVisible = false; }));
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CliPlaybackViewModel.Proposal))
                review.IsVisible = model.Proposal is not null;
            else if (args.PropertyName == nameof(CliPlaybackViewModel.Validation))
                validation.Text = model.Validation is { } accepted ? $"Validated: {accepted.Capabilities}" : null;
        };
        return new StackPanel { Children = { active, Action("SCR19.C02", "Edit CLI profile", async () =>
            { await model.EditProfileCommand.ExecuteAsync(Profile); edit.IsVisible = true; }),
            Action("SCR19.C01", "Choose engine", async () =>
            { await model.ChooseEngineCommand.ExecuteAsync(new(PlaybackStrategyIds.Cli, Profile)); }), edit, review } };
    }

    private static Button Action(string id, string label, Func<Task> run, System.Windows.Input.ICommand? availability = null)
    {
        var button = Named(new Button { Content = label }, id);
        button.Click += async (_, _) => await run();
        if (availability is not null)
        {
            button.IsEnabled = availability.CanExecute(null);
            availability.CanExecuteChanged += (_, _) => button.IsEnabled = availability.CanExecute(null);
        }
        return button;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed class CliPort(bool fails) : IQueryHandler<ListCliProfiles, CliProfileCatalog>, IQueryHandler<GetCliProfile, CliProfileDraft>,
        IQueryHandler<ValidateCliProfile, CliProfileValidation>, ICommandHandler<SaveCliProfile, CliProfileReceipt>,
        IQueryHandler<GetPlaybackStrategyProposal, PlaybackStrategyProposal>, ICommandHandler<ChangePlaybackStrategy, PlaybackState>,
        IQueryHandler<GetPreferenceCategory, PreferenceCategorySnapshot>
    {
        public static PlaybackState Initial { get; } = new(Session, 12, new(2, [new(Entry, Track)], false),
            PlaybackCapabilities.Transport | PlaybackCapabilities.Seek | PlaybackCapabilities.Equalizer | PlaybackCapabilities.Visualization,
            TransportStatus.Playing, Track, ActiveQueueEntryId: Entry);
        public CliProfileDraft? Validated { get; private set; }
        public SaveCliProfile? Saved { get; private set; }
        public GetPlaybackStrategyProposal? Chosen { get; private set; }
        public List<ChangePlaybackStrategy> Switches { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IRequestDispatcher Register() => new RequestDispatcher.Builder()
            .RegisterQuery<GetPreferenceCategory, PreferenceCategorySnapshot>(this)
            .RegisterQuery<ListCliProfiles, CliProfileCatalog>(this).RegisterQuery<GetCliProfile, CliProfileDraft>(this)
            .RegisterQuery<ValidateCliProfile, CliProfileValidation>(this).RegisterCommand<SaveCliProfile, CliProfileReceipt>(this)
            .RegisterQuery<GetPlaybackStrategyProposal, PlaybackStrategyProposal>(this)
            .RegisterCommand<ChangePlaybackStrategy, PlaybackState>(this).Build();

        public Task<Outcome<PreferenceCategorySnapshot>> HandleAsync(GetPreferenceCategory query, RequestContext context, CancellationToken token) =>
            Ok(new PreferenceCategorySnapshot(query.CategoryId, 9, null, [
                new EffectivePreference(PlaybackPreferences.AutomaticFadeDuration, new PreferenceValue.Duration(TimeSpan.FromSeconds(4)),
                    PreferenceSource.BuiltIn, 9, true, true)
            ]));

        public Task<Outcome<CliProfileCatalog>> HandleAsync(ListCliProfiles query, RequestContext context, CancellationToken token) =>
            Ok(new CliProfileCatalog([new(Profile, Saved is null ? 3 : 4, "Studio CLI", CliInvocationMode.Session)], 0));

        public Task<Outcome<CliProfileDraft>> HandleAsync(GetCliProfile query, RequestContext context, CancellationToken token) =>
            Ok(new CliProfileDraft(Profile, 3, 1, CliInvocationMode.Session, "/usr/local/bin/studio-player", ["--session"],
                PlaybackCapabilities.Transport, TimeSpan.FromSeconds(2),
                [new(CliPlaybackAction.Play, [], "play"), new(CliPlaybackAction.Pause, [], "pause"), new(CliPlaybackAction.Stop, [], "stop")],
                new("state", ImmutableDictionary<string, TransportStatus>.Empty.Add("playing", TransportStatus.Playing)
                    .Add("paused", TransportStatus.Paused).Add("stopped", TransportStatus.Stopped))) { DisplayName = "Studio CLI" });

        public Task<Outcome<CliProfileValidation>> HandleAsync(ValidateCliProfile query, RequestContext context, CancellationToken token)
        {
            Validated = query.ProfileDraft;
            return Ok(new CliProfileValidation(Profile, 3, PlaybackCapabilities.Transport, []));
        }

        public Task<Outcome<CliProfileReceipt>> HandleAsync(SaveCliProfile command, CommandContext context, CancellationToken token)
        {
            Saved = command;
            return Ok(new CliProfileReceipt(Profile, 4));
        }

        public Task<Outcome<PlaybackStrategyProposal>> HandleAsync(GetPlaybackStrategyProposal query, RequestContext context, CancellationToken token)
        {
            Chosen = query;
            return Ok(new PlaybackStrategyProposal(Session, Proposal, 12, PlaybackStrategyIds.Cli, PlaybackCapabilities.Transport, true, Profile));
        }

        public async Task<Outcome<PlaybackState>> HandleAsync(ChangePlaybackStrategy command, CommandContext context, CancellationToken token)
        {
            Switches.Add(command);
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            return fails ? new Outcome<PlaybackState>.DependencyFailure("audio-output-unavailable", true) :
                new Outcome<PlaybackState>.Success(Initial with { Revision = 13, Status = TransportStatus.Stopped,
                    Capabilities = PlaybackCapabilities.Transport, StrategyId = PlaybackStrategyIds.Cli, StrategyProfileId = Profile });
        }

        private static Task<Outcome<T>> Ok<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
