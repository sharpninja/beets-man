using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Identifies a catalog record and its specific occurrence on a music surface.</summary>
/// <remarks>2026-12-04: Keep repeated playlist and Queue entries distinct for TR-MUSICGRID-ARCH-001#ac-contract.</remarks>
public sealed record MusicGridRowKey(Guid CatalogId, Guid? OccurrenceId = null);

/// <summary>Projects one music record at its position in the complete result.</summary>
/// <remarks>2026-12-04: Use stable keys for selection, drag and activation for TEST-MUSICGRID-001.</remarks>
public sealed record MusicGridRow(MusicGridRowKey Key, CatalogRow Record)
{
    public int Offset { get; init; } = -1;
}

/// <summary>Identifies a group's complete range in the current result.</summary>
/// <remarks>2026-12-04: Keep group membership independent of the viewport for FR-MUSICGRID-001#ac-select-drag-group.</remarks>
public sealed record MusicGridGroup(int Id, string Title, int Start, int Count);

/// <summary>Describes a requested viewport range of the same continuously scrollable result.</summary>
/// <remarks>2026-12-04: Carry absolute offsets for FR-MUSICGRID-001#ac-continuous-scroll.</remarks>
public sealed record MusicGridRange(Guid ResultId, int Start, ImmutableArray<MusicGridRow> Rows);

/// <summary>Describes the complete ordered result and its initial realized range.</summary>
/// <remarks>2026-12-04: Pin the query, source revision, and group boundaries for TR-MUSICGRID-ARCH-001#ac-contract.</remarks>
public sealed record MusicGridResult(Guid ResultId, Guid SurfaceId, CatalogCategory Category, CatalogFilter Filter, CatalogSort Sort,
    long Revision, int Count, ImmutableArray<MusicGridGroup> Groups, MusicGridRange Initial, bool IsOffline)
{
    /// <summary>Identifies the stock beets criteria that established a native result's order.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query retains the exact native terms for repeat and repair without reinterpreting them as browse filters.</remarks>
    public NativeMusicGridCriteria? NativeQuery { get; init; }
}

/// <summary>Describes the native kind and ordered criteria of a music grid result.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query retains the stock beets terms including native sort.</remarks>
public sealed record NativeMusicGridCriteria(NativeEntityKind Kind, ImmutableArray<string> Terms)
{
    /// <summary>Gets the applied header sort, when one was requested after the native filter.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query pins both the stock criteria and the separate shared grid sort.</remarks>
    public CatalogSort? DisplaySort { get; init; }
}

/// <summary>Contains the complete ordered music rows used by a grid action.</summary>
/// <remarks>2026-12-04: Preserve exact occurrence identities from source selection through the destination for FR-MUSICGRID-001#ac-select-drag-group.</remarks>
public sealed record MusicGridSelection(Guid ResultId, ImmutableArray<MusicGridRow> Rows);

/// <summary>Preserves the exact source occurrences and their flattened recordings for a destination command.</summary>
public sealed record MusicGridTrackSelection(ImmutableArray<MusicGridRowKey> SourceRows, ImmutableArray<Guid> OrderedTrackIds);

/// <summary>Opens the current ordered music result for an independent grid surface.</summary>
/// <remarks>2026-12-04: Scope the result to the caller and exact catalog query for TR-MUSICGRID-ARCH-001#ac-contract.</remarks>
public sealed record OpenMusicGrid(Guid SurfaceId, CatalogCategory Category, CatalogFilter Filter, CatalogSort Sort,
    int InitialCount = 64) : IQuery<MusicGridResult>;

/// <summary>Loads virtual rows for a range of an existing music result.</summary>
/// <remarks>2026-12-04: Carry exact result identity through viewport movement for FR-MUSICGRID-001#ac-continuous-scroll.</remarks>
public sealed record ReadMusicGridRange(Guid SurfaceId, Guid ResultId, int Start, int Count) : IQuery<MusicGridRange>;

/// <summary>Resolves individual rows and groups for the active grid result.</summary>
/// <remarks>2026-12-04: Resolve complete groups while preventing stale selection and drag for TEST-MUSICGRID-001.</remarks>
public sealed record ResolveMusicGridSelection(Guid SurfaceId, Guid ResultId, ImmutableArray<MusicGridRowKey> RowKeys,
    ImmutableArray<int> GroupIds) : IQuery<MusicGridSelection>
{
    /// <summary>Requests every row of the pinned result for an explicit all-filtered action.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review keeps the full result separate from explicit row and group selections.</remarks>
    public bool EntireResult { get; init; }
}
