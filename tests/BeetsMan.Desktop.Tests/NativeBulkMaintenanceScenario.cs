using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Application.HostLibrary;
using Xunit;

namespace BeetsMan.Testing;

internal enum ReviewedNativeAction { WriteCatalogTags, Move, Copy, Repoint, RemoveCatalog, DeleteAudio }
internal enum NativeReviewStatus { Applied, Stale, CollisionChanged, SeparateDeletionApprovalRequired }
internal enum NativeCollisionDisposition { KeepBoth, Unresolved }
internal enum NativeReviewChange
{
    HeadlandGenre, CatalogVersion, TargetVersion, OccupiedFile, SourceFile, NewCollision, MissingDestination,
    NamingRules, VerifiedRepointDestination
}

internal sealed record ReviewedNativeTrack(Guid Id, Guid AlbumId, long NativeKey, int Number, string Album, string Title, string Path, long Revision);
internal sealed record ReviewedNativeAlbum(Guid Id, long NativeKey, string Name, long Revision, string Genre);
internal sealed record ReviewedNativeFile(string Content, string Genre);
internal sealed record ReviewedNativeTarget(ReviewedNativeTrack Entity, FileMove? PathChange, string? OccupiedPath, string? OccupiedDigest);
internal sealed record ReviewedCollisionChoice(Guid TargetId, string OccupiedPath, NativeCollisionDisposition Disposition, long Revision);
internal sealed record ReviewedNativeBulkPlan(Guid Library, Guid Id, long CatalogVersion, ReviewedNativeAction Action,
    ImmutableArray<ReviewedNativeAlbum> Albums, ImmutableArray<ReviewedNativeTarget> Targets, string? ProposedGenre, string NamingRule,
    ImmutableArray<ReviewedCollisionChoice> CollisionChoices);
internal sealed record ReviewedNativeBulkApproval(Guid PlanId, long CatalogVersion, ReviewedNativeAction Action,
    ImmutableArray<ReviewedCollisionChoice> CollisionChoices, Guid? AudioDeletionApprovalId = null);
internal sealed record ReviewedAudioDeletionTarget(Guid TrackId, long NativeKey, string Path, long Revision, string Digest);
internal sealed record ReviewedAudioDeletionConsent(Guid Id, Guid Library, Guid PlanId, long CatalogVersion,
    ImmutableArray<ReviewedAudioDeletionTarget> Targets);
internal sealed record ReviewedNativeBulkResult(NativeReviewStatus Status, ImmutableArray<Guid> VerifiedTargets);
internal sealed record ReviewedNativeOwner(long CatalogVersion,
    ImmutableDictionary<Guid, ReviewedNativeAlbum> Albums, ImmutableDictionary<Guid, ReviewedNativeTrack> Tracks,
    ImmutableDictionary<string, ReviewedNativeFile> Files, ImmutableArray<Guid> WrittenTargets);

/// <summary>Drives the same approved review and readback scenarios through a mock or production adapter.</summary>
/// <remarks>2026-12-12: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove, use case 20029.</remarks>
internal interface INativeBulkMaintenanceScenario
{
    Task<ReviewedNativeOwner> ReadOwnerAsync();
    Task<ReviewedNativeBulkPlan> PreviewAsync(ReviewedNativeAction action, Guid? narrowedTrack = null);
    Task ApplyOutsideChangeAsync(NativeReviewChange change);
    Task SelectCollisionDispositionAsync(Guid targetId, NativeCollisionDisposition disposition);
    Task<Guid?> ApproveAudioDeletionAsync(Guid planId);
    Task<ReviewedAudioDeletionConsent?> ReadAudioDeletionApprovalAsync(Guid approvalId);
    Task<ReviewedNativeBulkResult> ConfirmAsync(ReviewedNativeBulkApproval approval);
    Task CancelAsync(Guid planId);
}

internal static class NativeBulkMaintenanceScenario
{
    internal static readonly Guid Library = Guid.Parse("0f63d451-2bd2-4eb1-ba1b-484679409164");
    internal static readonly Guid OpenWater = Guid.Parse("cb8e4683-ec51-4deb-b61d-91429ad4db22");
    internal static readonly Guid Headland = Guid.Parse("d31661ad-a394-4846-8edc-ea8fd8c319bf");
    internal static readonly Guid OtherAlbum = Guid.Parse("0881497a-66b9-4751-a31d-e5585573ae11");
    internal const string EffectiveRule = "Organized/$album/$track $title";
    internal const string OldNight = "Aster and the Coast/Open Water/01 Night Drive.flac";
    internal const string OccupiedNight = "Organized/Open Water/01 Night Drive.flac";
    internal const string KeepBothNight = "Organized/Open Water/01 Night Drive (2).flac";
    internal const string OtherFile = "Juniper Line/Winter Signals/01 Grey Streets.flac";
    internal const string Genre = "Alternative";
    internal const long CatalogVersion = 40;

    internal static readonly ImmutableArray<ReviewedNativeTrack> Filtered =
    [
        Track(1, OpenWater, "Open Water", 1, "Night Drive"),
        Track(2, OpenWater, "Open Water", 2, "Full Tide"),
        Track(3, OpenWater, "Open Water", 3, "Cold Pier"),
        Track(4, OpenWater, "Open Water", 4, "Homebound"),
        Track(5, OpenWater, "Open Water", 5, "Spring Tide"),
        Track(6, OpenWater, "Open Water", 6, "Lines"),
        Track(7, OpenWater, "Open Water", 7, "Harbour"),
        Track(8, OpenWater, "Open Water", 8, "Afloat"),
        Track(9, OpenWater, "Open Water", 9, "Clearwater"),
        Track(10, OpenWater, "Open Water", 10, "Breakers"),
        Track(11, OpenWater, "Open Water", 11, "First Light"),
        Track(12, Headland, "Headland", 1, "American Sea"),
        Track(13, Headland, "Headland", 2, "Low Clouds"),
        Track(14, Headland, "Headland", 3, "Drift"),
        Track(15, Headland, "Headland", 4, "Northern Shore"),
        Track(16, Headland, "Headland", 5, "Pale Sky"),
        Track(17, Headland, "Headland", 6, "Harbor Road"),
        Track(18, Headland, "Headland", 7, "Waking"),
        Track(19, Headland, "Headland", 8, "Home")
    ];

    internal static readonly ReviewedNativeTrack OutsideSelection =
        new(Guid.Parse("13b59838-08d3-48c1-a114-fb9a2ed77cf6"), OtherAlbum, 221, 1, "Winter Signals", "Grey Streets", OtherFile, 4);

    internal static ReviewedNativeOwner Seed() => new(CatalogVersion, SeedAlbums(),
        Filtered.Append(OutsideSelection).ToImmutableDictionary(track => track.Id),
        Filtered.Append(OutsideSelection).ToImmutableDictionary(track => track.Path,
            track => new ReviewedNativeFile($"source-{track.NativeKey}", track.AlbumId == OtherAlbum ? "Jazz" : "Rock"), StringComparer.Ordinal)
            .Add(OccupiedNight, new ReviewedNativeFile("existing-destination", "Blues")), []);

    internal static string Digest(ReviewedNativeFile file) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.Content + "\n" + file.Genre)));

    internal static async Task BulkReviewPinsExactTargets(INativeBulkMaintenanceScenario owner, bool applyRefreshed)
    {
        var before = await owner.ReadOwnerAsync();
        var original = await owner.PreviewAsync(ReviewedNativeAction.WriteCatalogTags);
        VerifyReview(original, ReviewedNativeAction.WriteCatalogTags, Filtered, before, "Rock", "Rock");
        VerifyOwner(await owner.ReadOwnerAsync(), before, "preview must not write");
        await owner.ApplyOutsideChangeAsync(NativeReviewChange.HeadlandGenre);
        var external = await owner.ReadOwnerAsync();
        Assert.Equal(("Indie Rock", 1L), (external.Albums[Headland].Genre, external.Albums[Headland].Revision - before.Albums[Headland].Revision));
        VerifyOwner(external, before with
        {
            CatalogVersion = before.CatalogVersion + 1,
            Albums = before.Albums.SetItem(Headland, before.Albums[Headland] with
            {
                Genre = "Indie Rock", Revision = before.Albums[Headland].Revision + 1
            })
        }, "external metadata refresh must retain all other catalog rows and files");
        await VerifyRejected(owner, Approval(original), NativeReviewStatus.Stale, external);

        var refreshed = await owner.PreviewAsync(ReviewedNativeAction.WriteCatalogTags);
        Assert.NotEqual(original.Id, refreshed.Id);
        Assert.Equal(original.CatalogVersion + 1, refreshed.CatalogVersion);
        VerifyReview(refreshed, ReviewedNativeAction.WriteCatalogTags, Filtered, external, "Rock", "Indie Rock");
        await VerifyRejected(owner, Approval(original) with { CatalogVersion = refreshed.CatalogVersion }, NativeReviewStatus.Stale, external);
        if (!applyRefreshed)
        {
            await owner.CancelAsync(refreshed.Id);
            await VerifyRejected(owner, Approval(refreshed), NativeReviewStatus.Stale, external);
            return;
        }

        VerifyApplied(await owner.ConfirmAsync(Approval(refreshed)), Filtered);
        var expected = external with
        {
            CatalogVersion = external.CatalogVersion + 1,
            Albums = external.Albums.SetItem(OpenWater, external.Albums[OpenWater] with { Genre = Genre, Revision = external.Albums[OpenWater].Revision + 1 })
                .SetItem(Headland, external.Albums[Headland] with { Genre = Genre, Revision = external.Albums[Headland].Revision + 1 }),
            Files = external.Files.SetItems(Filtered.Select(track => KeyValuePair.Create(track.Path, external.Files[track.Path] with { Genre = Genre }))),
            WrittenTargets = [.. Filtered.Select(track => track.Id)]
        };
        VerifyOwner(await owner.ReadOwnerAsync(), expected, "the reviewed edit writes the exact 19 file tags and two album genres");
    }

    internal static async Task NativeOrganizationAndRemovalPreview(INativeBulkMaintenanceScenario owner, ReviewedNativeAction action, bool narrow)
    {
        var before = await ReadOrganizationOwner(owner, action);
        var targets = narrow ? Filtered[..1] : Filtered;
        var plan = await owner.PreviewAsync(action, narrow ? targets[0].Id : null);
        VerifyReview(plan, action, targets, before, "Rock", "Rock");
        VerifyOwner(await owner.ReadOwnerAsync(), before, "review reads the selected owner before approval");
        if (action == ReviewedNativeAction.DeleteAudio)
        {
            var recordOnly = await owner.PreviewAsync(ReviewedNativeAction.RemoveCatalog, targets[0].Id);
            await VerifyRejected(owner, Approval(plan), NativeReviewStatus.SeparateDeletionApprovalRequired, before);
            Assert.Null(await owner.ApproveAudioDeletionAsync(recordOnly.Id));
            await VerifyRejected(owner, Approval(plan) with { AudioDeletionApprovalId = recordOnly.Id }, NativeReviewStatus.SeparateDeletionApprovalRequired, before);
            await VerifyRejected(owner, Approval(plan) with { AudioDeletionApprovalId = plan.Id }, NativeReviewStatus.SeparateDeletionApprovalRequired, before);
            await VerifyRejected(owner, Approval(plan) with { Action = ReviewedNativeAction.RemoveCatalog }, NativeReviewStatus.SeparateDeletionApprovalRequired, before);
        }

        var accepted = action == ReviewedNativeAction.DeleteAudio ? await ApproveDeletion(owner, plan, before) : Approval(plan);
        VerifyApplied(await owner.ConfirmAsync(accepted), targets);
        var expectedVersion = action == ReviewedNativeAction.Copy ? before.CatalogVersion : before.CatalogVersion + 1;
        var expected = before with { CatalogVersion = expectedVersion, WrittenTargets = [.. targets.Select(track => track.Id)] };
        foreach (var track in targets)
            expected = ExpectedOrganization(expected, action, track);
        VerifyOwner(await owner.ReadOwnerAsync(), expected, "the approved command must preserve every unreviewed file and catalog row");
    }

    internal static async Task NativeOrganizationRejectsChangedReview(INativeBulkMaintenanceScenario owner, ReviewedNativeAction action,
        NativeReviewChange change, NativeReviewStatus rejection)
    {
        var before = await ReadOrganizationOwner(owner, action);
        var narrow = action is ReviewedNativeAction.Repoint or ReviewedNativeAction.DeleteAudio;
        var targets = narrow ? Filtered[..1] : Filtered;
        var plan = await owner.PreviewAsync(action, narrow ? targets[0].Id : null);
        VerifyReview(plan, action, targets, before, "Rock", "Rock");
        var approval = action == ReviewedNativeAction.DeleteAudio ? await ApproveDeletion(owner, plan, before) : Approval(plan);
        await owner.ApplyOutsideChangeAsync(change);
        var external = await owner.ReadOwnerAsync();
        await VerifyRejected(owner, approval, rejection, external);
    }

    internal static async Task NativeCollisionDispositionIsPinned(INativeBulkMaintenanceScenario owner, ReviewedNativeAction action)
    {
        var before = await owner.ReadOwnerAsync();
        var track = Filtered[0];
        var original = await owner.PreviewAsync(action, track.Id);
        VerifyReview(original, action, [track], before, "Rock", "Rock");
        var approved = Approval(original);
        var keepBoth = Assert.Single(approved.CollisionChoices);
        Assert.Equal(new ReviewedCollisionChoice(track.Id, OccupiedNight, NativeCollisionDisposition.KeepBoth, 1), keepBoth);

        await VerifyRejected(owner, approved with { CollisionChoices = [] }, NativeReviewStatus.CollisionChanged, before);
        await VerifyRejected(owner, approved with { CollisionChoices = [keepBoth with { Disposition = NativeCollisionDisposition.Unresolved }] },
            NativeReviewStatus.CollisionChanged, before);

        await owner.SelectCollisionDispositionAsync(track.Id, NativeCollisionDisposition.Unresolved);
        var unresolved = await owner.PreviewAsync(action, track.Id);
        VerifyCollisionRevision(original, unresolved, keepBoth with { Disposition = NativeCollisionDisposition.Unresolved, Revision = 2 });
        VerifyOwner(await owner.ReadOwnerAsync(), before, "changing the collision decision must keep source and destination bytes and catalog paths unchanged");
        await VerifyRejected(owner, approved, NativeReviewStatus.CollisionChanged, before);
        await VerifyRejected(owner, Approval(unresolved), NativeReviewStatus.CollisionChanged, before);

        await owner.SelectCollisionDispositionAsync(track.Id, NativeCollisionDisposition.KeepBoth);
        var renewed = await owner.PreviewAsync(action, track.Id);
        VerifyCollisionRevision(original, renewed, keepBoth with { Revision = 3 });
        await VerifyRejected(owner, approved, NativeReviewStatus.CollisionChanged, before);
        VerifyApplied(await owner.ConfirmAsync(Approval(renewed)), [track]);
        var version = action == ReviewedNativeAction.Copy ? before.CatalogVersion : before.CatalogVersion + 1;
        VerifyOwner(await owner.ReadOwnerAsync(), ExpectedOrganization(before with { CatalogVersion = version, WrittenTargets = [track.Id] }, action, track),
            "only the renewed keep-both approval may publish the exact reviewed effect");
    }

    private static void VerifyCollisionRevision(ReviewedNativeBulkPlan unchanged, ReviewedNativeBulkPlan observed, ReviewedCollisionChoice expected)
    {
        Assert.NotEqual(unchanged.Id, observed.Id);
        Assert.Equal((unchanged.Library, unchanged.CatalogVersion, unchanged.Action, unchanged.NamingRule),
            (observed.Library, observed.CatalogVersion, observed.Action, observed.NamingRule));
        Assert.True(unchanged.Targets.SequenceEqual(observed.Targets) && unchanged.Albums.SequenceEqual(observed.Albums),
            "collision disposition must change independently of the reviewed paths and file digests");
        Assert.Equal(expected, Assert.Single(observed.CollisionChoices));
    }

    internal static async Task ExplicitAudioDeletionRequiresCurrentScopedConsent(INativeBulkMaintenanceScenario owner)
    {
        var before = await owner.ReadOwnerAsync();
        var selected = Filtered[0];
        var plan = await owner.PreviewAsync(ReviewedNativeAction.DeleteAudio, selected.Id);
        await VerifyRejected(owner, Approval(plan), NativeReviewStatus.SeparateDeletionApprovalRequired, before);
        var otherPlan = await owner.PreviewAsync(ReviewedNativeAction.DeleteAudio, Filtered[1].Id);
        var otherConsent = await ApproveDeletion(owner, otherPlan, before);
        await VerifyRejected(owner, Approval(plan) with { AudioDeletionApprovalId = otherConsent.AudioDeletionApprovalId },
            NativeReviewStatus.SeparateDeletionApprovalRequired, before);
        var approved = await ApproveDeletion(owner, plan, before);
        await owner.ApplyOutsideChangeAsync(NativeReviewChange.CatalogVersion);
        var external = before with { CatalogVersion = before.CatalogVersion + 1 };
        VerifyOwner(await owner.ReadOwnerAsync(), external, "stale deletion fixture changes only the catalog revision");
        await VerifyRejected(owner, approved, NativeReviewStatus.Stale, external);

        var renewed = await owner.PreviewAsync(ReviewedNativeAction.DeleteAudio, selected.Id);
        Assert.True(renewed.Targets.SequenceEqual(plan.Targets), "refresh must leave deletion target paths and file bytes unchanged");
        await VerifyRejected(owner, Approval(renewed) with { AudioDeletionApprovalId = approved.AudioDeletionApprovalId },
            NativeReviewStatus.SeparateDeletionApprovalRequired, external);
        var freshConsent = await ApproveDeletion(owner, renewed, external);
        Assert.NotEqual(approved.AudioDeletionApprovalId, freshConsent.AudioDeletionApprovalId);
        VerifyApplied(await owner.ConfirmAsync(freshConsent), [selected]);
        var expected = ExpectedOrganization(external with
        {
            CatalogVersion = external.CatalogVersion + 1, WrittenTargets = [selected.Id]
        }, ReviewedNativeAction.DeleteAudio, selected);
        VerifyOwner(await owner.ReadOwnerAsync(), expected, "the explicit fresh consent must delete exactly one native item and its audio");
        await VerifyRejected(owner, freshConsent, NativeReviewStatus.Stale, expected);
    }

    private static async Task<ReviewedNativeBulkApproval> ApproveDeletion(INativeBulkMaintenanceScenario owner, ReviewedNativeBulkPlan plan,
        ReviewedNativeOwner before)
    {
        var id = await owner.ApproveAudioDeletionAsync(plan.Id);
        Assert.True(id is { } issued && issued != Guid.Empty && issued != plan.Id, "explicit deletion approval must have a distinct issued identifier");
        var consent = await owner.ReadAudioDeletionApprovalAsync(id!.Value);
        Assert.True(consent is not null && consent.Id == id && consent.Library == plan.Library && consent.PlanId == plan.Id &&
            consent.CatalogVersion == plan.CatalogVersion, "deletion consent must be scoped to the exact library, reviewed plan and catalog revision");
        var required = plan.Targets.Select(target => new ReviewedAudioDeletionTarget(target.Entity.Id, target.Entity.NativeKey,
            target.Entity.Path, target.Entity.Revision, Digest(before.Files[target.Entity.Path])));
        Assert.True(required.SequenceEqual(consent!.Targets), "deletion consent must bind exact native targets, source paths, revisions and bytes");
        VerifyOwner(await owner.ReadOwnerAsync(), before, "issuing explicit deletion consent must not change catalog rows, files or effects");
        return Approval(plan) with { AudioDeletionApprovalId = id };
    }

    private static async Task<ReviewedNativeOwner> ReadOrganizationOwner(INativeBulkMaintenanceScenario owner, ReviewedNativeAction action)
    {
        if (action == ReviewedNativeAction.Repoint)
            await owner.ApplyOutsideChangeAsync(NativeReviewChange.VerifiedRepointDestination);
        var before = await owner.ReadOwnerAsync();
        if (action == ReviewedNativeAction.Repoint)
            Assert.Equal(before.Files[OldNight], before.Files[OccupiedNight]);
        return before;
    }

    private static ReviewedNativeOwner ExpectedOrganization(ReviewedNativeOwner owner, ReviewedNativeAction action, ReviewedNativeTrack track)
    {
        var destination = Destination(track, action);
        return action switch
        {
            ReviewedNativeAction.Move => owner with
            {
                Tracks = owner.Tracks.SetItem(track.Id, track with { Path = destination, Revision = track.Revision + 1 }),
                Files = owner.Files.Add(destination, owner.Files[track.Path]).Remove(track.Path)
            },
            ReviewedNativeAction.Copy => owner with { Files = owner.Files.Add(destination, owner.Files[track.Path]) },
            ReviewedNativeAction.Repoint => owner with { Tracks = owner.Tracks.SetItem(track.Id, track with { Path = destination, Revision = track.Revision + 1 }) },
            ReviewedNativeAction.RemoveCatalog => owner with { Tracks = owner.Tracks.Remove(track.Id) },
            ReviewedNativeAction.DeleteAudio => owner with { Tracks = owner.Tracks.Remove(track.Id), Files = owner.Files.Remove(track.Path) },
            _ => throw new InvalidOperationException("Expected a distinct file or catalog operation.")
        };
    }

    private static void VerifyReview(ReviewedNativeBulkPlan plan, ReviewedNativeAction action, ImmutableArray<ReviewedNativeTrack> expected,
        ReviewedNativeOwner owner, string openWaterGenre, string headlandGenre)
    {
        Assert.NotEqual(Guid.Empty, plan.Id);
        Assert.Equal((Library, owner.CatalogVersion, action), (plan.Library, plan.CatalogVersion, plan.Action));
        Assert.True(expected.SequenceEqual(plan.Targets.Select(target => target.Entity)), "review shows the exact ordered targets and source paths");
        var albums = expected.Select(track => track.AlbumId).Distinct().Select(id => owner.Albums[id]);
        Assert.True(albums.SequenceEqual(plan.Albums), "review shows the exact native albums and their observed revisions");
        Assert.Equal(openWaterGenre, plan.Albums[0].Genre);
        if (expected.Length == Filtered.Length)
            Assert.Equal(headlandGenre, plan.Albums[1].Genre);
        Assert.Equal(action == ReviewedNativeAction.WriteCatalogTags ? Genre : null, plan.ProposedGenre);
        Assert.Equal(EffectiveRule, plan.NamingRule);

        foreach (var target in plan.Targets)
            VerifyPaths(target, action, owner);
        var collisions = plan.Targets.Where(target => target.OccupiedPath is not null)
            .Select(target => new ReviewedCollisionChoice(target.Entity.Id, target.OccupiedPath!, NativeCollisionDisposition.KeepBoth, 1));
        Assert.True(collisions.SequenceEqual(plan.CollisionChoices), "review shows the saved collision disposition and revision for every affected target");
    }

    private static void VerifyPaths(ReviewedNativeTarget target, ReviewedNativeAction action, ReviewedNativeOwner owner)
    {
        var track = target.Entity;
        var source = track.Path;
        var destination = Destination(track, action);
        var expected = action switch
        {
            ReviewedNativeAction.Move or ReviewedNativeAction.Copy or ReviewedNativeAction.Repoint => new FileMove(source, destination, track.Id),
            ReviewedNativeAction.DeleteAudio => new FileMove(source, string.Empty, track.Id),
            _ => null
        };
        Assert.True(expected == target.PathChange, "review shows the exact authorized path effect");
        var occupied = track.Id == Filtered[0].Id && action is ReviewedNativeAction.Move or ReviewedNativeAction.Copy ? OccupiedNight : null;
        Assert.Equal(occupied, target.OccupiedPath);
        Assert.Equal(occupied is null ? null : Digest(owner.Files[occupied]), target.OccupiedDigest);
    }

    private static async Task VerifyRejected(INativeBulkMaintenanceScenario owner, ReviewedNativeBulkApproval approval,
        NativeReviewStatus status, ReviewedNativeOwner expected)
    {
        var rejected = await owner.ConfirmAsync(approval);
        Assert.Equal(status, rejected.Status);
        Assert.Empty(rejected.VerifiedTargets);
        VerifyOwner(await owner.ReadOwnerAsync(), expected, "rejected approval must leave both owners as observed before the command");
    }

    private static void VerifyApplied(ReviewedNativeBulkResult result, ImmutableArray<ReviewedNativeTrack> expected)
    {
        Assert.Equal(NativeReviewStatus.Applied, result.Status);
        Assert.True(expected.Select(track => track.Id).SequenceEqual(result.VerifiedTargets), "receipt contains the exact verified targets in review order");
    }

    private static void VerifyOwner(ReviewedNativeOwner actual, ReviewedNativeOwner expected, string message)
    {
        Assert.True(actual.CatalogVersion == expected.CatalogVersion && actual.Albums.Count == expected.Albums.Count &&
            expected.Albums.All(pair => actual.Albums.TryGetValue(pair.Key, out var album) && album == pair.Value) &&
            actual.Tracks.Count == expected.Tracks.Count && expected.Tracks.All(pair => actual.Tracks.TryGetValue(pair.Key, out var track) && track == pair.Value),
            message + " (catalog)");
        Assert.True(actual.Files.Count == expected.Files.Count && expected.Files.All(pair =>
            actual.Files.TryGetValue(pair.Key, out var file) && file == pair.Value), message + " (files)");
        Assert.True(expected.WrittenTargets.SequenceEqual(actual.WrittenTargets), message + " (effects)");
    }

    private static ReviewedNativeBulkApproval Approval(ReviewedNativeBulkPlan plan) =>
        new(plan.Id, plan.CatalogVersion, plan.Action, plan.CollisionChoices);

    private static string Destination(ReviewedNativeTrack track, ReviewedNativeAction action) =>
        track.Id == Filtered[0].Id ? action == ReviewedNativeAction.Repoint ? OccupiedNight : KeepBothNight :
            "Organized/" + track.Path["Aster and the Coast/".Length..];

    private static ImmutableDictionary<Guid, ReviewedNativeAlbum> SeedAlbums() =>
        new ReviewedNativeAlbum[]
        {
            new(OpenWater, 31, "Open Water", 6, "Rock"), new(Headland, 32, "Headland", 9, "Rock"),
            new(OtherAlbum, 44, "Winter Signals", 3, "Jazz")
        }.ToImmutableDictionary(album => album.Id);

    private static ReviewedNativeTrack Track(int id, Guid albumId, string album, int number, string title) =>
        new(new Guid(id, 0x415d, 0x1a11, 0x98, 0x20, 0x73, 0x59, 0x37, 0x24, 0xaf, 0x22),
            albumId, 100 + id, number, album, title,
            FormattableString.Invariant($"Aster and the Coast/{album}/{number:00} {title}.flac"), id + 1);
}
