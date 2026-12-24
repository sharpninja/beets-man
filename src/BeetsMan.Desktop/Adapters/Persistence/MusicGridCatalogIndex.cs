using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Retains the current immutable ordered result for each catalog surface.</summary>
/// <remarks>2026-12-04: Fence virtual ranges and complete group selections for TR-MUSICGRID-ARCH-001#ac-contract.</remarks>
internal sealed class MusicGridCatalogIndex
{
    internal const int MaximumRange = 512;
    private readonly Lock gate = new();
    private readonly Dictionary<(Guid Surface, Guid? Origin), ActiveResult> surfaces = [];

    internal static bool IsValid(OpenMusicGrid request) => request.SurfaceId != Guid.Empty && request.Filter is not null && request.Sort is not null &&
        Enum.IsDefined(request.Category) && Enum.IsDefined(request.Sort.Key) && Enum.IsDefined(request.Sort.Grouping) &&
        request.InitialCount is > 0 and <= MaximumRange &&
        (request.Sort.Grouping == CatalogGrouping.None || request.Category is CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search) &&
        (request.Sort.Key != CatalogSortKey.PlaylistOrder || request is { Category: CatalogCategory.Tracks, Filter.PlaylistId: not null });

    internal Guid BeginOpen(Guid surface, Guid? origin)
    {
        var attempt = Guid.NewGuid();
        var key = (surface, origin);
        lock (gate)
        {
            var previous = surfaces.GetValueOrDefault(key)?.Snapshot;
            surfaces[key] = new(attempt, previous);
        }
        return attempt;
    }

    internal Outcome<MusicGridResult> Open(OpenMusicGrid request, Guid? origin, Guid attempt, MusicGridCatalogRevision revision, bool offline,
        ImmutableArray<IndexedMusicGridRow> rows, ImmutableArray<MusicGridGroup> groups, MusicGridAvailability availability, CancellationToken token)
    {
        var positions = new Dictionary<MusicGridRowKey, int>(rows.Length);
        for (var offset = 0; offset < rows.Length; offset++)
        {
            token.ThrowIfCancellationRequested();
            if (!positions.TryAdd(rows[offset].Row.Key, offset))
                return new Outcome<MusicGridResult>.Invalid([new("duplicate-music-grid-occurrence")]);
        }

        var snapshot = new Snapshot(attempt, revision, rows, groups, positions);
        var initial = MaterializeRange(snapshot, 0, request.InitialCount, availability, token);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var key = (request.SurfaceId, origin);
            if (!surfaces.TryGetValue(key, out var current) || current.Attempt != attempt)
                return new Outcome<MusicGridResult>.Cancelled();
            surfaces[key] = current with { Snapshot = snapshot };
        }

        return new Outcome<MusicGridResult>.Success(new(attempt, request.SurfaceId, request.Category, request.Filter, request.Sort,
            revision.CatalogRevision, rows.Length, groups, initial, offline));
    }

    internal Outcome<MusicGridRange> Read(ReadMusicGridRange query, Guid? origin, MusicGridCatalogRevision revision,
        MusicGridAvailability availability, CancellationToken token)
    {
        if (query.SurfaceId == Guid.Empty || query.ResultId == Guid.Empty || query.Start < 0 || query.Count is <= 0 or > MaximumRange)
            return new Outcome<MusicGridRange>.Invalid([new("invalid-music-grid-range")]);
        if (Find(query.SurfaceId, origin, query.ResultId, revision) is not { } snapshot)
            return new Outcome<MusicGridRange>.Conflict("stale-music-grid-result", revision.CatalogRevision);
        if (query.Start > snapshot.Rows.Length)
            return new Outcome<MusicGridRange>.Invalid([new("invalid-music-grid-range", nameof(query.Start))]);

        return new Outcome<MusicGridRange>.Success(MaterializeRange(snapshot, query.Start, query.Count, availability, token));
    }

    /// <summary>Refreshes row metadata after verifying that the accepted order and revision are still current.</summary>
    internal bool RefreshRows(MusicGridResult result, Guid? origin, MusicGridCatalogRevision revision, ImmutableArray<IndexedMusicGridRow> rows)
    {
        lock (gate)
        {
            var key = (result.SurfaceId, origin);
            if (!surfaces.TryGetValue(key, out var active) || active.Snapshot is not { } current ||
                current.Id != result.ResultId || current.Revision != revision ||
                !current.Rows.Select(item => item.Row.Key).SequenceEqual(rows.Select(item => item.Row.Key)))
                return false;
            surfaces[key] = active with { Snapshot = current with { Rows = rows } };
            return true;
        }
    }

    /// <summary>Resolves a current result's explicit members or complete ordered row set.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review retains exact all-filtered intent without using realized viewport rows.</remarks>
    internal Outcome<MusicGridSelection> Resolve(ResolveMusicGridSelection query, Guid? origin, MusicGridCatalogRevision revision,
        MusicGridAvailability availability, CancellationToken token)
    {
        if (query.SurfaceId == Guid.Empty || query.ResultId == Guid.Empty ||
            query.EntireResult && (!query.RowKeys.IsDefaultOrEmpty || !query.GroupIds.IsDefaultOrEmpty))
            return new Outcome<MusicGridSelection>.Invalid([new("invalid-music-grid-selection")]);
        if (Find(query.SurfaceId, origin, query.ResultId, revision) is not { } snapshot)
            return new Outcome<MusicGridSelection>.Conflict("stale-music-grid-result", revision.CatalogRevision);
        if (query.EntireResult)
            return new Outcome<MusicGridSelection>.Success(new(snapshot.Id,
                MaterializeRange(snapshot, 0, snapshot.Rows.Length, availability, token).Rows));

        var positions = new SortedSet<int>();
        foreach (var key in query.RowKeys.IsDefault ? [] : query.RowKeys)
        {
            token.ThrowIfCancellationRequested();
            if (key is null || !snapshot.Positions.TryGetValue(key, out var offset))
                return new Outcome<MusicGridSelection>.Invalid([new("unknown-music-grid-row", nameof(query.RowKeys))]);
            positions.Add(offset);
        }
        foreach (var id in query.GroupIds.IsDefault ? [] : query.GroupIds)
        {
            if (id < 0 || id >= snapshot.Groups.Length)
                return new Outcome<MusicGridSelection>.Invalid([new("unknown-music-grid-group", nameof(query.GroupIds))]);
            var group = snapshot.Groups[id];
            for (var offset = group.Start; offset < group.Start + group.Count; offset++)
            {
                token.ThrowIfCancellationRequested();
                positions.Add(offset);
            }
        }

        var selection = ImmutableArray.CreateBuilder<MusicGridRow>(positions.Count);
        foreach (var offset in positions)
        {
            token.ThrowIfCancellationRequested();
            selection.Add(Materialize(snapshot.Rows[offset], availability) with { Offset = offset });
        }
        return new Outcome<MusicGridSelection>.Success(new(snapshot.Id, selection.MoveToImmutable()));
    }

    private Snapshot? Find(Guid surface, Guid? origin, Guid result, MusicGridCatalogRevision revision)
    {
        lock (gate)
        {
            var snapshot = surfaces.GetValueOrDefault((surface, origin))?.Snapshot;
            return snapshot?.Id == result && snapshot.Revision == revision ? snapshot : null;
        }
    }

    private static MusicGridRange MaterializeRange(Snapshot snapshot, int start, int count, MusicGridAvailability availability, CancellationToken token)
    {
        var length = Math.Min(count, snapshot.Rows.Length - start);
        var rows = ImmutableArray.CreateBuilder<MusicGridRow>(length);
        for (var offset = start; offset < start + length; offset++)
        {
            token.ThrowIfCancellationRequested();
            rows.Add(Materialize(snapshot.Rows[offset], availability) with { Offset = offset });
        }
        return new(snapshot.Id, start, rows.MoveToImmutable());
    }

    private static MusicGridRow Materialize(IndexedMusicGridRow indexed, MusicGridAvailability availability) => indexed.IsTrack
        ? indexed.Row with { Record = indexed.Row.Record with { Availability = availability(indexed.Row.Key.CatalogId, indexed.CommittedPath) } }
        : indexed.Row;

    private sealed record ActiveResult(Guid Attempt, Snapshot? Snapshot);

    private sealed record Snapshot(Guid Id, MusicGridCatalogRevision Revision, ImmutableArray<IndexedMusicGridRow> Rows,
        ImmutableArray<MusicGridGroup> Groups, IReadOnlyDictionary<MusicGridRowKey, int> Positions);
}

/// <summary>Preserves the complete catalog, agreement and local batch revision fence.</summary>
/// <remarks>2026-12-04: Prevent retired scope or updated data from driving grid actions under TR-MUSICGRID-ARCH-001#ac-contract.</remarks>
internal sealed record MusicGridCatalogRevision(Guid Catalog, long CatalogRevision, Guid? BatchOrigin, long BatchRevision,
    Guid? Agreement = null, Guid? Snapshot = null);

/// <summary>Retains the committed media reference beside the effective staged row metadata.</summary>
/// <remarks>2026-12-04: Preserve committed playback paths while reflecting private batch edits for FR-LIBRARY-002.</remarks>
internal sealed record IndexedMusicGridRow(MusicGridRow Row, bool IsTrack, string? CommittedPath);

/// <summary>Reads live availability using the owning catalog's media boundary.</summary>
/// <remarks>2026-12-04: Resolve only the rows requested by a viewport or selection under TR-MUSICGRID-ARCH-001.</remarks>
internal delegate TrackAvailability MusicGridAvailability(Guid track, string? committedPath);
