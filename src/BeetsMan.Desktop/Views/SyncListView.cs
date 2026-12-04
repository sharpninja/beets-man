using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the staged files for a selected device and accepts a saved playlist from the Library.</summary>
/// <remarks>2026-11-26: Route STB10 playlist drops through the exact active plan for FR-FILESYNC-001#ac-playlist-drop.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class SyncListView : UserControl
{
    private readonly SyncListViewModel model;
    private readonly ListBox files = new() { MinHeight = 108 };
    private readonly TextBlock guidance = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border dropZone;

    /// <summary>Binds the visible drop zone to the staged-list command owner.</summary>
    internal SyncListView(SyncListViewModel model)
    {
        this.model = model;
        AutomationProperties.SetAutomationId(this, "Sync.Staged.Drop");
        AutomationProperties.SetAutomationId(files, "Sync.Staged.Files");
        AutomationProperties.SetName(files, "Staged files");
        AutomationProperties.SetAutomationId(guidance, "Sync.Staged.Status");
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DragLeaveEvent, DragLeave);
        AddHandler(DragDrop.DropEvent, Drop);

        dropZone = new Border
        {
            BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, Child = guidance
        }.WithSpacing(padding: new Thickness(12));
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { dropZone, files } }.WithSpacing(rowGap: 8);
        Grid.SetRow(files, 1);
        Content = layout;
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            ProjectPlan();
        };
        DetachedFromVisualTree += (_, _) => model.PropertyChanged -= ModelChanged;
        ProjectPlan();
    }

    /// <summary>Shows the backend's planned files and keeps playlist references inside the playlist entry.</summary>
    private void ProjectPlan()
    {
        var plan = model.Plan;
        files.ItemsSource = plan is { Entries.IsDefaultOrEmpty: false } ? plan.Entries.Select(entry => new StagedFileLine(entry)).ToArray() : [];
        guidance.Text = model.Failure is { } failure ? failure.Issues.FirstOrDefault()?.Code ?? failure.Code ?? "The playlist could not be staged." :
            plan is null ? "Choose a device and player before adding tracks or a playlist." : "Drop tracks or saved playlists here.";
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SyncListViewModel.Plan) or nameof(PresentationViewModel.Failure))
            ProjectPlan();
    }

    private void DragOver(object? sender, DragEventArgs args)
    {
        args.DragEffects = TryGetPlaylist(args.DataTransfer, out _) || GetMusicSelection(args.DataTransfer) is not null
            ? DragDropEffects.Copy : DragDropEffects.None;
        dropZone.BorderBrush = args.DragEffects == DragDropEffects.Copy ? Brushes.SeaGreen : Brushes.LightGray;
        args.Handled = true;
    }

    private void DragLeave(object? sender, DragEventArgs args) => dropZone.BorderBrush = Brushes.LightGray;

    /// <summary>Dispatches one valid local playlist drop without running the file publication command.</summary>
    private void Drop(object? sender, DragEventArgs args)
    {
        dropZone.BorderBrush = Brushes.LightGray;
        args.DragEffects = DragDropEffects.None;
        if (TryGetPlaylist(args.DataTransfer, out var playlist))
        {
            model.DropSavedPlaylistCommand.Execute(playlist);
            args.DragEffects = DragDropEffects.Copy;
        }
        else if (GetMusicSelection(args.DataTransfer) is { } selection)
        {
            model.DropMusicSelectionCommand.Execute(selection);
            args.DragEffects = DragDropEffects.Copy;
        }
        args.Handled = true;
    }

    private bool TryGetPlaylist(IDataTransfer data, out Guid playlist) =>
        Guid.TryParse(data.TryGetValue(PlaylistDrag.Format), out playlist) && IsEffectivelyEnabled &&
        model.DropSavedPlaylistCommand.CanExecute(playlist);

    private MusicGridTrackSelection? GetMusicSelection(IDataTransfer data) =>
        IsEffectivelyEnabled && data.TryGetValue(CatalogTrackDrag.Format) is { IsCurrent: true, IsPersonalCatalog: true } drag &&
        model.DropMusicSelectionCommand.CanExecute(drag.Selection) ? drag.Selection : null;

    /// <summary>Keeps the exact relative file identity and playlist format available for visible review.</summary>
    internal sealed record StagedFileLine(ExportEntry Entry)
    {
        public string Destination => Entry.Destination;
        public override string ToString() => Entry is ExportEntry.Playlist playlist
            ? $"{Destination} ({playlist.Format.ToUpperInvariant()})" : Destination;
    }
}

/// <summary>Transfers only an in-process saved playlist identity between Library and Sync.</summary>
/// <remarks>2026-11-26: Keep local drag data scoped to FR-FILESYNC-001#ac-playlist-drop rather than accepting arbitrary text or files.</remarks>
internal static class PlaylistDrag
{
    internal static readonly DataFormat<string> Format = DataFormat.CreateInProcessFormat<string>("beets-man/saved-playlist-id");

    /// <summary>Creates the payload from the saved playlist's stable identity.</summary>
    internal static DataTransfer Create(Guid playlist)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(Format, playlist.ToString("D")));
        return data;
    }
}
