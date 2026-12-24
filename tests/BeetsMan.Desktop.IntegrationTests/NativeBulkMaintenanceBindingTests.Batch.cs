using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeBulkMaintenanceBindingTests
{
    /// <summary>Stages both exact native operations without effects and commits them together through the existing batch.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-local and ac-batch-commit, FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
    [Fact]
    public async Task MixedMaintenanceBatchKeepsPrivateEffectsUntilApprovedCommit()
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var copied = NativeBulkMaintenanceScenario.Filtered[0];
        var removed = NativeBulkMaintenanceScenario.Filtered[1];
        var beforeCopy = await owner.HashAsync(copied.Path);
        var beforeRemoved = await owner.HashAsync(removed.Path);
        await owner.EnableBatchAsync();

        var copy = await owner.OpenReviewAsync(NativeMaintenanceAction.Copy, [copied.Id]);
        var remove = await owner.OpenReviewAsync(NativeMaintenanceAction.RemoveCatalog, [removed.Id]);
        Assert.Equal(NativeMaintenanceStatus.Staged, (await owner.ConfirmAsync(copy, Guid.NewGuid(), null)).Status);
        Assert.Equal(NativeMaintenanceStatus.Staged, (await owner.ConfirmAsync(remove, Guid.NewGuid(), null)).Status);
        Assert.False(File.Exists(owner.PathOf(NativeBulkMaintenanceScenario.KeepBothNight)));
        var stagedReadback = await owner.InspectAsync();
        Assert.Contains(stagedReadback.Items, item => item.NativeKey == remove.Items[0].Entity.Before.NativeKey);

        await owner.ReopenAsync();
        var approved = await owner.GetBatchAsync();
        Assert.Equal(2, approved.Entries.Length);
        Assert.Equal([NativeMaintenanceAction.Copy, NativeMaintenanceAction.RemoveCatalog], approved.Entries
            .Select(entry => Assert.IsType<LibraryBatchChange.NativeMaintenance>(entry.Change).Review.Action));
        var receipt = await owner.CommitBatchAsync(approved);
        Assert.Equal(approved.Version, receipt.Version);

        var after = await owner.InspectAsync();
        Assert.Contains(after.Items, item => item.NativeKey == copy.Items[0].Entity.Before.NativeKey && item.RelativeAudioPath == copied.Path);
        Assert.DoesNotContain(after.Items, item => item.NativeKey == remove.Items[0].Entity.Before.NativeKey);
        Assert.Equal(beforeCopy, await owner.HashAsync(copied.Path));
        Assert.Equal(beforeCopy, await owner.HashAsync(NativeBulkMaintenanceScenario.KeepBothNight));
        Assert.Equal(beforeRemoved, await owner.HashAsync(removed.Path));
    }

    /// <summary>Reverts a staged physical deletion without consuming another operation or changing either durable owner.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-revert and FR-NATIVELIBRARY-001#ac-organize-remove.</remarks>
    [Fact]
    public async Task RevertedMaintenanceBatchPreservesExactOriginalsAndRevokesDeletion()
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var target = NativeBulkMaintenanceScenario.Filtered[0];
        var before = await owner.HashAsync(target.Path);
        await owner.EnableBatchAsync();
        var review = await owner.OpenReviewAsync(NativeMaintenanceAction.DeleteAudio, [target.Id]);
        var consent = (await owner.ApproveAsync(review))!;
        var staged = await owner.ConfirmAsync(review, Guid.NewGuid(), consent.ConsentId);
        Assert.Equal(NativeMaintenanceStatus.Staged, staged.Status);
        Assert.Empty(staged.VerifiedItems);
        Assert.Equal(before, await owner.HashAsync(target.Path));

        await owner.ReopenAsync();
        var pending = await owner.GetBatchAsync();
        await owner.RevertBatchAsync(pending);
        await owner.ReopenAsync();
        var mode = await owner.GetBatchModeAsync();
        Assert.False(mode.IsEnabled);
        Assert.Equal(0, mode.ChangeCount);
        var replay = await owner.ConfirmAsync(review, Guid.NewGuid(), consent.ConsentId);
        Assert.Equal(NativeMaintenanceStatus.Stale, replay.Status);
        Assert.Empty(replay.VerifiedItems);
        Assert.Equal(before, await owner.HashAsync(target.Path));
        Assert.Contains((await owner.InspectAsync()).Items, item => item.NativeKey == review.Items[0].Entity.Before.NativeKey);
    }

    private sealed partial class Fixture
    {
        private LibraryBatchHandlers batches = null!;

        internal async Task EnableBatchAsync()
        {
            var current = Read(await batches.HandleAsync(new GetLibraryBatchMode(), request, token));
            Read(await batches.HandleAsync(new SetLibraryBatchMode(true, current.Revision), Context(), token));
        }

        internal async Task<LibraryBatchMode> GetBatchModeAsync() =>
            Read(await batches.HandleAsync(new GetLibraryBatchMode(), request, token));

        internal async Task<LibraryBatchReview> GetBatchAsync() =>
            Read(await batches.HandleAsync(new GetLibraryBatchReview(), request, token));

        internal async Task<LibraryBatchCommitReceipt> CommitBatchAsync(LibraryBatchReview review) =>
            Read(await batches.HandleAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value)), Context(), token));

        internal async Task RevertBatchAsync(LibraryBatchReview review) =>
            Read(await batches.HandleAsync(new RevertLibraryBatch(review.Version, KeepModeEnabled: false), Context(), token));
    }

    private sealed class UnexpectedImportBatchOwner : INativeImportBatchRunner
    {
        public Task<Outcome<bool>> ValidateAsync(NativeApprovedImportIntent intent, CommandContext context, CancellationToken token) =>
            throw new InvalidOperationException("A maintenance batch must not validate an import.");

        public Task<Outcome<NativeImportReceipt>> ApplyAsync(NativeApprovedImportIntent intent, CommandContext context, CancellationToken token) =>
            throw new InvalidOperationException("A maintenance batch must not run an import.");
    }
}
