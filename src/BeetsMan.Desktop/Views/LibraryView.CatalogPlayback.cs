using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    /// <summary>Projects the Library actions for the current category.</summary>
    /// <remarks>2026-11-27: Bind SCR06.C01, SCR07.C01 and SCR07.C02 under FR-LIBRARY-001#ac-browse.</remarks>
    private void PresentCatalogActions(CatalogCategory category)
    {
        var albums = category == CatalogCategory.Albums;
        openArtist.IsVisible = category == CatalogCategory.Artists;
        openAlbum.IsVisible = albums;
        enqueue.Command = albums ? library.QueueAlbumCommand : library.AddToQueueCommand;
        var label = albums ? "Queue album" : "Add to queue";
        AutomationProperties.SetAutomationId(enqueue, albums ? "SCR07.C02" : "Library.AddToQueue");
        AutomationProperties.SetName(enqueue, label);
        ToolTip.SetTip(enqueue, label);
    }

    /// <summary>Follows a confirmed Play Now result from the same active catalog selection.</summary>
    /// <remarks>2026-11-27: Respect later navigation, failure and the accepted occurrence for FR-PLAYER-001#ac-transport and FR-DISPATCH-001#ac-update.</remarks>
    private void BindSelectedPlayback(ShellViewModel owningShell, PlaybackViewModel player)
    {
        var command = library.PlaySelectionCommand;
        play.IsEnabled = command.CanExecute(play.CommandParameter);
        play.AttachedToVisualTree += (_, _) =>
        {
            command.CanExecuteChanged += AvailabilityChanged;
            AvailabilityChanged(null, EventArgs.Empty);
        };
        play.DetachedFromVisualTree += (_, _) => command.CanExecuteChanged -= AvailabilityChanged;
        play.PropertyChanged += (_, args) =>
        {
            if (args.Property == Button.CommandParameterProperty)
                AvailabilityChanged(null, EventArgs.Empty);
        };
        play.Click += async (_, _) =>
        {
            if (play.CommandParameter is not ImmutableArray<Guid> selected || !command.CanExecute(selected))
                return;
            var origin = owningShell.State;
            var page = library.Page;
            var gridResult = details.ResultId;
            await command.ExecuteAsync(selected);
            if (library.PlayedSelection is not { Status: TransportStatus.Playing, ActiveTrackId: { } track, ActiveQueueEntryId: { } entry } ||
                player.State is not { Status: TransportStatus.Playing } active || active.ActiveTrackId != track || active.ActiveQueueEntryId != entry ||
                owningShell.State != origin || details.ResultId != gridResult ||
                library.Page?.Category != page?.Category || library.Page?.Filter != page?.Filter ||
                play.CommandParameter is not ImmutableArray<Guid> current || !selected.AsSpan().SequenceEqual(current.AsSpan()) ||
                !play.IsEffectivelyVisible || TopLevel.GetTopLevel(play) is null)
                return;
            var route = new WorkspaceRoute(Workspace.NowPlaying);
            if (owningShell.NavigateCommand.CanExecute(route))
                await owningShell.NavigateCommand.ExecuteAsync(route);
        };

        void AvailabilityChanged(object? sender, EventArgs args) => play.IsEnabled = command.CanExecute(play.CommandParameter);
    }
}
