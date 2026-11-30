using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the STB09 and STB19 record states, ordered conflict review, and snapshot progress.</summary>
/// <remarks>2026-11-27: Exercise SCR45 through SCR47 for FR-RECORDS-001#ac-notify, ac-replicate and ac-offline, and TEST-RECORDS-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class RecordsScreenMockTests
{
    private static readonly Guid Library = Guid.Parse("14e77310-0000-0000-0000-000000000001");
    private static readonly Guid Instance = Guid.Parse("14e77310-0000-0000-0000-000000000002");
    private static readonly Guid ConflictId = Guid.Parse("14e77310-0000-0000-0000-000000000003");
    private static readonly Guid PlaylistId = Guid.Parse("14e77310-0000-0000-0000-000000000004");
    private static readonly Guid DraftId = Guid.Parse("14e77310-0000-0000-0000-000000000005");
    private static readonly PlaylistEntry Harbor = new(Key(6), Key(7));
    private static readonly PlaylistEntry Ridge = new(Key(8), Key(9));
    private static readonly PlaylistEntry HarborAgain = new(Key(10), Harbor.TrackId);
    private static readonly PlaylistEntry Night = new(Key(11), Key(12));
    private static readonly ReplicaConflict Conflict = new(ConflictId, PlaylistId, 189, "Night Drive", "Night Drive")
    {
        PlaylistBaseRevision = 184,
        Playlist = new(DraftId, [Harbor, Ridge, HarborAgain], [Harbor, Night, Ridge])
        {
            Captions = [new(Harbor.TrackId, "Harbor Lights"), new(Ridge.TrackId, "Ridge Line"), new(Night.TrackId, "Night Crossing")]
        }
    };

    /// <summary>Applies the same observable assertions to correct fixtures and specific incorrect variants.</summary>
    [Theory]
    [InlineData("keep", "mock", null)]
    [InlineData("reapply", "mock", null)]
    [InlineData("publish", "mock", null)]
    [InlineData("snapshot", "mock", null)]
    [InlineData("close", "mock", null)]
    [InlineData("stale", "mock", null)]
    [InlineData("keep", "drop occurrence", "exact host order")]
    [InlineData("reapply", "wrong revision", "approve the reviewed host revision")]
    [InlineData("snapshot", "early cursor", "old cursor remains committed")]
    [InlineData("close", "start on open", "require explicit approval to start")]
    [InlineData("stale", "close on rejected", "failed resolution stays visible")]
    [InlineData("publish", "early replay", "must wait for the committed feed")]
    [Trait("Category", "Integration")]
    public Task ShowsOnlyAcknowledgedReplicationAndResolution(string route, string binding, string? rejected) => VerifyAsync(route, binding, rejected);

    /// <summary>Drives the shared assertions through the designated window's RemoteControl endpoint.</summary>
    /// <remarks>2026-11-27: For FR-RECORDS-001#ac-offline, wait for the review to release Refresh and for the first refresh to show its host acknowledgment before simulating delivery.</remarks>
    internal static async Task VerifyAsync(string route, string binding, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new RecordsPort(route);
            var id = Guid.NewGuid();
            var initial = new ShellState(id, 0, new(Workspace.Sync), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var builder = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder()
                .RegisterQuery<GetMediaSyncState, MediaSyncState>(port)
                .RegisterQuery<GetReplicationStatus, ReplicationState>(port)
                .RegisterQuery<GetReplicaPlaylistReplay, ReplicaPlaylistReplay>(port)
                .RegisterCommand<ResumeReplication, ReplicationState>(port)
                .RegisterCommand<ResolveReplicaConflict, ReplicaConflictReceipt>(port));
            var services = new PresentationServices(builder.Build(), new AvaloniaUiScheduler(), Instance);
            using var shell = new ShellViewModel(services, id, initial);
            using var replica = new ReplicaViewModel(services, Guid.NewGuid(), Library, Instance, shell);
            using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
            using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
            using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export);
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var production = binding == "production";
            var root = production ? new LibraryView(library, draft, new SyncWorkspaceView(media, list, export, hasMediaHost: true), shell,
                replica: replica, registry: new(new Uri("https://studio-host.local:7443/"), null)) : Fixture(port, binding, token);
            var window = new Window { Width = 1120, Height = 740, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(window.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var invoked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(invoked.Succeeded, invoked.Message);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }

                async Task Settle(Func<bool> check)
                {
                    for (var attempt = 0; attempt < 180 && !check(); attempt++)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(check(), "The Records screen did not reach the expected state.");
                }

                async Task Check()
                {
                    await Click("Sync.Records");
                    await Settle(() => port.Reads > 0);
                    var cursor = Find<TextBlock>("Records.Cursor");
                    var pending = Find<TextBlock>("Records.Pending");
                    var result = Find<TextBlock>("Records.Result");
                    var conflictDialog = Find<Border>("Records.Conflict.Dialog");
                    var snapshotDialog = Find<Border>("Records.Snapshot.Dialog");
                    var snapshot = route is "snapshot" or "close";
                    Assert.Equal(snapshot ? "r184" : "r189", cursor.Text);
                    Assert.Equal(snapshot ? "2" : "1", pending.Text);
                    if (snapshot)
                    {
                        await Click("SCR45.C01");
                        Assert.True(snapshotDialog.IsVisible);
                        Assert.Contains("r184", Find<TextBlock>("Records.Snapshot.Expired").Text, StringComparison.Ordinal);
                        Assert.Contains("2 pending edits", Find<TextBlock>("Records.Snapshot.Pending").Text, StringComparison.Ordinal);
                        Assert.True(port.Recoveries.Count == 0, "Snapshot recovery must require explicit approval to start.");
                        if (production && route == "snapshot")
                            RemoteControlIntegrationTests.CaptureEvidence(window, "records-snapshot-expired.png");
                        if (route == "close")
                        {
                            await Click("SCR47.C02");
                            Assert.False(snapshotDialog.IsVisible);
                            Assert.Empty(port.Recoveries);
                            return;
                        }
                        await Click("SCR47.C01");
                        var request = Assert.Single(port.Recoveries);
                        Assert.Equal(new ResumeReplication(Library, Instance, ReplicaRecoveryMode.Snapshot, 184), request.Request);
                        Assert.NotEqual(Guid.Empty, request.Operation);
                        var progress = Find<ProgressBar>("Records.Snapshot.Progress");
                        await Settle(() => progress.Value == 45);
                        Assert.False(progress.IsIndeterminate);
                        Assert.True(cursor.Text == "r184", "The old cursor remains committed while the replacement downloads.");
                        Assert.Equal("2", pending.Text);
                        Assert.False(Find<Button>("SCR47.C02").IsEnabled);
                        if (production)
                            RemoteControlIntegrationTests.CaptureEvidence(window, "records-snapshot-downloading.png");
                        port.CompleteSnapshot.TrySetResult(true);
                        await Settle(() => !snapshotDialog.IsVisible && conflictDialog.IsVisible);
                        Assert.Equal("r189", cursor.Text);
                    }
                    else
                        await Click("Records.OpenConflict");

                    Assert.True(conflictDialog.IsVisible);
                    Assert.Contains("Revision 189", Find<TextBlock>("Records.Conflict.HostRevision").Text, StringComparison.Ordinal);
                    Assert.Contains("revision 184", Find<TextBlock>("Records.Conflict.BaseRevision").Text, StringComparison.Ordinal);
                    var host = Find<StackPanel>("Records.Conflict.HostOrder");
                    var local = Find<StackPanel>("Records.Conflict.LocalOrder");
                    Assert.True(Texts(host).SequenceEqual(["1. Harbor Lights", "2. Ridge Line", "3. Harbor Lights"]),
                        "The exact host order must retain repeated occurrences.");
                    Assert.True(Texts(local).SequenceEqual(["1. Harbor Lights", "2. Night Crossing", "3. Ridge Line"]),
                        "The exact offline draft order must be visible.");
                    Assert.Empty(port.Resolutions);
                    if (production)
                        RemoteControlIntegrationTests.CaptureEvidence(window, $"records-{route}-comparison.png");
                    var choice = route is "reapply" or "publish" ? ReplicaResolution.ReapplyLocal : ReplicaResolution.KeepHost;
                    await Click(choice == ReplicaResolution.KeepHost ? "SCR46.C01" : "SCR46.C02");
                    var resolution = Assert.Single(port.Resolutions);
                    Assert.True(resolution.Request.ExpectedHostRevision == 189, "Resolve must approve the reviewed host revision.");
                    Assert.Equal(new ResolveReplicaConflict(ConflictId, choice, 189), resolution.Request);
                    Assert.NotEqual(Guid.Empty, resolution.Operation);
                    if (route == "stale")
                    {
                        Assert.True(conflictDialog.IsVisible && !string.IsNullOrEmpty(Find<TextBlock>("Records.Conflict.Feedback").Text),
                            "A failed resolution stays visible with its original comparison.");
                        return;
                    }
                    await Settle(() => !conflictDialog.IsVisible && !string.IsNullOrEmpty(result.Text));
                    Assert.Contains(choice == ReplicaResolution.KeepHost ? "Host version kept" : "Local order queued", result.Text, StringComparison.Ordinal);
                    Assert.Equal(choice == ReplicaResolution.KeepHost ? "1" : "2", pending.Text);
                    if (route == "publish")
                    {
                        var refresh = Find<Button>("SCR45.C02");
                        await Settle(() => refresh.IsEffectivelyEnabled);
                        port.ReplayAccepted = true;
                        await Click("SCR45.C02");
                        await Settle(() => port.AcceptedReplayReads > 0 &&
                            (result.Text?.Contains("Waiting for r191", StringComparison.Ordinal) == true ||
                             result.Text?.Contains("Playlist reapplied", StringComparison.Ordinal) == true));
                        Assert.True(result.Text?.Contains("Playlist reapplied", StringComparison.Ordinal) == false,
                            "The status must wait for the committed feed after the host accepts the order.");
                        Assert.Equal("r189", cursor.Text);
                        await Settle(() => refresh.IsEffectivelyEnabled);
                        port.ReplayDelivered = true;
                        await Click("SCR45.C02");
                        await Settle(() => result.Text?.Contains("Playlist reapplied", StringComparison.Ordinal) == true);
                        Assert.Equal("r191", cursor.Text);
                        Assert.Equal("1", pending.Text);
                        Assert.Contains("r190", result.Text, StringComparison.Ordinal);
                        if (production)
                            RemoteControlIntegrationTests.CaptureEvidence(window, "records-playlist-reapplied.png");
                    }
                    if (production)
                        RemoteControlIntegrationTests.CaptureEvidence(window, $"records-{route}-resolved.png");
                }

                try
                {
                    if (rejected is null)
                        await Check();
                    else
                        Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.OrdinalIgnoreCase);
                }
                finally { port.CompleteSnapshot.TrySetResult(true); }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Reads ordered visible comparison lines, including repeated tracks.</summary>
    private static string?[] Texts(StackPanel panel) => panel.Children.OfType<TextBlock>().Select(text => text.Text).ToArray();

    /// <summary>Builds an independent view fixture and injects disallowed states for the negative controls.</summary>
    /// <remarks>2026-11-27: Distinguish host acknowledgment from the committed cursor for FR-RECORDS-001#ac-offline.</remarks>
    private static Control Fixture(RecordsPort port, string binding, CancellationToken token)
    {
        var records = Name(new Button { Content = "Records" }, "Sync.Records");
        var retry = Name(new Button { Content = "Retry" }, "SCR45.C01");
        var refreshRecords = Name(new Button { Content = "Refresh records" }, "SCR45.C02");
        var compare = Name(new Button { Content = "Compare" }, "Records.OpenConflict");
        var keep = Name(new Button { Content = "Keep host" }, "SCR46.C01");
        var reapply = Name(new Button { Content = "Reapply local" }, "SCR46.C02");
        var refresh = Name(new Button { Content = "Refresh snapshot" }, "SCR47.C01");
        var close = Name(new Button { Content = "Close" }, "SCR47.C02");
        var cursor = Name(new TextBlock(), "Records.Cursor");
        var pending = Name(new TextBlock(), "Records.Pending");
        var outcome = Name(new TextBlock(), "Records.Result");
        var expired = Name(new TextBlock(), "Records.Snapshot.Expired");
        var preserved = Name(new TextBlock(), "Records.Snapshot.Pending");
        var feedback = Name(new TextBlock(), "Records.Conflict.Feedback");
        var progress = Name(new ProgressBar(), "Records.Snapshot.Progress");
        var host = Name(new StackPanel(), "Records.Conflict.HostOrder");
        var local = Name(new StackPanel(), "Records.Conflict.LocalOrder");
        var review = Name(new Border { IsVisible = false, Child = new StackPanel { Children =
        {
            Name(new TextBlock { Text = "Revision 189" }, "Records.Conflict.HostRevision"), host,
            Name(new TextBlock { Text = "Based on revision 184" }, "Records.Conflict.BaseRevision"), local, feedback, keep, reapply
        } } }, "Records.Conflict.Dialog");
        var snapshot = Name(new Border { IsVisible = false, Child = new StackPanel { Children = { expired, progress, preserved, close, refresh } } },
            "Records.Snapshot.Dialog");
        var context = new RequestContext(Guid.NewGuid(), Instance);
        void Update(ReplicationState state)
        {
            cursor.Text = $"r{state.Cursor}";
            pending.Text = state.PendingCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        void ShowComparison()
        {
            review.IsVisible = true;
            host.Children.Clear();
            host.Children.AddRange(new[] { "1. Harbor Lights", "2. Ridge Line", "3. Harbor Lights" }
                .Take(binding == "drop occurrence" ? 2 : 3).Select(text => new TextBlock { Text = text }));
            local.Children.Clear();
            local.Children.AddRange(new[] { "1. Harbor Lights", "2. Night Crossing", "3. Ridge Line" }.Select(text => new TextBlock { Text = text }));
        }
        records.Click += async (_, _) => Update(Value(await port.HandleAsync(new GetReplicationStatus(Library, Instance), context, token)));
        refreshRecords.Click += async (_, _) =>
        {
            Update(Value(await port.HandleAsync(new GetReplicationStatus(Library, Instance), context, token)));
            if (port.ReplayAccepted)
                port.AcceptedReplayReads++;
            if (port.ReplayDelivered || port.ReplayAccepted && binding == "early replay")
                outcome.Text = "Playlist reapplied · r190";
            else if (port.ReplayAccepted)
                outcome.Text = "Host accepted the local order · Waiting for r191";
        };
        compare.Click += (_, _) => ShowComparison();
        close.Click += (_, _) => snapshot.IsVisible = false;
        async Task Start()
        {
            close.IsEnabled = false;
            var attempt = port.HandleAsync(new ResumeReplication(Library, Instance, ReplicaRecoveryMode.Snapshot, 184), new(context, Guid.NewGuid()), token);
            progress.Value = 45;
            if (binding == "early cursor")
                cursor.Text = "r189";
            Update(Value(await attempt));
            snapshot.IsVisible = false;
            ShowComparison();
        }
        retry.Click += async (_, _) =>
        {
            snapshot.IsVisible = true;
            expired.Text = "Cursor r184 has expired";
            preserved.Text = "2 pending edits will be preserved";
            if (binding == "start on open")
                await Start();
        };
        refresh.Click += async (_, _) => await Start();
        async Task Resolve(ReplicaResolution choice)
        {
            var reply = await port.HandleAsync(new ResolveReplicaConflict(ConflictId, choice, binding == "wrong revision" ? 184 : 189),
                new(context, Guid.NewGuid()), token);
            if (reply is Outcome<ReplicaConflictReceipt>.Success)
            {
                Update(Value(await port.HandleAsync(new GetReplicationStatus(Library, Instance), context, token)));
                outcome.Text = choice == ReplicaResolution.KeepHost ? "Host version kept." : "Local order queued.";
                review.IsVisible = false;
            }
            else
            {
                feedback.Text = "The host revision changed.";
                review.IsVisible = binding != "close on rejected";
            }
        }
        keep.Click += async (_, _) => await Resolve(ReplicaResolution.KeepHost);
        reapply.Click += async (_, _) => await Resolve(ReplicaResolution.ReapplyLocal);
        return new StackPanel { Children = { records, retry, refreshRecords, compare, cursor, pending, outcome, snapshot, review } };
    }

    private static T Value<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    private static Guid Key(int suffix) => Guid.Parse($"14e77310-0000-0000-0000-{suffix:D12}");

    private static T Name<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Supplies independent committed cursors, ordered occurrences, and held host operations.</summary>
    private sealed class RecordsPort(string route) : IQueryHandler<GetReplicationStatus, ReplicationState>,
        ICommandHandler<ResumeReplication, ReplicationState>, ICommandHandler<ResolveReplicaConflict, ReplicaConflictReceipt>,
        IQueryHandler<GetMediaSyncState, MediaSyncState>, IQueryHandler<GetReplicaPlaylistReplay, ReplicaPlaylistReplay>
    {
        private bool replaced = route is not ("snapshot" or "close");
        private ReplicaResolution? resolved;
        internal int Reads { get; private set; }
        internal bool ReplayAccepted { get; set; }
        internal bool ReplayDelivered { get; set; }
        internal int AcceptedReplayReads { get; set; }
        internal List<(ResumeReplication Request, Guid Operation)> Recoveries { get; } = [];
        internal List<(ResolveReplicaConflict Request, Guid Operation)> Resolutions { get; } = [];
        internal TaskCompletionSource<bool> CompleteSnapshot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<MediaSyncState>>(new Outcome<MediaSyncState>.Success(new(1, [], [])));

        public Task<Outcome<ReplicaPlaylistReplay>> HandleAsync(GetReplicaPlaylistReplay query, RequestContext context, CancellationToken token)
        {
            Assert.Equal(ConflictId, query.ConflictId);
            Assert.Equal(Assert.Single(Resolutions).Operation, query.OperationId);
            if (ReplayAccepted)
                AcceptedReplayReads++;
            return Task.FromResult<Outcome<ReplicaPlaylistReplay>>(new Outcome<ReplicaPlaylistReplay>.Success(new(query.ConflictId, query.OperationId,
                ReplayAccepted ? PendingPlaylistSaveStatus.Accepted : PendingPlaylistSaveStatus.Pending,
                ReplayAccepted ? new(DraftId, PlaylistId, 190) { FeedRevision = 191 } : null, null)));
        }

        public Task<Outcome<ReplicationState>> HandleAsync(GetReplicationStatus query, RequestContext context, CancellationToken token)
        {
            Reads++;
            return Task.FromResult<Outcome<ReplicationState>>(new Outcome<ReplicationState>.Success(Current()));
        }

        public async Task<Outcome<ReplicationState>> HandleAsync(ResumeReplication request, CommandContext context, CancellationToken token)
        {
            Recoveries.Add((request, context.OperationId));
            await CompleteSnapshot.Task.WaitAsync(token);
            replaced = true;
            return new Outcome<ReplicationState>.Success(Current() with { RecoveryOperationId = context.OperationId });
        }

        public Task<Outcome<ReplicaConflictReceipt>> HandleAsync(ResolveReplicaConflict request, CommandContext context, CancellationToken token)
        {
            Resolutions.Add((request, context.OperationId));
            if (route == "stale")
                return Task.FromResult<Outcome<ReplicaConflictReceipt>>(new Outcome<ReplicaConflictReceipt>.Conflict("stale-replica-conflict", 190));
            resolved = request.Resolution;
            return Task.FromResult<Outcome<ReplicaConflictReceipt>>(new Outcome<ReplicaConflictReceipt>.Success(new(ConflictId, request.Resolution, null)
                { ReplayOperationId = request.Resolution == ReplicaResolution.ReapplyLocal ? context.OperationId : null }));
        }

        private ReplicationState Current()
        {
            var cursor = ReplayDelivered ? 191L : replaced ? 189L : 184L;
            return new(Library, Instance, cursor, cursor, replaced && (resolved != ReplicaResolution.ReapplyLocal || ReplayDelivered) ? 1 : 2, !replaced,
                replaced && resolved is null ? [Conflict] : [])
            {
                AcknowledgedCursor = cursor,
                LatestHostCursor = ReplayAccepted ? 191 : 189,
                PendingEdits = !replaced || resolved == ReplicaResolution.ReapplyLocal && !ReplayDelivered ? [new("Playlist", "Night Drive"), new("Favorite")] : [new("Favorite")],
                SnapshotDownload = !replaced && Recoveries.Count == 1 ? new(Recoveries[0].Operation, 45, 100, 189) : null
            };
        }
    }
}

/// <summary>Runs the approved Records workflows through the real Library and Sync workspace.</summary>
/// <remarks>2026-11-27: Bind the STB09 and STB19 screen cases to production for FR-RECORDS-001#ac-replicate and ac-offline.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class RecordsScreenTests
{
    /// <summary>Verifies both conflict choices and the explicit, ordered snapshot recovery workflow.</summary>
    [Theory]
    [InlineData("keep")]
    [InlineData("reapply")]
    [InlineData("publish")]
    [InlineData("snapshot")]
    [InlineData("close")]
    [InlineData("stale")]
    [Trait("Category", "Integration")]
    public Task ShowsOnlyAcknowledgedReplicationAndResolution(string route) => RecordsScreenMockTests.VerifyAsync(route, "production", null);
}
