using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Owns ordered playlist edits and retains user input through validation or conflicts.</summary>
/// <remarks>2026-11-24: Bind the catalog playlist workflow and preserve offline drafts for FR-LIBRARY-001#ac-browse and FR-RECORDS-001#ac-offline.</remarks>
/// <remarks>2026-11-24: Preserve the authoritative backing revision when staging a local save for FR-LIBRARY-002#ac-batch-local.</remarks>
/// <remarks>2026-11-25: Present the accepted stage and clear its receipt at batch resolution for FR-LIBRARY-002#ac-batch-review and ac-batch-revert.</remarks>
public sealed partial class PlaylistDraftViewModel(PresentationServices services, Guid ownerId, PlaybackPresentation playback, Guid? primaryCatalog = null)
    : PresentationViewModel(services, ownerId)
{
    private PlaylistDraft? draft;
    private PlaylistSavedReceipt? saved;
    private DirectPeerCatalogTarget? libraryCatalog;
    private DirectPeerCatalogTarget? draftCatalog;
    private DraftProjection? privateDraft;
    private readonly Dictionary<DirectPeerCatalogTarget, DraftProjection> sharedDrafts = [];

    [ObservableProperty] private string name = string.Empty;
    [ObservableProperty] private LibraryBatchStageReceipt? stagedSave;

    /// <summary>Gets the authoritative draft and entry order.</summary>
    public PlaylistDraft? Draft => draft;

    /// <summary>Gets the last committed playlist receipt for this draft.</summary>
    public PlaylistSavedReceipt? Saved => saved;

    protected override DirectPeerCatalogTarget? CatalogForRequest(object request) => draftCatalog;

    /// <summary>Restores the editable draft for the selected Library while retaining other catalog drafts.</summary>
    /// <remarks>2026-11-30: Keep draft names and exact shared playlist versions independent for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal void SelectCatalog(DirectPeerCatalogTarget? target)
    {
        if (libraryCatalog == target)
            return;
        libraryCatalog = target;
        ShowDraft(target);
    }

    /// <summary>Moves the draft projection to the catalog that owns its input.</summary>
    /// <remarks>2026-11-30: Keep a copied queue draft bound to that queue's catalog for FR-PLAYER-001#ac-queue-autosave.</remarks>
    private void ShowDraft(DirectPeerCatalogTarget? target)
    {
        if (draftCatalog == target)
            return;
        var previous = new DraftProjection(draft, saved, Name, StagedSave);
        if (draftCatalog is { } prior)
            sharedDrafts[prior] = previous;
        else
            privateDraft = previous;

        draftCatalog = target;
        Activate(Scope.OwnerId);
        var snapshot = target is { } next ? sharedDrafts.GetValueOrDefault(next) : privateDraft;
        SetProperty(ref draft, snapshot?.Draft, nameof(Draft));
        SetProperty(ref saved, snapshot?.Saved, nameof(Saved));
        Name = snapshot?.Name ?? string.Empty;
        StagedSave = snapshot?.StagedSave;
        OnWriteAvailabilityChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task NewAsync(CancellationToken token) => CreateLibraryDraftAsync(new PlaylistDraftSource.Empty(), token);

    [RelayCommand(CanExecute = nameof(CanCopyQueue))]
    private Task CreateFromQueueAsync(CancellationToken token)
    {
        if (!CanCopyQueue() || playback.State?.Queue is not { } queue)
            return Task.CompletedTask;
        ShowDraft(queue.DirectCatalog);
        return CreateAsync(new PlaylistDraftSource.QueueSnapshot(playback.SessionId, queue.QueueRevision,
            [.. queue.Entries.Select(entry => entry.TrackId)])
        {
            AlbumContexts = [.. queue.Entries.Select(entry => entry.AlbumContextId)]
        }, token);
    }

    [RelayCommand]
    private Task OpenAsync(Guid draftId, CancellationToken token) =>
        ReadAsync(new GetPlaylistDraft(draftId), "draft", ApplyDraft, token,
            result => result.DraftId == draftId && IsCurrentRevision(result));

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task EditSavedPlaylistAsync(PlaylistVersion playlist, CancellationToken token) =>
        CreateLibraryDraftAsync(new PlaylistDraftSource.SavedPlaylist(playlist.PlaylistId, playlist.Revision), token);

    [RelayCommand(CanExecute = nameof(CanAddTracks))]
    private Task AddSelectedAsync(ImmutableArray<Guid> tracks, CancellationToken token) => CanAddTracks(tracks)
        ? EditAsync(new PlaylistDraftEdit.Append(tracks), token) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanAddTracks))]
    private Task DropTracksAsync(ImmutableArray<Guid> tracks, CancellationToken token) => CanAddTracks(tracks)
        ? EditAsync(new PlaylistDraftEdit.Append(tracks), token) : Task.CompletedTask;

    /// <summary>Appends the resolved recordings in order and retains the source occurrence keys on the command.</summary>
    /// <remarks>2026-12-04: Keep all matching group occurrences at the playlist boundary for FR-MUSICGRID-001.</remarks>
    [RelayCommand(CanExecute = nameof(CanDropMusicSelection))]
    private Task DropMusicSelectionAsync(MusicGridTrackSelection? selection, CancellationToken token) =>
        selection is not null && CanDropMusicSelection(selection)
            ? EditAsync(new PlaylistDraftEdit.Append(selection.OrderedTrackIds) { SourceRows = selection.SourceRows }, token)
            : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanEditEntries))]
    private Task ReorderAsync(ImmutableArray<Guid> entries, CancellationToken token) => EditAsync(new PlaylistDraftEdit.Reorder(entries), token);

    [RelayCommand(CanExecute = nameof(CanEditEntries))]
    private Task RemoveTracksAsync(ImmutableArray<Guid> entries, CancellationToken token) => EditAsync(new PlaylistDraftEdit.Remove(entries), token);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync(CancellationToken token)
    {
        if (draft is not { } captured)
            return Task.CompletedTask;
        var submittedName = Name;
        return WriteAsync(new SavePlaylist(captured.DraftId, submittedName, captured.Revision, captured.BasePlaylist?.Revision), result =>
        {
            if (draft is { } current && current.DraftId == result.DraftId)
            {
                StagedSave = result.LocalBatch;
                if (result.LocalBatch is { } stage)
                {
                    Services.PresentBatchStage(stage);
                    return;
                }
                var committed = current with
                {
                    BasePlaylist = new(result.PlaylistId, result.Revision), Name = submittedName,
                    Revision = Math.Max(current.Revision, result.DraftRevision ?? current.Revision)
                };
                SetProperty(ref draft, committed, nameof(Draft));
                SetProperty(ref saved, result, nameof(Saved));
            }
        }, token, result => result.DraftId == captured.DraftId && draft?.DraftId == result.DraftId, retryInvalid: true);
    }

    /// <summary>Clears feedback for a resolved batch while keeping the operator's editable draft.</summary>
    /// <remarks>2026-12-15: FR-LIBRARY-002#ac-batch-revert updates a staged playlist only when the batch belongs to its exact draft catalog.</remarks>
    internal void ReceiveBatchMode(LibraryBatchMode mode, DirectPeerCatalogTarget? catalog)
    {
        if (draftCatalog != catalog || catalog is null && primaryCatalog is { } library && mode.LibraryId != library)
            return;
        if (StagedSave is { } stage && mode.Revision > stage.Version.Revision && stage.Version.BatchId != mode.BatchId)
            StagedSave = null;
    }

    protected override void OnWriteAvailabilityChanged()
    {
        NewCommand.NotifyCanExecuteChanged(); CreateFromQueueCommand.NotifyCanExecuteChanged(); EditSavedPlaylistCommand.NotifyCanExecuteChanged();
        AddSelectedCommand.NotifyCanExecuteChanged(); DropTracksCommand.NotifyCanExecuteChanged();
        DropMusicSelectionCommand.NotifyCanExecuteChanged(); ReorderCommand.NotifyCanExecuteChanged();
        RemoveTracksCommand.NotifyCanExecuteChanged(); SaveCommand.NotifyCanExecuteChanged();
    }

    private bool CanStart() => CanWrite;
    private bool CanCopyQueue() => CanWrite && playback.State?.Queue is { Entries.IsDefaultOrEmpty: false };
    private bool CanSave() => CanWrite && draft is not null;
    private bool CanEditEntries(ImmutableArray<Guid> ids) => CanSave() && !ids.IsDefaultOrEmpty;
    private bool CanAddTracks(ImmutableArray<Guid> ids) => draftCatalog == libraryCatalog && CanEditEntries(ids);
    private bool CanDropMusicSelection(MusicGridTrackSelection? selection) =>
        selection is not null && CanAddTracks(selection.OrderedTrackIds);
    private bool IsCurrentRevision(PlaylistDraft next) => draft?.DraftId != next.DraftId || next.Revision >= draft.Revision;

    private Task CreateAsync(PlaylistDraftSource source, CancellationToken token) =>
        WriteAsync(new CreatePlaylistDraft(source), ApplyDraft, token, IsCurrentRevision);

    private Task CreateLibraryDraftAsync(PlaylistDraftSource source, CancellationToken token)
    {
        if (!CanStart())
            return Task.CompletedTask;
        ShowDraft(libraryCatalog);
        return CreateAsync(source, token);
    }

    private Task EditAsync(PlaylistDraftEdit edit, CancellationToken token) => draft is { } current
        ? WriteAsync(new EditPlaylistDraft(current.DraftId, edit, current.Revision), ApplyDraft, token,
            next => next.DraftId == current.DraftId && draft?.DraftId == next.DraftId && IsCurrentRevision(next))
        : Task.CompletedTask;

    private void ApplyDraft(PlaylistDraft next)
    {
        if (draft?.DraftId != next.DraftId)
        {
            Name = next.Name;
            SetProperty(ref saved, null, nameof(Saved));
            StagedSave = null;
        }
        else if (Name == draft.Name)
        {
            Name = next.Name;
        }
        SetProperty(ref draft, next, nameof(Draft));
        OnWriteAvailabilityChanged();
    }

    private sealed record DraftProjection(PlaylistDraft? Draft, PlaylistSavedReceipt? Saved, string Name, LibraryBatchStageReceipt? StagedSave);
}
