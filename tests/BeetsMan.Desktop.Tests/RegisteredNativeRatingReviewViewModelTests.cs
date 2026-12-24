using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds the durable Registered rating review to the selected projection and its Toolkit commands.</summary>
public sealed class RegisteredNativeRatingReviewViewModelTests
{
    [Fact]
    public async Task SelectionAndExplicitDeferralProtectTheReviewedChoice()
    {
        var fixture = new RatingFixture();
        using var shell = fixture.CreateShell();
        using var model = fixture.CreateReplica(shell);
        await model.RefreshStatusCommand.ExecuteAsync(null);
        Assert.Equal(0, fixture.ReviewReads);
        fixture.Select();
        await model.RefreshStatusCommand.ExecuteAsync(null);
        Assert.Equal(fixture.Review, model.RegisteredRatingReview);
        var reviewed = fixture.Decide(RegisteredNativeAppConflictChoice.KeepLocal);
        Assert.False(model.ResolveRegisteredRatingCommand.CanExecute(reviewed));
        model.OpenRegisteredRatingReviewCommand.Execute(null);
        Assert.True(model.ResolveRegisteredRatingCommand.CanExecute(reviewed));
        model.DeferRegisteredRatingReviewCommand.Execute(null);
        Assert.Equal(fixture.Review, model.RegisteredRatingReview);
        Assert.False(model.ResolveRegisteredRatingCommand.CanExecute(reviewed));
        model.OpenRegisteredRatingReviewCommand.Execute(null);
        fixture.Select(Guid.NewGuid());
        await model.ResolveRegisteredRatingCommand.ExecuteAsync(reviewed);
        Assert.Equal(0, fixture.Resolutions);
        Assert.False(model.ResolveRegisteredRatingCommand.CanExecute(reviewed));
        await model.RefreshStatusCommand.ExecuteAsync(null);
        Assert.Null(model.RegisteredRatingReview);
    }

    [Fact]
    public async Task RetryUsesDurableAwaitingDecisionInsteadOfOfferingNewChoice()
    {
        var fixture = new RatingFixture();
        using var shell = fixture.CreateShell();
        using var model = fixture.CreateReplica(shell);
        fixture.Select();
        await model.RefreshStatusCommand.ExecuteAsync(null);
        model.OpenRegisteredRatingReviewCommand.Execute(null);
        var choice = fixture.Decide(RegisteredNativeAppConflictChoice.KeepHost);
        var write = model.ResolveRegisteredRatingCommand.ExecuteAsync(choice);
        Assert.True(model.IsInteractionBlocked);
        Assert.False(model.ResolveRegisteredRatingCommand.CanExecute(choice));
        fixture.LoseReply();
        await write;
        Assert.False(model.IsInteractionBlocked);
        var awaiting = Assert.IsType<RegisteredNativeRatingConflictReview>(model.RegisteredRatingReview);
        Assert.True(awaiting.IsAwaitingHost);
        Assert.False(model.ResolveRegisteredRatingCommand.CanExecute(fixture.Decide(RegisteredNativeAppConflictChoice.KeepLocal)));
        Assert.True(model.RetryRegisteredRatingCommand.CanExecute(awaiting));
        var replaced = awaiting with { PreparedDecision = awaiting.PreparedDecision! with { OperationId = Guid.NewGuid() } };
        await model.RetryRegisteredRatingCommand.ExecuteAsync(replaced);
        Assert.Equal(1, fixture.Resolutions);
        fixture.Select(Guid.NewGuid());
        await model.RetryRegisteredRatingCommand.ExecuteAsync(awaiting);
        Assert.Equal(1, fixture.Resolutions);
        fixture.Select();
        await model.RetryRegisteredRatingCommand.ExecuteAsync(awaiting);
        Assert.Null(model.RegisteredRatingReview);
        Assert.Equal(2, fixture.Resolutions);
    }

    private sealed class RatingFixture : IQueryHandler<GetReplicationStatus, ReplicationState>,
        IQueryHandler<GetRegisteredNativeRatingConflict, RegisteredNativeRatingConflictReview?>,
        ICommandHandler<ResolveRegisteredNativeRatingConflict, RegisteredNativeRatingSettlement>
    {
        private readonly Guid library = Guid.NewGuid();
        private readonly Guid origin = Guid.NewGuid();
        private readonly ShellState shell;
        private readonly PresentationServices services;
        private readonly TaskCompletionSource<Outcome<RegisteredNativeRatingSettlement>> resolve = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly RegisteredNativeRatingConflictReview review;
        private (Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)? selection;
        private readonly ReplicationState state;
        private Guid operation;

        internal RatingFixture()
        {
            var id = Guid.NewGuid();
            var scope = new RegisteredNativeEditAccess(new(library, Guid.NewGuid(), 4, new string('a', 64)), Guid.NewGuid(), Guid.NewGuid(), 43,
                new string('b', 64), new string('c', 64));
            var local = new RegisteredNativeRatingOwner(new(null, 12), 12);
            var track = Guid.NewGuid();
            var hostId = Guid.NewGuid();
            var authored = new NativeRatingDelivery(1, new(library, scope.Enrollment.AgreementId, origin, Guid.NewGuid()),
                scope.LocalCatalogId, scope.SnapshotId, hostId, track, 1, scope.Enrollment.AgreementRevision, scope.Enrollment.ScopeDigest, null, local.Accepted!);
            var original = new RegisteredNativeRatingConflictReference(track, authored, null);
            review = new(original, new(null, 10), local, new(original, hostId, 43, new(new(4, 12), 12)), scope);
            Review = review;
            shell = new(id, 0, new(Workspace.Sync), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            state = new(library, origin, 1, 43, 1, false, []);
            var dispatch = new RequestDispatcher.Builder().RegisterQuery<GetReplicationStatus, ReplicationState>(this)
                .RegisterQuery<GetRegisteredNativeRatingConflict, RegisteredNativeRatingConflictReview?>(this)
                .RegisterCommand<ResolveRegisteredNativeRatingConflict, RegisteredNativeRatingSettlement>(this).Build();
            services = new(dispatch, new InlineScheduler(), origin);
        }

        internal RegisteredNativeRatingConflictReview? Review { get; private set; }
        internal int ReviewReads { get; private set; }
        internal int Resolutions { get; private set; }

        internal ShellViewModel CreateShell() => new(services, shell.WindowId, shell);
        internal ReplicaViewModel CreateReplica(ShellViewModel owner) => new(services, Guid.NewGuid(), library, origin, owner, () => selection);
        internal ResolveRegisteredNativeRatingConflict Decide(RegisteredNativeAppConflictChoice choice) => new(Review!, choice);
        internal void Select(Guid? snapshot = null) => selection = (review.Scope.Enrollment.AgreementId, snapshot ?? review.Scope.SnapshotId, review.Scope.LocalCatalogId);
        internal void LoseReply()
        {
            Review = review with { IsAwaitingHost = true, PreparedDecision = new(operation, RegisteredNativeAppConflictChoice.KeepHost) };
            resolve.SetResult(new Outcome<RegisteredNativeRatingSettlement>.DependencyFailure("registered-rating-reply-lost", true));
        }

        public Task<Outcome<ReplicationState>> HandleAsync(GetReplicationStatus query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<ReplicationState>>(new Outcome<ReplicationState>.Success(state));

        public Task<Outcome<RegisteredNativeRatingConflictReview?>> HandleAsync(GetRegisteredNativeRatingConflict query, RequestContext context, CancellationToken token)
        {
            ReviewReads++;
            return Task.FromResult<Outcome<RegisteredNativeRatingConflictReview?>>(new Outcome<RegisteredNativeRatingConflictReview?>.Success(Review));
        }

        public Task<Outcome<RegisteredNativeRatingSettlement>> HandleAsync(ResolveRegisteredNativeRatingConflict command, CommandContext context, CancellationToken token)
        {
            Assert.Equal(Review, command.Expected);
            Assert.Equal(RegisteredNativeAppConflictChoice.KeepHost, command.Choice);
            if (++Resolutions == 1)
            {
                operation = context.OperationId;
                return resolve.Task;
            }
            Assert.Equal(operation, context.OperationId);
            var submitted = new ResolveRegisteredNativeRatingCompetition(review.Scope, review.Host!, review.Local, operation, command.Choice);
            var settlement = new RegisteredNativeRatingSettlement(new(library, review.Scope.Enrollment.AgreementId, origin, operation),
                RegisteredNativeRatingConflictJson.Fingerprint(submitted), review.Host!.ObservedHostPosition, review.Host.Host);
            Review = null;
            return Task.FromResult<Outcome<RegisteredNativeRatingSettlement>>(new Outcome<RegisteredNativeRatingSettlement>.Success(settlement));
        }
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
}
