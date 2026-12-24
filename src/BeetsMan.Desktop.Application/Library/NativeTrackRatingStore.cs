using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Reads and commits scoped app-owned ratings for native Items.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps accepted native ratings separate from the pending library batch and legacy catalog.</remarks>
public interface INativeTrackRatingStore
{
    /// <summary>Joins an exact native Item to its current mapping revision and accepted rating.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating distinguishes a missing native Item, no rating record, and an accepted clear.</remarks>
    Task<Outcome<NativeTrackRatingSnapshot>> ReadNativeTrackRatingAsync(NativeTrackRatingTarget target, CancellationToken cancellationToken);

    /// <summary>Joins exact native Items to accepted ratings from one read lane in the supplied order.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating scopes browse results to the native Items still owned by the selected catalog.</remarks>
    Task<Outcome<ImmutableArray<NativeTrackRatingSnapshot>>> ReadNativeTrackRatingsAsync(Guid libraryId, Guid localCatalogId,
        ImmutableArray<NativeTrackRatingTarget> targets, CancellationToken cancellationToken);

    /// <summary>Commits the rating, next mapping revision, and original stable receipt together.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories requires atomic app-owned effects and exact replay.</remarks>
    Task<Outcome<NativeTrackRatingReceipt>> SetNativeTrackRatingAsync(NativeTrackRatingMutation mutation, CancellationToken cancellationToken);
}
