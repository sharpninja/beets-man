using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the local installation, review, and enablement steps of STB06.</summary>
/// <remarks>2026-11-26: Verify SCR22 and SCR23 for FR-PLUGINS-001#ac-manage and FR-DISPATCH-001#ac-wait-pointer.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class PluginTrustScreenTests
{
    private const string Package = "example.notes";
    private const string Version = "1.4.2";
    private const string Previous = "1.4.1";
    private static readonly string Digest = new('A', 64);
    private static readonly Guid Selection = new("23000000-0000-0000-0000-000000000001");

    /// <summary>Rejects installation side effects or trust that does not match the reviewed package.</summary>
    [Theory]
    [InlineData("approve", true, null)]
    [InlineData("cancel", false, null)]
    [InlineData("enable early", false, "staged version must remain disabled")]
    [InlineData("wrong version", true, "trust the reviewed archive")]
    [InlineData("wrong digest", true, "trust the reviewed archive")]
    [InlineData("premature dismissal", true, "keep the review visible")]
    [InlineData("production approve", true, null)]
    [InlineData("production cancel", false, null)]
    [Trait("Category", "Integration")]
    public async Task RequiresExplicitVersionTrustBeforeEnable(string fixture, bool approve, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            using var wait = new Cursor(StandardCursorType.Wait);
            var port = new ReviewScript(fixture);
            var start = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var dispatcher = new ShellHandlers(start, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetPluginState, PluginState>(port)
                .RegisterCommand<InstallPluginPackage, PluginState>(port)
                .RegisterCommand<SetPluginTrust, PluginState>(port)
                .RegisterCommand<SetPluginEnabled, PluginState>(port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(start.PlaybackSessionId);
            using var shell = new ShellViewModel(services, start.WindowId, start);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var settings = new SettingsViewModel(services, Guid.NewGuid());
            using var plugins = new ExtensionsViewModel(services, Guid.NewGuid(), playback);
            var view = fixture.StartsWith("production", StringComparison.Ordinal)
                ? BindProduction(library, draft, shell, settings, plugins) : Mock(port, wait);
            var window = new Window { Width = 1120, Height = 690, Content = view.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(view.Root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var reply = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(reply.Succeeded, reply.Message);
                }

                async Task Check()
                {
                    await Click("Workspace.Settings");
                    await Click("Settings.Plugins");
                    await view.Settle();
                    if (fixture.StartsWith("production", StringComparison.Ordinal))
                    {
                        var card = Find<Border>("Plugins.InstallCard");
                        Assert.Contains(Find<Button>("SCR22.C01"), card.GetVisualDescendants());
                    }
                    await Click("SCR22.C01");
                    await view.Settle();
                    // 2026-11-27: Wait for the install view to project its new selection for FR-PLUGINS-001#ac-manage.
                    using (var ready = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        ready.CancelAfter(TimeSpan.FromSeconds(3));
                        while (!Find<Button>("SCR22.C01").IsEffectivelyEnabled)
                            await Task.Delay(15, ready.Token);
                    }
                    Assert.Equal(new InstallPluginPackage(Selection), Assert.Single(port.Installs));
                    Assert.Contains("Listening Notes", Find<TextBlock>("Plugins.Selected.Identity").Text, StringComparison.Ordinal);
                    Assert.Contains(Version, Find<TextBlock>("Plugins.Selected.Identity").Text, StringComparison.Ordinal);
                    Assert.Equal("Awaiting local trust", Find<TextBlock>("Plugins.Selected.Trust").Text);
                    var toggle = Find<Button>("SCR22.C02");
                    if (fixture.StartsWith("production", StringComparison.Ordinal))
                    {
                        var card = Find<Border>("Plugins.Selected.Card");
                        Assert.Contains(toggle, card.GetVisualDescendants());
                        Assert.Contains(Find<Button>("Plugins.ReviewTrust"), card.GetVisualDescendants());
                    }
                    Assert.True(!toggle.IsEffectivelyEnabled, "The staged version must remain disabled before trust.");
                    Assert.Empty(port.Approvals);
                    Assert.Empty(port.Enables);
                    await Click("Plugins.ReviewTrust");
                    await view.Settle();
                    var review = Find<Control>("Plugins.TrustReview");
                    Assert.True(review.IsEffectivelyVisible);
                    Assert.Contains($"{Package} · Version {Version}", Find<TextBlock>("Plugins.Trust.Identity").Text, StringComparison.Ordinal);
                    Assert.Contains("Compatible · v1", Find<TextBlock>("Plugins.Trust.Protocol").Text, StringComparison.Ordinal);
                    Assert.Contains("Listening Notes", Find<TextBlock>("Plugins.Trust.Contributions").Text, StringComparison.Ordinal);
                    Assert.Contains("on this desktop", Find<TextBlock>("Plugins.Trust.Scope").Text, StringComparison.Ordinal);
                    if (!approve)
                    {
                        await Click("SCR23.C02");
                        await view.Settle();
                        Assert.False(review.IsEffectivelyVisible);
                        Assert.Empty(port.Approvals);
                        Assert.Empty(port.Enables);
                        Assert.Equal("Awaiting local trust", Find<TextBlock>("Plugins.Selected.Trust").Text);
                        return;
                    }

                    await Click("SCR23.C01");
                    await port.TrustStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.True(Assert.Single(port.Approvals) == new Approval(Package, Version, Digest),
                        "Approval must trust the reviewed archive and exact installed version.");
                    Assert.True(review.IsEffectivelyVisible, "Approval must keep the review visible until acknowledged.");
                    Assert.Equal(wait.ToString(), review.Cursor?.ToString());
                    Assert.False(Find<Button>("SCR23.C02").IsEffectivelyEnabled);
                    port.ReleaseTrust.TrySetResult();
                    await view.Settle();
                    Assert.False(review.IsEffectivelyVisible);
                    Assert.Equal("Trusted", Find<TextBlock>("Plugins.Selected.Trust").Text);
                    Assert.Empty(port.Enables);
                    await Click("SCR22.C02");
                    await view.Settle();
                    Assert.Equal(new SetPluginEnabled(Package, Version, true), Assert.Single(port.Enables));
                    Assert.Equal("Running", Find<TextBlock>("Plugins.Selected.Worker").Text);
                }

                try
                {
                    if (rejection is null)
                        await Check();
                    else
                        Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }
                finally
                {
                    port.ReleaseTrust.TrySetResult();
                    await view.Settle();
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Exercises the actual Settings route, review and exact Toolkit commands through RemoteControl.</summary>
    /// <remarks>2026-11-26: Use the same trust and wait assertions in production for FR-PLUGINS-001#ac-manage.</remarks>
    private static Driver BindProduction(LibraryViewModel library, PlaylistDraftViewModel draft, ShellViewModel shell,
        SettingsViewModel settings, ExtensionsViewModel plugins) =>
        new(new LibraryView(library, draft, shell: shell, settings: settings, extensions: plugins,
            pickPluginPackage: _ => Task.FromResult<Guid?>(Selection)), async () =>
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.WhenAll(shell.NavigateCommand.ExecutionTask ?? Task.CompletedTask,
                plugins.LoadCommand.ExecutionTask ?? Task.CompletedTask, plugins.InstallCommand.ExecutionTask ?? Task.CompletedTask,
                plugins.TrustLocallyCommand.ExecutionTask ?? Task.CompletedTask, plugins.EnableCommand.ExecutionTask ?? Task.CompletedTask);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        });

    /// <summary>Validates the storyboard assertions against independent scripted state before production wiring.</summary>
    private static Driver Mock(ReviewScript port, Cursor wait)
    {
        var root = new StackPanel();
        var settings = new StackPanel { IsVisible = false };
        var plugins = new StackPanel { IsVisible = false };
        root.Children.Add(settings);
        settings.Children.Add(plugins);
        AddButton(root, "Workspace.Settings", () => settings.IsVisible = true);
        AddButton(settings, "Settings.Plugins", () => plugins.IsVisible = true);
        var identity = Named(new TextBlock(), "Plugins.Selected.Identity");
        var trust = Named(new TextBlock(), "Plugins.Selected.Trust");
        var worker = Named(new TextBlock(), "Plugins.Selected.Worker");
        plugins.Children.Add(identity);
        plugins.Children.Add(trust);
        plugins.Children.Add(worker);
        var review = Named(new StackPanel { IsVisible = false }, "Plugins.TrustReview");
        root.Children.Add(review);
        review.Children.Add(Named(new TextBlock { Text = $"{Package} · Version {Version}" }, "Plugins.Trust.Identity"));
        review.Children.Add(Named(new TextBlock { Text = "Compatible · v1" }, "Plugins.Trust.Protocol"));
        review.Children.Add(Named(new TextBlock { Text = "Listening Notes extension panel" }, "Plugins.Trust.Contributions"));
        review.Children.Add(Named(new TextBlock { Text = $"Trust applies to version {Version} on this desktop." }, "Plugins.Trust.Scope"));
        var toggle = AddButton(plugins, "SCR22.C02", () =>
        {
            port.Enables.Add(new(Package, Version, true));
            worker.Text = "Running";
        });
        AddButton(plugins, "SCR22.C01", () =>
        {
            port.Installs.Add(new(Selection));
            identity.Text = $"Listening Notes · {Version}";
            trust.Text = "Awaiting local trust";
            worker.Text = "Disabled";
            toggle.IsEnabled = port.Fixture == "enable early";
        });
        AddButton(plugins, "Plugins.ReviewTrust", () => review.IsVisible = true);
        var cancel = AddButton(review, "SCR23.C02", () => review.IsVisible = false);
        var pending = Task.CompletedTask;
        AddButton(review, "SCR23.C01", () => pending = ApproveAsync());
        return new(root, () => pending);

        async Task ApproveAsync()
        {
            review.Cursor = wait;
            cancel.IsEnabled = false;
            if (port.Fixture == "premature dismissal")
                review.IsVisible = false;
            await port.TrustAsync(new(Package, port.Fixture == "wrong version" ? Previous : Version,
                port.Fixture == "wrong digest" ? new string('B', 64) : Digest), TestContext.Current.CancellationToken);
            review.IsVisible = false;
            review.Cursor = null;
            trust.Text = "Trusted";
            toggle.IsEnabled = true;
        }
    }

    private static Button AddButton(Panel parent, string id, Action click)
    {
        var button = Named(new Button { Content = id }, id);
        button.Click += (_, _) => click();
        parent.Children.Add(button);
        return button;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record Driver(Control Root, Func<Task> Settle);
    private sealed record Approval(string PluginId, string Version, string? Digest);

    /// <summary>Records the independently expected command scopes while holding the trust acknowledgment.</summary>
    private sealed class ReviewScript(string fixture) : IQueryHandler<GetPluginState, PluginState>,
        ICommandHandler<InstallPluginPackage, PluginState>, ICommandHandler<SetPluginTrust, PluginState>,
        ICommandHandler<SetPluginEnabled, PluginState>
    {
        private static readonly PluginPackage Manifest = new(Package, Version, 1, 1, "bin/notes",
            [new("listening-notes", PluginContributionKind.Panel, Panel: new("Listening Notes", "save-note",
                [new("note", "Note", PluginPanelFieldKind.Text, true, 64)]))], Digest);
        private readonly PluginInfo previous = new(Package, Previous, PluginTrust.Local, true, PluginWorkerStatus.Ready, []);
        private PluginInfo? installed;
        private long revision;
        public string Fixture { get; } = fixture;
        public List<InstallPluginPackage> Installs { get; } = [];
        public List<Approval> Approvals { get; } = [];
        public List<SetPluginEnabled> Enables { get; } = [];
        public TaskCompletionSource TrustStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseTrust { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task TrustAsync(Approval value, CancellationToken token)
        {
            Approvals.Add(value);
            TrustStarted.TrySetResult();
            await ReleaseTrust.Task.WaitAsync(token);
        }

        public Task<Outcome<PluginState>> HandleAsync(GetPluginState query, RequestContext context, CancellationToken token) => Task.FromResult(State());

        public Task<Outcome<PluginState>> HandleAsync(InstallPluginPackage command, CommandContext context, CancellationToken token)
        {
            Installs.Add(command);
            installed = new(Package, Version, PluginTrust.Untrusted, false, PluginWorkerStatus.Stopped, []) { VerifiedPackage = Manifest };
            revision++;
            return Task.FromResult(State());
        }

        public async Task<Outcome<PluginState>> HandleAsync(SetPluginTrust command, CommandContext context, CancellationToken token)
        {
            Assert.Equal(PluginTrust.Local, command.Trust);
            await TrustAsync(new(command.PluginId, command.Version, command.ExpectedArchiveSha256), token);
            installed = installed! with { Trust = PluginTrust.Local };
            revision++;
            return State();
        }

        public Task<Outcome<PluginState>> HandleAsync(SetPluginEnabled command, CommandContext context, CancellationToken token)
        {
            Enables.Add(command);
            installed = installed! with { Enabled = command.Enabled, Worker = PluginWorkerStatus.Ready };
            revision++;
            return Task.FromResult(State());
        }

        private Outcome<PluginState> State() => new Outcome<PluginState>.Success(new(revision,
            installed is null ? [previous] : [previous with { Enabled = !installed.Enabled }, installed]));
    }
}
