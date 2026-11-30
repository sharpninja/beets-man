using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Presentation;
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

        private Outcome<DirectPeerProposalReview> CreateProposal(CreateDirectPeerProposal command)
        {
            CreatedProposal = command;
            return new Outcome<DirectPeerProposalReview>.Success(original);
        }

        private Outcome<DirectPeerReceivingRoot> ApproveRoot()
        {
            rootApproved = true;
            return new Outcome<DirectPeerReceivingRoot>.Success(Root);
        }
    }
}
