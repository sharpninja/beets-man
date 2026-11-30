using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;
using static BeetsMan.Testing.DirectPeerMetadataAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Edits and approves shared catalog tags while proving private and audio isolation.</summary>
    /// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to regular tag commands, job replay and compatible artist creation.</remarks>
    [Fact]
    public async Task SelectedMetadataHonorsReviewAndScope()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var other = Guid.NewGuid();
        var jobTrack = Guid.NewGuid();
        var privateLibrary = Guid.NewGuid();
        var profile = directory.CreateSubdirectory("shared-tags");
        var sourceFiles = await PrepareBaselineStoreAsync(directory, library,
            [BrowseTrack(track, "Shared original", 1), BrowseTrack(other, "Other track", 2), BrowseTrack(jobTrack, "Before job", 1)], token);
        var privateFiles = await PrepareBaselineStoreAsync(profile, privateLibrary, [BrowseTrack(track, "Private title", 5)], token);
        var original = await SeedAudioAsync(sourceFiles.MusicRoot, [10, 20, 30]);
        var personal = await SeedAudioAsync(privateFiles.MusicRoot, [5, 15, 25]);

        using var leftKeys = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var rightKeys = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(leftKeys);
        await using var receiver = CreateDesktop(rightKeys, profile, privateLibrary);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(receiver, token);
        var (agreement, _) = await StartAuthoringPairAsync(left, right, token);
        var rightState = await ReadAsync(right, token);
        var binding = rightState.Agreements.Single(item => item.AgreementId == agreement);
        var leftScope = Request() with { DirectCatalog = new(agreement, library) };
        var rightScope = Request() with { DirectCatalog = new(agreement, Assert.IsType<Guid>(binding.LocalCatalogId)) };
        var initial = await TagsAsync(right, rightScope, track);
        var initialJobTags = await TagsAsync(right, rightScope, jobTrack);
        var jobEdit = new EditTrackTags(jobTrack, Patch(("title", "Published job")), initialJobTags.CatalogRevision);
        var jobContext = new CommandContext(rightScope, Guid.NewGuid());
        var job = Success(await right.SendAsync(jobEdit, jobContext, token));
        Assert.NotNull(await WaitForAsync(async () => string.Equals((await TagsAsync(left, leftScope, jobTrack)).Tags["title"], "Published job", StringComparison.Ordinal)
            ? job : null, token));

        Success(await right.SendAsync(new SetLibraryBatchMode(true, 0), EditContext(rightScope), token));
        var draft = new EditTrackTags(track, Patch(("title", "Draft title")), initial.CatalogRevision);
        Assert.NotNull(Success(await right.SendAsync(draft, EditContext(rightScope), token)).LocalBatch);
        var staged = await TagsAsync(right, rightScope, track);
        Assert.NotNull(staged.OverlayBatchId);
        var draftedGrid = new BrowseCatalog(CatalogCategory.Tracks, new("Draft title"), new(CatalogSortKey.Title));
        Assert.Equal(track, Assert.Single(Success(await right.QueryAsync(draftedGrid, rightScope, token)).Rows).Id);
        Assert.Empty(Success(await left.QueryAsync(draftedGrid, leftScope, token)).Rows);
        var remote = await TagsAsync(left, leftScope, track);
        var review = Success(await right.QueryAsync(new GetLibraryBatchReview(), rightScope, token));
        Success(await right.SendAsync(new RevertLibraryBatch(review.Version), EditContext(rightScope), token));
        var reverted = await TagsAsync(right, rightScope, track);
        Assert.Empty(Success(await right.QueryAsync(draftedGrid, rightScope, token)).Rows);

        var offline = Success(await right.SendAsync(new SetPeerDiscoveryEnabled(false, rightState.Discovery.PreferenceRevision), Command(), token));
        var concurrent = await TagsAsync(left, leftScope, other);
        Success(await left.SendAsync(new EditTrackTags(other, Patch(("artist", "New artist")), concurrent.CatalogRevision), EditContext(leftScope), token));
        var firstStage = new EditTrackTags(track, Patch(("title", "Reviewed draft"), ("year", "02025"), ("artist", "Temporary artist")), reverted.CatalogRevision);
        Assert.NotNull(Success(await right.SendAsync(firstStage, EditContext(rightScope), token)).LocalBatch);
        var secondStage = new EditTrackTags(track, Patch(("title", "Approved title"), ("artist", "New artist"), ("album", "Reviewed album"),
            ("albumartist", "Reviewed album artist"), ("genre", null)), reverted.CatalogRevision);
        Assert.NotNull(Success(await right.SendAsync(secondStage, EditContext(rightScope), token)).LocalBatch);
        var rating = Success(await right.QueryAsync(new GetTrackRating(track), rightScope, token));
        Assert.NotNull(Success(await right.SendAsync(new SetTrackRating(track, rating.TrackRevision, 4), EditContext(rightScope), token)).Stage);
        var finalReview = Success(await right.QueryAsync(new GetLibraryBatchReview(), rightScope, token));
        Assert.Equal(3, finalReview.Entries.Length);
        Success(await right.SendAsync(new CommitLibraryBatch(new(finalReview.Version, finalReview.ReviewId!.Value), KeepModeEnabled: false), EditContext(rightScope), token));
        Assert.Equal("Shared original", (await TagsAsync(left, leftScope, track)).Tags["title"]);
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(true, offline.PreferenceRevision), Command(), token));
        var final = await WaitForAsync(async () =>
        {
            var candidate = await TagsAsync(left, leftScope, track);
            return string.Equals(candidate.Tags["title"], "Approved title", StringComparison.Ordinal) && candidate.Tags.ContainsKey("artist") ? candidate : null;
        }, token);
        var plan = new BrowseCatalog(CatalogCategory.Artists, new("New artist"), new(CatalogSortKey.Title));
        var sharedArtist = Assert.Single(Success(await left.QueryAsync(plan, leftScope, token)).Rows);
        var otherRemote = await WaitForAsync(async () =>
        {
            var candidate = await TagsAsync(right, rightScope, other);
            return string.Equals(candidate.Tags.GetValueOrDefault("artist"), "New artist", StringComparison.Ordinal) ? candidate : null;
        }, token);
        var receivingArtist = Assert.Single(Success(await right.QueryAsync(plan, rightScope, token)).Rows);
        var conflictPage = new GetDirectPeerConflicts(agreement, Cursor: null, PageSize: 100);
        var leftConflicts = Success(await left.QueryAsync(conflictPage, Request(), token));
        var rightConflicts = Success(await right.QueryAsync(conflictPage, Request(), token));
        var temporary = Success(await right.QueryAsync(plan with { Filter = new("Temporary artist") }, rightScope, token));
        var converged = sharedArtist.Id == receivingArtist.Id && otherRemote.Tags.ContainsKey("artist") &&
            leftConflicts.Conflicts.IsEmpty && rightConflicts.Conflicts.IsEmpty && temporary.Rows.IsEmpty;
        var finalRating = Success(await left.QueryAsync(new GetTrackRating(track), leftScope, token));
        var editedGrid = Success(await left.QueryAsync(draftedGrid with { Filter = new("Approved title") }, leftScope, token));
        Assert.Equal("Reviewed album", Assert.Single(editedGrid.Rows).Album);
        await receiver.DisposeAsync();

        await using var restarted = CreateDesktop(rightKeys, profile, privateLibrary);
        var reopened = await OpenAsync(restarted, token);
        var replay = Success(await reopened.SendAsync(jobEdit, jobContext, token));
        var changed = Assert.IsType<Outcome<LibraryJobReceipt>.Conflict>(await reopened.SendAsync(jobEdit with { TagChanges = Patch(("title", "Different replay")) }, jobContext, token));
        var completed = Success(await reopened.QueryAsync(new GetLibraryJob(job.JobId), rightScope, token));
        Assert.Equal((await TagsAsync(reopened, rightScope, jobTrack)).CatalogRevision, completed.CatalogRevision);
        var stale = Assert.IsType<Outcome<LibraryJobReceipt>.Conflict>(await reopened.SendAsync(draft, EditContext(rightScope), token));
        var ownRead = Success(await reopened.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new("Private title"), new(CatalogSortKey.Title)), Request(), token));
        var live = (await ReadAsync(reopened, token)).Agreements.Single(item => item.AgreementId == agreement);
        Success(await reopened.SendAsync(new RevokeDirectPeerAgreement(agreement, live.Revision), Command(), token));
        var denied = Assert.IsType<Outcome<LibraryJobReceipt>.Invalid>(await reopened.SendAsync(draft with { ExpectedCatalogRevision = final.CatalogRevision }, EditContext(rightScope), token));
        Verify(new(initial.Tags["title"], staged.Tags["title"], remote.Tags["title"], reverted.Tags["title"], final.Tags["title"], final.Tags["artist"],
            final.Tags["album"], final.Tags["albumartist"], final.Tags["year"], !final.Tags.ContainsKey("genre"), finalRating.Rating,
            Assert.Single(ownRead.Rows).Title, (await File.ReadAllBytesAsync(original, token)).SequenceEqual(new byte[] { 10, 20, 30 }) &&
                (await File.ReadAllBytesAsync(personal, token)).SequenceEqual(new byte[] { 5, 15, 25 }),
            job == replay, completed.Phase == LibraryJobPhase.Published, stale.Code, changed.Code, Assert.Single(denied.Issues).Code, converged));

        async Task<TrackTagSnapshot> TagsAsync(IRequestDispatcher dispatcher, RequestContext scope, Guid id) =>
            Success(await dispatcher.QueryAsync(new GetTrackTags(id), scope, token));

        async Task<string> SeedAudioAsync(string music, byte[] bytes)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(music, "test")).FullName, "clip.flac");
            await File.WriteAllBytesAsync(path, bytes, token);
            return path;
        }
    }

    private static CommandContext EditContext(RequestContext scope) => new(scope, Guid.NewGuid());

    private static ImmutableDictionary<string, string?> Patch(params (string Field, string? Value)[] fields) =>
        fields.ToImmutableDictionary(item => item.Field, item => item.Value, StringComparer.Ordinal);
}
