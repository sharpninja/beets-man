using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Confirms or classifies a separately selected recording in the exact Track Details owner.</summary>
/// <remarks>2026-12-27: Require an explicit listener action for FR-TRACKVERSION-001#ac-confirmed-versions and ac-verified-modes.</remarks>
public sealed record ConfirmTrackDetailsVersion(NativeEntityKey Subject, Guid AlternateTrackId, RecordingClassification Classification,
    long ExpectedRevision) : ICommand<StoredRecordingVersions>;

/// <summary>Saves a confirmed alternate as preferred or clears the preferred file.</summary>
/// <remarks>2026-12-27: Persist preference independently of the current playing file for FR-TRACKVERSION-001#ac-confirmed-versions.</remarks>
public sealed record SaveTrackDetailsVersionPreference(NativeEntityKey Subject, Guid? PreferredTrackId,
    long ExpectedRevision) : ICommand<StoredRecordingVersions>;

/// <summary>Routes version edits through the same verified native owner as Track Details reads.</summary>
/// <remarks>2026-12-27: Reject stale and foreign catalog mappings for TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
public sealed class TrackDetailsVersionHandlers(INativeTrackDetailsSource source, IRecordingVersionStore versions) :
    ICommandHandler<ConfirmTrackDetailsVersion, StoredRecordingVersions>, ICommandHandler<SaveTrackDetailsVersionPreference, StoredRecordingVersions>
{
    /// <summary>Registers the local version authoring commands.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterCommand<ConfirmTrackDetailsVersion, StoredRecordingVersions>(this)
        .RegisterCommand<SaveTrackDetailsVersionPreference, StoredRecordingVersions>(this);

    /// <inheritdoc />
    public async Task<Outcome<StoredRecordingVersions>> HandleAsync(ConfirmTrackDetailsVersion command, CommandContext context,
        CancellationToken token)
    {
        var subject = await source.ReadDetailsFileAsync(command.Subject.StableEntityId, context.Request, token).ConfigureAwait(false);
        if (subject is not Outcome<NativeTrackDetailsFile>.Success { Value.Identity: var current } || current != command.Subject)
            return Changed();
        var alternate = await source.ReadDetailsFileAsync(command.AlternateTrackId, context.Request, token).ConfigureAwait(false);
        if (alternate is not Outcome<NativeTrackDetailsFile>.Success { Value.Identity: var related } ||
            related.LocalCatalogId != current.LocalCatalogId || related.LibraryId != current.LibraryId)
            return Changed();

        return await versions.ConfirmVersionAsync(current, related, command.Classification, command.ExpectedRevision, token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Outcome<StoredRecordingVersions>> HandleAsync(SaveTrackDetailsVersionPreference command, CommandContext context,
        CancellationToken token)
    {
        var subject = await source.ReadDetailsFileAsync(command.Subject.StableEntityId, context.Request, token).ConfigureAwait(false);
        return subject is Outcome<NativeTrackDetailsFile>.Success { Value.Identity: var current } && current == command.Subject
            ? await versions.SaveVersionPreferenceAsync(current, command.PreferredTrackId, command.ExpectedRevision, token).ConfigureAwait(false)
            : Changed();
    }

    /// <summary>Rejects a stale or unrelated native owner before persisting changes.</summary>
    private static Outcome<StoredRecordingVersions> Changed() => new Outcome<StoredRecordingVersions>.Conflict("recording-owner-changed", null);
}
