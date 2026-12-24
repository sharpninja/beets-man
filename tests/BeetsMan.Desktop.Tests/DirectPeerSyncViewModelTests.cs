using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Desktop.Tests.DirectPeerPresentationAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds the qualified direct Sync assertions to Toolkit commands and scheduled ViewModel results.</summary>
/// <remarks>2026-11-30: Exercise concrete requests, result projection, and logical wait for TEST-PEERSYNC-001 and TEST-DISPATCH-001.</remarks>
public sealed class DirectPeerSyncViewModelTests
{
    [Fact]
    public async Task DirectSyncCommandsRetainTheExactReview()
    {
        var app = new PeerDispatcher();
        using var model = new DirectPeerSyncViewModel(new(app, new InlineScheduler(), app.Origin), Guid.NewGuid(), app.Library);
        await model.RefreshCommand.ExecuteAsync(null);
        await model.SetDiscoveryCommand.ExecuteAsync(true);
        var offer = new CreateDirectPeerProposal(app.Candidate.Id, app.Candidate.Revision, app.Terms);
        Assert.False(model.CreateProposalCommand.CanExecute(offer with { ExpectedCandidateRevision = offer.ExpectedCandidateRevision - 1 }));
        await model.CreateProposalCommand.ExecuteAsync(offer);
        var original = Assert.IsType<DirectPeerProposalReview>(model.ReviewedProposal);
        var refreshed = original with { Revision = original.Revision + 1, RemotelyApproved = true };
        app.State = app.State with { Proposals = [refreshed] };
        await model.RefreshCommand.ExecuteAsync(null);
        var wrongFingerprint = !model.DecideProposalCommand.CanExecute(new DirectPeerProposalChoice(true, "wrong"));
        var originalConsent = new DirectPeerProposalChoice(true, original.Fingerprint);
        app.Decision = Resolved<DirectPeerProposalDecision>(new Outcome<DirectPeerProposalDecision>.Conflict("direct-peer-proposal-changed", refreshed.Revision));
        await model.DecideProposalCommand.ExecuteAsync(originalConsent);
        Assert.Equal("direct-peer-proposal-changed", model.Failure?.Code);
        Assert.Equal(original, model.ReviewedProposal);
        Assert.Equal(new DecideDirectPeerProposal(original.ProposalId, original.Revision, original.TermsDigest, true, original.Fingerprint),
            Assert.IsType<DecideDirectPeerProposal>(app.LastCommand));

        model.ReviewProposalCommand.Execute(refreshed);
        var stale = new TaskCompletionSource<Outcome<DirectPeerState>>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.NextState = stale.Task;
        var oldRead = model.RefreshCommand.ExecuteAsync(null);
        var finishDecision = new TaskCompletionSource<Outcome<DirectPeerProposalDecision>>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Decision = finishDecision.Task;
        var submitting = model.DecideProposalCommand.ExecuteAsync(new DirectPeerProposalChoice(true, refreshed.Fingerprint));
        var waiting = model.IsInteractionBlocked && model.IsWriting && !model.ReviewProposalCommand.CanExecute(null);
        var acknowledged = refreshed with { Revision = refreshed.Revision + 1, LocallyApproved = true, RemotelyApproved = false };
        finishDecision.SetResult(new Outcome<DirectPeerProposalDecision>.Success(new(acknowledged, null)));
        await submitting;
        var released = !model.IsInteractionBlocked && !model.IsWriting;
        var localOnly = model.LastDecision?.Review.Status;
        stale.SetResult(new Outcome<DirectPeerState>.Success(app.State));
        await oldRead;
        var fenced = model.State?.Proposals.Single().LocallyApproved == true;
        var decision = Assert.IsType<DecideDirectPeerProposal>(app.LastCommand);

        app.State = app.State with
        {
            Proposals = [acknowledged with { Status = DirectPeerProposalStatus.Accepted, RemotelyApproved = true }],
            Agreements = [app.ApprovedAgreement]
        };
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectAgreementCommand.Execute(app.ApprovedAgreement.AgreementId);
        var couldNotSelectWhilePending = !model.SelectCatalogCommand.CanExecute(app.ApprovedAgreement.AgreementId);
        await model.ApproveReceivingRootCommand.ExecuteAsync(app.Root.AbsolutePath);
        var requestedStart = new StartDirectPeerSync(app.ApprovedAgreement.AgreementId, app.ApprovedAgreement.Revision, app.Library,
            DirectPeerCatalogChoice.UseSourceCatalog, app.Root.Id);
        Assert.False(model.StartSyncCommand.CanExecute(requestedStart with { ReceivingRootId = Guid.NewGuid() }));
        Assert.False(model.StartSyncCommand.CanExecute(requestedStart with { ReceivingRootId = null }));
        await model.StartSyncCommand.ExecuteAsync(requestedStart);
        var acceptedStart = model.LastSyncAdmission is { } start && start.JobId == app.LastOperation && start.LocalCatalogId == app.Library &&
            model.SelectedAgreement?.SyncStage == DirectPeerSyncStage.Admitted && !model.IsInteractionBlocked;
        Assert.Equal(requestedStart, Assert.IsType<StartDirectPeerSync>(app.LastCommand));

        app.State = app.State with { Agreements = [app.ActivatedAgreement], Discovery = app.State.Discovery with { IsRunning = false } };
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectCatalogCommand.Execute(app.ActivatedAgreement.AgreementId);
        var selection = new DirectPeerCatalogTarget(app.ActivatedAgreement.AgreementId, app.Library);
        var scoped = couldNotSelectWhilePending && model.SelectedCatalog == selection && !model.SelectCatalogCommand.CanExecute(Guid.NewGuid());
        await model.LoadConflictsCommand.ExecuteAsync(null);
        var reviewed = Assert.Single(model.Conflicts!.Conflicts);
        await model.ResolveConflictCommand.ExecuteAsync(new DirectPeerConflictChoice(reviewed, new DirectPeerResolution.Keep(reviewed.Heads[0].Id)));
        var resolve = Assert.IsType<ResolveDirectPeerConflict>(app.LastCommand);
        var heads = resolve.AgreementId == selection.AgreementId && resolve.ConflictId == reviewed.Id &&
            resolve.ExpectedRevision == reviewed.Revision && resolve.ReviewedHeads.SequenceEqual(reviewed.Heads.Select(head => head.Id)) &&
            model.LastResolution is not null;

        await model.ReviewAudioTrackCommand.ExecuteAsync(app.Audio.TrackId);
        Assert.Equal(app.Audio, model.AudioReview);
        await model.RequestAudioCommand.ExecuteAsync(null);
        var audio = Assert.IsType<RequestDirectPeerAudio>(app.LastCommand);
        var queued = model.LastAudioAdmission?.Status == DirectPeerAudioStatus.Queued && model.LastAudioAdmission.TransferId == app.LastOperation &&
            !model.IsInteractionBlocked;
        await model.RevokeAgreementCommand.ExecuteAsync(model.SelectedAgreement);
        var revoke = Assert.IsType<RevokeDirectPeerAgreement>(app.LastCommand);

        Verify(new(app.DiscoveryRequest!.ExpectedPreferenceRevision, app.CreatedProposal == offer,
            decision == new DecideDirectPeerProposal(refreshed.ProposalId, refreshed.Revision, refreshed.TermsDigest, true, refreshed.Fingerprint),
            wrongFingerprint, localOnly, waiting, released, fenced, acceptedStart, scoped, heads,
            audio == new RequestDirectPeerAudio(app.Audio.AgreementId, app.Audio.AgreementRevision, app.Audio.TrackId, app.Audio.MediaVersion), queued,
            revoke == new RevokeDirectPeerAgreement(app.ActivatedAgreement.AgreementId, app.ActivatedAgreement.Revision),
            model.SelectedAgreement?.IsRevoked == true && model.SelectedCatalog == selection && model.SelectCatalogCommand.CanExecute(selection.AgreementId)));
    }

    [Fact]
    public async Task ChangingAgreementDiscardsAnInFlightAudioReview()
    {
        var app = new PeerDispatcher();
        using var model = new DirectPeerSyncViewModel(new(app, new InlineScheduler(), app.Origin), Guid.NewGuid(), app.Library);
        app.State = app.State with { Agreements = [app.ActivatedAgreement] };
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectAgreementCommand.Execute(app.ActivatedAgreement.AgreementId);
        var review = new TaskCompletionSource<Outcome<DirectPeerAudioTrackReview>>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.NextAudio = review.Task;
        var read = model.ReviewAudioTrackCommand.ExecuteAsync(app.Audio.TrackId);
        model.SelectAgreementCommand.Execute(null);
        model.SelectAgreementCommand.Execute(app.ActivatedAgreement.AgreementId);
        review.SetResult(new Outcome<DirectPeerAudioTrackReview>.Success(app.Audio));
        await read;
        Assert.Null(model.AudioReview);
        Assert.False(model.RequestAudioCommand.CanExecute(null));
    }

    private static Task<Outcome<T>> Resolved<T>(Outcome<T> value) => Task.FromResult(value);

    /// <summary>Uses the chosen native database for a complete offer and opens published metadata during pending audio.</summary>
    [Fact]
    public async Task NativeEnrollmentUsesTheLocalCatalogAndMakesPublishedMetadataSelectable()
    {
        var app = new PeerDispatcher();
        var sourceCatalog = Guid.NewGuid();
        using var model = new DirectPeerSyncViewModel(new(app, new InlineScheduler(), app.Origin), Guid.NewGuid(), app.Library, () => sourceCatalog);
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(sourceCatalog, model.NativeSourceCatalogId);
        await model.SetDiscoveryCommand.ExecuteAsync(true);
        var complete = app.Terms with
        {
            RecordKinds = DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist | DirectPeerRecordKinds.Favorite |
                DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1
        };
        var offer = new CreateDirectPeerProposal(app.Candidate.Id, app.Candidate.Revision, complete);
        Assert.False(model.CreateProposalCommand.CanExecute(offer with { Terms = app.Terms }));
        Assert.True(model.CreateProposalCommand.CanExecute(offer));
        await model.CreateProposalCommand.ExecuteAsync(offer);
        Assert.Equal(complete, model.ReviewedProposal?.Terms);

        var agreement = app.ApprovedAgreement with { Terms = complete };
        app.State = app.State with { Agreements = [agreement] };
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectAgreementCommand.Execute(agreement.AgreementId);
        var start = new StartDirectPeerSync(agreement.AgreementId, agreement.Revision, sourceCatalog, DirectPeerCatalogChoice.UseSourceCatalog, null);
        Assert.False(model.StartSyncCommand.CanExecute(start with { LocalCatalogId = app.Library }));
        Assert.True(model.StartSyncCommand.CanExecute(start));
        await model.StartSyncCommand.ExecuteAsync(start);
        Assert.Equal(start, app.LastCommand);

        var snapshot = Guid.NewGuid();
        app.State = app.State with
        {
            Agreements = [agreement with
            {
                LocalCatalogId = sourceCatalog,
                SnapshotId = snapshot,
                SyncStage = DirectPeerSyncStage.VerifiedBaseline,
                NativeReplica = new(sourceCatalog, snapshot, DirectPeerSyncStage.VerifiedBaseline, true, false, 8, 0, 4)
            }]
        };
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.True(model.SelectCatalogCommand.CanExecute(agreement.AgreementId));
        model.SelectCatalogCommand.Execute(agreement.AgreementId);
        Assert.Equal(new DirectPeerCatalogTarget(agreement.AgreementId, sourceCatalog), model.SelectedCatalog);
    }

    /// <summary>Routes the approved Direct comparison to the exact reviewed native group and projects its durable outcome.</summary>
    [Fact]
    public async Task NativeConflictCommandsRetainAuthorCompetitionAndRequireTheFreshPeerChoice()
    {
        var app = new PeerDispatcher();
        using var model = new DirectPeerSyncViewModel(new(app, new InlineScheduler(), app.Origin), Guid.NewGuid(), app.Library);
        var agreement = app.ActivatedAgreement with
        {
            Terms = app.Terms with { RecordKinds = app.Terms.RecordKinds | DirectPeerRecordKinds.CompleteNativeReplicaV1 }
        };
        app.State = app.State with { Agreements = [agreement] };
        var target = new DirectPeerCatalogTarget(agreement.AgreementId, agreement.LocalCatalogId!.Value);
        var digest = new string('A', 64);
        var scope = new DirectNativeEditScope(app.Library, agreement.AgreementId, agreement.SnapshotId!.Value, agreement.Peer.InstanceId,
            app.State.LocalIdentity!.InstanceId, agreement.Revision, digest);
        var token = new DirectNativeAppRecordConflictToken(scope, target.LocalCatalogId, Guid.NewGuid(), 3, 4, digest, digest);
        var id = Guid.NewGuid();
        var local = new DirectNativeAppRecordEdition(CatalogEntityKind.Favorite, id, 7, null,
            new(CatalogEntityKind.Favorite, CatalogEntityOperation.Upsert, id, new ReplicaFavorite(app.Audio.TrackId)));
        var peer = local with { OwnerRevision = 4, Listener = new(CatalogEntityKind.Favorite, CatalogEntityOperation.Delete, id) };
        var conflict = new DirectNativeAppRecordConflict(token, CatalogEntityKind.Favorite, id, [local], [peer], true);
        app.NativeAppConflicts = [conflict];

        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectAgreementCommand.Execute(agreement.AgreementId);
        await model.LoadConflictsCommand.ExecuteAsync(null);
        Assert.Equal(conflict, Assert.Single(model.NativeAppRecordConflicts));
        Assert.Null(model.Conflicts);
        var localChoice = new DirectNativeConflictDecision(new DirectNativeConflictReview.AppRecords(conflict), DirectNativeMetadataChoice.KeepLocal);
        await model.ResolveNativeConflictCommand.ExecuteAsync(localChoice);
        Assert.Equal(new ResolveDirectNativeAppRecordConflict(target, token, DirectNativeMetadataChoice.KeepLocal), app.LastCommand);
        Assert.True(model.NativeConflictFeedback?.AwaitingPeer);
        Assert.False(model.ResolveNativeConflictCommand.CanExecute(localChoice));

        var fresher = conflict with
        {
            Token = token with { AuthorCompetitionSha256 = new string('B', 64) },
            ReviewState = DirectNativeConflictReviewState.AuthorCompeting,
            AuthorCompetition = [peer with { OwnerRevision = 5 }]
        };
        app.NativeAppConflicts = [fresher];
        await model.RefreshInBackgroundAsync(CancellationToken.None);
        Assert.Equal(fresher, Assert.Single(model.NativeAppRecordConflicts));
        var freshReview = new DirectNativeConflictReview.AppRecords(fresher);
        Assert.False(model.ResolveNativeConflictCommand.CanExecute(localChoice with { Choice = DirectNativeMetadataChoice.KeepPeer }));
        Assert.False(model.ResolveNativeConflictCommand.CanExecute(new DirectNativeConflictDecision(freshReview, DirectNativeMetadataChoice.KeepLocal)));
        var peerChoice = new DirectNativeConflictDecision(freshReview, DirectNativeMetadataChoice.KeepPeer);
        Assert.True(model.ResolveNativeConflictCommand.CanExecute(peerChoice));
        await model.ResolveNativeConflictCommand.ExecuteAsync(peerChoice);
        Assert.Equal(new ResolveDirectNativeAppRecordConflict(target, fresher.Token, DirectNativeMetadataChoice.KeepPeer), app.LastCommand);
        Assert.False(model.NativeConflictFeedback?.AwaitingPeer);
        Assert.Empty(model.NativeAppRecordConflicts);

        model.SelectAgreementCommand.Execute(null);
        Assert.Null(model.NativeConflictFeedback);
        Assert.False(model.ResolveNativeConflictCommand.CanExecute(peerChoice));
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }

    private sealed class PeerDispatcher : IRequestDispatcher
    {
        private readonly DirectPeerProposalReview original;
        private bool rootApproved;

        internal PeerDispatcher()
        {
            var peer = new DirectPeerIdentity(Guid.NewGuid(), "peer");
            var local = new DirectPeerIdentity(Guid.NewGuid(), "local");
            var agreement = Guid.NewGuid();
            Candidate = new(Guid.NewGuid(), "Adjacent desktop", 3, DateTimeOffset.UnixEpoch.AddDays(100_000));
            Terms = new(Library, local.InstanceId, DirectPeerRecordKinds.Catalog,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator);
            var digest = new string('A', 64);
            original = new(agreement, 7, local, peer, Terms, digest, digest, Candidate.ExpiresAtUtc, DirectPeerProposalStatus.Pending, false, false);
            State = new(new(false, false, 4, 6, []), [], [], []) { LocalIdentity = local };
            ApprovedAgreement = new(agreement, peer, Terms, 9, false, null, null, 0, null, null, [], 0);
            ActivatedAgreement = ApprovedAgreement with { LocalCatalogId = Library, SnapshotId = Guid.NewGuid(), SyncStage = DirectPeerSyncStage.Incremental,
                BaselinePeerConfirmed = true, VerifiedBaselineRows = 5, TotalBaselineRows = 5 };
            Root = new(Guid.NewGuid(), Path.Combine(Path.GetTempPath(), "beets-peer-test"));
            var track = Guid.NewGuid();
            Audio = new(agreement, 9, track, new(peer.InstanceId, Guid.NewGuid()), Root.Id);
            Conflict = new(new string('B', 64), 1, DirectPeerRecordKinds.Catalog, track,
                [new(Audio.MediaVersion, new(false, [1])), new(new(local.InstanceId, Guid.NewGuid()), new(false, [2]))]);
        }

        internal Guid Origin { get; } = Guid.NewGuid();
        internal Guid Library { get; } = Guid.NewGuid();
        internal DirectPeerCandidate Candidate { get; }
        internal DirectPeerTerms Terms { get; }
        internal DirectPeerState State { get; set; }
        internal DirectPeerAgreementProjection ApprovedAgreement { get; }
        internal DirectPeerAgreementProjection ActivatedAgreement { get; }
        internal DirectPeerReceivingRoot Root { get; }
        internal DirectPeerAudioTrackReview Audio { get; }
        internal DirectPeerConflict Conflict { get; }
        internal ImmutableArray<DirectNativeAppRecordConflict> NativeAppConflicts { get; set; } = [];
        internal Task<Outcome<DirectPeerState>>? NextState { get; set; }
        internal Task<Outcome<DirectPeerAudioTrackReview>>? NextAudio { get; set; }
        internal Task<Outcome<DirectPeerProposalDecision>>? Decision { get; set; }
        internal SetPeerDiscoveryEnabled? DiscoveryRequest { get; private set; }
        internal CreateDirectPeerProposal? CreatedProposal { get; private set; }
        internal object? LastCommand { get; private set; }
        internal Guid LastOperation { get; private set; }

        public async Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken cancellationToken)
        {
            Assert.Equal(Origin, context.OriginInstanceId);
            Assert.Null(context.DirectCatalog);
            if (query is GetDirectPeerState && NextState is { } deferred)
            {
                NextState = null;
                return (Outcome<TResult>)(object)await deferred.WaitAsync(cancellationToken);
            }
            if (query is GetDirectPeerAudioTrack && NextAudio is { } audio)
                return (Outcome<TResult>)(object)await audio.WaitAsync(cancellationToken);

            object result = query switch
            {
                GetDirectPeerState => new Outcome<DirectPeerState>.Success(State),
                GetDirectPeerReceivingRoots => new Outcome<ImmutableArray<DirectPeerReceivingRoot>>.Success(rootApproved ? [Root] : []),
                GetDirectPeerConflicts value when value.AgreementId == ApprovedAgreement.AgreementId => new Outcome<DirectPeerConflictPage>.Success(new([Conflict], null)),
                GetDirectNativeMetadataConflicts => new Outcome<ImmutableArray<DirectNativeMetadataConflict>>.Success([]),
                GetDirectNativeAppRecordConflicts => new Outcome<ImmutableArray<DirectNativeAppRecordConflict>>.Success(NativeAppConflicts),
                GetDirectNativeRatingConflicts => new Outcome<ImmutableArray<DirectNativeRatingConflict>>.Success([]),
                GetDirectPeerAudioTrack value when value.AgreementId == Audio.AgreementId && value.TrackId == Audio.TrackId =>
                    new Outcome<DirectPeerAudioTrackReview>.Success(Audio),
                _ => throw new InvalidOperationException($"Unexpected query {query.GetType().Name}.")
            };
            return (Outcome<TResult>)result;
        }

        public async Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken cancellationToken)
        {
            LastCommand = command;
            LastOperation = context.OperationId;
            if (command is DecideDirectPeerProposal && Decision is { } decision)
                return (Outcome<TResult>)(object)await decision.WaitAsync(cancellationToken);

            object result = command switch
            {
                SetPeerDiscoveryEnabled value => SetDiscovery(value),
                CreateDirectPeerProposal value => CreateProposal(value),
                ApproveDirectPeerReceivingRoot value when value.AbsolutePath == Root.AbsolutePath => ApproveRoot(),
                StartDirectPeerSync value => new Outcome<DirectPeerSyncAdmission>.Success(new(context.OperationId, value.LocalCatalogId, DirectPeerSyncStage.Admitted)),
                ResolveDirectPeerConflict => new Outcome<DirectPeerResolutionReceipt>.Success(new(context.OperationId, Audio.MediaVersion, null)),
                ResolveDirectNativeAppRecordConflict value => ResolveNative(value, context.OperationId),
                RequestDirectPeerAudio value => new Outcome<DirectPeerAudioAdmission>.Success(new(value.AgreementId, value.TrackId,
                    context.OperationId, DirectPeerAudioStatus.Queued, 0, null, null)),
                RevokeDirectPeerAgreement value => new Outcome<DirectPeerRevocationReceipt>.Success(new(value.AgreementId, value.ExpectedRevision + 1, true)),
                _ => throw new InvalidOperationException($"Unexpected command {command.GetType().Name}.")
            };
            return (Outcome<TResult>)result;
        }

        private Outcome<DirectPeerDiscoveryState> SetDiscovery(SetPeerDiscoveryEnabled command)
        {
            DiscoveryRequest = command;
            State = State with { Discovery = new(command.Enabled, command.Enabled, command.ExpectedPreferenceRevision + 1, 8, [Candidate]) };
            return new Outcome<DirectPeerDiscoveryState>.Success(State.Discovery);
        }

        private Outcome<DirectNativeAppRecordResolutionReceipt> ResolveNative(ResolveDirectNativeAppRecordConflict command, Guid operation)
        {
            var current = Assert.Single(NativeAppConflicts);
            Assert.Equal(current.Token, command.Expected);
            var awaiting = command.Choice == DirectNativeMetadataChoice.KeepLocal;
            NativeAppConflicts = awaiting ? [current with { ReviewState = DirectNativeConflictReviewState.AwaitingAuthor }] : [];
            return new Outcome<DirectNativeAppRecordResolutionReceipt>.Success(new(operation, command.Expected, command.Choice,
                awaiting ? DirectNativeAppRecordResolutionState.AwaitingAuthor : DirectNativeAppRecordResolutionState.PeerApplied));
        }

        private Outcome<DirectPeerProposalReview> CreateProposal(CreateDirectPeerProposal command)
        {
            CreatedProposal = command;
            return new Outcome<DirectPeerProposalReview>.Success(original with { Terms = command.Terms });
        }

        private Outcome<DirectPeerReceivingRoot> ApproveRoot()
        {
            rootApproved = true;
            return new Outcome<DirectPeerReceivingRoot>.Success(Root);
        }
    }
}
