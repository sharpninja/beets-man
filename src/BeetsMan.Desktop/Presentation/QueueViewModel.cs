using System.Collections.Immutable;
using System.ComponentModel;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Owns queue selection and edits for the active playback session.</summary>
/// <remarks>2026-11-24: Bind queue edits and report authoritative auto-save outcomes under FR-PLAYER-001#ac-queue-autosave.</remarks>
/// <remarks>2026-11-26: Dispatch the exact clicked occurrence for FR-PLAYER-001#ac-transport.</remarks>
public sealed partial class QueueViewModel : PresentationViewModel
{
    private readonly PlaybackPresentation playback;
    private DirectPeerCatalogTarget? libraryCatalog;
    private DirectPeerCatalogTarget? projectedQueueCatalog;

    [ObservableProperty] private ImmutableArray<Guid> selectedEntryIds = [];
    [ObservableProperty] private QueueEdit? pendingEdit;
    /// <summary>Gets or sets the shared display grouping of the queue.</summary>
    /// <remarks>2026-11-27: Apply a local, read-only grouping to both queue views for FR-LIBRARY-003#ac-music-grouping.</remarks>
    [ObservableProperty] private CatalogGrouping grouping;

    /// <summary>Creates the queue editor over the shared playback session.</summary>
    public QueueViewModel(PresentationServices services, PlaybackPresentation playback) : base(services, playback.SessionId)
    {
        this.playback = playback;
        playback.PropertyChanged += OnPlaybackChanged;
    }

    /// <summary>Gets the queue, including its optional playlist and latest auto-save receipt.</summary>
    public QueueSnapshot? Queue => playback.State?.Queue;

    /// <summary>Sets the Library owner used when loading a newly selected saved playlist.</summary>
    /// <remarks>2026-11-30: Keep the loaded queue independent of subsequent Library selection for FR-PLAYER-001#ac-queue-autosave.</remarks>
    internal void SelectLibraryCatalog(DirectPeerCatalogTarget? target) => libraryCatalog = target;

    protected override DirectPeerCatalogTarget? CatalogForRequest(object request) => request is LoadPlaylistQueue ? libraryCatalog : Queue?.DirectCatalog;

    /// <summary>Changes how rows are grouped in the queue views.</summary>
    /// <remarks>2026-11-27: Keep the accepted playback and playlist order untouched for FR-LIBRARY-003#ac-music-grouping.</remarks>
    [RelayCommand(CanExecute = nameof(IsGroupingChoice))]
    private void GroupQueue(CatalogGrouping choice)
    {
        if (IsGroupingChoice(choice))
            Grouping = choice;
    }

    /// <summary>Accepts only the supported choices in the Group by control.</summary>
    /// <remarks>2026-11-27: Validate queue grouping for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private static bool IsGroupingChoice(CatalogGrouping choice) => Enum.IsDefined(choice);

    [RelayCommand(CanExecute = nameof(CanLoad))]
    private Task LoadPlaylistAsync(PlaylistVersion playlist, CancellationToken token) =>
        Send(new LoadPlaylistQueue(playback.SessionId, playlist.PlaylistId, playlist.Revision), token);

    /// <summary>Returns to the exact manual queue without publishing a playlist edit.</summary>
    /// <remarks>2026-12-29: Keep Queue mode available from a loaded Playlist for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    [RelayCommand(CanExecute = nameof(CanReturnToManual))]
    private Task ReturnToManualAsync(CancellationToken token) => Queue is { } queue && CanReturnToManual()
        ? Send(new ReturnToManualQueue(playback.SessionId, queue.QueueRevision), token) : Task.CompletedTask;

    /// <summary>Starts playback of the selected queue occurrence in the shared session.</summary>
    [RelayCommand(CanExecute = nameof(CanPlayEntry))]
    private Task PlayEntryAsync(Guid entryId, CancellationToken token) => CanPlayEntry(entryId)
        ? Send(new PlayQueueEntry(playback.SessionId, entryId), token) : Task.CompletedTask;

    /// <summary>Starts the stopped Manual queue through the shared transport using its current checks.</summary>
    /// <remarks>2026-12-29: Bind the explicit Play checked action for FR-PLAYQUEUE-001#ac-checked-occurrence and ac-mode-order.</remarks>
    [RelayCommand(CanExecute = nameof(CanPlayChecked))]
    private Task PlayCheckedAsync(CancellationToken token) => CanPlayChecked()
        ? Send(new Transport(playback.SessionId, TransportAction.Play), token) : Task.CompletedTask;

    /// <summary>Changes the selected occurrence's eligibility through the shared playback owner.</summary>
    /// <remarks>2026-12-29: Use the displayed queue revision for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
    internal Task SetOccurrenceCheckAsync(Guid entryId, long queueRevision, bool isChecked) =>
        CanWrite ? Send(new SetQueueOccurrenceCheck(playback.SessionId, entryId, queueRevision, isChecked), CancellationToken.None) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task ReorderAsync(ImmutableArray<Guid> ids, CancellationToken token) => EditAsync(new QueueEdit.Reorder(ids), token);

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task RemoveAsync(ImmutableArray<Guid> ids, CancellationToken token) => EditAsync(new QueueEdit.Remove(ids), token);

    [RelayCommand(CanExecute = nameof(CanSetAutoSave))]
    private Task SetAutoSaveAsync(bool enabled, CancellationToken token) => Queue is { BackingPlaylist: not null } queue
        ? Send(new SetQueueAutoSave(playback.SessionId, enabled, queue.QueueRevision), token) : Task.CompletedTask;

    protected override void OnDisposed() => playback.PropertyChanged -= OnPlaybackChanged;

    protected override void OnWriteAvailabilityChanged()
    {
        LoadPlaylistCommand.NotifyCanExecuteChanged();
        ReturnToManualCommand.NotifyCanExecuteChanged();
        PlayEntryCommand.NotifyCanExecuteChanged();
        PlayCheckedCommand.NotifyCanExecuteChanged();
        ReorderCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        SetAutoSaveCommand.NotifyCanExecuteChanged();
    }

    private bool CanLoad() => CanWrite;
    private bool CanReturnToManual() => CanWrite && Queue is { } queue && (queue.BackingPlaylist is not null || queue.IsAlbum);
    private bool CanPlayEntry(Guid entryId) => CanWrite && playback.State is { } state &&
        state.Capabilities.HasFlag(PlaybackCapabilities.Transport) && state.Queue.Entries.Any(entry => entry.EntryId == entryId && entry.IsChecked);
    /// <summary>Offers the explicit start when the stopped Manual queue contains a checked occurrence.</summary>
    /// <remarks>2026-12-29: Keep a checked occurrence eligible without starting it for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
    private bool CanPlayChecked() => CanWrite && playback.State is { Status: TransportStatus.Stopped } state &&
        state.Queue is { IsAlbum: false, BackingPlaylist: null } && state.Capabilities.HasFlag(PlaybackCapabilities.Transport) &&
        state.Queue.Entries.Any(entry => entry.IsChecked);
    private bool CanEdit(ImmutableArray<Guid> ids) => CanWrite && Queue is { IsAlbum: false } && !ids.IsDefaultOrEmpty;
    private bool CanSetAutoSave() => CanWrite && Queue?.BackingPlaylist is not null;

    private Task EditAsync(QueueEdit edit, CancellationToken token)
    {
        if (!CanWrite || Queue is not { } queue)
            return Task.CompletedTask;
        PendingEdit = edit;
        return WriteAsync(new EditQueue(playback.SessionId, edit, queue.QueueRevision, queue.BackingPlaylist?.Revision), result =>
        {
            playback.Apply(result);
            if (result.Queue.SaveStatus != QueueSaveStatus.Conflict)
                PendingEdit = null;
        }, token, playback.Accepts);
    }

    private Task Send(ICommand<PlaybackState> request, CancellationToken token) => WriteAsync(request, playback.Apply, token, playback.Accepts);

    private void OnPlaybackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Queue?.DirectCatalog != projectedQueueCatalog)
        {
            projectedQueueCatalog = Queue?.DirectCatalog;
            SelectedEntryIds = [];
            PendingEdit = null;
            ClearFailure();
        }
        if (Queue is { } queue)
            SelectedEntryIds = [.. SelectedEntryIds.Where(id => queue.Entries.Any(entry => entry.EntryId == id))];
        OnPropertyChanged(nameof(Queue));
        OnWriteAvailabilityChanged();
    }
}
