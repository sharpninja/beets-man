using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Application.HostLibrary;
using static BeetsMan.Testing.NativeBulkMaintenanceScenario;

namespace BeetsMan.Testing;

internal enum NativeBulkMockDefect
{
    None, DropLastTarget, SwapTargets, WrongPath, HideCollision, AcceptStaleReview, AcceptChangedCollision,
    CopyChangesCatalog, RepointMovesAudio, RemoveCatalogDeletesFile, DeleteWithoutSeparateApproval, OmitReceiptTarget,
    WritesBeforeStaleRejection, OmitCollisionDecision, IgnoreSubmittedCollisionChoice, IgnoreChangedCollisionChoice,
    IgnoreCollisionDecisionRevision, ReuseReviewIdForDeletionConsent, WrongDeletionLibrary, WrongDeletionBytes,
    AcceptOtherTargetDeletionConsent, AcceptSupersededDeletionConsent
}

/// <summary>Records preview and confirmation interactions against a private, independently mutable catalog and file set.</summary>
/// <remarks>2026-12-12: The fixture has no references to the real maintenance handler or the assertion methods.</remarks>
internal sealed class NativeBulkMaintenanceMockOwner(NativeBulkMockDefect defect = NativeBulkMockDefect.None) : INativeBulkMaintenanceScenario
{
    private const string InitialNamingRule = "Organized/$album/$track $title";
    private readonly Dictionary<Guid, CapturedReview> reviews = [];
    private readonly Dictionary<Guid, ReviewedAudioDeletionConsent> deletionConsents = [];
    private readonly Dictionary<Guid, CollisionState> collisionDecisions = [];
    private ReviewedNativeOwner owner = Seed();
    private string namingRule = InitialNamingRule;

    public Task<ReviewedNativeOwner> ReadOwnerAsync() => Task.FromResult(owner);

    public Task<ReviewedNativeBulkPlan> PreviewAsync(ReviewedNativeAction action, Guid? narrowedTrack = null)
    {
        // The selection belongs to the current artist and album filter until the caller explicitly narrows it.
        var tracks = owner.Tracks.Values.Where(track => track.AlbumId != OtherAlbum && (!narrowedTrack.HasValue || track.Id == narrowedTrack))
            .OrderBy(track => track.AlbumId == OpenWater ? 0 : 1).ThenBy(track => track.Number);
        ImmutableArray<ReviewedNativeTarget> targets = [.. tracks.Select(track => BuildTarget(track, action))];
        targets = defect switch
        {
            NativeBulkMockDefect.DropLastTarget => targets.RemoveAt(targets.Length - 1),
            NativeBulkMockDefect.SwapTargets => targets.SetItem(0, targets[1]).SetItem(1, targets[0]),
            _ => targets
        };
        ImmutableArray<ReviewedNativeAlbum> albums = [.. targets.Select(target => target.Entity.AlbumId).Distinct().Select(id => owner.Albums[id])];
        ImmutableArray<ReviewedCollisionChoice> collisions = defect == NativeBulkMockDefect.OmitCollisionDecision
            ? [] : [.. targets.Where(target => target.OccupiedPath is not null).Select(ReadCollisionChoice)];
        var preview = new ReviewedNativeBulkPlan(Library, Guid.NewGuid(), owner.CatalogVersion, action, albums, targets,
            action == ReviewedNativeAction.WriteCatalogTags ? "Alternative" : null, namingRule, collisions);
        var reviewedFiles = targets.SelectMany(FileWitnessPaths).Distinct(StringComparer.Ordinal)
            .ToImmutableDictionary(path => path, path => owner.Files.GetValueOrDefault(path), StringComparer.Ordinal);
        reviews.Add(preview.Id, new(preview, reviewedFiles));
        return Task.FromResult(preview);
    }

    public Task ApplyOutsideChangeAsync(NativeReviewChange change)
    {
        var night = owner.Tracks.Values.Single(track => track.AlbumId == OpenWater && track.Number == 1);
        var destination = ComposePath(night);
        switch (change)
        {
            case NativeReviewChange.HeadlandGenre:
                UpdateAlbumGenre(Headland, "Indie Rock");
                owner = owner with { CatalogVersion = owner.CatalogVersion + 1 };
                break;
            case NativeReviewChange.CatalogVersion:
                owner = owner with { CatalogVersion = owner.CatalogVersion + 1 };
                break;
            case NativeReviewChange.TargetVersion:
                var last = owner.Tracks.Values.Single(track => track.AlbumId == Headland && track.Number == 8);
                owner = owner with { Tracks = owner.Tracks.SetItem(last.Id, last with { Revision = last.Revision + 1 }) };
                break;
            case NativeReviewChange.OccupiedFile:
                SetAudio(destination, new("replaced-existing-destination", "Blues"));
                break;
            case NativeReviewChange.SourceFile:
                SetAudio(night.Path, new("replaced-original-source", "Rock"));
                break;
            case NativeReviewChange.NewCollision:
                SetAudio(NextName(destination), new("newly-occupied-keep-both-destination", "Folk"));
                break;
            case NativeReviewChange.MissingDestination:
                owner = owner with { Files = owner.Files.Remove(destination) };
                break;
            case NativeReviewChange.NamingRules:
                namingRule = "Reorganized/$album/$track $title";
                break;
            case NativeReviewChange.VerifiedRepointDestination:
                SetAudio(destination, owner.Files[night.Path]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }
        return Task.CompletedTask;
    }

    public Task<ReviewedNativeBulkResult> ConfirmAsync(ReviewedNativeBulkApproval approval)
    {
        if (!reviews.TryGetValue(approval.PlanId, out var captured))
            return Rejected(NativeReviewStatus.Stale);

        var plan = captured.Plan;
        if (plan.Action == ReviewedNativeAction.DeleteAudio && !HasDeletionConsent(captured, approval))
            return Rejected(NativeReviewStatus.SeparateDeletionApprovalRequired);
        if (defect != NativeBulkMockDefect.AcceptStaleReview && (IsStale(plan, approval) ||
            plan.Targets.Any(target => FileChanged(captured, target.Entity.Path))))
        {
            if (defect == NativeBulkMockDefect.WritesBeforeStaleRejection)
                Execute(plan, plan.Targets[0]);
            return Rejected(NativeReviewStatus.Stale);
        }
        if (defect != NativeBulkMockDefect.AcceptChangedCollision &&
            plan.Targets.Any(target => (target.OccupiedPath is { } occupied && FileChanged(captured, occupied)) ||
                (target.PathChange is { Destination.Length: > 0 } move && FileChanged(captured, move.Destination))))
            return Rejected(NativeReviewStatus.CollisionChanged);
        if (CollisionChoiceChanged(plan, approval))
            return Rejected(NativeReviewStatus.CollisionChanged);

        if (plan.ProposedGenre is { } genre)
            foreach (var album in plan.Albums)
                UpdateAlbumGenre(album.Id, genre);
        foreach (var target in plan.Targets)
            Execute(plan, target);

        var version = plan.Action == ReviewedNativeAction.Copy ? owner.CatalogVersion : owner.CatalogVersion + 1;
        var writes = plan.Targets.Select(target => target.Entity.Id).ToImmutableArray();
        owner = owner with { CatalogVersion = version, WrittenTargets = writes };
        reviews.Remove(plan.Id);
        if (approval.AudioDeletionApprovalId is { } used)
            deletionConsents.Remove(used);
        return Task.FromResult(new ReviewedNativeBulkResult(NativeReviewStatus.Applied,
            defect == NativeBulkMockDefect.OmitReceiptTarget ? writes.RemoveAt(writes.Length - 1) : writes));
    }

    public Task CancelAsync(Guid planId)
    {
        reviews.Remove(planId);
        return Task.CompletedTask;
    }

    public Task SelectCollisionDispositionAsync(Guid targetId, NativeCollisionDisposition disposition)
    {
        var live = GetCollisionState(targetId);
        collisionDecisions[targetId] = new(disposition, live.Revision + 1);
        return Task.CompletedTask;
    }

    private CollisionState GetCollisionState(Guid targetId) =>
        collisionDecisions.GetValueOrDefault(targetId) ?? new(NativeCollisionDisposition.KeepBoth, 1);

    private ReviewedCollisionChoice ReadCollisionChoice(ReviewedNativeTarget target)
    {
        var state = GetCollisionState(target.Entity.Id);
        return new(target.Entity.Id, target.OccupiedPath!, state.Disposition, state.Revision);
    }

    private bool CollisionChoiceChanged(ReviewedNativeBulkPlan plan, ReviewedNativeBulkApproval approval)
    {
        if (defect != NativeBulkMockDefect.IgnoreSubmittedCollisionChoice &&
            !plan.CollisionChoices.SequenceEqual(approval.CollisionChoices))
            return true;
        if (defect == NativeBulkMockDefect.IgnoreChangedCollisionChoice)
            return false;
        return plan.CollisionChoices.Any(saved =>
        {
            var live = GetCollisionState(saved.TargetId);
            return saved.Disposition != NativeCollisionDisposition.KeepBoth || saved.Disposition != live.Disposition ||
                (defect != NativeBulkMockDefect.IgnoreCollisionDecisionRevision && saved.Revision != live.Revision);
        });
    }

    public Task<Guid?> ApproveAudioDeletionAsync(Guid planId)
    {
        if (!reviews.TryGetValue(planId, out var captured) || captured.Plan.Action != ReviewedNativeAction.DeleteAudio ||
            captured.Plan.CatalogVersion != owner.CatalogVersion ||
            captured.Plan.Targets.Any(target => target.Entity != owner.Tracks.GetValueOrDefault(target.Entity.Id) || FileChanged(captured, target.Entity.Path)))
            return Task.FromResult<Guid?>(null);

        var id = defect == NativeBulkMockDefect.ReuseReviewIdForDeletionConsent ? planId : Guid.NewGuid();
        var library = defect == NativeBulkMockDefect.WrongDeletionLibrary ? Guid.Empty : captured.Plan.Library;
        var targets = DeletionTargets(captured);
        if (defect == NativeBulkMockDefect.WrongDeletionBytes)
            targets = targets.SetItem(0, targets[0] with { Digest = "not-the-approved-file" });
        deletionConsents.Add(id, new(id, library, planId, captured.Plan.CatalogVersion, targets));
        return Task.FromResult<Guid?>(id);
    }

    public Task<ReviewedAudioDeletionConsent?> ReadAudioDeletionApprovalAsync(Guid approvalId) =>
        Task.FromResult(deletionConsents.GetValueOrDefault(approvalId));

    private bool HasDeletionConsent(CapturedReview captured, ReviewedNativeBulkApproval approval)
    {
        if (defect == NativeBulkMockDefect.DeleteWithoutSeparateApproval)
            return true;
        if (approval.Action != ReviewedNativeAction.DeleteAudio || approval.AudioDeletionApprovalId is not { } id ||
            !deletionConsents.TryGetValue(id, out var consent) || id == captured.Plan.Id || consent.Library != captured.Plan.Library)
            return false;
        if (defect == NativeBulkMockDefect.AcceptOtherTargetDeletionConsent)
            return true;
        if (!consent.Targets.SequenceEqual(DeletionTargets(captured)))
            return false;
        return defect == NativeBulkMockDefect.AcceptSupersededDeletionConsent ||
            (consent.PlanId == captured.Plan.Id && consent.CatalogVersion == captured.Plan.CatalogVersion);
    }

    private static ImmutableArray<ReviewedAudioDeletionTarget> DeletionTargets(CapturedReview captured) =>
        [.. captured.Plan.Targets.Select(target =>
        {
            var track = target.Entity;
            var approvedFile = captured.Files[track.Path] ??
                throw new InvalidOperationException("The separate deletion approval must identify available audio in its review.");
            return new ReviewedAudioDeletionTarget(track.Id, track.NativeKey, track.Path, track.Revision, Digest(approvedFile));
        })];

    private bool IsStale(ReviewedNativeBulkPlan plan, ReviewedNativeBulkApproval approval) =>
        approval.CatalogVersion != plan.CatalogVersion || plan.CatalogVersion != owner.CatalogVersion || approval.Action != plan.Action ||
        !string.Equals(plan.NamingRule, namingRule, StringComparison.Ordinal) ||
        plan.Albums.Any(album => album != owner.Albums.GetValueOrDefault(album.Id)) ||
        plan.Targets.Any(target => target.Entity != owner.Tracks.GetValueOrDefault(target.Entity.Id));

    private bool FileChanged(CapturedReview review, string path) =>
        review.Files.GetValueOrDefault(path) != owner.Files.GetValueOrDefault(path);

    private ReviewedNativeTarget BuildTarget(ReviewedNativeTrack track, ReviewedNativeAction action)
    {
        if (action == ReviewedNativeAction.DeleteAudio)
            return new(track, new(track.Path, string.Empty, track.Id), null, null);
        if (action is ReviewedNativeAction.WriteCatalogTags or ReviewedNativeAction.RemoveCatalog)
            return new(track, null, null, null);

        var destination = ComposePath(track);
        var collision = action is ReviewedNativeAction.Move or ReviewedNativeAction.Copy ? owner.Files.GetValueOrDefault(destination) : null;
        if (collision is null)
            return new(track, new FileMove(track.Path, destination, track.Id), null, null);
        var keepBoth = NextName(destination);
        if (defect == NativeBulkMockDefect.WrongPath)
            keepBoth = destination;
        return defect == NativeBulkMockDefect.HideCollision
            ? new(track, new FileMove(track.Path, keepBoth, track.Id), null, null)
            : new(track, new FileMove(track.Path, keepBoth, track.Id), destination, Digest(collision));
    }

    private void Execute(ReviewedNativeBulkPlan plan, ReviewedNativeTarget target)
    {
        var track = target.Entity;
        var destination = target.PathChange?.Destination;
        switch (plan.Action)
        {
            case ReviewedNativeAction.WriteCatalogTags:
                SetAudio(track.Path, owner.Files[track.Path] with { Genre = plan.ProposedGenre! });
                break;
            case ReviewedNativeAction.Move:
                CopyAudio(track.Path, destination!);
                RemoveAudio(track.Path);
                SetCatalogPath(track, destination!);
                break;
            case ReviewedNativeAction.Copy:
                CopyAudio(track.Path, destination!);
                if (defect == NativeBulkMockDefect.CopyChangesCatalog)
                    SetCatalogPath(track, destination!);
                break;
            case ReviewedNativeAction.Repoint:
                SetCatalogPath(track, destination!);
                if (defect == NativeBulkMockDefect.RepointMovesAudio)
                    RemoveAudio(track.Path);
                break;
            case ReviewedNativeAction.RemoveCatalog:
            case ReviewedNativeAction.DeleteAudio:
                owner = owner with { Tracks = owner.Tracks.Remove(track.Id) };
                if (plan.Action == ReviewedNativeAction.DeleteAudio || defect == NativeBulkMockDefect.RemoveCatalogDeletesFile)
                    RemoveAudio(track.Path);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(plan));
        }
    }

    private void UpdateAlbumGenre(Guid id, string genre)
    {
        var album = owner.Albums[id];
        owner = owner with { Albums = owner.Albums.SetItem(id, album with { Genre = genre, Revision = album.Revision + 1 }) };
    }

    private void SetCatalogPath(ReviewedNativeTrack track, string destination) =>
        owner = owner with { Tracks = owner.Tracks.SetItem(track.Id, track with { Path = destination, Revision = track.Revision + 1 }) };

    private void SetAudio(string path, ReviewedNativeFile file) => owner = owner with { Files = owner.Files.SetItem(path, file) };
    private void CopyAudio(string source, string destination) => SetAudio(destination, owner.Files[source]);
    private void RemoveAudio(string path) => owner = owner with { Files = owner.Files.Remove(path) };

    private string ComposePath(ReviewedNativeTrack track) => namingRule
        .Replace("$album", owner.Albums[track.AlbumId].Name, StringComparison.Ordinal)
        .Replace("$track", track.Number.ToString("00", CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("$title", track.Title, StringComparison.Ordinal) + Path.GetExtension(track.Path);

    private static string NextName(string path) => path[..^Path.GetExtension(path).Length] + " (2)" + Path.GetExtension(path);

    private static IEnumerable<string> FileWitnessPaths(ReviewedNativeTarget target)
    {
        yield return target.Entity.Path;
        if (target.PathChange is { Destination.Length: > 0 } move)
            yield return move.Destination;
        if (target.OccupiedPath is { } collision)
            yield return collision;
    }

    private static Task<ReviewedNativeBulkResult> Rejected(NativeReviewStatus status) => Task.FromResult(new ReviewedNativeBulkResult(status, []));

    private sealed record CapturedReview(ReviewedNativeBulkPlan Plan, ImmutableDictionary<string, ReviewedNativeFile?> Files);
    private sealed record CollisionState(NativeCollisionDisposition Disposition, long Revision);
}
