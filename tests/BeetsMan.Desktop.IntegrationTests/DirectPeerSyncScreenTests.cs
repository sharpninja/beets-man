using System.Collections.Immutable;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Grpc.Core;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the real standalone Sync view through action-only Avalonia RemoteControl.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 and TEST-DISPATCH-002 to the actual controls and typed requests.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class DirectPeerSyncScreenTests
{
    /// <summary>Requires both an explicit destination and approved audio folder before the receiving desktop can start.</summary>
    /// <remarks>2026-11-30: Exercise both receiving catalog routes for FR-PEERSYNC-001#ac-library-baseline and ac-missing-audio.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceiverChoosesStorageAndApprovedFolder(bool separate)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var app = new PeerFixture(audio: true, receiving: true);
            app.PrepareReceivingAgreement();
            var services = new PresentationServices(app, new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, app.Shell.WindowId, app.Shell);
            using var model = new DirectPeerSyncViewModel(services, Guid.NewGuid(), app.Library);
            var playback = new PlaybackPresentation(app.Shell.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var sync = new DirectPeerSyncView(model, shell);
            var workspace = new LibraryView(library, draft, shell: shell, directSync: sync);
            var window = new Window { Content = workspace, Width = 980, Height = 720 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                var remote = new RemoteActions(client, headers, deadline, token);
                await remote.ClickAsync("Workspace.Sync");
                await remote.ClickAsync($"DirectSync.Agreement.{app.Review.ProposalId:N}");
                var beforeChoice = await remote.IsAvailableAsync("DirectSync.Start");
                await remote.ClickAsync(separate ? "DirectSync.SeparateCatalog" : "DirectSync.EmptyCatalog");
                var beforeFolder = await remote.IsAvailableAsync("DirectSync.Start");
                await remote.SetAsync("DirectSync.ReceivingFolder", "SelectedIndex", "0");
                var selector = Visible<ComboBox>(sync, "DirectSync.ReceivingFolder");
                var folder = (selector.SelectedItem as ComboBoxItem)?.Content as string;
                RemoteControlIntegrationTests.CaptureEvidence(window, separate ? "direct-sync-11-receiver-separate.png" : "direct-sync-12-receiver-empty.png");
                await remote.ClickAsync("DirectSync.Start");
                if (model.StartSyncCommand.ExecutionTask is { } starting)
                    await starting.WaitAsync(token);
                DirectPeerDetailsScreenAssertions.VerifyReceiver(app.Review.ProposalId, app.Library, app.Root, separate,
                    new(beforeChoice, beforeFolder, app.Started, folder));
            }, token, ["SelectedIndex"]);
            return true;
        }, token);
    }

    /// <summary>Uses the visible conflict and Library actions to choose and submit only explicitly reviewed versions.</summary>
    /// <remarks>2026-11-30: Bind FR-PEERSYNC-001#ac-committed-records and ac-missing-audio through the action-only server.</remarks>
    [Fact]
    public async Task DetailsUseTheReviewedVersions()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var app = new PeerFixture(audio: true);
            app.PrepareDetailReview();
            var services = new PresentationServices(app, new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, app.Shell.WindowId, app.Shell);
            using var model = new DirectPeerSyncViewModel(services, Guid.NewGuid(), app.Library);
            var playback = new PlaybackPresentation(app.Shell.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            await library.BrowseCommand.ExecuteAsync(new CatalogBrowseInput(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)));
            var sync = new DirectPeerSyncView(model, shell);
            var workspace = new LibraryView(library, draft, shell: shell, directSync: sync);
            var window = new Window { Content = workspace, Width = 1080, Height = 800 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, (client, headers, deadline) =>
                VerifyDetailsAsync(new(client, headers, deadline, token), window, sync, model, library, app, token), token, ["SelectedIndex"]);
            return true;
        }, token);
    }

    [Fact]
    public async Task StandaloneConsentRequiresAnExactReviewedProposal()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var app = new PeerFixture();
            var services = new PresentationServices(app, new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, app.Shell.WindowId, app.Shell);
            using var model = new DirectPeerSyncViewModel(services, Guid.NewGuid(), app.Library);
            var playback = new PlaybackPresentation(app.Shell.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var sync = new DirectPeerSyncView(model, shell);
            var workspace = new LibraryView(library, draft, shell: shell, directSync: sync);
            var window = new Window { Content = workspace, Width = 980, Height = 720 };

            try
            {
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, (client, headers, deadline) =>
                    VerifyWorkflowAsync(new(client, headers, deadline, token), window, sync, model, app, token), token, ["Text"]);
            }
            finally
            {
                app.Decision.TrySetResult(new Outcome<DirectPeerProposalDecision>.Cancelled());
                if (model.DecideProposalCommand.ExecutionTask is { } execution)
                    await execution.WaitAsync(token);
            }
            return true;
        }, token);
    }

    private static async Task VerifyWorkflowAsync(RemoteActions remote, Window window, DirectPeerSyncView sync,
        DirectPeerSyncViewModel model, PeerFixture app, CancellationToken token)
    {
        var nav = await remote.AvailableAsync("Workspace.Sync");
        await remote.ClickAsync("Workspace.Sync");
        await remote.ClickAsync("DirectSync.Discover");
        var first = await remote.AvailableAsync($"DirectSync.Candidate.{app.First.Id:N}");
        var second = await remote.AvailableAsync($"DirectSync.Candidate.{app.Second.Id:N}");
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-01-discovery.png");
        await remote.ClickAsync(first.AutomationId);
        await remote.ClickAsync("DirectSync.Propose");
        await remote.AvailableAsync("DirectSync.PeerCode");
        Assert.Equal(app.First.Id, app.Offered?.CandidateId);
        Assert.Equal(app.First.Revision, app.Offered?.ExpectedCandidateRevision);

        var own = Visible<SelectableTextBlock>(sync, "DirectSync.OwnIdentity").Text;
        var peer = Visible<SelectableTextBlock>(sync, "DirectSync.PeerIdentity").Text;
        var fingerprint = Visible<SelectableTextBlock>(sync, "DirectSync.Fingerprint").Text;
        var before = await remote.IsAvailableAsync("DirectSync.Approve");
        await remote.SetTextAsync("DirectSync.PeerCode", "incorrect");
        var wrong = await remote.IsAvailableAsync("DirectSync.Approve");
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-02-proposal-review.png");

        await remote.SetTextAsync("DirectSync.PeerCode", app.Review.Fingerprint);
        await remote.ClickAsync("DirectSync.Approve");
        await app.Submitted.Task.WaitAsync(token);
        var waiting = SyncWait(sync);
        app.AcknowledgeLocalApproval();
        await model.DecideProposalCommand.ExecutionTask!.WaitAsync(token);

        var earlyStart = await remote.IsAvailableAsync("DirectSync.Start");
        var pending = string.Equals(Visible<TextBlock>(sync, "DirectSync.ReviewStatus").Text,
            "Waiting for the other desktop to approve", StringComparison.Ordinal);
        DirectPeerScreenAssertions.Verify(app.Review, new(nav.IsEnabled, app.DiscoveryEnabled, first.AutomationName, second.AutomationName,
            own, peer, fingerprint, before, wrong, app.Submitted.Task.Result, waiting, SyncWait(sync), pending, earlyStart));
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-03-local-approval.png");

        app.AcknowledgeMutualApproval();
        await remote.ClickAsync("DirectSync.OpenAgreement");
        await remote.AvailableAsync("DirectSync.Start");
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-04-initial-storage.png");
        await remote.ClickAsync("DirectSync.Start");
        if (model.StartSyncCommand.ExecutionTask is { } starting)
            await starting.WaitAsync(token);
        Assert.Equal(new StartDirectPeerSync(app.Review.ProposalId, 5, app.Library, DirectPeerCatalogChoice.UseSourceCatalog, null), app.Started);
        Assert.False(await remote.IsAvailableAsync("DirectSync.OpenCatalog"));
        Assert.False(SyncWait(sync));
        Assert.True(Visible<ProgressBar>(sync, "DirectSync.BaselineProgress").IsIndeterminate);
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-05-initial-sync.png");
        app.CompleteBaseline();
        await remote.AvailableAsync("DirectSync.OpenCatalog");
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-06-library-ready.png");
        await remote.ClickAsync("DirectSync.OpenCatalog");
        Assert.Equal(new DirectPeerCatalogTarget(app.Review.ProposalId, app.Library), model.SelectedCatalog);
        Assert.Equal(Workspace.Library, app.Shell.Route.Workspace);
    }

    private static bool SyncWait(Control view) => string.Equals(view.Cursor?.ToString(), nameof(StandardCursorType.Wait), StringComparison.Ordinal);

    private static async Task VerifyDetailsAsync(RemoteActions remote, Window window, DirectPeerSyncView sync,
        DirectPeerSyncViewModel model, LibraryViewModel library, PeerFixture app, CancellationToken token)
    {
        await remote.ClickAsync("Workspace.Sync");
        await remote.ClickAsync($"DirectSync.Agreement.{app.Review.ProposalId:N}");
        await remote.ClickAsync("DirectSync.LoadConflicts");
        await remote.ClickAsync($"DirectSync.Conflict.{app.Conflict.Id}");
        var beforeChoice = await remote.IsAvailableAsync("DirectSync.ResolveConflict");
        var first = Visible<TextBlock>(sync, $"DirectSync.Version.{app.Conflict.Heads[0].Id.OperationId:N}").Text;
        var second = Visible<TextBlock>(sync, $"DirectSync.Version.{app.Conflict.Heads[1].Id.OperationId:N}").Text;
        await remote.ClickAsync($"DirectSync.Keep.{app.Conflict.Heads[1].Id.OperationId:N}");
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-07-conflicting-versions.png");
        await remote.ClickAsync("DirectSync.ResolveConflict");
        if (model.ResolveConflictCommand.ExecutionTask is { } resolving)
            await resolving.WaitAsync(token);

        await remote.ClickAsync("DirectSync.OpenCatalog");
        await remote.SetAsync("Library.Details", "SelectedIndex", "0");
        Assert.False(await remote.IsAvailableAsync("Library.RequestAudio"));
        await remote.SetAsync("Library.Details", "SelectedIndex", "1");
        await remote.ClickAsync("Library.RequestAudio");
        await remote.AvailableAsync("DirectSync.RequestAudio");
        var beforeReview = app.AudioRequested is not null;
        var track = Visible<TextBlock>(sync, "DirectSync.Audio.Track").Text;
        var directory = Visible<TextBlock>(sync, "DirectSync.Audio.Destination").Text;
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-08-review-missing-audio.png");
        await remote.ClickAsync("DirectSync.RequestAudio");
        if (model.RequestAudioCommand.ExecutionTask is { } audio)
            await audio.WaitAsync(token);
        var status = $"DirectSync.Transfer.{app.TransferId:N}.Status";
        var queued = Visible<TextBlock>(sync, status).Text;
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-09-audio-queued.png");
        app.CompleteAudio();
        await remote.WaitForAsync(() => Visible<TextBlock>(sync, status).Text?.StartsWith("Available", StringComparison.Ordinal) == true);
        var finished = Visible<TextBlock>(sync, status).Text;
        RemoteControlIntegrationTests.CaptureEvidence(window, "direct-sync-10-audio-available.png");
        await remote.ClickAsync("DirectSync.OpenCatalog");
        await remote.WaitForAsync(() => library.Page?.Rows.Any(row => row.Id == app.Missing && row.Availability == TrackAvailability.Downloaded) == true);
        DirectPeerDetailsScreenAssertions.Verify(app.Conflict, app.MediaReview, app.Root.AbsolutePath,
            new(beforeChoice, first, second, app.ConflictResolved, beforeReview, track, directory, app.AudioRequested, queued, finished,
                library.Page?.Rows.Any(row => row.Id == app.Missing && row.Availability == TrackAvailability.Downloaded) == true));
    }

    private static T Visible<T>(Control view, string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
        item => item.IsEffectivelyVisible && string.Equals(AutomationProperties.GetAutomationId(item), id, StringComparison.Ordinal));

    private sealed class RemoteActions(RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        internal async Task<TreeNode> AvailableAsync(string id)
        {
            while (DateTime.UtcNow < deadline)
            {
                if (await ReadAsync(id) is { IsVisible: true, IsEnabled: true } node)
                    return node;
                await Task.Delay(30, token);
            }
            throw new TimeoutException($"Direct Sync action '{id}' did not become available.");
        }

        internal async Task<bool> IsAvailableAsync(string id) => await ReadAsync(id) is { IsVisible: true, IsEnabled: true };

        internal async Task ClickAsync(string id)
        {
            var node = await AvailableAsync(id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }

        internal Task SetTextAsync(string id, string text) => SetAsync(id, "Text", text);

        internal async Task SetAsync(string id, string property, string value)
        {
            var node = await AvailableAsync(id);
            var result = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }

        internal async Task WaitForAsync(Func<bool> available)
        {
            while (!available())
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("The requested Direct Sync projection did not arrive.");
                await Task.Delay(35, token);
            }
        }

        private async Task<TreeNode?> ReadAsync(string id)
        {
            var result = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            return result.Nodes.FirstOrDefault(item => string.Equals(item.AutomationId, id, StringComparison.Ordinal));
        }
    }

    private sealed class PeerFixture : IRequestDispatcher
    {
        private readonly DirectPeerIdentity local = new(Guid.NewGuid(), new string('A', 64));
        private readonly DirectPeerIdentity other = new(Guid.NewGuid(), new string('B', 64));
        private DirectPeerState state = new(new(false, false, 0, 0, []), [], [], []);

        internal PeerFixture(bool audio = false, bool receiving = false)
        {
            var expiry = DateTimeOffset.UtcNow.AddMinutes(2);
            First = new(Guid.NewGuid(), "Music desktop", 3, expiry);
            Second = new(Guid.NewGuid(), "Music desktop", 4, expiry);
            var initiator = receiving ? other : local;
            var responder = receiving ? local : other;
            var audioDirection = receiving ? DirectPeerDirections.InitiatorToResponder : DirectPeerDirections.ResponderToInitiator;
            Review = new(Guid.NewGuid(), 2, initiator, responder, new(receiving ? Guid.NewGuid() : Library, initiator.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator,
                audio ? audioDirection : DirectPeerDirections.None),
                new string('D', 64), new string('C', 64), expiry, DirectPeerProposalStatus.Pending, false, false);
            Conflict = new(new string('E', 64), 2, DirectPeerRecordKinds.Catalog, Missing,
                [Version(local.InstanceId, "Private edit"), Version(other.InstanceId, "Other desktop edit")]);
            MediaReview = new(Review.ProposalId, 5, Missing, Conflict.Heads[1].Id, Root.Id);
        }

        internal ShellState Shell { get; private set; } = new(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
        internal Guid Library { get; } = Guid.NewGuid();
        internal DirectPeerCandidate First { get; }
        internal DirectPeerCandidate Second { get; }
        internal DirectPeerProposalReview Review { get; }
        internal bool DiscoveryEnabled { get; private set; }
        internal CreateDirectPeerProposal? Offered { get; private set; }
        internal StartDirectPeerSync? Started { get; private set; }
        internal Guid Missing { get; } = Guid.NewGuid();
        internal Guid Present { get; } = Guid.NewGuid();
        internal DirectPeerConflict Conflict { get; }
        internal DirectPeerAudioTrackReview MediaReview { get; }
        internal DirectPeerReceivingRoot Root { get; } = new(Guid.NewGuid(), Path.Combine(Path.GetTempPath(), "approved-music"));
        internal ResolveDirectPeerConflict? ConflictResolved { get; private set; }
        internal RequestDirectPeerAudio? AudioRequested { get; private set; }
        internal Guid TransferId { get; private set; }
        internal TaskCompletionSource<DecideDirectPeerProposal> Submitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Outcome<DirectPeerProposalDecision>> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void AcknowledgeLocalApproval()
        {
            var localApproval = Review with { LocallyApproved = true, Revision = 3 };
            state = state with { Proposals = [localApproval] };
            Decision.SetResult(new Outcome<DirectPeerProposalDecision>.Success(new(localApproval, null)));
        }

        internal void AcknowledgeMutualApproval() => state = state with
        {
            Proposals = [Review with { LocallyApproved = true, RemotelyApproved = true, Status = DirectPeerProposalStatus.Accepted, Revision = 4 }],
            Agreements = [new(Review.ProposalId, other, Review.Terms, 5, false, null, null, 0, null, null, [], 0)]
        };

        internal void PrepareDetailReview()
        {
            PrepareReceivingAgreement();
            state = state with { Agreements = [Assert.Single(state.Agreements) with { LocalCatalogId = Library, OpenConflicts = 1 }] };
            CompleteBaseline();
        }

        internal void PrepareReceivingAgreement()
        {
            EnableDiscovery();
            AcknowledgeMutualApproval();
        }

        public Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken token)
        {
            object result = query switch
            {
                GetDirectPeerState => state,
                GetDirectPeerReceivingRoots => ImmutableArray.Create(Root),
                GetDirectPeerConflicts { AgreementId: var scope } when scope == Review.ProposalId =>
                    new DirectPeerConflictPage(ConflictResolved is null ? [Conflict] : [], null),
                GetDirectPeerAudioTrack queryAudio when queryAudio.AgreementId == Review.ProposalId && queryAudio.TrackId == Missing => MediaReview,
                BrowseCatalog browse => new CatalogPage(browse.Category, browse.Filter, browse.Sort, 1,
                    [new(Present, "Already here", [Present], Availability: TrackAvailability.Downloaded),
                     new(Missing, "Track to sync", [Missing], Availability: state.Transfers.Any(item => item.TrackId == Missing &&
                         item.Status == DirectPeerAudioStatus.Available) ? TrackAvailability.Downloaded : TrackAvailability.Unavailable)]),
                _ => throw new InvalidOperationException($"Unexpected query {query.GetType().Name}.")
            };
            return Task.FromResult<Outcome<TResult>>(new Outcome<TResult>.Success((TResult)result));
        }

        public async Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> request, CommandContext context, CancellationToken token)
        {
            if (request is DecideDirectPeerProposal decision)
            {
                Submitted.SetResult(decision);
                return (Outcome<TResult>)(object)await Decision.Task.WaitAsync(token);
            }
            object result = request switch
            {
                NavigateWorkspace navigation => Shell = Shell with { Route = navigation.Route, Revision = Shell.Revision + 1 },
                SetPeerDiscoveryEnabled { Enabled: true, ExpectedPreferenceRevision: 0 } => EnableDiscovery(),
                CreateDirectPeerProposal proposal => Offer(proposal),
                StartDirectPeerSync start => BeginBaseline(start, context.OperationId),
                ResolveDirectPeerConflict resolve => Resolve(resolve, context.OperationId),
                RequestDirectPeerAudio audioRequest => QueueAudio(audioRequest, context.OperationId),
                _ => throw new InvalidOperationException($"Unexpected command {request.GetType().Name}.")
            };
            return new Outcome<TResult>.Success((TResult)result);
        }

        private DirectPeerDiscoveryState EnableDiscovery()
        {
            DiscoveryEnabled = true;
            state = state with { LocalIdentity = local, Discovery = new(true, true, 1, 2, [First, Second]) };
            return state.Discovery;
        }

        private DirectPeerProposalReview Offer(CreateDirectPeerProposal request)
        {
            Offered = request;
            state = state with { Proposals = [Review] };
            return Review;
        }

        private DirectPeerSyncAdmission BeginBaseline(StartDirectPeerSync request, Guid operation)
        {
            Started = request;
            var agreement = Assert.Single(state.Agreements) with { LocalCatalogId = request.LocalCatalogId, SyncStage = DirectPeerSyncStage.Admitted };
            state = state with { Agreements = [agreement] };
            return new(operation, request.LocalCatalogId, DirectPeerSyncStage.Admitted);
        }

        internal void CompleteBaseline() => state = state with { Agreements = [Assert.Single(state.Agreements) with
            { SnapshotId = Guid.NewGuid(), SyncStage = DirectPeerSyncStage.Incremental, BaselinePeerConfirmed = true }] };

        private DirectPeerVersion Version(Guid origin, string title) => new(new(origin, Guid.NewGuid()), new(false, [.. JsonSerializer.SerializeToUtf8Bytes(
            new CatalogFeedChange(CatalogEntityKind.Track, CatalogEntityOperation.Upsert, Missing,
                new ReplicaTrack(title, "track.flac", null, null, null, null, null, null, null, 4, null, false, null, false, null)))]));

        private DirectPeerResolutionReceipt Resolve(ResolveDirectPeerConflict request, Guid operation)
        {
            ConflictResolved = request;
            state = state with { Agreements = [Assert.Single(state.Agreements) with { OpenConflicts = 0 }] };
            return new(operation, new(local.InstanceId, operation), null);
        }

        private DirectPeerAudioAdmission QueueAudio(RequestDirectPeerAudio request, Guid operation)
        {
            AudioRequested = request;
            TransferId = operation;
            var admitted = new DirectPeerAudioAdmission(request.AgreementId, request.TrackId, operation, DirectPeerAudioStatus.Queued, 0, null, null);
            state = state with { Transfers = [admitted] };
            return admitted;
        }

        internal void CompleteAudio() => state = state with { Transfers = [Assert.Single(state.Transfers) with
            { Status = DirectPeerAudioStatus.Available, TotalBytes = 1024, VerifiedBytes = 1024, ContentDigest = new string('F', 64) }] };
    }
}
