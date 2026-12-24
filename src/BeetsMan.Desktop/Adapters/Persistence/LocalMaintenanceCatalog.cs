using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Projects each track's local catalog membership and proposed path from the active batch.</summary>
/// <remarks>2026-11-24: Keep pending organization and removal visible to the originating desktop for FR-LIBRARY-002#ac-batch-local and ac-batch-revert.</remarks>
internal sealed class LocalMaintenanceCatalog
{
    /// <summary>Represents the authoritative projection when there is no local origin scope.</summary>
    public static LocalMaintenanceCatalog Unscoped { get; } = new(null, 0, []);

    private readonly HashSet<Guid> removed = [];
    private readonly Dictionary<Guid, string> proposedPaths = [];
    private readonly Dictionary<Guid, int?> proposedRatings = [];
    private readonly Dictionary<Guid, ImmutableSortedDictionary<string, string?>> proposedTags = [];

    /// <summary>Folds the ordered maintenance effects for the given origin and batch revision.</summary>
    public LocalMaintenanceCatalog(Guid? origin, long revision, ImmutableArray<LibraryBatchEntry> entries)
    {
        Origin = origin;
        Revision = revision;
        foreach (var entry in entries)
        {
            switch (entry.Change)
            {
                case LibraryBatchChange.Remove removal:
                    removed.UnionWith(removal.Plan.TrackIds);
                    break;
                case LibraryBatchChange.Organize organize:
                    foreach (var move in organize.Plan.Moves)
                        if (move.TrackId != Guid.Empty)
                            proposedPaths[move.TrackId] = move.Destination;
                    break;
                case LibraryBatchChange.TrackRating rating:
                    proposedRatings[rating.TrackId] = rating.Rating;
                    break;
                case LibraryBatchChange.TrackTags tags:
                    AddTags(tags.TrackId, tags.Changes);
                    break;
                case LibraryBatchChange.NativeMetadata { Intent: { TargetKind: NativeEntityKind.Item, Before: not null, Accepted: null } } removal:
                    removed.Add(removal.Intent.StableEntityId);
                    break;
                case LibraryBatchChange.NativeMetadata { Intent: { TargetKind: NativeEntityKind.Item, Before: { } before, Accepted: { } after } edit }:
                    var baseline = NativeReplicaTrackTagPatch.Visible(before);
                    var accepted = NativeReplicaTrackTagPatch.Visible(after);
                    AddTags(edit.StableEntityId, baseline.Keys.Union(accepted.Keys, StringComparer.Ordinal)
                        .Where(field => !string.Equals(baseline.GetValueOrDefault(field), accepted.GetValueOrDefault(field), StringComparison.Ordinal))
                        .ToImmutableSortedDictionary(field => field, field => accepted.GetValueOrDefault(field), StringComparer.Ordinal));
                    break;
            }
        }
    }

    private void AddTags(Guid trackId, ImmutableSortedDictionary<string, string?> changes) =>
        proposedTags[trackId] = proposedTags.TryGetValue(trackId, out var previous) ? previous.SetItems(changes) : changes;

    /// <summary>Identifies the desktop scope used when issuing a page cursor.</summary>
    public Guid? Origin { get; }

    /// <summary>Gets the local revision used with the independent authoritative catalog revision.</summary>
    public long Revision { get; }

    /// <summary>Returns whether the working catalog still includes the track.</summary>
    public bool Includes(Guid trackId) => !removed.Contains(trackId);

    /// <summary>Returns the proposed display path or the committed path when no move is staged.</summary>
    public string? RelativePath(Guid trackId, string? committed) => proposedPaths.TryGetValue(trackId, out var proposed) ? proposed : committed;

    /// <summary>Projects a pending rating, including an explicit clear, over the committed value.</summary>
    /// <remarks>2026-11-27: Apply FR-LIBRARY-003#ac-rating-batch before catalog sorting and paging.</remarks>
    public int? Rating(Guid trackId, int? committed) => proposedRatings.GetValueOrDefault(trackId, committed);

    /// <summary>Returns the final value of each field staged for one track in the active batch.</summary>
    /// <remarks>2026-11-30: Preview the shared Library edits locally for FR-LIBRARY-002#ac-batch-local.</remarks>
    internal ImmutableSortedDictionary<string, string?>? Tags(Guid trackId) => proposedTags.GetValueOrDefault(trackId);

    /// <summary>Lists tag edits that need to be projected onto a native snapshot.</summary>
    internal IReadOnlyDictionary<Guid, ImmutableSortedDictionary<string, string?>> TagEdits => proposedTags;
}
