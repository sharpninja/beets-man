using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Views;

/// <summary>Owns common columns, scrolling, selection, group headers, and row activation for music surfaces.</summary>
/// <remarks>2026-12-04: Reuse Avalonia row realization and column gestures while retaining a single continuous result for FR-MUSICGRID-001.</remarks>
internal sealed partial class MusicGridControl<TRow> : DataGrid where TRow : class
{
    private VirtualRows? virtualRows;

    internal MusicGridControl()
    {
        AutoGenerateColumns = false;
        IsReadOnly = true;
        SelectionMode = DataGridSelectionMode.Extended;
        CanUserSortColumns = true;
        CanUserResizeColumns = true;
        ColumnLayout = new(this, ownsResize: true);
        LoadingRow += (_, args) =>
        {
            if (args.Row.DataContext is TRow item && virtualRows is { } current)
                current.Request(item);
        };
        LoadingRowGroup += (_, args) =>
        {
            args.RowGroupHeader.IsPropertyNameVisible = false;
            args.RowGroupHeader.IsItemCountVisible = false;
        };
    }

    protected override Type StyleKeyOverride => typeof(DataGrid);

    internal MusicGridColumnLayout<TRow> ColumnLayout { get; }
    internal Guid? ResultId => virtualRows?.Result.ResultId ?? ownedResult?.Result.ResultId;

    /// <summary>Adds a resizable wrapped text column and its fit-to-content measurement projection.</summary>
    /// <remarks>2026-12-04: Keep typography, sizing and wrap behavior in one shared component for FR-MUSICGRID-001.</remarks>
    internal DataGridColumn AddTextColumn(string title, string path, Func<TRow, string> text, double width,
        bool fixedWidth = false, double textEms = 0, string? sortPath = null)
    {
        var column = new WrappingMusicColumn
        {
            Header = title,
            Binding = new Binding(path),
            SortMemberPath = sortPath ?? path,
            Width = fixedWidth ? new(width) : new(width, DataGridLengthUnitType.Star),
            CanUserSort = true,
            CanUserResize = true
        };
        Columns.Add(column);
        ColumnLayout.Add(column, text, textEms);
        return column;
    }

    /// <summary>Removes the displayed columns before projecting a different catalog schema.</summary>
    /// <remarks>2026-12-15: FR-LIBRARY-001#ac-browse preserves Avalonia's internal group spacer when leaving grouped tracks for the artist or album list.</remarks>
    internal void ClearColumns()
    {
        while (Columns.Count > 0)
            Columns.RemoveAt(Columns.Count - 1);
        ColumnLayout.Clear();
    }

    /// <summary>Adds the same revision-bound pointer and keyboard stars to any music row projection.</summary>
    /// <remarks>2026-12-04: Keep track rating commands and typography consistent across FR-MUSICGRID-001 surfaces.</remarks>
    internal DataGridColumn AddRatingColumn(LibraryViewModel owner, Func<TRow, CatalogRow?> read, Func<TRow, Guid> occurrence,
        string automationPrefix, string sortPath)
    {
        var column = new DataGridTemplateColumn
        {
            Header = "Rating",
            SortMemberPath = sortPath,
            MinWidth = MusicRatingCell.RatingColumnWidth,
            Width = new(MusicRatingCell.RatingColumnWidth),
            CanUserSort = true,
            CanUserResize = true,
            CellTemplate = new FuncDataTemplate<TRow>((row, _) => row is null ? null :
                new MusicRatingCell(owner, () => read(row), () => occurrence(row), automationPrefix, row as INotifyPropertyChanged))
        };
        Columns.Add(column);
        ColumnLayout.Add(column, templateWidth: MusicRatingCell.RatingColumnWidth);
        return column;
    }

    /// <summary>Dispatches activation for the exact clicked row and preserves the same keyboard route.</summary>
    /// <remarks>2026-12-04: Keep occurrence activation separate from divider and rating gestures for FR-MUSICGRID-001.</remarks>
    internal void BindActivation(Func<TRow, Task> activate, Predicate<Visual>? ignore = null)
    {
        DoubleTapped += async (_, args) =>
        {
            if (args.Source is not Visual source || ignore?.Invoke(source) == true || FindRow(source)?.DataContext is not TRow row ||
                ownedSource is not null && !ContainsOwnedRow(row))
                return;
            args.Handled = true;
            await activate(row);
        };
        KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter || args.KeyModifiers != KeyModifiers.None || args.Source is not Visual source ||
                ignore?.Invoke(source) == true || (FindRow(source)?.DataContext ?? SelectedItem) is not TRow row ||
                ownedSource is not null && !ContainsOwnedRow(row))
                return;
            args.Handled = true;
            await activate(row);
        };
    }

    internal static DataGridRow? FindRow(object? source) => (source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true);

    internal static MusicGridGroup? FindGroup(object? source) => source is Visual visual &&
        visual.FindAncestorOfType<ToggleButton>(includeSelf: true) is null &&
        visual.FindAncestorOfType<DataGridRowGroupHeader>(includeSelf: true)?.DataContext is DataGridCollectionViewGroup { Key: MusicGroupHeader header }
            ? header.Group : null;

    internal void SelectResolvedGroup(MusicGridGroup group, MusicGridSelection selection)
    {
        if (virtualRows is not { } current || current.Result.ResultId != selection.ResultId ||
            group.Count != selection.Rows.Length || !current.Result.Groups.Contains(group))
            return;
        SelectResolvedRows(selection);
    }

    internal void SelectResolvedRows(MusicGridSelection selection)
    {
        if (virtualRows is not { } current || current.Result.ResultId != selection.ResultId ||
            selection.Rows.Any(row => row.Offset < 0 || row.Offset >= current.Result.Count))
            return;
        SelectedItems.Clear();
        foreach (var row in selection.Rows)
        {
            current.Apply(row.Offset, row);
            SelectedItems.Add(current[row.Offset]);
        }
    }

    internal TRow[] OrderedSelection()
    {
        if (SelectedItems.Count == 0 || ItemsSource is null)
            return [];
        if (ownedResult is { } owned)
        {
            var keys = SelectedItems.OfType<TRow>().Where(owned.Positions.ContainsKey).Select(item => owned.Positions[item]).ToImmutableArray();
            return ResolveOwnedSelection(new(owned.Result.SurfaceId, owned.Result.ResultId, keys, [])) is Outcome<MusicGridSelection>.Success resolved
                ? [.. resolved.Value.Rows.Select(row => owned.Items[row.Offset])] : [];
        }
        var selected = SelectedItems.OfType<TRow>().ToHashSet(ReferenceEqualityComparer.Instance);
        return ItemsSource.OfType<TRow>().Where(selected.Contains).ToArray();
    }

    /// <summary>Loads every selected row needed by an action without replacing the viewport rows.</summary>
    internal Task<bool> LoadSelectionAsync(TRow[] selection, CancellationToken token) =>
        virtualRows?.EnsureAvailableAsync(selection, token) ?? Task.FromResult(true);

    /// <summary>Replaces the virtual result identity or updates the active rows in place.</summary>
    /// <remarks>2026-12-04: Realize only requested row data while retaining one scroll range, columns and selection for TR-MUSICGRID-ARCH-001.</remarks>
    internal void ShowVirtual(MusicGridResult result, MusicGridRange range, Func<int, MusicGridGroup?, TRow> create,
        Action<TRow, MusicGridRow> update, Func<MusicGridViewportInput, CancellationToken, bool, Task<MusicGridRange?>> read, ILogger logger)
    {
        if (virtualRows?.Result.ResultId == result.ResultId)
        {
            virtualRows.Apply(range);
            return;
        }

        var scroll = virtualRows is { } old && old.Result.Category == result.Category && old.Result.Filter == result.Filter &&
            old.Result.Sort == result.Sort ? VerticalScrollBar()?.Value : null;
        virtualRows?.Dispose();
        virtualRows = new(result, create, update, read, logger);
        virtualRows.Apply(result.Initial);
        virtualRows.Apply(range);
        ColumnLayout.ReadFitRows = virtualRows.MeasureRowsAsync;
        ColumnLayout.FitRowCount = result.Count;
        ItemsSource = virtualRows.View;
        SelectedItems.Clear();
        if (scroll is { } position && position > 0)
            Dispatcher.UIThread.Post(() =>
            {
                if (ResultId == result.ResultId && VerticalScrollBar() is { } bar)
                    bar.Value = Math.Clamp(position, bar.Minimum, bar.Maximum);
            }, DispatcherPriority.Loaded);
    }

    private ScrollBar? VerticalScrollBar() => this.GetVisualDescendants().OfType<ScrollBar>()
        .FirstOrDefault(bar => bar.Name == "PART_VerticalScrollbar");

    internal void ClearVirtual()
    {
        virtualRows?.Dispose();
        virtualRows = null;
        ColumnLayout.ReadFitRows = null;
        ItemsSource = null;
    }

    private sealed class VirtualRows : IDisposable
    {
        private const int RangeSize = 64;
        private readonly Func<int, MusicGridGroup?, TRow> create;
        private readonly Action<TRow, MusicGridRow> update;
        private readonly Func<MusicGridViewportInput, CancellationToken, bool, Task<MusicGridRange?>> read;
        private readonly ILogger logger;
        private readonly CancellationTokenSource lifetime = new();
        private readonly TRow[] rows;
        private readonly Dictionary<TRow, int> positions = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<int> requested = [];
        private readonly bool[] available;
        private bool disposed;

        internal VirtualRows(MusicGridResult result, Func<int, MusicGridGroup?, TRow> create, Action<TRow, MusicGridRow> update,
            Func<MusicGridViewportInput, CancellationToken, bool, Task<MusicGridRange?>> read, ILogger logger)
        {
            Result = result;
            this.create = create;
            this.update = update;
            this.read = read;
            this.logger = logger;
            rows = new TRow[result.Count];
            available = new bool[result.Count];
            var groupIndex = 0;
            for (var index = 0; index < rows.Length; index++)
            {
                if (groupIndex < result.Groups.Length && index >= result.Groups[groupIndex].Start + result.Groups[groupIndex].Count)
                    groupIndex++;
                var group = groupIndex < result.Groups.Length ? result.Groups[groupIndex] : null;
                rows[index] = create(index, group);
                positions.Add(rows[index], index);
            }
            if (result.Groups.IsDefaultOrEmpty)
                View = rows;
            else
            {
                var grouped = new DataGridCollectionView(rows);
                grouped.GroupDescriptions.Add(new BoundGroups(result.Groups, positions));
                View = grouped;
            }
        }

        internal MusicGridResult Result { get; }
        internal TRow this[int offset] => rows[offset];
        internal System.Collections.IEnumerable View { get; }

        internal void Request(TRow item)
        {
            if (disposed || !positions.TryGetValue(item, out var position) || available[position])
                return;
            var offset = position / RangeSize * RangeSize;
            if (requested.Add(offset))
                Dispatcher.UIThread.Post(() =>
                {
                    if (!disposed)
                        _ = DesktopFaults.ObserveBackgroundAsync(() => LoadAsync(offset), logger, lifetime.Token);
                }, DispatcherPriority.Background);
        }

        private async Task LoadAsync(int offset)
        {
            if (disposed)
                return;
            try
            {
                if (await read(new(Result.ResultId, offset, RangeSize), lifetime.Token, true) is { } range && !disposed)
                    Apply(range);
            }
            finally { requested.Remove(offset); }
        }

        internal async Task<bool> EnsureAvailableAsync(TRow[] selection, CancellationToken token)
        {
            if (disposed)
                return false;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            var offsets = selection.Select(item => positions.GetValueOrDefault(item, -1)).ToArray();
            if (offsets.Any(position => position < 0))
                return false;
            foreach (var offset in offsets.Where(position => !available[position]).Select(position => position / RangeSize * RangeSize).Distinct())
            {
                if (await read(new(Result.ResultId, offset, RangeSize), request.Token, true) is not { } range || disposed)
                    return false;
                Apply(range);
            }
            return !request.IsCancellationRequested && offsets.All(position => available[position]);
        }

        internal void Apply(MusicGridRange range)
        {
            if (range.ResultId != Result.ResultId || range.Start < 0 || range.Start > rows.Length - range.Rows.Length)
                return;
            for (var index = 0; index < range.Rows.Length; index++)
                Apply(range.Start + index, range.Rows[index]);
        }

        internal void Apply(int offset, MusicGridRow row)
        {
            update(rows[offset], row);
            available[offset] = true;
        }

        internal async IAsyncEnumerable<TRow> MeasureRowsAsync([EnumeratorCancellation] CancellationToken token)
        {
            for (var start = 0; start < rows.Length; start += RangeSize)
            {
                var end = Math.Min(rows.Length, start + RangeSize);
                if (available.AsSpan(start, end - start).IndexOf(false) < 0)
                {
                    for (var index = start; index < end; index++)
                        yield return rows[index];
                }
                else
                {
                    if (await read(new(Result.ResultId, start, RangeSize), token, false) is not { } range || disposed)
                        yield break;
                    foreach (var entry in range.Rows)
                    {
                        var sample = create(-1, null);
                        update(sample, entry);
                        yield return sample;
                    }
                }
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            lifetime.Cancel();
            lifetime.Dispose();
        }
    }

    private sealed class BoundGroups : DataGridGroupDescription
    {
        private readonly ImmutableArray<MusicGridGroup> groups;
        private readonly IReadOnlyDictionary<TRow, int> positions;

        internal BoundGroups(ImmutableArray<MusicGridGroup> groups, IReadOnlyDictionary<TRow, int> positions)
        {
            this.groups = groups;
            this.positions = positions;
            GroupKeys.AddRange(groups.Select(group => new MusicGroupHeader(group)));
        }

        public override object GroupKeyFromItem(object item, int level, CultureInfo culture)
        {
            var slot = positions[(TRow)item];
            var low = 0;
            var high = groups.Length - 1;
            while (low < high)
            {
                var middle = low + (high - low + 1) / 2;
                if (groups[middle].Start <= slot)
                    low = middle;
                else
                    high = middle - 1;
            }
            return GroupKeys[low];
        }
    }
}

/// <summary>Displays a heading without losing its action identity or merging unrelated groups.</summary>
/// <remarks>2026-12-04: Bind header clicks and drags to the exact group under FR-MUSICGRID-001#ac-select-drag-group.</remarks>
internal sealed record MusicGroupHeader(MusicGridGroup Group)
{
    public override string ToString() => Group.Title;
}
