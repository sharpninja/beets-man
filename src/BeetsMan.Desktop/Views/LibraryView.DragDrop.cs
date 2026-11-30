using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    private static readonly DataFormat<DraftEntryDrag> DraftEntryFormat = DataFormat.CreateInProcessFormat<DraftEntryDrag>("beets-man/draft-entry");

    /// <summary>Connects the catalog and playlist drag sources to the existing playlist command owner.</summary>
    /// <remarks>2026-11-26: Bind STB03 and SCR10.C02 for FR-LIBRARY-001#ac-browse and FR-DISPATCH-001#ac-routing.</remarks>
    /// <remarks>2026-11-27: Reserve a visible outline in STB03-9 without resizing the playlist on hover for FR-LIBRARY-001#ac-browse and TEST-LIBRARY-002.</remarks>
    private void BindPlaylistDrag()
    {
        NativeDrag.Attach(details, args => (args.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext
            is LibraryDetail row ? CaptureCatalogDrag(row) : null, DragDropEffects.Copy);
        NativeDrag.Attach(draftRows, args => (args.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext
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
            if (drop.Effects == DragDropEffects.Copy)
                draft.DropTracksCommand.Execute(drop.Ids);
            else if (drop.Effects == DragDropEffects.Move)
                draft.ReorderCommand.Execute(drop.Ids);
        });
    }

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
        if (draft.Draft is not { } current || !current.Entries.Any(entry => entry.EntryId == row.Entry.EntryId))
            return null;
        var snapshot = new DraftEntryDrag(current.DraftId, current.Revision, row.Entry.EntryId);
        return () =>
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(DraftEntryFormat, snapshot));
            return data;
        };
    }

    /// <summary>Resolves a valid append or an occurrence reorder against the current visible draft.</summary>
    /// <remarks>2026-11-26: Use the target row's top or bottom half as the insertion point for FR-LIBRARY-001#ac-browse.</remarks>
    private (DragDropEffects Effects, ImmutableArray<Guid> Ids) ReadPlaylistDrop(DragEventArgs args)
    {
        if (!draftRows.IsEffectivelyEnabled || draft.Draft is not { } current)
            return default;
        if (args.DataTransfer.TryGetValue(CatalogTrackDrag.Format) is { } drag && draft.DropTracksCommand.CanExecute(drag.TrackIds))
            return (DragDropEffects.Copy, drag.TrackIds);
        if (args.DataTransfer.TryGetValue(DraftEntryFormat) is not { } move || move.DraftId != current.DraftId || move.Revision != current.Revision)
            return default;

        var target = (args.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        var line = target?.DataContext as PlaylistLine;
        var before = target is not null && args.GetPosition(target).Y < target.Bounds.Height / 2;
        var order = NativeDrag.MoveEntry(current.Entries.Select(entry => entry.EntryId), move.EntryId, line?.Entry.EntryId, before);
        return draft.ReorderCommand.CanExecute(order) ? (DragDropEffects.Move, order) : default;
    }

    /// <summary>Identifies one displayed occurrence in a captured playlist revision.</summary>
    private sealed record DraftEntryDrag(Guid DraftId, long Revision, Guid EntryId);
}

/// <summary>Transfers ordered catalog occurrences between the Library and its local list panes.</summary>
/// <remarks>2026-11-26: Preserve the selected track order in the in-process payload for FR-LIBRARY-001#ac-browse.</remarks>
internal sealed record CatalogTrackDrag(ImmutableArray<Guid> TrackIds)
{
    internal static readonly DataFormat<CatalogTrackDrag> Format = DataFormat.CreateInProcessFormat<CatalogTrackDrag>("beets-man/catalog-tracks");

    /// <summary>Creates a local transfer with the identity of each selected occurrence.</summary>
    internal static DataTransfer Create(ImmutableArray<Guid> trackIds)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(Format, new CatalogTrackDrag(trackIds)));
        return data;
    }
}
