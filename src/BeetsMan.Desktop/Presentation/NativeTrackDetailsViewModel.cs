using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Keeps the same exact-track dialog and drafts for both desktop entry points.</summary>
/// <remarks>2026-12-27: Preserve accepted and rejected parts independently for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed partial class NativeTrackDetailsViewModel(PresentationServices services, Guid id, Func<Guid?>? selectedCatalog,
    PlaybackPresentation playback, Func<DirectPeerCatalogTarget?>? selectedDirectCatalog = null)
    : PresentationViewModel(services, id)
{
    [ObservableProperty] private Guid? openedTrack;
    [ObservableProperty] private NativeTrackDetailsSnapshot? snapshot;
    [ObservableProperty] private NativeTrackDetailsSaveResult? saveResult;
    [ObservableProperty] private MetadataLookupResult? lookup;
    private Guid? scope;
    private DirectPeerCatalogTarget? directScope;
    private long? nativeDraftRevision;
    private NativeTrackPlaybackOptions? optionDraft;
    private readonly Dictionary<(NativeEntityKey Recording, DirectPeerCatalogTarget? DirectOwner), RejectedDraft> rejectedDrafts = [];

    /// <summary>Opens the exact selected track without submitting any playback request.</summary>
    /// <remarks>2026-12-27: Keep Library and Now Playing on the same passive Track Details route for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    [RelayCommand]
    private Task OpenAsync(Guid trackId, CancellationToken token)
    {
        if (trackId == Guid.Empty || selectedCatalog?.Invoke() is not { } nativeCatalog || nativeCatalog == Guid.Empty)
            return Task.CompletedTask;

        // 2026-12-27: Fence delayed results and require the exact native modal owner under FR-PLAYBACKPROFILE-001#ac-track-details.
        Activate(Scope.OwnerId);
        scope = nativeCatalog;
        directScope = selectedDirectCatalog?.Invoke();
        OpenedTrack = trackId;
        Snapshot = null;
        SaveResult = null;
        Lookup = null;
        nativeDraftRevision = null;
        optionDraft = null;
        return ReloadAsync(false, token);
    }

    /// <summary>Closes the modal while retaining rejected submitted edits for the same owner.</summary>
    /// <remarks>2026-12-27: Restore refused edits after reopening under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    [RelayCommand]
    private void Close()
    {
        Deactivate();
        OpenedTrack = null;
        Snapshot = null;
        Lookup = null;
        SaveResult = null;
        nativeDraftRevision = null;
        optionDraft = null;
    }

    /// <summary>Reloads the accepted source before the user explicitly applies any replacement draft.</summary>
    [RelayCommand]
    private Task ReloadAsync(CancellationToken token) => ReloadAsync(false, token);

    /// <summary>Requests suggestions without editing the catalog or the playback session.</summary>
    [RelayCommand]
    private Task LookupMetadataAsync(CancellationToken token) => ReadMetadataAsync(null, token);

    /// <summary>Retries with an explicitly offered source without saving it as the listener's preference.</summary>
    /// <remarks>2026-12-27: Keep provider recovery one-time for FR-MEDIAWORKFLOW-001#ac-explicit-provider.</remarks>
    [RelayCommand]
    private Task RecoverMetadataAsync(MetadataRecoveryAction? action, CancellationToken token)
    {
        if (action is not { } offered || Lookup?.Alternatives.Contains(offered) != true)
            return Task.CompletedTask;
        return offered switch
        {
            MetadataRecoveryAction.MusicBrainz => ReadMetadataAsync(MetadataProviderPreferences.MusicBrainz, token),
            MetadataRecoveryAction.EmbeddedTags => ReadMetadataAsync(MetadataProviderPreferences.EmbeddedTags, token),
            _ => Task.CompletedTask
        };
    }

    /// <summary>Fences every lookup result to the current modal owner and exact recording.</summary>
    /// <remarks>2026-12-27: Reject delayed results after switching catalog or track for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    private Task ReadMetadataAsync(string? provider, CancellationToken token) =>
        HasCurrentOwner && Snapshot is { File.Identity: var identity }
            ? ReadAsync(new LookupNativeTrackDetailsMetadata(identity, provider), "track-details-lookup", result => Lookup = result, token,
                _ => HasCurrentOwner && Snapshot?.File.Identity == identity)
            : Task.CompletedTask;

    /// <summary>Applies the staged tag and option parts to their two owners and refreshes accepted values.</summary>
    /// <remarks>2026-12-28: Preserve submitted edits when the owner rejects the command before either stage, under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    [RelayCommand]
    private Task SaveAsync(TrackDetailsDraft? draft, CancellationToken token)
    {
        if (!HasCurrentOwner || draft is null || Snapshot is not { } read || OpenedTrack != read.File.Identity.StableEntityId)
            return Task.CompletedTask;

        if (draft.Tags.Count > 0)
            nativeDraftRevision ??= read.CatalogTags.CatalogRevision;
        if (draft.OptionsChanged)
        {
            optionDraft ??= read.Options;
            optionDraft = optionDraft with { EqProfileId = draft.EqProfileId, CrossfadeOffsetTicks = draft.CrossfadeOffset?.Ticks };
        }
        var request = new SaveNativeTrackDetails(read.File.Identity, nativeDraftRevision ?? read.CatalogTags.CatalogRevision,
            draft.Tags, draft.OptionsChanged ? optionDraft : null);
        var owner = (DraftRecording(read.File.Identity), directScope);
        return WriteAsync(request, RememberResult, token, _ => IsCurrentRecording(),
            afterResult: RefreshAfterSave);

        bool IsCurrentRecording() => HasCurrentOwner && Snapshot?.File.Identity == read.File.Identity;

        void RememberResult(NativeTrackDetailsSaveResult result)
        {
            var rejectedTags = result.NativeTags.Disposition is TrackDetailsSaveDisposition.Failed or TrackDetailsSaveDisposition.Stale
                ? request.TagChanges : null;
            var rejectedOptions = result.PlaybackOptions.Disposition is TrackDetailsSaveDisposition.Failed or TrackDetailsSaveDisposition.Stale
                ? request.Options : null;
            if (rejectedTags is { Count: > 0 } || rejectedOptions is not null)
                rejectedDrafts[owner] = new(rejectedTags, request.ExpectedTagRevision, rejectedOptions, result);
            else
                rejectedDrafts.Remove(owner);
            SaveResult = result;
            if (result.NativeTags.Disposition == TrackDetailsSaveDisposition.Saved)
                nativeDraftRevision = null;
            if (result.PlaybackOptions.Disposition == TrackDetailsSaveDisposition.Saved)
                optionDraft = null;
        }

        Task RefreshAfterSave()
        {
            if (!IsCurrentRecording())
                return Task.CompletedTask;

            if (Failure is { Kind: PresentationFailureKind.Conflict, Code: "track-details-owner-changed" } failure &&
                failure.RequestType == typeof(SaveNativeTrackDetails))
            {
                var stale = new TrackDetailsSaveStage(TrackDetailsSaveDisposition.Stale, failure.Code);
                var unchanged = new TrackDetailsSaveStage(TrackDetailsSaveDisposition.Unchanged);
                RememberResult(new(request.TagChanges is { Count: > 0 } ? stale : unchanged,
                    request.Options is not null ? stale : unchanged));
            }
            return SaveResult is not null ? ReloadAsync(true, token) : Task.CompletedTask;
        }
    }

    /// <summary>Saves or clears the selected album profile independently from pending track edits.</summary>
    /// <remarks>2026-12-27: Preserve track overrides when editing album inheritance for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    [RelayCommand]
    private Task SaveAlbumProfileAsync(Guid? profile, CancellationToken token) =>
        HasCurrentOwner && Snapshot is { File.Album.Identity: var album, AlbumOptions: { } original } read
            ? WriteAsync(new SaveTrackDetailsAlbumProfile(read.File.Identity, album, original with { EqProfileId = profile }),
                accepted => Snapshot = read with { AlbumOptions = accepted }, token,
                _ => HasCurrentOwner && Snapshot?.File.Album?.Identity == album)
            : Task.CompletedTask;

    /// <summary>Accepts the reusable curve without replacing either assignment or any pending track edits.</summary>
    /// <remarks>2026-12-27: Keep the profile revision independent of its uses for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    [RelayCommand]
    private Task SaveReusableProfileAsync(NativePlaybackProfile? draft, CancellationToken token) =>
        HasCurrentOwner && draft is not null && Snapshot is { } read
            ? WriteAsync(new SaveTrackDetailsProfile(read.File.Identity, draft), saved =>
            {
                var retained = read.Profiles.FirstOrDefault(profile => profile.ProfileId == saved.ProfileId);
                Snapshot = read with { Profiles = retained is null ? read.Profiles.Add(saved) : read.Profiles.Replace(retained, saved) };
            }, token, saved => HasCurrentOwner && Snapshot?.File.Identity == read.File.Identity && saved.ProfileId == draft.ProfileId)
            : Task.CompletedTask;

    /// <summary>Confirms the user-selected candidate in the existing native owner.</summary>
    /// <remarks>2026-12-27: Make recording classifications depend on explicit listener actions for FR-TRACKVERSION-001#ac-verified-modes.</remarks>
    [RelayCommand]
    private Task ConfirmVersionAsync(TrackDetailsVersionEdit? edit, CancellationToken token) =>
        HasCurrentOwner && edit is not null && Snapshot is { } read
            ? WriteAsync(new ConfirmTrackDetailsVersion(read.File.Identity, edit.TrackId, edit.Classification, read.Versions.Revision),
                result => Snapshot = read with { Versions = result }, token, _ => OpenedTrack == read.File.Identity.StableEntityId,
                afterResult: () => ReloadAsync(true, token))
            : Task.CompletedTask;

    /// <summary>Marks one confirmed alternate as preferred or clears the stored preference.</summary>
    [RelayCommand]
    private Task PreferVersionAsync(Guid? track, CancellationToken token) => HasCurrentOwner && Snapshot is { } read
        ? WriteAsync(new SaveTrackDetailsVersionPreference(read.File.Identity, track, read.Versions.Revision),
            result => Snapshot = read with { Versions = result }, token, _ => OpenedTrack == read.File.Identity.StableEntityId,
            afterResult: () => ReloadAsync(true, token))
        : Task.CompletedTask;

    /// <summary>Plays the exact chosen file on the current or newly appended occurrence of the opened track.</summary>
    /// <remarks>2026-12-27: Keep existing queue order and the saved preference when using Play this version under FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    [RelayCommand]
    private async Task PlayVersionAsync(Guid alternate, CancellationToken token)
    {
        if (!HasCurrentOwner || Snapshot is not { } read || alternate == Guid.Empty || playback.State is not { } state ||
            state.Queue.DirectCatalog != directScope)
            return;
        var subject = read.File.Identity.StableEntityId;
        var occurrence = state.Queue.Entries.FirstOrDefault(item => item.TrackId == subject && item.EntryId == state.ActiveQueueEntryId)
            ?? state.Queue.Entries.FirstOrDefault(item => item.TrackId == subject);
        if (occurrence is null)
        {
            var before = state.Queue.Entries.Select(item => item.EntryId).ToHashSet();
            await WriteAsync(new EnqueueTracks(playback.SessionId, [subject], EnqueueMode.Append), result =>
            {
                playback.Apply(result);
                occurrence = result.Queue.Entries.SingleOrDefault(item => item.TrackId == subject && !before.Contains(item.EntryId));
            }, token, playback.Accepts);
        }
        if (occurrence is not null && HasCurrentOwner && OpenedTrack == subject)
            await WriteAsync(new PlayRecordingVersion(playback.SessionId, occurrence.EntryId, alternate), playback.Apply, token, playback.Accepts);
    }

    /// <summary>Checks that Now Playing and the current view name the same catalog before opening Track Details.</summary>
    /// <remarks>2026-12-27: Prevent a duplicate track ID from reopening against a different owner for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    internal bool CanOpenPlaybackDetails => playback.State is { ActiveTrackId: not null } state &&
        selectedCatalog?.Invoke() is { } catalog && catalog != Guid.Empty && state.Queue.DirectCatalog == selectedDirectCatalog?.Invoke();

    /// <summary>Checks the captured native owner before dispatching any request for an open draft.</summary>
    private bool HasCurrentOwner => scope.HasValue && selectedCatalog?.Invoke() == scope && selectedDirectCatalog?.Invoke() == directScope;

    /// <summary>Identifies the verified recording independently of a catalog revision change.</summary>
    /// <remarks>2026-12-27: Scope rejected edits to the exact recording for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    internal static NativeEntityKey DraftRecording(NativeEntityKey identity) => identity with { LastObservedRevision = 0 };

    /// <summary>Finds a prior rejected submission for the currently selected exact recording.</summary>
    /// <remarks>2026-12-27: Include the Direct owner when restoring drafts for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    internal RejectedDraft? FindRejectedDraft(NativeEntityKey identity) =>
        HasCurrentOwner && OpenedTrack == identity.StableEntityId
            ? rejectedDrafts.GetValueOrDefault((DraftRecording(identity), directScope))
            : null;

    /// <summary>Holds the rejected parts and their original edit revisions for a retry.</summary>
    /// <remarks>2026-12-27: Track native and app rejection independently for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    internal sealed record RejectedDraft(ImmutableDictionary<string, string?>? Tags, long TagRevision,
        NativeTrackPlaybackOptions? Options, NativeTrackDetailsSaveResult Result);

    /// <inheritdoc />
    /// <remarks>2026-12-27: Send a selected Direct owner to the existing agreement dispatcher for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    protected override DirectPeerCatalogTarget? CatalogForRequest(object request) => directScope;

    /// <summary>Refreshes only against the originally captured catalog and current track selection.</summary>
    private Task ReloadAsync(bool retainDrafts, CancellationToken token)
    {
        if (!HasCurrentOwner || OpenedTrack is not { } track)
            return Task.CompletedTask;
        var currentScope = scope;
        if (!retainDrafts)
        {
            nativeDraftRevision = null;
            optionDraft = null;
        }

        return ReadAsync(new GetNativeTrackDetails(track, currentScope), "track-details", result =>
        {
            if (Snapshot is null || DraftRecording(Snapshot.File.Identity) != DraftRecording(result.File.Identity))
            {
                var rejected = FindRejectedDraft(result.File.Identity);
                nativeDraftRevision = rejected?.Tags is { Count: > 0 } ? rejected.TagRevision : null;
                optionDraft = rejected?.Options;
                SaveResult = rejected?.Result;
            }
            Snapshot = result;
        }, token,
            result => HasCurrentOwner && OpenedTrack == track && scope == currentScope && result.File.Identity.StableEntityId == track &&
                (!currentScope.HasValue || result.File.Identity.LocalCatalogId == currentScope), preserveFailure: retainDrafts);
    }
}

/// <summary>Contains the visible draft for independent native tag and playback option writes.</summary>
/// <remarks>2026-12-27: Keep application materials separate from native metadata in FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed record TrackDetailsDraft(ImmutableDictionary<string, string?> Tags, bool OptionsChanged, Guid? EqProfileId, TimeSpan? CrossfadeOffset);

/// <summary>Captures the exact native candidate and user-selected recording classification.</summary>
public sealed record TrackDetailsVersionEdit(Guid TrackId, RecordingClassification Classification);
