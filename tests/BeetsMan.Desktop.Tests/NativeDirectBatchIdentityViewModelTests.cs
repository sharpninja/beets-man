using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using Xunit;
using Fixture = BeetsMan.Desktop.Tests.NativeDirectBatchIdentityMockTests.Fixture;

namespace BeetsMan.Desktop.Tests;

public sealed class NativeDirectBatchIdentityViewModelTests
{
    [Fact]
    public async Task ToolkitCommandsKeepLogicalLibraryAndFenceAnEarlierAgreement()
    {
        var dispatcher = new BatchDispatcher();
        var services = new PresentationServices(dispatcher, new InlineScheduler());
        using var batch = new LibraryBatchViewModel(services, Guid.NewGuid(), Fixture.Library);
        using var host = new HostLibraryViewModel(services, Guid.NewGuid(), Fixture.Library);
        var modeNotifications = new List<(LibraryBatchMode, DirectPeerCatalogTarget?)>();
        services.BatchModeChanged += (mode, target) => modeNotifications.Add((mode, target));

        batch.SelectCatalog(Fixture.First, Fixture.Library);
        await batch.LoadCommand.ExecuteAsync(null);
        var firstMode = batch.Mode;
        var modeTarget = dispatcher.ModeTarget;
        await OpenApprovalAsync(batch);
        await batch.CommitCommand.ExecuteAsync(true);
        var acceptedCommit = batch.LastCommit;
        var operation = dispatcher.CommitOperation;
        Assert.NotEqual(Guid.Empty, operation);

        batch.SelectCatalog(null);
        batch.SelectCatalog(Fixture.First, Fixture.Library);
        dispatcher.Mode = Fixture.FirstMode;
        await batch.LoadCommand.ExecuteAsync(null);
        await OpenApprovalAsync(batch);
        dispatcher.DelayedMode = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateMode = batch.LoadCommand.ExecuteAsync(null);
        dispatcher.DelayedCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateCommit = batch.CommitCommand.ExecuteAsync(true);
        Assert.False(lateMode.IsCompleted);
        Assert.False(lateCommit.IsCompleted);
        var commitTarget = dispatcher.CommitTarget;
        Assert.Equal(Fixture.First, dispatcher.ModeTarget);
        var delayedMode = dispatcher.DelayedMode;
        var delayedCommit = dispatcher.DelayedCommit;
        dispatcher.DelayedMode = null;
        dispatcher.DelayedCommit = null;

        batch.SelectCatalog(Fixture.Second, Fixture.Library);
        dispatcher.Mode = Fixture.SecondMode;
        await batch.LoadAsync(CancellationToken.None);
        Assert.Equal(Fixture.Second, dispatcher.ModeTarget);
        delayedMode.SetResult(Fixture.FirstMode with { Revision = Fixture.FirstMode.Revision + 1 });
        await lateMode;
        delayedCommit.SetResult(Fixture.FirstCommit with { OperationId = dispatcher.CommitOperation });
        await lateCommit;

        Fixture.Verify(new(firstMode, acceptedCommit, modeTarget, commitTarget, batch.Mode, batch.LastCommit,
            modeNotifications.Count(item => item.Item2 is null)), operation);
        Assert.Null(batch.Review);
        Assert.Null(host.BatchMode);
        Assert.Contains((Fixture.FirstMode, Fixture.First), modeNotifications);
        Assert.Single(modeNotifications, item => item.Item2 == Fixture.Second);
    }

    [Fact]
    public async Task NativeRejectsAgreementAsLibraryWhileOrdinaryAndLegacyStillProject()
    {
        var wrongLibraryMode = Fixture.FirstMode with { LibraryId = Fixture.First.AgreementId };
        var dispatcher = new BatchDispatcher { Mode = wrongLibraryMode };
        var services = new PresentationServices(dispatcher, new InlineScheduler());
        using var batch = new LibraryBatchViewModel(services, Guid.NewGuid(), Fixture.Library);
        using var host = new HostLibraryViewModel(services, Guid.NewGuid(), Fixture.Library);

        batch.SelectCatalog(Fixture.First, Fixture.Library);
        await batch.LoadCommand.ExecuteAsync(null);
        Assert.Null(batch.Mode);
        dispatcher.Mode = Fixture.FirstMode;
        await batch.LoadCommand.ExecuteAsync(null);
        await OpenApprovalAsync(batch);
        dispatcher.Commit = Fixture.FirstCommit with { LibraryId = Fixture.First.AgreementId };
        await batch.CommitCommand.ExecuteAsync(true);
        Assert.Null(batch.LastCommit);
        Assert.NotNull(batch.Review);

        batch.SelectCatalog(Fixture.First);
        dispatcher.Mode = wrongLibraryMode;
        await batch.LoadCommand.ExecuteAsync(null);
        Assert.Equal(wrongLibraryMode, batch.Mode);
        Assert.Null(host.BatchMode);

        batch.SelectCatalog(null);
        dispatcher.Mode = Fixture.FirstMode;
        await batch.LoadCommand.ExecuteAsync(null);
        Assert.Equal(Fixture.FirstMode, batch.Mode);
        Assert.Equal(Fixture.FirstMode, host.BatchMode);
        Assert.Null(dispatcher.ModeTarget);
    }

    private static async Task OpenApprovalAsync(LibraryBatchViewModel batch)
    {
        Assert.True(batch.OpenReviewCommand.CanExecute(null));
        await batch.OpenReviewCommand.ExecuteAsync(null);
        Assert.True(batch.CommitCommand.CanExecute(true));
    }

    private sealed class BatchDispatcher : IRequestDispatcher
    {
        private static readonly Guid ReviewId = Guid.Parse("60000000-0000-0000-0000-000000000001");
        private static readonly LibraryBatchReview Review = new(Fixture.FirstVersion, ReviewId,
            [new(Fixture.Operation, 1, new LibraryBatchChange.Favorite(Fixture.Library, 7, false, true))]);

        internal LibraryBatchMode Mode { get; set; } = Fixture.FirstMode;
        internal LibraryBatchCommitReceipt Commit { get; set; } = Fixture.FirstCommit;
        internal TaskCompletionSource<LibraryBatchMode>? DelayedMode { get; set; }
        internal TaskCompletionSource<LibraryBatchCommitReceipt>? DelayedCommit { get; set; }
        internal DirectPeerCatalogTarget? ModeTarget { get; private set; }
        internal DirectPeerCatalogTarget? CommitTarget { get; private set; }
        internal Guid CommitOperation { get; private set; }

        public async Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken cancellationToken)
        {
            if (query is GetLibraryBatchReview)
            {
                Assert.Equal(Fixture.First, context.DirectCatalog);
                return Success<TResult>(Review);
            }
            Assert.IsType<GetLibraryBatchMode>(query);
            ModeTarget = context.DirectCatalog;
            return Success<TResult>(DelayedMode is { } delayed ? await delayed.Task : Mode);
        }

        public async Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken cancellationToken)
        {
            var commit = Assert.IsType<CommitLibraryBatch>(command);
            Assert.Equal(new(Fixture.FirstVersion, ReviewId), commit.Approval);
            CommitTarget = context.Request.DirectCatalog;
            CommitOperation = context.OperationId;
            return Success<TResult>(DelayedCommit is { } delayed ? await delayed.Task : Commit with { OperationId = context.OperationId });
        }

        private static Outcome<TResult> Success<TResult>(object payload) => new Outcome<TResult>.Success((TResult)payload);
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
