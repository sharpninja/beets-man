using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Reads and writes stars through the selected catalog's native owner.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating uses the known native projection only to locate the exact owning Item and expected binding.</remarks>
internal sealed class SelectedNativeTrackRatings(LiteDbDesktopPlaylistStore store, LiteDbCatalogReader reader, LibraryBatchScope scope)
    : INativeTrackRatingWorkspace
{
    /// <inheritdoc />
    public Task<Outcome<SelectedNativeTrackRating?>> ReadSelectedAsync(Guid track, bool writable, CancellationToken token)
    {
        if (!reader.TryReadNativeRatingSelection(track, out var selected))
            return Task.FromResult<Outcome<SelectedNativeTrackRating?>>(new Outcome<SelectedNativeTrackRating?>.Success(null));
        if (selected is null)
            return Task.FromResult<Outcome<SelectedNativeTrackRating?>>(new Outcome<SelectedNativeTrackRating?>.Invalid([new("library-track-unavailable")]));
        return store.ReadSelectedNativeTrackRatingAsync(scope, selected, writable, token);
    }

    /// <inheritdoc />
    public Task<Outcome<TrackRatingState>> WriteSelectedAsync(NativeTrackRatingSelection selection, SetTrackRating command, Guid operation, CancellationToken token) =>
        reader.TryReadNativeRatingSelection(command.TrackId, out var current) && current == selection
            ? store.WriteSelectedNativeTrackRatingAsync(scope, selection, command, operation, token)
            : Task.FromResult<Outcome<TrackRatingState>>(new Outcome<TrackRatingState>.Conflict("native-track-rating-binding-changed", null));
}

public sealed partial class LiteDbCatalogReader
{
    /// <summary>Distinguishes a missing Item in the selected native view from a still-selected legacy profile.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating prohibits legacy fallback for a native stable track ID.</remarks>
    internal bool TryReadNativeRatingSelection(Guid track, out NativeTrackRatingSelection? selection)
    {
        var state = Volatile.Read(ref nativeCatalog);
        selection = state is not null && state.Rows.RatingTargets.TryGetValue(track, out var target)
            ? new(target, state.Rows.Binding.ProfileId, state.Rows.Binding.Revision, state.Agreement, state.Snapshot) : null;
        return state is not null;
    }
}
