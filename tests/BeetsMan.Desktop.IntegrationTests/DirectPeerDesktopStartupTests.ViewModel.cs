using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Pairs and synchronizes two composed desktop ViewModels through the app's real startup and transport.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 for FR-PEERSYNC-001#ac-discovery, ac-mutual-agreement, and ac-baseline.</remarks>
    [Fact]
    public async Task StandaloneViewModels_ActivateAndRetainTheReviewedSharedCatalog()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(55));
        var token = deadline.Token;
        var targetProfile = directory.CreateSubdirectory("presentation-target");
        var privateCatalog = Guid.NewGuid();
        var sharedCatalog = Guid.NewGuid();
        var track = Guid.NewGuid();
        await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(track, "Shared track")], token);
        await PrepareBaselineStoreAsync(targetProfile, privateCatalog, [BaselineTrack(track, "Private track")], token);
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(sourceVault, presentationScheduler: new FixturePresentationScheduler());
        await using var target = CreateDesktop(targetVault, targetProfile, privateCatalog, presentationScheduler: new FixturePresentationScheduler());
        var (left, sourceIdentity) = await StartSyncViewModelAsync(source, token);
        var (right, targetIdentity) = await StartSyncViewModelAsync(target, token);

        var terms = new DirectPeerTerms(library, sourceIdentity.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var offered = await WaitForProjectionAsync(left, async state =>
        {
            var candidate = state.Discovery.Candidates.FirstOrDefault(item => string.Equals(item.DisplayName, Environment.MachineName, StringComparison.Ordinal));
            if (candidate is null)
                return null;
            await left.CreateProposalCommand.ExecuteAsync(new CreateDirectPeerProposal(candidate.Id, candidate.Revision, terms));
            Assert.True(left.Failure is null || string.Equals(left.Failure.Code, "direct-peer-candidate-changed", StringComparison.Ordinal), left.Failure?.Code);
            return left.ReviewedProposal;
        }, token);
        Assert.Equal(targetIdentity, offered.Responder);
        Assert.Equal(sourceIdentity, offered.Initiator);
        await left.DecideProposalCommand.ExecuteAsync(new DirectPeerProposalChoice(true, offered.Fingerprint));
        Assert.Null(left.Failure);
        Assert.Equal(DirectPeerProposalStatus.Pending, left.LastDecision?.Review.Status);
        Assert.Empty(left.State!.Agreements);

        var reviewed = await WaitForProjectionAsync(right, state => Task.FromResult(state.Proposals.FirstOrDefault(item =>
            item.ProposalId == offered.ProposalId && item.RemotelyApproved)), token);
        Assert.Equal(offered.TermsDigest, reviewed.TermsDigest);
        Assert.Equal(offered.Fingerprint, reviewed.Fingerprint);
        right.ReviewProposalCommand.Execute(reviewed);
        await right.DecideProposalCommand.ExecuteAsync(new DirectPeerProposalChoice(true, reviewed.Fingerprint));
        Assert.Null(right.Failure);

        var id = offered.ProposalId;
        await AdmitBaselineAsync(left, id, library, DirectPeerCatalogChoice.UseSourceCatalog, token);
        await AdmitBaselineAsync(right, id, sharedCatalog, DirectPeerCatalogChoice.CreateSeparateCatalog, token);
        var activated = await WaitForProjectionAsync(right, state => Task.FromResult(state.Agreements.FirstOrDefault(item =>
            item.AgreementId == id && item.BaselinePeerConfirmed && item.SyncStage == DirectPeerSyncStage.Incremental)), token);
        Assert.Equal(sharedCatalog, activated.LocalCatalogId);
        var presentation = Assert.IsType<DesktopPresentation>(target.ActiveWorkspace?.Presentation);
        var libraryModel = presentation.Library;
        var browse = new CatalogBrowseInput(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title));
        await libraryModel.BrowseCommand.ExecuteAsync(browse);
        Assert.Equal("Private track", Assert.Single(libraryModel.Page!.Rows).Title);
        libraryModel.SelectedIds = [track];
        right.SelectCatalogCommand.Execute(id);
        Assert.Equal(new DirectPeerCatalogTarget(id, sharedCatalog), right.SelectedCatalog);
        await libraryModel.BrowseCommand.ExecuteAsync(browse);
        Assert.Equal("Shared track", Assert.Single(libraryModel.Page!.Rows).Title);
        Assert.Empty(libraryModel.SelectedIds);
        var sourceWorkspace = Assert.IsAssignableFrom<IRequestDispatcher>(source.ActiveWorkspace?.Workspace);
        await ExerciseSharedEditorsAsync(presentation, sourceWorkspace, id, track, token);

        await right.RevokeAgreementCommand.ExecuteAsync(right.SelectedAgreement);
        Assert.Null(right.Failure);
        Assert.Equal(id, right.LastRevocation?.AgreementId);
        Assert.True(right.SelectedAgreement?.IsRevoked);
        Assert.Equal(new DirectPeerCatalogTarget(id, sharedCatalog), right.SelectedCatalog);
        await WaitForProjectionAsync(left, state => Task.FromResult(state.Agreements.FirstOrDefault(item => item.AgreementId == id && item.IsRevoked)), token);
        await libraryModel.BrowseCommand.ExecuteAsync(browse);
        Assert.Equal("Reviewed shared title", Assert.Single(libraryModel.Page!.Rows).Title);
        right.SelectCatalogCommand.Execute(null);
        await libraryModel.BrowseCommand.ExecuteAsync(browse);
        Assert.Equal("Private track", Assert.Single(libraryModel.Page!.Rows).Title);
    }

    /// <summary>Stages two edits in the shared catalog, publishes the approved version, and preserves the queue's owner.</summary>
    /// <remarks>2026-11-30: Exercise TEST-PEERSYNC-001 with the normal authoring commands for FR-LIBRARY-002#ac-batch-commit.</remarks>
    private async Task ExerciseSharedEditorsAsync(DesktopPresentation presentation, IRequestDispatcher source, Guid agreement, Guid track, CancellationToken token)
    {
        var batch = presentation.LibraryBatch;
        var tag = presentation.TagEdit;
        var playlist = presentation.PlaylistDraft;
        var queue = presentation.Queue;
        await WaitForAsync(() => batch.Mode is { } mode && mode.LibraryId == agreement ? mode : null, token);
        await batch.SetModeCommand.ExecuteAsync(true);
        Assert.True(batch.Mode?.IsEnabled);

        await tag.OpenCommand.ExecuteAsync(track);
        Assert.Equal("Shared track", tag.Track?.Tags["title"]);
        tag.Changes = tag.Changes.Add("title", "Reviewed shared title");
        await tag.SaveCommand.ExecuteAsync(null);
        Assert.Null(tag.Failure);
        Assert.NotNull(tag.StagedEdit);

        await playlist.NewCommand.ExecuteAsync(null);
        await playlist.AddSelectedCommand.ExecuteAsync(ImmutableArray.Create(track, track));
        playlist.Name = "Shared ViewModel playlist";
        await playlist.SaveCommand.ExecuteAsync(null);
        Assert.Null(playlist.Failure);
        Assert.NotNull(playlist.StagedSave);
        await batch.OpenReviewCommand.ExecuteAsync(null);
        Assert.Collection(Assert.IsType<LibraryBatchReview>(batch.Review).Entries,
            entry => Assert.IsType<LibraryBatchChange.TrackTags>(entry.Change), entry => Assert.IsType<LibraryBatchChange.Playlist>(entry.Change));

        var sourceContext = Request() with { DirectCatalog = new(agreement, library) };
        Assert.Equal("Shared track", Success(await source.QueryAsync(new GetTrackTags(track), sourceContext, token)).Tags["title"]);
        await batch.CommitCommand.ExecuteAsync(false);
        Assert.Null(batch.Failure);
        var receipt = Assert.IsType<LibraryBatchCommitReceipt>(batch.LastCommit);
        var version = Assert.Single(receipt.Playlists).Version;
        await WaitForAsync(async () => await source.QueryAsync(new GetTrackTags(track), sourceContext, token) is
            Outcome<TrackTagSnapshot>.Success { Value: var updated } && string.Equals(updated.Tags["title"], "Reviewed shared title", StringComparison.Ordinal)
            ? updated : null, token);

        await queue.LoadPlaylistCommand.ExecuteAsync(version);
        Assert.Null(queue.Failure);
        var original = Assert.IsType<QueueSnapshot>(queue.Queue);
        Assert.Equal(presentation.DirectPeerSync.SelectedCatalog, original.DirectCatalog);
        Assert.Equal(2, original.Entries.Length);
        presentation.DirectPeerSync.SelectCatalogCommand.Execute(null);
        await queue.ReorderCommand.ExecuteAsync(ImmutableArray.Create(original.Entries[1].EntryId, original.Entries[0].EntryId));
        Assert.Null(queue.Failure);
        Assert.Equal(original.DirectCatalog, queue.Queue?.DirectCatalog);
        Assert.Equal(original.Entries[1].EntryId, queue.Queue?.Entries[0].EntryId);
        presentation.DirectPeerSync.SelectCatalogCommand.Execute(agreement);
    }

    private async Task<(DirectPeerSyncViewModel Model, DirectPeerIdentity Identity)> StartSyncViewModelAsync(DesktopStartup desktop, CancellationToken token)
    {
        var active = Success(await desktop.StartAsync(token));
        var model = Assert.IsType<DesktopPresentation>(active.Presentation).DirectPeerSync;
        await model.RefreshCommand.ExecuteAsync(null);
        var initial = Assert.IsType<DirectPeerState>(model.State);
        await model.SetDiscoveryCommand.ExecuteAsync(true);
        Assert.Null(model.Failure);
        var persisted = await ReadAsync(Assert.IsAssignableFrom<IRequestDispatcher>(active.Workspace), token);
        var expected = Assert.IsType<DirectPeerIdentity>(persisted.LocalIdentity);
        var projected = DirectPeerDiscoveryPresentationAssertions.Verify(initial, Assert.IsType<DirectPeerState>(model.State), model.IsInteractionBlocked, expected.InstanceId);
        Assert.Equal(expected, projected);
        return (model, projected);
    }

    private static async Task AdmitBaselineAsync(DirectPeerSyncViewModel model, Guid id, Guid catalog, DirectPeerCatalogChoice choice, CancellationToken token)
    {
        var agreement = await WaitForProjectionAsync(model, state => Task.FromResult(state.Agreements.FirstOrDefault(item => item.AgreementId == id)), token);
        model.SelectAgreementCommand.Execute(id);
        await model.StartSyncCommand.ExecuteAsync(new StartDirectPeerSync(id, agreement.Revision, catalog, choice, null));
        Assert.Null(model.Failure);
        Assert.Equal(catalog, model.LastSyncAdmission?.LocalCatalogId);
        Assert.False(model.IsInteractionBlocked);
    }

    private static Task<T> WaitForProjectionAsync<T>(DirectPeerSyncViewModel model, Func<DirectPeerState, Task<T?>> lookup, CancellationToken token)
        where T : class => WaitForAsync(async () =>
    {
        await model.RefreshInBackgroundAsync(token);
        return model.State is { } state ? await lookup(state) : null;
    }, token);

    private sealed class FixturePresentationScheduler : IUiScheduler
    {
        private readonly Lock gate = new();

        public Task PostAsync(Action action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
                action();
            return Task.CompletedTask;
        }
    }
}
