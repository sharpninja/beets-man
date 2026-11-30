using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks STB10's explicit pairing review from the Sync overview.</summary>
/// <remarks>2026-11-26: Exercise SCR48.C01 and SCR51 for FR-FILESYNC-001#ac-mirror, ac-layouts and FR-DISPATCH-001#ac-wait-pointer.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class MediaPairingScreenTests
{
    private static readonly Guid Phone = new("51000000-0000-0000-0000-000000000001");
    private static readonly Guid EarlierPhone = new("51000000-0000-0000-0000-000000000002");
    private const string PhoneId = "phone";
    private const string EarlierId = "phone-earlier";
    private const string Destination = "/storage/emulated/0/Music/Beets";
    private static readonly ShareSelection AndroidShare = new(MediaPeerKind.Android, Destination, "musicolet");

    /// <summary>Verifies the reviewed destination, explicit approval, pending pointer and safe cancellation.</summary>
    /// <remarks>2026-11-27: The production case also accepts an isolated receiver for TEST-FILESYNC-001.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("late candidate", "current reviewed destination")]
    [InlineData("wrong identity", "exact reviewed identity and revision")]
    [InlineData("premature close", "open until the host acknowledges")]
    [InlineData("newer observation", null)]
    [InlineData("rolled back observation", "keep the newer observed phase")]
    [InlineData("production", null)]
    [InlineData("production newer", null)]
    [Trait("Category", "Integration")]
    public async Task ApprovesOnlyTheCurrentPairingReview(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            if (fixture == "production" && Environment.GetEnvironmentVariable(NativeAndroidConsent.ConfigVariable) is { Length: > 0 } config)
            {
                await VerifyNativeConsentAsync(config, token);
                return true;
            }
            using var wait = new Cursor(StandardCursorType.Wait);
            var host = new PairingFixture(fixture);
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var bus = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetMediaSyncState, MediaSyncState>(host)
                .RegisterQuery<GetMediaPairingCandidate, MediaPairingCandidate>(host)
                .RegisterCommand<PairMediaPeer, MediaSyncState>(host).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
            using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
            using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export);
            var panel = fixture.StartsWith("production", StringComparison.Ordinal)
                ? BindProduction(shell, library, draft, media, list, export) : BuildMock(host, wait);
            var window = new Window { Width = 1120, Height = 690, Content = panel.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var control = Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    var invoked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
                    Assert.True(invoked.Succeeded, invoked.Message);
                }
                T Find<T>(string id) where T : Control => Assert.Single(panel.Root.GetVisualDescendants().OfType<T>(),
                    item => AutomationProperties.GetAutomationId(item) == id);

                async Task Check()
                {
                    await Click("Workspace.Sync");
                    await panel.Settle();
                    await Click("SCR48.C01");
                    await panel.Settle();
                    await Click("Pairing.Android");
                    var field = Find<TextBox>("Pairing.DeviceId");
                    Assert.False(Find<Button>("SCR51.C01").IsEffectivelyEnabled);

                    field.Text = EarlierId;
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(EarlierId, field.Text);
                    if (fixture.StartsWith("production", StringComparison.Ordinal))
                    {
                        var lookup = Assert.IsAssignableFrom<Task>(media.LookupPairingCommand.ExecutionTask);
                        await Task.WhenAny(host.EarlierLookupStarted.Task, lookup).WaitAsync(TimeSpan.FromSeconds(5), token);
                        Assert.True(host.EarlierLookupStarted.Task.IsCompleted,
                            $"The first validated input must reach CQRS. Active overlay: {media.ActivePairingOverlay.HasValue}, task: {lookup.Status}, failure: {media.Failure?.Code}, issue: {media.Failure?.Issues.FirstOrDefault()?.Code}.");
                    }
                    await host.EarlierLookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    field.Text = PhoneId;
                    // 2026-11-26: Wait for TextChanged to dispatch the current SCR51 lookup before settling FR-FILESYNC-001#ac-mirror.
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    await panel.Settle();
                    host.ReleaseEarlierLookup.TrySetResult();
                    await host.EarlierLookupReturned.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    await panel.Settle();
                    Assert.True(Find<TextBlock>("Pairing.Destination").Text == Destination,
                        "The dialog must preserve the current reviewed destination when an old query returns.");
                    Assert.Empty(host.Approvals);

                    await Click("SCR51.C01");
                    await host.ApprovalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.True(Assert.Single(host.Approvals) == new Approval(Phone, AndroidShare, 7, PhoneId),
                        "Share files must submit the exact reviewed identity and revision.");
                    var dialog = Find<Control>("Pairing.Dialog");
                    Assert.True(dialog.IsEffectivelyVisible, "The dialog must remain open until the host acknowledges the offer.");
                    Assert.Equal(wait.ToString(), dialog.Cursor?.ToString());
                    Assert.False(Find<Button>("SCR51.C02").IsEffectivelyEnabled);
                    var observeNewer = fixture is "newer observation" or "rolled back observation" or "production newer";
                    if (observeNewer)
                    {
                        host.NewerObserved = true;
                        await panel.Observe();
                    }
                    host.ReleaseApproval.TrySetResult();
                    await panel.Settle();
                    Assert.False(dialog.IsEffectivelyVisible);
                    Assert.True(Find<TextBlock>("Sync.Overview.ShareStatus").Text == (observeNewer ? "Ready" : "Share invitation pending"),
                        "A pairing acknowledgment must keep the newer observed phase when available.");

                    await Click("SCR48.C01");
                    await panel.Settle();
                    Assert.True(dialog.IsEffectivelyVisible);
                    await Click("SCR51.C02");
                    await panel.Settle();
                    Assert.False(dialog.IsEffectivelyVisible);
                    Assert.Single(host.Approvals);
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
                    host.ReleaseEarlierLookup.TrySetResult();
                    host.ReleaseApproval.TrySetResult();
                    await panel.Settle();
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Runs the same review assertions on the actual shell, dialog and Toolkit commands.</summary>
    /// <remarks>2026-11-26: Bind the SCR51 mock evidence to the FR-FILESYNC-001 production presentation.</remarks>
    private static DialogDriver BindProduction(ShellViewModel shell, LibraryViewModel library, PlaylistDraftViewModel draft,
        MediaSyncViewModel media, SyncListViewModel list, DeviceExportViewModel export)
    {
        var root = new LibraryView(library, draft, new SyncWorkspaceView(media, list, export), shell);
        async Task Settle()
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await (shell.NavigateCommand.ExecutionTask ?? Task.CompletedTask);
            await Task.WhenAll(media.OpenMirrorsCommand.ExecutionTask ?? Task.CompletedTask,
                media.BeginPairingCommand.ExecutionTask ?? Task.CompletedTask, media.LookupPairingCommand.ExecutionTask ?? Task.CompletedTask,
                media.ApprovePairingCommand.ExecutionTask ?? Task.CompletedTask, shell.CancelDialogCommand.ExecutionTask ?? Task.CompletedTask);
        }
        return new(root, Settle, () => media.LoadCommand.ExecuteAsync(null));
    }

    /// <summary>Uses an independent dialog with the same expected control and receipt observations.</summary>
    /// <remarks>2026-11-26: Prove stale-candidate, wrong-identity and early-close rejections before binding STB10.</remarks>
    private static DialogDriver BuildMock(PairingFixture host, Cursor wait)
    {
        var enter = Named(new Button { Content = "Sync" }, "Workspace.Sync");
        var open = Named(new Button { Content = "+", IsVisible = false }, "SCR48.C01");
        var android = Named(new Button { Content = "Android export" }, "Pairing.Android");
        var native = Named(new TextBox(), "Pairing.DeviceId");
        var destination = Named(new TextBlock(), "Pairing.Destination");
        var status = Named(new TextBlock(), "Sync.Overview.ShareStatus");
        var share = Named(new Button { Content = "✓", IsEnabled = false }, "SCR51.C01");
        var cancel = Named(new Button { Content = "×" }, "SCR51.C02");
        var dialog = Named(new StackPanel { IsVisible = false, Children = { native, android, destination, share, cancel } }, "Pairing.Dialog");
        var root = new StackPanel { Children = { enter, open, status, dialog } };
        var task = Task.CompletedTask;
        MediaPairingCandidate? review = null;
        var kind = MediaPeerKind.PcMirror;
        enter.Click += (_, _) => open.IsVisible = true;
        open.Click += (_, _) => { native.Text = string.Empty; dialog.IsVisible = true; };
        android.Click += (_, _) => { kind = MediaPeerKind.Android; task = ReadAsync(); };
        native.TextChanged += (_, _) => task = ReadAsync();
        share.Click += (_, _) => task = ApplyAsync();
        cancel.Click += (_, _) => dialog.IsVisible = false;
        return new(root, () => task, () =>
        {
            status.Text = "Ready";
            return Task.CompletedTask;
        });

        async Task ReadAsync()
        {
            var id = native.Text;
            review = null;
            share.IsEnabled = false;
            destination.Text = null;
            if (string.IsNullOrWhiteSpace(id))
                return;
            var candidate = await host.ReadAsync(new(id, kind), TestContext.Current.CancellationToken);
            if (id != native.Text && host.Fixture != "late candidate")
                return;
            review = candidate;
            destination.Text = candidate.Share.LocalRoot;
            share.IsEnabled = true;
        }

        async Task ApplyAsync()
        {
            var accepted = review!;
            dialog.Cursor = wait;
            dialog.IsEnabled = false;
            if (host.Fixture == "premature close")
                dialog.IsVisible = false;
            await host.OfferAsync(new(accepted.PeerId, accepted.Share, accepted.Revision,
                host.Fixture == "wrong identity" ? EarlierId : accepted.SyncthingDeviceId), TestContext.Current.CancellationToken);
            if (!host.NewerObserved || host.Fixture == "rolled back observation")
                status.Text = "Share invitation pending";
            dialog.Cursor = null;
            dialog.IsEnabled = true;
            dialog.IsVisible = false;
        }
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record DialogDriver(Control Root, Func<Task> Settle, Func<Task> Observe);
    private sealed record Approval(Guid PeerId, ShareSelection Share, long Revision, string? NativeId);

    /// <summary>Records approvals and returns held results for two different registered identities.</summary>
    private sealed class PairingFixture(string fixture) : IQueryHandler<GetMediaSyncState, MediaSyncState>,
        IQueryHandler<GetMediaPairingCandidate, MediaPairingCandidate>, ICommandHandler<PairMediaPeer, MediaSyncState>
    {
        public string Fixture { get; } = fixture;
        public bool NewerObserved { get; set; }
        public List<Approval> Approvals { get; } = [];
        public TaskCompletionSource EarlierLookupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource EarlierLookupReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEarlierLookup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ApprovalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseApproval { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<MediaSyncState>>(new Outcome<MediaSyncState>.Success(NewerObserved
                ? State(9, MediaSharePhase.Ready) : new(7, [], [])));

        public async Task<Outcome<MediaPairingCandidate>> HandleAsync(GetMediaPairingCandidate query, RequestContext context, CancellationToken token) =>
            new Outcome<MediaPairingCandidate>.Success(await ReadAsync(query, token).ConfigureAwait(false));

        public async Task<Outcome<MediaSyncState>> HandleAsync(PairMediaPeer command, CommandContext context, CancellationToken token)
        {
            await OfferAsync(new(command.PeerId, command.ShareSelection, command.ExpectedRevision, command.ExpectedSyncthingDeviceId), token)
                .ConfigureAwait(false);
            return new Outcome<MediaSyncState>.Success(State(8, MediaSharePhase.AwaitingAcceptance));
        }

        private static MediaSyncState State(long revision, MediaSharePhase phase) =>
            new(revision, [new(Phone, "Pixel 6", MediaPeerKind.Android, false, 0)],
                [new(new Guid("51000000-0000-0000-0000-000000000010"), Phone, false, 0) { Progress = new(phase, null, null, null) }]);

        public async Task<MediaPairingCandidate> ReadAsync(GetMediaPairingCandidate query, CancellationToken token)
        {
            if (query.SyncthingDeviceId == EarlierId)
            {
                EarlierLookupStarted.TrySetResult();
                await ReleaseEarlierLookup.Task.WaitAsync(TimeSpan.FromSeconds(10));
                EarlierLookupReturned.TrySetResult();
                return new(EarlierPhone, "Earlier phone", EarlierId, AndroidShare with { LocalRoot = Destination + "/Earlier" }, 6);
            }
            return new(Phone, "Pixel 6", PhoneId, AndroidShare, 7);
        }

        public async Task OfferAsync(Approval approval, CancellationToken token)
        {
            Approvals.Add(approval);
            ApprovalStarted.TrySetResult();
            await ReleaseApproval.Task.WaitAsync(token);
        }
    }
}
