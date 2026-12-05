using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Collections;
using Avalonia.Threading;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Views;

internal sealed partial class MusicGridControl<TRow> where TRow : class
{
    private readonly Guid ownedSurface = Guid.NewGuid();
    private readonly MusicGridCatalogIndex ownedIndex = new();
    private DataGridCollectionView? ownedSource;
    private Func<TRow, MusicGridRow>? describeOwnedRow;
    private MusicGridCatalogRevision? ownedRevision;
    private CatalogGrouping ownedGrouping;
    private OwnedResult? ownedResult;
    private bool refreshingOwnedRows;
    internal MusicGridResult? OwnedSnapshot => ownedResult?.Result;

    /// <summary>Binds the accepted draft or playback snapshot to the common continuous result index.</summary>
    /// <remarks>2026-12-04: Fence local range, activation and reorder intents by result for TR-MUSICGRID-ARCH-001.</remarks>
    internal void ShowOwnedRows(DataGridCollectionView source, Guid owner, long revision, CatalogGrouping grouping, Func<TRow, MusicGridRow> describe)
    {
        ownedRevision = new(owner, revision, null, 0);
        ownedGrouping = grouping;
        describeOwnedRow = describe;
        if (!ReferenceEquals(ownedSource, source))
        {
            ClearOwnedRows();
            ownedSource = source;
            ownedSource.CollectionChanged += OwnedOrderChanged;
            ItemsSource = ownedSource;
        }
        PublishOwnedResult();
    }

    internal void ClearOwnedRows()
    {
        if (ownedSource is not null)
            ownedSource.CollectionChanged -= OwnedOrderChanged;
        ownedSource = null;
        ownedResult = null;
        ColumnLayout.ReadFitRows = null;
    }

    /// <summary>Refreshes one accepted list without publishing intermediate rows or losing its scroll position.</summary>
    internal void RefreshOwnedRows(Action refresh, bool retainViewport)
    {
        var scroll = retainViewport ? VerticalScrollBar()?.Value : null;
        var source = ownedSource;
        var result = ownedResult?.Result.ResultId;
        refreshingOwnedRows = true;
        try { refresh(); }
        finally { refreshingOwnedRows = false; }
        if (scroll is > 0)
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(source, ownedSource) && result == ResultId && VerticalScrollBar() is { } bar)
                    bar.Value = Math.Clamp(scroll.Value, bar.Minimum, bar.Maximum);
            }, DispatcherPriority.Loaded);
    }

    private void OwnedOrderChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (!refreshingOwnedRows)
            PublishOwnedResult();
    }

    private void PublishOwnedResult()
    {
        if (ownedSource is not { } source || describeOwnedRow is not { } describe || ownedRevision is not { } revision)
            return;

        var items = source.OfType<TRow>().ToImmutableArray();
        var projected = items.Select(item => new IndexedMusicGridRow(describe(item), false, null)).ToImmutableArray();
        var groups = ImmutableArray.CreateBuilder<MusicGridGroup>();
        var offset = 0;
        if (source.Groups is { } grouped)
        {
            foreach (var group in grouped.OfType<DataGridCollectionViewGroup>())
            {
                var count = group.Items.Count;
                var title = Convert.ToString(group.Key, CultureInfo.CurrentCulture) ?? "Unknown";
                groups.Add(new(groups.Count, title, offset, count));
                offset += count;
            }
        }
        var bounds = groups.ToImmutable();
        var direction = source.SortDescriptions.FirstOrDefault();
        var key = direction?.PropertyPath?.Split('.').LastOrDefault() switch
        {
            "Title" => CatalogSortKey.Title,
            "Artist" => CatalogSortKey.Artist,
            "Album" => CatalogSortKey.Album,
            "Duration" => CatalogSortKey.Duration,
            "Rating" => CatalogSortKey.Rating,
            _ => CatalogSortKey.PlaylistOrder
        };
        var sort = new CatalogSort(key, direction?.Direction == System.ComponentModel.ListSortDirection.Descending) { Grouping = ownedGrouping };
        var result = UpdateOwnedIndex(revision, sort, projected, bounds);
        if (result is null)
        {
            ownedResult = null;
            return;
        }
        var positions = new Dictionary<TRow, MusicGridRowKey>(items.Length, ReferenceEqualityComparer.Instance);
        for (var index = 0; index < items.Length; index++)
            positions.Add(items[index], projected[index].Row.Key);
        ownedResult = new(result, revision, items, positions);
        ColumnLayout.ReadFitRows = MeasureOwnedRowsAsync;
        ColumnLayout.FitRowCount = result.Count;
    }

    private MusicGridResult? UpdateOwnedIndex(MusicGridCatalogRevision revision, CatalogSort sort, ImmutableArray<IndexedMusicGridRow> rows,
        ImmutableArray<MusicGridGroup> groups)
    {
        if (ownedResult is { } previous && previous.Revision == revision && previous.Result.Sort == sort &&
            previous.Result.Groups.SequenceEqual(groups) && ownedIndex.RefreshRows(previous.Result, null, revision, rows) &&
            ownedIndex.Read(new(ownedSurface, previous.Result.ResultId, 0, 64), null, revision, UnusedAvailability, CancellationToken.None)
                is Outcome<MusicGridRange>.Success refreshed)
            return previous.Result with { Initial = refreshed.Value };

        var request = new OpenMusicGrid(ownedSurface, CatalogCategory.Tracks, new(), sort);
        var attempt = ownedIndex.BeginOpen(ownedSurface, null);
        return ownedIndex.Open(request, null, attempt, revision, false, rows, groups, UnusedAvailability,
            CancellationToken.None) is Outcome<MusicGridResult>.Success opened ? opened.Value : null;
    }

    internal Outcome<MusicGridRange> ReadOwnedRange(ReadMusicGridRange query) => ownedResult is { } active
        ? ownedIndex.Read(query, null, active.Revision, UnusedAvailability, CancellationToken.None)
        : new Outcome<MusicGridRange>.Conflict("stale-music-grid-result", 0);

    internal Outcome<MusicGridSelection> ResolveOwnedSelection(ResolveMusicGridSelection query) => ownedResult is { } active
        ? ownedIndex.Resolve(query, null, active.Revision, UnusedAvailability, CancellationToken.None)
        : new Outcome<MusicGridSelection>.Conflict("stale-music-grid-result", 0);

    internal bool ContainsOwnedRow(TRow item) => ownedResult?.Positions.ContainsKey(item) == true;

    private async IAsyncEnumerable<TRow> MeasureOwnedRowsAsync([EnumeratorCancellation] CancellationToken token)
    {
        if (ownedResult is not { } active)
            yield break;
        for (var start = 0; start < active.Result.Count; start += 128)
        {
            token.ThrowIfCancellationRequested();
            if (ReadOwnedRange(new(ownedSurface, active.Result.ResultId, start, 128)) is not Outcome<MusicGridRange>.Success range)
                yield break;
            foreach (var row in range.Value.Rows)
                yield return active.Items[row.Offset];
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
    }

    private static TrackAvailability UnusedAvailability(Guid track, string? path) => TrackAvailability.Unknown;

    private sealed record OwnedResult(MusicGridResult Result, MusicGridCatalogRevision Revision, ImmutableArray<TRow> Items,
        IReadOnlyDictionary<TRow, MusicGridRowKey> Positions);
}
