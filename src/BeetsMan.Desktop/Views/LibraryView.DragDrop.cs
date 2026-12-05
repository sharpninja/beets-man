using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    private static readonly DataFormat<DraftEntryDrag> DraftEntryFormat = DataFormat.CreateInProcessFormat<DraftEntryDrag>("beets-man/draft-entry");

    /// <summary>Connects the catalog and playlist drag sources to the existing playlist command owner.</summary>
    /// <remarks>2026-11-26: Bind STB03 and SCR10.C02 for FR-LIBRARY-001#ac-browse and FR-DISPATCH-001#ac-routing.</remarks>
    /// <remarks>2026-11-27: Reserve a visible outline in STB03-9 without resizing the playlist on hover for FR-LIBRARY-001#ac-browse and TEST-LIBRARY-002.</remarks>
    private void BindPlaylistDrag(Func<PointerPressedEventArgs, IDataTransfer, DragDropEffects, Task<DragDropEffects>>? transferCatalogDrag)
    {
        NativeDrag.AttachAsync(details, CaptureGridDrag, DragDropEffects.Copy, transferCatalogDrag);
        details.AddHandler(InputElement.TappedEvent, async (_, args) =>
        {
            if (MusicGridControl<LibraryDetail>.FindGroup(args.Source) is not { } group || details.ResultId is not { } result)
                return;
            args.Handled = true;
            await SelectGroupAsync(result, group, CancellationToken.None);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        NativeDrag.Attach(draftRows, args => (args.Source is not Visual visual || !IsRatingInput(visual)) &&
            MusicGridControl<PlaylistLine>.FindRow(args.Source)?.DataContext
            is PlaylistLine row ? CaptureDraftEntryDrag(row) : null, DragDropEffects.Move);
        draftRows.BorderThickness = new Thickness(2);
        DragDrop.SetAllowDrop(draftRows, true);
        draftRows.AddHandler(DragDrop.DragOverEvent, (_, args) =>
        {
            args.DragEffects = ReadPlaylistDrop(args).Effects;
            if (args.DragEffects == DragDropEffects.None)
                draftRows.ClearValue(BorderBrushProperty);
            else
                draftRows.BorderBrush = Brushes.SeaGreen;
            args.Handled = true;
        });
        draftRows.AddHandler(DragDrop.DragLeaveEvent, (_, _) => draftRows.ClearValue(BorderBrushProperty));
        draftRows.AddHandler(DragDrop.DropEvent, (_, args) =>
        {
            var drop = ReadPlaylistDrop(args);
            draftRows.ClearValue(BorderBrushProperty);
            args.DragEffects = drop.Effects;
            args.Handled = true;
            if (drop.Selection is { SourceRows.IsDefaultOrEmpty: true } legacy)
                draft.DropTracksCommand.Execute(legacy.OrderedTrackIds);
            else if (drop.Selection is { } selection)
                draft.DropMusicSelectionCommand.Execute(selection);
            else if (drop.Effects == DragDropEffects.Move)
                draft.ReorderCommand.Execute(drop.Ids);
        });
    }

    private Func<CancellationToken, Task<DataTransfer?>>? CaptureGridDrag(PointerPressedEventArgs args)
    {
        if (details.ResultId is not { } result || !library.HasActionableMusicResult)
            return null;
        if (MusicGridControl<LibraryDetail>.FindGroup(args.Source) is { } group)
            return token => CreateMusicGroupDragAsync(result, group, token);
        if (args.Source is Visual visual && IsRatingInput(visual) ||
            MusicGridControl<LibraryDetail>.FindRow(args.Source)?.DataContext is not LibraryDetail { IsLoaded: true } row)
            return null;

        var selection = details.OrderedSelection();
        if (!selection.Contains(row))
            selection = [row];
        return async token => await ResolveSelectedRowsAsync(result, selection, token) is { Rows.IsDefaultOrEmpty: false } resolved
            ? CatalogTrackDrag.Create(resolved, () => IsCurrentMusicResult(result), library.IsPersonalMusicCatalog) : null;
    }

    private async Task<MusicGridSelection?> ResolveSelectedRowsAsync(Guid result, LibraryDetail[] selected, CancellationToken token)
    {
        if (!IsCurrentMusicResult(result) || !await details.LoadSelectionAsync(selected, token) || !IsCurrentMusicResult(result))
            return null;
        ImmutableArray<MusicGridRowKey> keys = [.. selected.Select(item => new MusicGridRowKey(item.Catalog.Id, item.Catalog.PlaylistEntryId))];
        return await library.ResolveMusicSelectionAsync(new(result, keys, []), token);
    }

    internal async Task<DataTransfer?> CreateMusicGroupDragAsync(Guid result, MusicGridGroup group, CancellationToken token) =>
        await SelectGroupAsync(result, group, token) is { } selected
            ? CatalogTrackDrag.Create(selected, () => IsCurrentMusicResult(result), library.IsPersonalMusicCatalog) : null;

    internal async Task<MusicGridSelection?> SelectGroupAsync(Guid result, MusicGridGroup group, CancellationToken token)
    {
        if (!IsCurrentMusicResult(result) ||
            await library.ResolveMusicSelectionAsync(new(result, [], [group.Id]), token) is not { } selected ||
            !IsCurrentMusicResult(result))
            return null;

        replacingRows = true;
        try { details.SelectResolvedGroup(group, selected); }
        finally { replacingRows = false; }
        selectedWholeGroup = true;
        UpdateSelection();
        return selected;
    }

    private bool IsCurrentMusicResult(Guid result) => library.HasActionableMusicResult && details.ResultId == result;

    /// <summary>Captures the catalog's selected occurrences in Details order or the single originating row.</summary>
    /// <remarks>2026-11-26: Preserve repeated tracks and extended selection on STB03 before Avalonia applies the pending click.</remarks>
    internal Func<DataTransfer>? CaptureCatalogDrag(LibraryDetail row)
    {
        if (details.ItemsSource is not IEnumerable<LibraryDetail> rows || !rows.Any(candidate => ReferenceEquals(candidate, row)))
            return null;
        var selected = details.SelectedItems.Cast<LibraryDetail>().Select(item => item.SelectionId).ToHashSet();
        ImmutableArray<Guid> tracks = selected.Contains(row.SelectionId)
            ? [.. rows.Where(item => selected.Contains(item.SelectionId)).SelectMany(item => item.Catalog.TrackIds)]
            : row.Catalog.TrackIds;
        return tracks.IsDefaultOrEmpty ? null : () => CatalogTrackDrag.Create(tracks);
    }

    /// <summary>Captures the exact draft and revision before moving one displayed occurrence.</summary>
    /// <remarks>2026-11-26: Discard a STB03 reorder if the draft advances or is replaced before the drop.</remarks>
    internal Func<DataTransfer>? CaptureDraftEntryDrag(PlaylistLine row)
    {
        if (draftRows.ResultId is not { } result || !draftRows.ContainsOwnedRow(row) ||
            draftRows.CollectionView?.SortDescriptions.Count > 0 || draft.Draft is not { } current ||
            !current.Entries.Any(entry => entry.EntryId == row.Entry.EntryId))
            return null;
        var snapshot = new DraftEntryDrag(result, current.DraftId, current.Revision, row.Entry.EntryId);
        return () =>
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(DraftEntryFormat, snapshot));
            return data;
        };
    }

    /// <summary>Resolves a valid append or an occurrence reorder against the current visible draft.</summary>
    /// <remarks>2026-11-26: Use the target row's top or bottom half as the insertion point for FR-LIBRARY-001#ac-browse.</remarks>
    private (DragDropEffects Effects, ImmutableArray<Guid> Ids, MusicGridTrackSelection? Selection) ReadPlaylistDrop(DragEventArgs args)
    {
        if (!draftRows.IsEffectivelyEnabled || draft.Draft is not { } current)
            return default;
        if (args.DataTransfer.TryGetValue(CatalogTrackDrag.Format) is { IsCurrent: true } drag &&
            draft.DropMusicSelectionCommand.CanExecute(drag.Selection))
            return (DragDropEffects.Copy, [], drag.Selection);
        if (draftRows.CollectionView?.SortDescriptions.Count > 0 || args.DataTransfer.TryGetValue(DraftEntryFormat) is not { } move ||
            move.ResultId != draftRows.ResultId || move.DraftId != current.DraftId || move.Revision != current.Revision)
            return default;

        var target = MusicGridControl<PlaylistLine>.FindRow(args.Source);
        var line = target?.DataContext as PlaylistLine;
        var before = target is not null && args.GetPosition(target).Y < target.Bounds.Height / 2;
        var order = NativeDrag.MoveEntry(current.Entries.Select(entry => entry.EntryId), move.EntryId, line?.Entry.EntryId, before);
        return draft.ReorderCommand.CanExecute(order) ? (DragDropEffects.Move, order, null) : default;
    }

    /// <summary>Identifies one displayed occurrence in a captured playlist revision.</summary>
    private sealed record DraftEntryDrag(Guid ResultId, Guid DraftId, long Revision, Guid EntryId);
}

/// <summary>Transfers ordered catalog occurrences between the Library and its local list panes.</summary>
/// <remarks>2026-11-26: Preserve the selected track order in the in-process payload for FR-LIBRARY-001#ac-browse.</remarks>
internal sealed record CatalogTrackDrag(ImmutableArray<Guid> TrackIds, ImmutableArray<MusicGridRowKey> SourceRows = default,
    Func<bool>? VerifySource = null, bool IsPersonalCatalog = false)
{
    internal static readonly DataFormat<CatalogTrackDrag> Format = DataFormat.CreateInProcessFormat<CatalogTrackDrag>("beets-man/catalog-tracks");
    internal bool IsCurrent => VerifySource?.Invoke() != false;
    internal MusicGridTrackSelection Selection => new(SourceRows.IsDefault ? [] : SourceRows, TrackIds);

    /// <summary>Creates a local transfer with the identity of each selected occurrence.</summary>
    internal static DataTransfer Create(ImmutableArray<Guid> trackIds)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(Format, new CatalogTrackDrag(trackIds)));
        return data;
    }

    /// <summary>Transfers all resolved occurrence identities and verifies the source at the destination.</summary>
    /// <remarks>2026-12-04: Keep repeated rows in exact order and reject a retired source for FR-MUSICGRID-001.</remarks>
    internal static DataTransfer Create(MusicGridSelection selection, Func<bool> isCurrent, bool isPersonalCatalog)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(Format, new CatalogTrackDrag([.. selection.Rows.SelectMany(row => row.Record.TrackIds)],
            [.. selection.Rows.Select(row => row.Key)], isCurrent, isPersonalCatalog)));
        return data;
    }
}
