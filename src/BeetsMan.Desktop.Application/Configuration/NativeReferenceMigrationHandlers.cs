using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Coordinates read-only review, listener approval and durable app-owned native reference cutover.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection revalidates exact source and destination evidence immediately before an approved write.</remarks>
public sealed class NativeReferenceMigrationHandlers(NativeReferenceMigrationScope scope, INativeReferenceMigrationStore store,
    INativeLibraryBindingStore bindings, INativeLibraryWorker worker) :
    ICommandHandler<PreviewNativeReferenceMigration, NativeReferenceMigrationReview>,
    ICommandHandler<ApproveNativeReferenceMigration, NativeReferenceMigrationReceipt>,
    ICommandHandler<CancelNativeReferenceMigration, bool>,
    ICommandHandler<CompleteEmptyNativeReferenceMigration, NativeReferenceMigrationReceipt>,
    IQueryHandler<GetNativeReferenceMigrationStatus, NativeReferenceMigrationStatus>, IDisposable
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly SemaphoreSlim lane = new(1, 1);
    private NativeReferenceMigrationReview? pending;

    /// <summary>Registers the review, approval, cancellation and activation conditions for this profile.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterCommand<PreviewNativeReferenceMigration, NativeReferenceMigrationReview>(this)
        .RegisterCommand<ApproveNativeReferenceMigration, NativeReferenceMigrationReceipt>(this)
        .RegisterCommand<CancelNativeReferenceMigration, bool>(this)
        .RegisterCommand<CompleteEmptyNativeReferenceMigration, NativeReferenceMigrationReceipt>(this)
        .RegisterQuery<GetNativeReferenceMigrationStatus, NativeReferenceMigrationStatus>(this);

    /// <inheritdoc />
    public Task<Outcome<NativeReferenceMigrationStatus>> HandleAsync(GetNativeReferenceMigrationStatus query,
        RequestContext context, CancellationToken token) => store.ReadNativeReferenceMigrationStatusAsync(scope, token);

    /// <inheritdoc />
    public async Task<Outcome<NativeReferenceMigrationReview>> HandleAsync(PreviewNativeReferenceMigration command,
        CommandContext context, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            pending = null;
            var result = await BuildReviewAsync(Guid.NewGuid(), token).ConfigureAwait(false);
            if (result is Outcome<NativeReferenceMigrationReview>.Success success)
                pending = success.Value;
            return result;
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeReferenceMigrationReceipt>> HandleAsync(ApproveNativeReferenceMigration command,
        CommandContext context, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var previous = await store.ReadNativeReferenceMigrationReceiptAsync(scope.ProfileId, command.ReviewId, token).ConfigureAwait(false);
            if (previous is not Outcome<NativeReferenceMigrationReceipt?>.Success { Value: var receipt })
                return Forward<NativeReferenceMigrationReceipt?, NativeReferenceMigrationReceipt>(previous);
            if (receipt is not null)
                return receipt.Review.Scope == scope && receipt.ReviewDigest == command.ReviewDigest
                    ? new Outcome<NativeReferenceMigrationReceipt>.Success(receipt)
                    : new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-review-identity-reused", receipt.BindingRevision);
            if (pending is not { } review || review.ReviewId != command.ReviewId || review.ComputeDigest() != command.ReviewDigest)
                return new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-review-stale", null);

            var refreshed = await BuildReviewAsync(review.ReviewId, token).ConfigureAwait(false);
            if (refreshed is not Outcome<NativeReferenceMigrationReview>.Success { Value: var latest })
                return Forward<NativeReferenceMigrationReview, NativeReferenceMigrationReceipt>(refreshed);
            if (latest.ComputeDigest() != command.ReviewDigest)
            {
                pending = null;
                return new Outcome<NativeReferenceMigrationReceipt>.Conflict("native-migration-evidence-changed", latest.BindingRevision);
            }

            var result = await store.CommitNativeReferenceMigrationAsync(latest, token).ConfigureAwait(false);
            if (result is Outcome<NativeReferenceMigrationReceipt>.Success or Outcome<NativeReferenceMigrationReceipt>.Conflict)
                pending = null;
            return result;
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> HandleAsync(CancelNativeReferenceMigration command, CommandContext context, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var found = pending?.ReviewId == command.ReviewId;
            if (found)
                pending = null;
            return new Outcome<bool>.Success(found);
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public Task<Outcome<NativeReferenceMigrationReceipt>> HandleAsync(CompleteEmptyNativeReferenceMigration command,
        CommandContext context, CancellationToken token) => store.CompleteEmptyNativeReferenceMigrationAsync(scope, token);

    /// <inheritdoc />
    public void Dispose() => lane.Dispose();

    /// <summary>Collects exact evidence while leaving both the native and legacy databases unchanged.</summary>
    private async Task<Outcome<NativeReferenceMigrationReview>> BuildReviewAsync(Guid reviewId, CancellationToken token)
    {
        var selected = await bindings.ReadNativeLibraryBindingAsync(scope.ProfileId, token).ConfigureAwait(false);
        if (selected is not Outcome<NativeLibraryBinding?>.Success { Value: var binding })
            return Forward<NativeLibraryBinding?, NativeReferenceMigrationReview>(selected);
        if (binding is null || binding.MigrationReviewId is not null)
            return new Outcome<NativeReferenceMigrationReview>.Conflict("native-migration-binding-unavailable", binding?.Revision);

        var references = await store.ReadLegacyReferencesAsync(scope, token).ConfigureAwait(false);
        if (references is not Outcome<ImmutableArray<NativeLegacyReference>>.Success { Value: var source })
            return Forward<ImmutableArray<NativeLegacyReference>, NativeReferenceMigrationReview>(references);

        var inspection = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect,
            new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot)), token).ConfigureAwait(false);
        if (inspection is not { Status: NativeWorkerStatus.Success, Inspection: { Capabilities.ReadCatalog: true } destination })
            return new Outcome<NativeReferenceMigrationReview>.DependencyFailure(inspection.Code ?? "native-migration-catalog-unavailable", true);
        if (destination.Capabilities.CapabilityDigest != binding.CapabilityDigest || !SameRoot(destination.Options.MusicRoot, binding.MusicRoot))
            return new Outcome<NativeReferenceMigrationReview>.Conflict("native-migration-destination-changed", binding.Revision);

        var mapped = await bindings.ReadNativeEntityKeysAsync(binding.LibraryId, binding.LocalCatalogId, token).ConfigureAwait(false);
        if (mapped is not Outcome<ImmutableArray<NativeEntityKey>>.Success { Value: var mappings })
            return Forward<ImmutableArray<NativeEntityKey>, NativeReferenceMigrationReview>(mapped);

        var entries = RetainIncompleteDrafts(Match(source, destination, mappings, SameRoot(scope.LegacyMusicRoot, binding.MusicRoot)));
        var ratingTrackIds = entries.Where(entry => entry.CanApply && entry.Source.Kind == NativeLegacyReferenceKind.Rating)
            .Select(entry => entry.Item!.StableEntityId).Distinct().ToImmutableArray();
        var accepted = await store.ReadMigrationRatingsAsync(binding.LibraryId, ratingTrackIds, token).ConfigureAwait(false);
        if (accepted is not Outcome<ImmutableArray<NativeMigrationRating>>.Success { Value: var ratings })
            return Forward<ImmutableArray<NativeMigrationRating>, NativeReferenceMigrationReview>(accepted);
        var ratingsByTrack = ratings.ToDictionary(rating => rating.StableTrackId, rating => rating.Rating);
        return new Outcome<NativeReferenceMigrationReview>.Success(new(1, reviewId, scope, binding.LibraryId, binding.LocalCatalogId,
            binding.Revision, [.. entries.Select(entry => CompareAcceptedRating(entry, ratingsByTrack))]));
    }

    /// <summary>Requires a unique native Item and an independent, exactly scoped Album match when an occurrence names one.</summary>
    private static ImmutableArray<NativeReferenceMigrationEntry> Match(ImmutableArray<NativeLegacyReference> source,
        NativeCatalogInspection native, ImmutableArray<NativeEntityKey> mappings, bool sameRoot)
    {
        var items = native.Items.Where(item => item.Kind == NativeEntityKind.Item).ToLookup(item => RelativePath(item.RelativeAudioPath) ?? string.Empty, PathComparer);
        var sourcePaths = source.Where(reference => RelativePath(reference.RelativePath) is not null)
            .ToLookup(reference => RelativePath(reference.RelativePath) ?? string.Empty, PathComparer);
        var keys = mappings.ToLookup(key => (key.EntityKind, key.NativeKey, key.NativeIdentityDigest));
        var albums = native.Albums.Where(album => album.Kind == NativeEntityKind.Album)
            .ToLookup(album => (album.NativeKey, album.IdentityDigest));
        var albumContexts = mappings.Where(mapping => mapping.EntityKind == NativeEntityKind.Album).ToLookup(mapping => mapping.StableEntityId);

        return [.. source.Select(reference =>
        {
            NativeReferenceMigrationEntry Retain(NativeReferenceMigrationDisposition disposition) => new(reference, disposition, null, null, null);

            if (reference.Kind == NativeLegacyReferenceKind.PendingPlaylist)
                return Retain(NativeReferenceMigrationDisposition.PendingPlaylist);
            if (!sameRoot)
                return Retain(NativeReferenceMigrationDisposition.DifferentRoot);
            if (RelativePath(reference.RelativePath) is not { } path || reference.TrackDigest is null)
                return Retain(NativeReferenceMigrationDisposition.Missing);
            var found = items[path].Take(2).ToArray();
            if (found.Length == 0)
                return Retain(NativeReferenceMigrationDisposition.Missing);
            if (found.Length > 1 || sourcePaths[path].Select(other => other.TrackId).Distinct().Take(2).Count() > 1)
                return Retain(NativeReferenceMigrationDisposition.Ambiguous);
            var item = found[0];
            var observed = keys[(NativeEntityKind.Item, item.NativeKey, item.IdentityDigest)].Take(2).ToArray();
            if (observed.Length != 1)
                return Retain(NativeReferenceMigrationDisposition.UnverifiedItem);

            NativeEntityKey? albumKey = null;
            if (reference.AlbumContextId is { } context)
            {
                var observedAlbums = albumContexts[context].Take(2).ToArray();
                if (observedAlbums.Length != 1 ||
                    albums[(observedAlbums[0].NativeKey, observedAlbums[0].NativeIdentityDigest)].Take(2).Count() != 1)
                    return Retain(NativeReferenceMigrationDisposition.UnverifiedAlbum);
                albumKey = observedAlbums[0];
            }
            return new(reference, NativeReferenceMigrationDisposition.Move, observed[0], albumKey, null);
        })];
    }

    /// <summary>Keeps a legacy draft under its original profile when any occurrence cannot be mapped.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection preserves the complete ordered contents of an unresolved draft.</remarks>
    private static ImmutableArray<NativeReferenceMigrationEntry> RetainIncompleteDrafts(ImmutableArray<NativeReferenceMigrationEntry> entries)
    {
        var incomplete = entries.Where(entry => entry.Source.Kind == NativeLegacyReferenceKind.Draft && !entry.CanApply)
            .Select(entry => entry.Source.OwnerKey).ToHashSet(StringComparer.Ordinal);
        return [.. entries.Select(entry => entry.Source.Kind == NativeLegacyReferenceKind.Draft && entry.CanApply &&
            incomplete.Contains(entry.Source.OwnerKey)
                ? entry with { Disposition = NativeReferenceMigrationDisposition.UnverifiedDraft }
                : entry)];
    }

    private static NativeReferenceMigrationEntry CompareAcceptedRating(NativeReferenceMigrationEntry entry,
        Dictionary<Guid, NativeAcceptedTrackRating> ratings)
    {
        if (!entry.CanApply || entry.Source.Kind != NativeLegacyReferenceKind.Rating ||
            !ratings.TryGetValue(entry.Item!.StableEntityId, out var rating))
            return entry;
        var same = rating.Rating == entry.Source.Rating && rating.AcceptedTrackRevision <= entry.Item.LastObservedRevision;
        return entry with
        {
            Disposition = same ? NativeReferenceMigrationDisposition.ReuseRating : NativeReferenceMigrationDisposition.RatingConflict,
            BeforeRating = rating
        };
    }

    private static bool SameRoot(string first, string second) =>
        Path.IsPathFullyQualified(first) && Path.IsPathFullyQualified(second) &&
        PathComparer.Equals(Path.TrimEndingDirectorySeparator(first), Path.TrimEndingDirectorySeparator(second));

    private static string? RelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains(':') || path.Any(char.IsControl))
            return null;
        var normalized = OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
        if (normalized.Split('/').Any(segment => segment is "" or "." or ".."))
            return null;
        return normalized;
    }

    private static Outcome<TTarget> Forward<TSource, TTarget>(Outcome<TSource> outcome) => outcome switch
    {
        Outcome<TSource>.Invalid invalid => new Outcome<TTarget>.Invalid(invalid.Issues),
        Outcome<TSource>.Conflict conflict => new Outcome<TTarget>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TSource>.Cancelled => new Outcome<TTarget>.Cancelled(),
        Outcome<TSource>.DependencyFailure failure => new Outcome<TTarget>.DependencyFailure(failure.Code, failure.Retryable),
        _ => throw new InvalidOperationException("Only failed outcomes can be forwarded.")
    };
}
