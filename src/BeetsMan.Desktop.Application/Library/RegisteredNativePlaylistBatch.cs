using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Retains the earliest safe local catalog revision and exact saved versions for Registered playlist stages.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-002#ac-batch-commit binds all approved queue and named saves to one local review result.</remarks>
public sealed record RegisteredNativePlaylistBatchPlan(long Baseline, ImmutableArray<LibraryBatchPublishedPlaylist> Playlists);

/// <summary>Preflights the approved Registered native playlist group before any physical native batch mutation.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review finalizes the plan only from the local owning store transaction.</remarks>
public interface IRegisteredNativePlaylistBatchStore
{
    Task<Outcome<RegisteredNativePlaylistBatchPlan>> PrepareRegisteredNativePlaylistsAsync(LibraryBatchScope scope, LibraryBatchReview review,
        Guid operation, CancellationToken token);
}
