using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Drives SCR42 through SCR44 from the Sync Instances tab.</summary>
/// <remarks>2026-11-27: Verify the STB09 roster, enrollment, and exact reviewed revocation for FR-RECORDS-001#ac-register and TEST-RECORDS-001.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class RegisteredInstancesScreenMockTests
{
    private static readonly Guid Library = Guid.Parse("c6260500-0000-0000-0000-000000000001");
    private static readonly Guid Studio = Guid.Parse("c6260500-0000-0000-0000-000000000002");
    private static readonly Guid Travel = Guid.Parse("c6260500-0000-0000-0000-000000000003");
    private static readonly Guid Selection = Guid.Parse("c6260500-0000-0000-0000-000000000004");
    private static readonly Guid Dormant = Guid.Parse("c6260500-0000-0000-0000-000000000005");
    private static readonly Uri Host = new("https://studio-host.local:7443/");
    private static readonly DateTimeOffset LastSeen = new(2026, 11, 19, 8, 16, 0, TimeSpan.Zero);
    private const long Revision = 17;

    /// <summary>Exercises the same approved routes and verifies that incorrect behavior is rejected.</summary>
    [Theory]
    [InlineData("register", "mock", null)]
    [InlineData("revoke", "mock", null)]
    [InlineData("cancel", "mock", null)]
    [InlineData("listener", "mock", null)]
    [InlineData("stale", "mock", null)]
    [InlineData("register", "wrong credential", "opaque credential selection")]
    [InlineData("revoke", "wrong target", "exact reviewed instance")]
    [InlineData("cancel", "writes on open", "must wait for confirmation")]
    [InlineData("listener", "listener can revoke", "listener cannot revoke")]
    [InlineData("stale", "closes on stale", "stale revocation keeps the review")]
    [Trait("Category", "Integration")]
    public Task InstancesExposeOnlyTheReviewedActions(string route, string binding, string? rejected) => VerifyAsync(route, binding, rejected);

    /// <summary>Runs the common test through RemoteControl with independent inputs and expected output.</summary>
    internal static async Task VerifyAsync(string route, string binding, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new RegistryPort(route);
            var windowId = Guid.NewGuid();
            var initial = new ShellState(windowId, 0, new(Workspace.Sync), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var routes = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder()
                .RegisterQuery<GetRegisteredInstances, RegisteredInstancesSnapshot>(port)
                .RegisterCommand<RegisterInstance, RegistrationReceipt>(port)
                .RegisterCommand<RevokeInstance, RegisteredInstancesSnapshot>(port)
                .RegisterQuery<GetMediaSyncState, MediaSyncState>(port)
                .RegisterQuery<GetDirectPeerState, DirectPeerState>(port)
                .RegisterQuery<GetDirectPeerReceivingRoots, ImmutableArray<DirectPeerReceivingRoot>>(port));
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler(), port.Origin);
            using var shell = new ShellViewModel(services, windowId, initial);
            using var replica = new ReplicaViewModel(services, Guid.NewGuid(), Library, port.Origin, shell);
            using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
            using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
            using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export);
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var direct = new DirectPeerSyncViewModel(services, Guid.NewGuid(), Library);
            var production = binding == "production";
            var root = production ? new LibraryView(library, draft, new SyncWorkspaceView(media, list, export, hasMediaHost: true),
                shell, replica: replica, registry: new(Host, Selection), directSync: new DirectPeerSyncView(direct, shell)) : Fixture(port, binding, token);
            var window = new Window { Width = 1120, Height = 690, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(window.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Click(string id)
                {
                    var result = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(result.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var invoked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(invoked.Succeeded, invoked.Message);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }

                async Task Settle(Func<bool> check)
                {
                    for (var attempt = 0; attempt < 150 && !check(); attempt++)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(check(), "The registry did not reach the expected state.");
                }

                RegisteredInstance[] Rows() => Find<DataGrid>("Instances.Roster").ItemsSource?.Cast<RegisteredInstance>().ToArray() ?? [];

                async Task Check()
                {
                    if (production && route == "register")
                    {
                        await Click("Sync.Direct");
                        Assert.True(Find<DirectPeerSyncView>("DirectSync.Workspace").IsEffectivelyVisible);
                        await Click("DirectSync.EnrollRegisteredHost");
                        Assert.False(Find<DirectPeerSyncView>("DirectSync.Workspace").IsEffectivelyVisible);
                    }
                    else
                    {
                        await Click("Sync.Instances");
                    }
                    await Settle(() => port.Reads > 0 && (route == "register" || Rows().Length == 3));
                    var grid = Find<DataGrid>("Instances.Roster");
                    var register = Find<Button>("SCR42.C01");
                    var revoke = Find<Button>("SCR42.C02");
                    if (route == "register")
                    {
                        Assert.Empty(Rows());
                        await Click("SCR42.C01");
                        var dialog = Find<Border>("Instances.Register.Dialog");
                        Assert.True(dialog.IsVisible);
                        Assert.Equal(Host.AbsoluteUri, Find<TextBlock>("Instances.Register.Host").Text);
                        Assert.Equal("••••••••", Find<TextBlock>("Instances.Register.Credential").Text);
                        Assert.False(Find<Button>("SCR43.C01").IsEnabled);
                        Find<TextBox>("Instances.Register.Name").Text = " Travel laptop ";
                        if (production)
                            RemoteControlIntegrationTests.CaptureEvidence(window, "instances-registration-review.png");
                        Assert.Empty(port.Enrollments);
                        await Click("SCR43.C01");
                        var enrollment = Assert.Single(port.Enrollments);
                        Assert.True(enrollment.Request.Draft.CredentialSelectionToken == Selection, "Registration requires the opaque credential selection.");
                        Assert.Equal(new RegistrationDraft("Travel laptop", Host, Selection), enrollment.Request.Draft);
                        Assert.Equal(Revision, enrollment.Request.ExpectedRevision);
                        Assert.NotEqual(Guid.Empty, enrollment.Operation);
                        await Settle(() => !dialog.IsVisible && Rows().Any(row => row.InstanceId == Travel && !row.Revoked));
                        Assert.Equal(DesktopRegistrationRole.Listener, Rows().Single(row => row.InstanceId == Travel).Role);
                        Assert.False(register.IsEnabled);
                        if (production)
                            RemoteControlIntegrationTests.CaptureEvidence(window, "instances-travel-enrolled.png");
                        return;
                    }

                    var rows = Rows();
                    Assert.Equal(LastSeen, rows.Single(row => row.InstanceId == Travel).LastSeenUtc);
                    Assert.Equal(DesktopRegistrationRole.Operator, rows.Single(row => row.InstanceId == Studio).Role);
                    Assert.False(register.IsEnabled);
                    grid.SelectedItem = rows.Single(row => row.InstanceId == port.Origin);
                    Assert.False(revoke.IsEnabled);
                    grid.SelectedItem = rows.Single(row => row.InstanceId == Dormant);
                    Assert.False(revoke.IsEnabled);
                    grid.SelectedItem = rows.Single(row => row.InstanceId == (route == "listener" ? Studio : Travel));
                    if (route == "listener")
                    {
                        Assert.True(!revoke.IsEnabled, "A listener cannot revoke another instance.");
                        return;
                    }

                    await Click("SCR42.C02");
                    var review = Find<Border>("Instances.Revoke.Dialog");
                    Assert.True(review.IsVisible);
                    Assert.Contains("Travel laptop", Find<TextBlock>("Instances.Revoke.Target").Text, StringComparison.Ordinal);
                    Assert.Contains(Travel.ToString(), Find<TextBlock>("Instances.Revoke.Target").Text, StringComparison.Ordinal);
                    if (production && route == "revoke")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "instances-revocation-review.png");
                    Assert.True(port.Revocations.Count == 0, "Revocation must wait for confirmation.");
                    if (route == "cancel")
                    {
                        await Click("SCR44.C02");
                        await Settle(() => !review.IsVisible && revoke.IsEnabled);
                        Assert.Empty(port.Revocations);
                        Assert.Equal(Travel, Assert.IsType<RegisteredInstance>(grid.SelectedItem).InstanceId);
                        if (production)
                            RemoteControlIntegrationTests.CaptureEvidence(window, "instances-revocation-canceled.png");
                        return;
                    }

                    await Click("SCR44.C01");
                    var write = Assert.Single(port.Revocations);
                    Assert.True(write.Request.InstanceId == Travel, "The exact reviewed instance must be revoked.");
                    Assert.Equal(Revision, write.Request.ExpectedRevision);
                    Assert.NotEqual(Guid.Empty, write.Operation);
                    if (route == "stale")
                    {
                        Assert.True(review.IsVisible && !string.IsNullOrEmpty(Find<TextBlock>("Instances.Revoke.Feedback").Text),
                            "A stale revocation keeps the review and shows a conflict.");
                        Assert.False(Rows().Single(row => row.InstanceId == Travel).Revoked);
                        return;
                    }
                    await Settle(() => !review.IsVisible && Rows().Single(row => row.InstanceId == Travel).Revoked);
                    Assert.Equal(Travel, Assert.IsType<RegisteredInstance>(grid.SelectedItem).InstanceId);
                    Assert.False(revoke.IsEnabled);
                    if (production)
                        RemoteControlIntegrationTests.CaptureEvidence(window, "instances-travel-revoked.png");
                }

                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.OrdinalIgnoreCase);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Forms an independent roster fixture with deliberate role, intent and revision errors.</summary>
    private static Control Fixture(RegistryPort port, string binding, CancellationToken token)
    {
        var instances = Name(new Button { Content = "Instances" }, "Sync.Instances");
        var grid = Name(new DataGrid { AutoGenerateColumns = false, Height = 90 }, "Instances.Roster");
        var openRegister = Name(new Button { Content = "Register" }, "SCR42.C01");
        var openRevoke = Name(new Button { Content = "Revoke" }, "SCR42.C02");
        var submit = Name(new Button { Content = "Register", IsEnabled = false }, "SCR43.C01");
        var revoke = Name(new Button { Content = "Revoke" }, "SCR44.C01");
        var cancel = Name(new Button { Content = "Cancel" }, "SCR44.C02");
        var name = Name(new TextBox(), "Instances.Register.Name");
        var target = Name(new TextBlock(), "Instances.Revoke.Target");
        var feedback = Name(new TextBlock(), "Instances.Revoke.Feedback");
        var enroll = Name(new Border { IsVisible = false, Child = new StackPanel { Children = {
            Name(new TextBlock { Text = Host.AbsoluteUri }, "Instances.Register.Host"), name,
            Name(new TextBlock { Text = "••••••••" }, "Instances.Register.Credential"), submit } } }, "Instances.Register.Dialog");
        var review = Name(new Border { IsVisible = false, Child = new StackPanel { Children = { target, feedback, revoke, cancel } } }, "Instances.Revoke.Dialog");
        RegisteredInstancesSnapshot? roster = null;
        RegisteredInstance? approved = null;
        var context = new RequestContext(Guid.NewGuid(), port.Origin);
        void Show(RegisteredInstancesSnapshot current)
        {
            var id = (grid.SelectedItem as RegisteredInstance)?.InstanceId;
            roster = current;
            grid.ItemsSource = current.Instances;
            grid.SelectedItem = current.Instances.FirstOrDefault(row => row.InstanceId == id);
            openRegister.IsEnabled = !current.Instances.Any(row => row.InstanceId == port.Origin);
        }
        instances.Click += async (_, _) => Show(Assert.IsType<Outcome<RegisteredInstancesSnapshot>.Success>(
            await port.HandleAsync(new GetRegisteredInstances(Library), context, token)).Value);
        grid.SelectionChanged += (_, _) => openRevoke.IsEnabled = grid.SelectedItem is RegisteredInstance { Revoked: false } row &&
            row.InstanceId != port.Origin && (roster?.CanManage == true || binding == "listener can revoke");
        openRegister.Click += (_, _) => enroll.IsVisible = true;
        name.TextChanged += (_, _) => submit.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        submit.Click += async (_, _) =>
        {
            var selection = binding == "wrong credential" ? Dormant : Selection;
            await port.HandleAsync(new RegisterInstance(Library, new(name.Text!.Trim(), Host, selection), roster!.Revision), new(context, Guid.NewGuid()), token);
            Show(Assert.IsType<Outcome<RegisteredInstancesSnapshot>.Success>(await port.HandleAsync(new GetRegisteredInstances(Library), context, token)).Value);
            enroll.IsVisible = false;
        };
        openRevoke.Click += async (_, _) =>
        {
            approved = Assert.IsType<RegisteredInstance>(grid.SelectedItem);
            target.Text = $"{approved.Name} · {approved.InstanceId}";
            review.IsVisible = true;
            if (binding == "writes on open")
                await port.HandleAsync(new RevokeInstance(Library, approved.InstanceId, roster!.Revision), new(context, Guid.NewGuid()), token);
        };
        revoke.Click += async (_, _) =>
        {
            var result = await port.HandleAsync(new RevokeInstance(Library, binding == "wrong target" ? Studio : approved!.InstanceId, roster!.Revision),
                new(context, Guid.NewGuid()), token);
            if (result is Outcome<RegisteredInstancesSnapshot>.Success success)
            {
                Show(success.Value);
                review.IsVisible = false;
            }
            else
            {
                feedback.Text = "The registry changed.";
                review.IsVisible = binding != "closes on stale";
            }
        };
        cancel.Click += (_, _) => review.IsVisible = false;
        return new StackPanel { Children = { instances, grid, openRegister, openRevoke, enroll, review } };
    }

    /// <summary>Names controls consistently for the fixture and the real view.</summary>
    private static T Name<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Provides a revision-pinned registry without any credential value or external mutation.</summary>
    private sealed class RegistryPort(string route) : IQueryHandler<GetRegisteredInstances, RegisteredInstancesSnapshot>,
        ICommandHandler<RegisterInstance, RegistrationReceipt>, ICommandHandler<RevokeInstance, RegisteredInstancesSnapshot>,
        IQueryHandler<GetMediaSyncState, MediaSyncState>, IQueryHandler<GetDirectPeerState, DirectPeerState>,
        IQueryHandler<GetDirectPeerReceivingRoots, ImmutableArray<DirectPeerReceivingRoot>>
    {
        private bool enrolled;
        private bool revoked;
        internal Guid Origin { get; } = route is "register" or "listener" ? Travel : Studio;
        internal int Reads { get; private set; }
        internal List<(RegisterInstance Request, Guid Operation)> Enrollments { get; } = [];
        internal List<(RevokeInstance Request, Guid Operation)> Revocations { get; } = [];

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Success(new MediaSyncState(1, [], []));

        public Task<Outcome<DirectPeerState>> HandleAsync(GetDirectPeerState query, RequestContext context, CancellationToken token) =>
            Success(new DirectPeerState(new(false, false, 1, 1, []), [], [], []));

        public Task<Outcome<ImmutableArray<DirectPeerReceivingRoot>>> HandleAsync(GetDirectPeerReceivingRoots query,
            RequestContext context, CancellationToken token) => Success(ImmutableArray<DirectPeerReceivingRoot>.Empty);

        public Task<Outcome<RegisteredInstancesSnapshot>> HandleAsync(GetRegisteredInstances query, RequestContext context, CancellationToken token)
        {
            Reads++;
            return Success(Snapshot());
        }

        public Task<Outcome<RegistrationReceipt>> HandleAsync(RegisterInstance command, CommandContext context, CancellationToken token)
        {
            Enrollments.Add((command, context.OperationId));
            enrolled = true;
            return Success(new RegistrationReceipt(Library, TravelRow(), Revision + 1));
        }

        public Task<Outcome<RegisteredInstancesSnapshot>> HandleAsync(RevokeInstance command, CommandContext context, CancellationToken token)
        {
            Revocations.Add((command, context.OperationId));
            if (route == "stale")
                return Task.FromResult<Outcome<RegisteredInstancesSnapshot>>(new Outcome<RegisteredInstancesSnapshot>.Conflict("stale-instance-registry", Revision + 1));
            revoked = true;
            return Success(Snapshot());
        }

        private RegisteredInstancesSnapshot Snapshot()
        {
            ImmutableArray<RegisteredInstance> items = route == "register" && !enrolled ? [] :
                [new(Studio, "Studio desktop", false) { Role = DesktopRegistrationRole.Operator }, TravelRow(), new(Dormant, "Old desktop", true)];
            return new(Library, enrolled || revoked ? Revision + 1 : Revision, items) { CanManage = Origin == Studio };
        }

        private RegisteredInstance TravelRow() => new(Travel, "Travel laptop", revoked) { Role = DesktopRegistrationRole.Listener, LastSeenUtc = LastSeen };

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}

/// <summary>Verifies the approved registry routes through the real Sync workspace.</summary>
/// <remarks>2026-11-27: Bind all five STB09 registry cases for FR-RECORDS-001#ac-register and TEST-RECORDS-001.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class RegisteredInstancesScreenTests
{
    /// <summary>Exercises actual roster, enrollment, confirmation, cancellation and stale rejection controls.</summary>
    [Theory]
    [InlineData("register")]
    [InlineData("revoke")]
    [InlineData("cancel")]
    [InlineData("listener")]
    [InlineData("stale")]
    [Trait("Category", "Integration")]
    public Task InstancesExposeOnlyTheReviewedActions(string route) => RegisteredInstancesScreenMockTests.VerifyAsync(route, "production", null);
}
