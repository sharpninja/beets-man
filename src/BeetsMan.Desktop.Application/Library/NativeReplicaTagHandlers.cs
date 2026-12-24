using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Owns the link between the existing tag editor and the exact local native replica.</summary>
public interface INativeReplicaTrackTags
{
    /// <summary>Reads the native item, its stable key and its currently accepted mapped revision.</summary>
    Task<Outcome<NativeReplicaTagBaseline>> ReadAsync(Guid trackId, CancellationToken token);

    /// <summary>Applies a visible single-edit approval to the owning native catalog.</summary>
    Task<Outcome<LibraryJobReceipt>> WriteAsync(Guid trackId, long expectedRevision, ImmutableSortedDictionary<string, string?> patch,
        Guid operationId, CancellationToken token);

    /// <summary>Reads the scope's durable native edit outcome.</summary>
    Task<Outcome<LibraryJobStatus>> ReadJobAsync(Guid jobId, CancellationToken token);
}

/// <summary>Holds a fresh native item and the mapped catalog revision that guards an update.</summary>
public sealed record NativeReplicaTagBaseline(NativeEntityRecord Item, long Revision);

/// <summary>Routes ordinary track-tag commands and the local batch review through typed native inputs.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review applies edits locally before they become eligible for ordered peer delivery.</remarks>
public sealed class NativeReplicaTagHandlers(Guid libraryId, Guid agreementId, Guid localCatalogId, Guid origin,
    INativeReplicaTrackTags owner, LibraryBatchHandlers batches, Guid? jobOwner = null)
    : IQueryHandler<GetTrackTags, TrackTagSnapshot>, ICommandHandler<EditTrackTags, LibraryJobReceipt>, IQueryHandler<GetLibraryJob, LibraryJobStatus>
{
    /// <summary>Registers the existing tag editor's commands for the selected native owner.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder, bool includeJob = true)
    {
        builder.RegisterQuery<GetTrackTags, TrackTagSnapshot>(this).RegisterCommand<EditTrackTags, LibraryJobReceipt>(this);
        return includeJob ? builder.RegisterQuery<GetLibraryJob, LibraryJobStatus>(this) : builder;
    }

    /// <inheritdoc />
    public async Task<Outcome<TrackTagSnapshot>> HandleAsync(GetTrackTags query, RequestContext context, CancellationToken token)
    {
        var selected = await ReadForEditAsync(query.TrackId, context, token).ConfigureAwait(false);
        if (selected is not Outcome<TagEditView>.Success { Value: var view })
            return LibraryBatchHandlers.CopyFailure<TagEditView, TrackTagSnapshot>(selected);
        return new Outcome<TrackTagSnapshot>.Success(new(query.TrackId, view.VisibleRevision, NativeReplicaTrackTagPatch.Visible(view.Current), view.BatchId));
    }

    /// <inheritdoc />
    public Task<Outcome<LibraryJobReceipt>> HandleAsync(EditTrackTags command, CommandContext context, CancellationToken token)
    {
        if (command.TrackId == Guid.Empty || command.ExpectedCatalogRevision <= 0 || TrackTagPatch.Normalize(command.TagChanges) is not { } patch)
            return Task.FromResult<Outcome<LibraryJobReceipt>>(new Outcome<LibraryJobReceipt>.Invalid([new("invalid-track-tag-edit")]));
        return batches.RouteMutationAsync<LibraryBatchChange.NativeMetadata, LibraryJobReceipt>(context,
            ct => owner.WriteAsync(command.TrackId, command.ExpectedCatalogRevision, patch, context.OperationId, ct),
            PrepareAsync, stored => stored.Intent.StableEntityId == command.TrackId && stored.ReviewedCatalogRevision == command.ExpectedCatalogRevision &&
                NativeReplicaTrackTagPatch.Matches(stored.Intent, patch),
            (_, stage) => new(Guid.Empty, jobOwner ?? localCatalogId, 0, stage), token);

        async Task<Outcome<LibraryBatchChange.NativeMetadata>> PrepareAsync(CancellationToken ct)
        {
            var selected = await ReadForEditAsync(command.TrackId, context.Request, ct).ConfigureAwait(false);
            if (selected is not Outcome<TagEditView>.Success { Value: var view })
                return LibraryBatchHandlers.CopyFailure<TagEditView, LibraryBatchChange.NativeMetadata>(selected);
            if (view.VisibleRevision != command.ExpectedCatalogRevision)
                return new Outcome<LibraryBatchChange.NativeMetadata>.Conflict("stale-track-tags", view.VisibleRevision);
            var key = new NativeReplicaOperationKey(libraryId, agreementId, origin, context.OperationId);
            var intent = NativeReplicaTrackTagPatch.Create(key, localCatalogId, command.TrackId, view.Current, view.WriteRevision, patch);
            return new Outcome<LibraryBatchChange.NativeMetadata>.Success(new(intent, command.ExpectedCatalogRevision));
        }
    }

    /// <inheritdoc />
    public Task<Outcome<LibraryJobStatus>> HandleAsync(GetLibraryJob query, RequestContext context, CancellationToken token) =>
        owner.ReadJobAsync(query.JobId, token);

    private async Task<Outcome<TagEditView>> ReadForEditAsync(Guid trackId, RequestContext request, CancellationToken token)
    {
        var overlay = await batches.ReadNativeTrackChangesAsync(trackId, request, token).ConfigureAwait(false);
        if (overlay is not Outcome<LibraryBatchHandlers.NativeTrackBatchOverlay?>.Success { Value: var local })
            return LibraryBatchHandlers.CopyFailure<LibraryBatchHandlers.NativeTrackBatchOverlay?, TagEditView>(overlay);
        if (local is { Changes.IsEmpty: false } && local.Changes[^1].Accepted is null)
            return new Outcome<TagEditView>.Invalid([new("native-replica-track-removed-in-batch")]);
        if (local is { Changes.IsEmpty: false } && local.Changes[0].ExpectedNativeRevision is { } original &&
            local.Changes[^1] is { Accepted: { } current, ExpectedNativeRevision: { } latest })
            return new Outcome<TagEditView>.Success(new(current, original, checked(latest + 1), local.BatchId));

        var read = await owner.ReadAsync(trackId, token).ConfigureAwait(false);
        return read is Outcome<NativeReplicaTagBaseline>.Success { Value: var baseline }
            ? new Outcome<TagEditView>.Success(new(baseline.Item, baseline.Revision, baseline.Revision, null))
            : LibraryBatchHandlers.CopyFailure<NativeReplicaTagBaseline, TagEditView>(read);
    }

    private sealed record TagEditView(NativeEntityRecord Current, long VisibleRevision, long WriteRevision, Guid? BatchId);
}

/// <summary>Projects the existing tag patch onto its owning beets record without altering unedited fields or native keys.</summary>
public static class NativeReplicaTrackTagPatch
{
    /// <summary>Creates the immutable before and accepted metadata for one native track edit.</summary>
    public static NativeApplyIntent Create(NativeReplicaOperationKey key, Guid catalogId, Guid trackId, NativeEntityRecord before,
        long revision, ImmutableSortedDictionary<string, string?> patch) =>
        new(1, key, catalogId, NativeEntityKind.Item, trackId, before, Apply(before, patch), null, revision);

    /// <summary>Checks a replay against the original accepted metadata and exact unchanged owner fields.</summary>
    public static bool Matches(NativeApplyIntent stored, ImmutableSortedDictionary<string, string?> patch) =>
        stored.Before is { } before && NativeApprovalDigest.Compute(stored) ==
            NativeApprovalDigest.Compute(stored with { Accepted = Apply(before, patch) });

    /// <summary>Returns the editable tag values, leaving cleared fields absent.</summary>
    public static ImmutableDictionary<string, string> Visible(NativeEntityRecord item)
    {
        var output = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        AddText("title", item.Title);
        AddText("artist", item.Artist);
        AddText("album", item.Album);
        AddText("albumartist", item.AlbumArtist);
        AddText("genre", item.Genre);
        AddNumber("year", item.Year);
        AddNumber("track", item.TrackNumber);
        AddNumber("disc", item.DiscNumber);
        return output.ToImmutable();

        void AddText(string key, string value)
        {
            if (!string.IsNullOrEmpty(value))
                output.Add(key, value);
        }
        void AddNumber(string key, int value)
        {
            if (value > 0)
                output.Add(key, value.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static NativeEntityRecord Apply(NativeEntityRecord before, ImmutableSortedDictionary<string, string?> patch)
    {
        var updated = before with
        {
            Title = Text("title", before.Title), Artist = Text("artist", before.Artist),
            Album = Text("album", before.Album), AlbumArtist = Text("albumartist", before.AlbumArtist),
            Genre = Text("genre", before.Genre), Year = Number("year", before.Year),
            TrackNumber = Number("track", before.TrackNumber), DiscNumber = Number("disc", before.DiscNumber),
            Fields = before.Fields.Select(field => patch.TryGetValue(field.Name, out var value)
                ? field.Name is "year" or "track" or "disc"
                    ? field with { Kind = NativeFieldKind.Integer, Value = value ?? "0" }
                    : field with { Kind = NativeFieldKind.Text, Value = value ?? string.Empty }
                : field).ToArray()
        };
        return updated;

        string Text(string key, string current) => patch.TryGetValue(key, out var value) ? value ?? string.Empty : current;
        int Number(string key, int current) => patch.TryGetValue(key, out var value)
            ? (value is null ? 0 : int.Parse(value, CultureInfo.InvariantCulture)) : current;
    }
}
