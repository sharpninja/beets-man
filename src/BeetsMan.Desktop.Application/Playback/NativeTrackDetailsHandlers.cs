using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Coordinates the read-only dialog and separately acknowledged native and app writes.</summary>
/// <remarks>2026-12-27: Retain the exact selected owner and partial outcomes for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
public sealed class NativeTrackDetailsHandlers(INativeTrackDetailsSource source, INativeTrackDetailsMediaReader media,
    INativePlaybackPolicyStore options, IRecordingVersionStore versions, IMetadataLookup metadata, Func<IRequestDispatcher> commands,
    Guid? metadataListener = null) :
    IQueryHandler<GetNativeTrackDetails, NativeTrackDetailsSnapshot>,
    ICommandHandler<SaveNativeTrackDetails, NativeTrackDetailsSaveResult>,
    ICommandHandler<SaveTrackDetailsAlbumProfile, NativeAlbumPlaybackOptions>,
    ICommandHandler<SaveTrackDetailsProfile, NativePlaybackProfile>,
    IQueryHandler<LookupNativeTrackDetailsMetadata, MetadataLookupResult>
{
    /// <summary>Registers the dialog routes while retaining the existing native tag commands as the only writer.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterQuery<GetNativeTrackDetails, NativeTrackDetailsSnapshot>(this)
        .RegisterCommand<SaveNativeTrackDetails, NativeTrackDetailsSaveResult>(this)
        .RegisterCommand<SaveTrackDetailsAlbumProfile, NativeAlbumPlaybackOptions>(this)
        .RegisterCommand<SaveTrackDetailsProfile, NativePlaybackProfile>(this)
        .RegisterQuery<LookupNativeTrackDetailsMetadata, MetadataLookupResult>(this);

    /// <inheritdoc />
    public async Task<Outcome<NativeTrackDetailsSnapshot>> HandleAsync(GetNativeTrackDetails query, RequestContext context, CancellationToken token)
    {
        var input = await source.ReadDetailsFileAsync(query.TrackId, context, token).ConfigureAwait(false);
        if (input is not Outcome<NativeTrackDetailsFile>.Success { Value: var file })
            return LibraryBatchHandlers.CopyFailure<NativeTrackDetailsFile, NativeTrackDetailsSnapshot>(input);

        if (query.LocalCatalogId is { } expectedCatalog && file.Identity.LocalCatalogId != expectedCatalog)
            return new Outcome<NativeTrackDetailsSnapshot>.Conflict("track-details-owner-changed", null);

        var dispatcher = commands();
        var tags = await dispatcher.QueryAsync(new GetTrackTags(query.TrackId), context, token).ConfigureAwait(false);
        if (tags is not Outcome<TrackTagSnapshot>.Success { Value: var catalogTags })
            return LibraryBatchHandlers.CopyFailure<TrackTagSnapshot, NativeTrackDetailsSnapshot>(tags);

        var app = await options.ReadTrackAsync(file.Identity.LibraryId, query.TrackId, token).ConfigureAwait(false);
        if (app is not Outcome<NativeTrackPlaybackOptions>.Success { Value: var trackOptions })
            return LibraryBatchHandlers.CopyFailure<NativeTrackPlaybackOptions, NativeTrackDetailsSnapshot>(app);

        NativeAlbumPlaybackOptions? albumOptions = null;
        if (file.Album is { Identity: var album })
        {
            var albumRead = await options.ReadAlbumAsync(album.LibraryId, album.StableEntityId, token).ConfigureAwait(false);
            if (albumRead is not Outcome<NativeAlbumPlaybackOptions>.Success accepted)
                return LibraryBatchHandlers.CopyFailure<NativeAlbumPlaybackOptions, NativeTrackDetailsSnapshot>(albumRead);
            albumOptions = accepted.Value;
        }

        var recordings = await versions.ReadVersionsAsync(new(file.Identity.LibraryId, file.Identity.LocalCatalogId), query.TrackId, token)
            .ConfigureAwait(false);
        if (recordings is not Outcome<StoredRecordingVersions>.Success { Value: var versionsRead })
            return LibraryBatchHandlers.CopyFailure<StoredRecordingVersions, NativeTrackDetailsSnapshot>(recordings);
        var savedProfiles = await options.ListProfilesAsync(token).ConfigureAwait(false);
        if (savedProfiles is not Outcome<ImmutableArray<NativePlaybackProfile>>.Success { Value: var profiles })
            return LibraryBatchHandlers.CopyFailure<ImmutableArray<NativePlaybackProfile>, NativeTrackDetailsSnapshot>(savedProfiles);

        // 2026-12-27: Read saved inheritance without running gain analysis or committing playback options.
        var policy = (await options.ReadPolicyAsync(token).ConfigureAwait(false) as Outcome<NativePlaybackPolicy>.Success)?.Value;
        var configured = await dispatcher.QueryAsync(new GetPreference(MetadataProviderPreferences.Source), context, token).ConfigureAwait(false);
        var provider = (configured as Outcome<EffectivePreference>.Success)?.Value.Value as PreferenceValue.Text;
        var read = file.LocalPath is { } path ? await media.ReadDetailsMediaAsync(path, token).ConfigureAwait(false) : null;
        var versionRows = ImmutableArray.CreateBuilder<TrackDetailsVersionInfo>(versionsRead.Relations.Length);
        foreach (var relation in versionsRead.Relations)
        {
            var alternate = await source.ReadDetailsFileAsync(relation.StableTrackId, context, token).ConfigureAwait(false);
            var related = (alternate as Outcome<NativeTrackDetailsFile>.Success)?.Value;
            var sameOwner = related is { Identity: var linked } && linked.LibraryId == file.Identity.LibraryId && linked.LocalCatalogId == file.Identity.LocalCatalogId;
            versionRows.Add(new(relation.StableTrackId, sameOwner ? related!.Title : "Unavailable recording",
                sameOwner ? related!.Identity.NativeKey : null, relation.Classification, versionsRead.PreferredTrackId == relation.StableTrackId));
        }
        token.ThrowIfCancellationRequested();
        var recheck = await source.ReadDetailsFileAsync(query.TrackId, context, token).ConfigureAwait(false);
        if (recheck is not Outcome<NativeTrackDetailsFile>.Success { Value.Identity: var identity } || identity != file.Identity)
            return new Outcome<NativeTrackDetailsSnapshot>.Conflict("track-details-owner-changed", null);
        return new Outcome<NativeTrackDetailsSnapshot>.Success(new(file, catalogTags, (read as Outcome<NativeTrackDetailsMedia>.Success)?.Value,
            trackOptions, versionsRead, profiles, provider?.Value, versionRows.MoveToImmutable(), albumOptions, policy));
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeTrackDetailsSaveResult>> HandleAsync(SaveNativeTrackDetails command, CommandContext context,
        CancellationToken token)
    {
        var input = await source.ReadDetailsFileAsync(command.Identity.StableEntityId, context.Request, token).ConfigureAwait(false);
        if (input is not Outcome<NativeTrackDetailsFile>.Success { Value: var file } || file.Identity != command.Identity)
            return new Outcome<NativeTrackDetailsSaveResult>.Conflict("track-details-owner-changed", null);

        var tagResult = command.TagChanges is { Count: > 0 } changes
            ? await SaveTagsAsync(command, changes, context, token).ConfigureAwait(false)
            : new TrackDetailsSaveStage(TrackDetailsSaveDisposition.Unchanged);

        var appResult = command.Options is { } draft
            ? await SaveOptionsAsync(file, draft, context.Request, token).ConfigureAwait(false)
            : new TrackDetailsSaveStage(TrackDetailsSaveDisposition.Unchanged);
        return new Outcome<NativeTrackDetailsSaveResult>.Success(new(tagResult, appResult));
    }

    /// <inheritdoc />
    /// <remarks>2026-12-27: Save the album's profile without changing the selected track's assignment for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    public async Task<Outcome<NativeAlbumPlaybackOptions>> HandleAsync(SaveTrackDetailsAlbumProfile command, CommandContext context,
        CancellationToken token)
    {
        var current = await source.ReadDetailsFileAsync(command.Track.StableEntityId, context.Request, token).ConfigureAwait(false);
        if (current is not Outcome<NativeTrackDetailsFile>.Success { Value: var file } || file.Identity != command.Track ||
            file.Album?.Identity != command.Album || command.Options.LibraryId != command.Album.LibraryId ||
            command.Options.StableAlbumId != command.Album.StableEntityId)
            return new Outcome<NativeAlbumPlaybackOptions>.Conflict("native-album-owner-changed", null);

        return await options.SaveAlbumAsync(command.Options, token, command.Album).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>2026-12-27: Saving a named profile must never assign it to a track or album under FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    public async Task<Outcome<NativePlaybackProfile>> HandleAsync(SaveTrackDetailsProfile command, CommandContext context,
        CancellationToken token)
    {
        var current = await source.ReadDetailsFileAsync(command.Track.StableEntityId, context.Request, token).ConfigureAwait(false);
        if (current is not Outcome<NativeTrackDetailsFile>.Success { Value.Identity: var identity } || identity != command.Track)
            return new Outcome<NativePlaybackProfile>.Conflict("track-details-owner-changed", null);
        return await options.SaveProfileAsync(command.Profile, token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Outcome<MetadataLookupResult>> HandleAsync(LookupNativeTrackDetailsMetadata query, RequestContext context, CancellationToken token)
    {
        var input = await source.ReadDetailsFileAsync(query.Identity.StableEntityId, context, token).ConfigureAwait(false);
        if (input is not Outcome<NativeTrackDetailsFile>.Success { Value: var file } || file.Identity != query.Identity)
            return new Outcome<MetadataLookupResult>.Conflict("track-details-owner-changed", null);
        var tags = await commands().QueryAsync(new GetTrackTags(query.Identity.StableEntityId), context, token).ConfigureAwait(false);
        if (tags is not Outcome<TrackTagSnapshot>.Success { Value: var catalogTags })
            return LibraryBatchHandlers.CopyFailure<TrackTagSnapshot, MetadataLookupResult>(tags);
        if (context.OriginInstanceId is not { } catalogActor)
            return new Outcome<MetadataLookupResult>.Invalid([new("track-details-listener-unavailable")]);

        // 2026-12-27: The Direct agreement authorizes catalog reads, while the desktop owns metadata preferences for FR-MEDIAWORKFLOW-001#ac-explicit-provider.
        var subject = new MetadataLookupSubject(metadataListener ?? catalogActor, MetadataConsumer.TrackDetails,
            query.Identity.StableEntityId.ToString("D"), query.Identity.LocalCatalogId);
        var result = await metadata.LookupAsync(new(subject, new(Album: catalogTags.Tags.GetValueOrDefault("album"),
            Artist: catalogTags.Tags.GetValueOrDefault("artist"), TrackTitle: file.Title, EmbeddedFile: file.LocalPath),
            query.OneTimeProviderId), token).ConfigureAwait(false);
        if (result is Outcome<MetadataLookupResult>.Success { Value: var suggested } &&
            (suggested.Subject != subject || suggested.Required != MetadataCapability.Track ||
                query.OneTimeProviderId is { } selected && !string.Equals(suggested.Provider.Id, selected, StringComparison.Ordinal)))
            return new Outcome<MetadataLookupResult>.Conflict("track-details-metadata-source-changed", null);
        return result;
    }

    /// <summary>Verifies actual publication or reports an acknowledged pending native edit.</summary>
    private async Task<TrackDetailsSaveStage> SaveTagsAsync(SaveNativeTrackDetails command, ImmutableDictionary<string, string?> changes,
        CommandContext context, CancellationToken token)
    {
        var dispatcher = commands();
        var edit = await dispatcher.SendAsync(new EditTrackTags(command.Identity.StableEntityId, changes, command.ExpectedTagRevision), context, token)
            .ConfigureAwait(false);
        if (edit is not Outcome<LibraryJobReceipt>.Success { Value: var accepted })
            return ReadStage(edit);
        if (accepted.LocalBatch is not null)
            return new(TrackDetailsSaveDisposition.Pending, "track-details-tag-edit-staged", accepted);
        var status = await dispatcher.QueryAsync(new GetLibraryJob(accepted.JobId), context.Request, token).ConfigureAwait(false);
        if (status is not Outcome<LibraryJobStatus>.Success { Value: var job })
            return new(TrackDetailsSaveDisposition.Pending, "track-details-tag-job-pending", accepted);
        if (job.Phase == LibraryJobPhase.Published)
            return new(TrackDetailsSaveDisposition.Saved);
        return job.Phase is LibraryJobPhase.Failed or LibraryJobPhase.Skipped
            ? new(TrackDetailsSaveDisposition.Failed, job.FailureCode ?? "track-details-tag-job-failed")
            : new(TrackDetailsSaveDisposition.Pending, "track-details-tag-job-pending", accepted);
    }

    /// <summary>Checks the still-owned Item and actual decoded duration before applying the independent app draft.</summary>
    private async Task<TrackDetailsSaveStage> SaveOptionsAsync(NativeTrackDetailsFile file, NativeTrackPlaybackOptions draft,
        RequestContext context, CancellationToken token)
    {
        if (file.Identity.LibraryId != draft.LibraryId || file.Identity.StableEntityId != draft.StableTrackId)
            return new(TrackDetailsSaveDisposition.Stale, "track-details-option-owner-changed");

        var current = await source.ReadDetailsFileAsync(draft.StableTrackId, context, token).ConfigureAwait(false);
        if (current is not Outcome<NativeTrackDetailsFile>.Success { Value: var after } ||
            after.Identity.LibraryId != file.Identity.LibraryId || after.Identity.LocalCatalogId != file.Identity.LocalCatalogId ||
            after.Identity.NativeKey != file.Identity.NativeKey)
            return new(TrackDetailsSaveDisposition.Stale, "track-details-option-owner-changed");

        if (draft.CrossfadeOffsetTicks is { } ticks)
        {
            var facts = after.LocalPath is { } path ? await media.ReadDetailsMediaAsync(path, token).ConfigureAwait(false) : null;
            if (facts is not Outcome<NativeTrackDetailsMedia>.Success { Value.Duration: { } limit } || ticks < 0 || ticks > limit.Ticks)
                return new(TrackDetailsSaveDisposition.Failed, "track-details-crossfade-out-of-range");
        }
        return ReadStage(await options.SaveTrackAsync(draft, token).ConfigureAwait(false));
    }

    /// <summary>Maps actual failure and stale revisions to owner-specific feedback.</summary>
    private static TrackDetailsSaveStage ReadStage<T>(Outcome<T> result) => result switch
    {
        Outcome<T>.Success => new(TrackDetailsSaveDisposition.Saved),
        Outcome<T>.Conflict conflict => new(TrackDetailsSaveDisposition.Stale, conflict.Code),
        Outcome<T>.Invalid invalid => new(TrackDetailsSaveDisposition.Failed, invalid.Issues.FirstOrDefault()?.Code),
        Outcome<T>.DependencyFailure failure => new(TrackDetailsSaveDisposition.Failed, failure.Code),
        _ => new(TrackDetailsSaveDisposition.Failed, "track-details-save-interrupted")
    };
}
