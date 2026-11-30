using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.DirectPeerRemovalAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Exercises reviewed, reversible and durable catalog removal using ordinary desktop commands.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to exact removal plans, independent audio ownership and restarted delivery.</remarks>
    [Fact]
    public async Task CatalogRemovalFollowsTheReviewedSelection()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var survivor = Guid.NewGuid();
        var playlist = Guid.NewGuid();
        var occurrence = Guid.NewGuid();
        var repeated = Guid.NewGuid();
        var keptEntry = Guid.NewGuid();
        var personalCatalog = Guid.NewGuid();
        var receiverProfile = directory.CreateSubdirectory("shared-removal");
        var sourceSettings = await PrepareBaselineStoreAsync(directory, library,
        [
            BaselineTrack(first, "First removal"), BaselineTrack(second, "Second removal"), BaselineTrack(survivor, "Shared survivor"),
            new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, playlist,
                new ReplicaPlaylist("Kept playlist", 1, [new(occurrence, first), new(repeated, first), new(keptEntry, survivor)]))
        ], token);
        var receiverSettings = await PrepareBaselineStoreAsync(receiverProfile, personalCatalog, [BaselineTrack(first, "Private same ID")], token);
        var sourceFile = await SeedMediaAsync(sourceSettings.MusicRoot, [8, 10, 12]);
        var receiverFile = await SeedMediaAsync(receiverSettings.MusicRoot, [7, 9, 11]);
        using var leftKey = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var rightKey = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(leftKey);
        await using var receiver = CreateDesktop(rightKey, receiverProfile, personalCatalog);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(receiver, token);
        var (agreement, _) = await StartAuthoringPairAsync(left, right, token);
        var current = await ReadAsync(right, token);
        var binding = Assert.IsType<Guid>(current.Agreements.Single(item => item.AgreementId == agreement).LocalCatalogId);
        var leftScope = Request() with { DirectCatalog = new(agreement, library) };
        var rightScope = Request() with { DirectCatalog = new(agreement, binding) };
        var firstPlan = await PlanAsync(right, first);
        var priorSecondPlan = await PlanAsync(right, second);
        var approvedFirst = Confirm(firstPlan);
        var audio = Assert.IsType<Outcome<RemovalPlan>.Invalid>(await right.QueryAsync(new GetRemovalPlan(binding, [first],
            RemovalMode.CatalogAndAudio, firstPlan.CatalogRevision), rightScope, token));
        var forged = Assert.IsType<Outcome<LibraryJobReceipt>.Invalid>(await right.SendAsync(approvedFirst with
        {
            ReviewedPlan = firstPlan with { TrackIds = [first, survivor] }
        }, EditContext(rightScope), token));

        Success(await right.SendAsync(new SetLibraryBatchMode(true, 0), EditContext(rightScope), token));
        Assert.NotNull(Success(await right.SendAsync(approvedFirst, EditContext(rightScope), token)).LocalBatch);
        var staged = !(await RowsAsync(right, rightScope)).Rows.Any(row => row.Id == first);
        var unchanged = (await RowsAsync(left, leftScope)).Rows.Any(row => row.Id == first);
        var review = Success(await right.QueryAsync(new GetLibraryBatchReview(), rightScope, token));
        var stagedRemoval = Assert.IsType<LibraryBatchChange.Remove>(Assert.Single(review.Entries).Change);
        Assert.Equal(first, Assert.Single(stagedRemoval.Plan.TrackIds));
        Success(await right.SendAsync(new RevertLibraryBatch(review.Version), EditContext(rightScope), token));
        var restored = (await RowsAsync(right, rightScope)).Rows.Any(row => row.Id == first);

        var offline = Success(await right.SendAsync(new SetPeerDiscoveryEnabled(false, current.Discovery.PreferenceRevision), Command(), token));
        var cleared = await PlanAsync(right, first);
        Assert.NotNull(Success(await right.SendAsync(Confirm(cleared), EditContext(rightScope), token)).LocalBatch);
        review = Success(await right.QueryAsync(new GetLibraryBatchReview(), rightScope, token));
        Success(await right.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value), KeepModeEnabled: false), EditContext(rightScope), token));

        var stale = Assert.IsType<Outcome<LibraryJobReceipt>.Conflict>(await right.SendAsync(Confirm(priorSecondPlan), EditContext(rightScope), token));
        var secondPlan = await PlanAsync(right, second);
        var survivorPlan = await PlanAsync(right, survivor);
        var approvedSecond = Confirm(secondPlan);
        var operation = EditContext(rightScope);
        var accepted = Success(await right.SendAsync(approvedSecond, operation, token));
        await receiver.DisposeAsync();
        await using var restarted = CreateDesktop(rightKey, receiverProfile, personalCatalog);
        var resumed = await OpenAsync(restarted, token);
        var keptOffline = (await RowsAsync(resumed, rightScope)).Rows.Select(row => row.Id).SequenceEqual([survivor]) &&
            (await RowsAsync(left, leftScope)).Rows.Any(row => row.Id == first);
        var replay = Success(await resumed.SendAsync(approvedSecond, operation, token));
        var changed = Assert.IsType<Outcome<LibraryJobReceipt>.Conflict>(await resumed.SendAsync(Confirm(survivorPlan), operation, token));
        var job = Success(await resumed.QueryAsync(new GetLibraryJob(accepted.JobId), rightScope, token));
        Success(await resumed.SendAsync(new SetPeerDiscoveryEnabled(true, offline.PreferenceRevision), Command(), token));
        var delivered = await WaitForAsync(async () =>
        {
            var page = await RowsAsync(left, leftScope);
            return page.Rows.Any(row => row.Id == first || row.Id == second) ? null : page;
        }, token);
        var local = await RowsAsync(resumed, rightScope);
        var visiblePlaylist = Success(await resumed.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(PlaylistId: playlist),
            new(CatalogSortKey.PlaylistOrder)), rightScope, token));
        var savedPlaylist = Success(await resumed.QueryAsync(new GetPublishedPlaylist(playlist), rightScope, token));
        Assert.Equal(keptEntry, Assert.Single(visiblePlaylist.Rows).PlaylistEntryId);
        var lists = Success(await resumed.QueryAsync(new BrowseCatalog(CatalogCategory.Playlists, new(PlaylistId: playlist), new(CatalogSortKey.Title)), rightScope, token));
        Assert.Equal(survivor, Assert.Single(Assert.Single(lists.Rows).TrackIds));
        var privateTrack = Assert.Single((await RowsAsync(resumed, Request())).Rows);
        var finalPlan = Confirm(await PlanAsync(resumed, survivor));
        var consent = (await ReadAsync(resumed, token)).Agreements.Single(item => item.AgreementId == agreement);
        Success(await resumed.SendAsync(new RevokeDirectPeerAgreement(agreement, consent.Revision), Command(), token));
        var revoked = Assert.IsType<Outcome<LibraryJobReceipt>.Invalid>(await resumed.SendAsync(finalPlan, EditContext(rightScope), token));

        Verify(new(firstPlan.TrackIds.SequenceEqual([first]) && firstPlan.AudioPaths.IsEmpty && firstPlan.LibraryId == binding,
            staged, unchanged, restored, keptOffline, !local.Rows.Any(row => row.Id == first || row.Id == second),
            delivered.Rows.Any(row => row.Id == survivor) && local.Rows.Any(row => row.Id == survivor), privateTrack.Id == first && privateTrack.Title == "Private same ID",
            (await File.ReadAllBytesAsync(sourceFile, token)).SequenceEqual(new byte[] { 8, 10, 12 }) &&
                (await File.ReadAllBytesAsync(receiverFile, token)).SequenceEqual(new byte[] { 7, 9, 11 }),
            savedPlaylist.Entries.Select(entry => entry.EntryId).SequenceEqual([occurrence, repeated, keptEntry]), replay == accepted,
            job.Phase == LibraryJobPhase.Published && job.CatalogRevision > secondPlan.CatalogRevision,
            Assert.Single(forged.Issues).Code, stale.Code, Assert.Single(audio.Issues).Code, changed.Code, Assert.Single(revoked.Issues).Code));

        async Task<CatalogPage> RowsAsync(IRequestDispatcher dispatcher, RequestContext scope) =>
            Success(await dispatcher.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)), scope, token));

        async Task<RemovalPlan> PlanAsync(IRequestDispatcher dispatcher, Guid id) => Success(await dispatcher.QueryAsync(
            new GetRemovalPlan(binding, [id], RemovalMode.CatalogOnly, (await RowsAsync(dispatcher, rightScope)).Revision), rightScope, token));

        async Task<string> SeedMediaAsync(string root, byte[] bytes)
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "test")).FullName, "clip.flac");
            await File.WriteAllBytesAsync(file, bytes, token);
            return file;
        }
    }

    private static RemoveTracks Confirm(RemovalPlan plan) => new(plan.PlanId, plan.CatalogRevision, new(plan.PlanId, plan.Mode), plan);
}
