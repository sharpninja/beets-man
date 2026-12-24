using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private sealed record HeldDirectNativeAppRecord(DirectNativeAppRecordConflict Review, DirectNativePlaylistFrame Frame, BsonDocument Row);

    internal Task<Outcome<ImmutableArray<DirectNativeAppRecordConflict>>> ReadDirectNativeAppRecordConflictsAsync(DirectPeerCatalogTarget target,
        Guid local, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<DirectNativeAppRecordConflict>>(repository =>
    {
        var authority = ResolveDirectNativeCatalog(repository, target, writable: false, token);
        if (authority is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: { } selected })
            return authority is Outcome<SelectedDirectNativeCatalog?>.Success ? NativePlaylistDenied<ImmutableArray<DirectNativeAppRecordConflict>>() :
                NativeBaselineFailure<SelectedDirectNativeCatalog?, ImmutableArray<DirectNativeAppRecordConflict>>(authority);
        if (ResolveDirectNativeAppRecordScope(repository, target, local, selected) is not { } scope)
            return NativePlaylistDenied<ImmutableArray<DirectNativeAppRecordConflict>>();
        var held = ReadHeldDirectNativeAppRecord(scope, selected.Binding, selected.IsActive);
        return held is Outcome<HeldDirectNativeAppRecord?>.Success found
            ? new Outcome<ImmutableArray<DirectNativeAppRecordConflict>>.Success(found.Value is { } conflict ? [conflict.Review] : []) :
              NativeBaselineFailure<HeldDirectNativeAppRecord?, ImmutableArray<DirectNativeAppRecordConflict>>(held);
    }, token), token);

    private DirectNativeEditScope? ResolveDirectNativeAppRecordScope(DirectPeerAgreements repository, DirectPeerCatalogTarget target, Guid local,
        SelectedDirectNativeCatalog selected)
    {
        if (local == Guid.Empty || selected.LocalInstanceId != local || repository.Find(target.AgreementId) is not { } current)
            return null;
        var transcript = current.Transcript;
        var author = transcript.Initiator.InstanceId == local ? transcript.Responder.InstanceId : transcript.Initiator.InstanceId;
        var scope = new DirectNativeEditScope(selected.Binding.LibraryId, target.AgreementId, selected.SnapshotId, author, local,
            current.IsActive ? current.Revision : current.Revision - 1, current.TermsDigest);
        return scope.IsValid() ? scope : null;
    }

    private Outcome<HeldDirectNativeAppRecord?> ReadHeldDirectNativeAppRecord(DirectNativeEditScope scope, NativeLibraryBinding binding, bool active)
    {
        var prefix = NativePlaylistProgressId(scope, NativePlaylistConflict) + "/";
        var pending = PendingRecords().Find(Query.EQ("DirectAgreementId", scope.AgreementId)).Where(row =>
            RegisteredRevocationText(row, "CommandType", NativePlaylistConflict) && NativeBaselineGuid(row["LibraryId"], scope.LibraryId) &&
            NativeBaselineGuid(row["OriginInstanceId"], scope.AuthorInstanceId) && row["_id"].IsString &&
            row["_id"].AsString.StartsWith(prefix, StringComparison.Ordinal) && !RegisteredRevocationText(row, "State", "Resolved"))
            .Select(row => (Row: row, Frame: ReadHeldNativeAppFrame(row))).Take(2).ToArray();
        if (pending.Length == 0)
            return new Outcome<HeldDirectNativeAppRecord?>.Success(null);
        var (stored, loaded) = pending[0];
        if (pending.Length != 1 || loaded is not { } frame || frame.Scope != scope || !ValidNativePlaylistFrame(frame) ||
            !RegisteredRevocationText(stored, "_id", NativePlaylistConflictId(scope, frame.CatalogRevision)) ||
            !RegisteredRevocationText(stored, "IntentDigest", DirectNativePlaylistJson.Fingerprint(frame)) || !stored["StableEntityId"].IsGuid ||
            !Enum.TryParse<CatalogEntityKind>(stored["EntityKind"].AsString, out var heldKind) ||
            ReadNativePlaylistProgress(scope, NativePlaylistReceived) is not Outcome<DirectNativePlaylistProgress>.Success
                { Value.ThroughRevision: var cursor } || cursor != frame.PreviousRevision)
            return HeldAppRecordUnavailable<HeldDirectNativeAppRecord?>();
        var editions = ReadDirectNativeAppOwnerGroup(frame);
        var requested = NativeAppPeerGroup(frame);
        var original = NativeAppFrameOperation(frame);
        var id = stored["StableEntityId"].AsGuid;
        if (!requested.Any(edition => edition.Kind == heldKind && edition.RecordId == id))
            return HeldAppRecordUnavailable<HeldDirectNativeAppRecord?>();
        var reviewed = new DirectNativeAppRecordConflictToken(scope, binding.LocalCatalogId, original, frame.PreviousRevision, frame.CatalogRevision,
            stored["IntentDigest"].AsString, DirectNativeAppRecordConflictJson.Fingerprint(editions));
        var competition = ImmutableArray<DirectNativeAppRecordEdition>.Empty;
        var state = RegisteredRevocationText(stored, "State", "AwaitingAuthor")
            ? DirectNativeConflictReviewState.AwaitingAuthor : DirectNativeConflictReviewState.Available;
        if (RegisteredRevocationText(stored, "State", "Competing"))
        {
            if (!stored["ResolutionOperationId"].IsGuid || PendingRecords().FindById(DirectNativeAppRecordResolutionId(scope,
                    stored["ResolutionOperationId"].AsGuid)) is not { } row || ReadDirectNativeAppAuthorResult(row) is not
                { State: DirectNativeAppRecordResolutionState.Competing } result ||
                result.Expected with { LocalGroupSha256 = reviewed.LocalGroupSha256 } != reviewed)
                return HeldAppRecordUnavailable<HeldDirectNativeAppRecord?>();
            competition = result.AuthorGroup;
            reviewed = reviewed with { AuthorCompetitionSha256 = DirectNativeAppResolutionJson.Digest(result) };
            state = DirectNativeConflictReviewState.AuthorCompeting;
        }
        return new Outcome<HeldDirectNativeAppRecord?>.Success(new(new(reviewed, heldKind, id, editions, requested, active, competition, state), frame, stored));
    }

    private static DirectNativePlaylistFrame? ReadHeldNativeAppFrame(BsonDocument row)
    {
        if (!row["Payload"].IsString)
            return null;
        try { return JsonSerializer.Deserialize(row["Payload"].AsString, DirectNativePlaylistJson.Default.DirectNativePlaylistFrame); }
        catch (JsonException) { return null; }
    }

    private ImmutableArray<DirectNativeAppRecordEdition> ReadDirectNativeAppOwnerGroup(DirectNativePlaylistFrame frame) =>
        [.. frame.Editions.Select(edition => ReadDirectNativeAppOwner(frame.Scope.LibraryId, CatalogEntityKind.Playlist, edition.Playlist.Version.PlaylistId)),
         .. (frame.Records ?? []).Select(edition => ReadDirectNativeAppOwner(frame.Scope.LibraryId, edition.Change.Kind, edition.Change.RecordId))];

    private DirectNativeAppRecordEdition ReadDirectNativeAppOwner(Guid library, CatalogEntityKind kind, Guid id)
    {
        var row = CatalogProjectionTable(kind).FindById(id);
        var revision = row is not null && NativeBaselineGuid(row["LibraryId"], library) && row["SourceRevision"].IsInt64 ? row["SourceRevision"].AsInt64 : 0;
        return kind == CatalogEntityKind.Playlist ? new(kind, id, revision, ReadNativePlaylistEdition(library, id), null) :
            new(kind, id, revision, null, ReadNativeListenerEdition(library, kind, id));
    }

    private static ImmutableArray<DirectNativeAppRecordEdition> NativeAppPeerGroup(DirectNativePlaylistFrame frame) =>
        [.. frame.Editions.Select(edition => new DirectNativeAppRecordEdition(CatalogEntityKind.Playlist, edition.Playlist.Version.PlaylistId,
            frame.CatalogRevision, edition.Playlist, null)), .. (frame.Records ?? []).Select(edition => new DirectNativeAppRecordEdition(edition.Change.Kind,
            edition.Change.RecordId, frame.CatalogRevision, null, edition.Change.Operation == CatalogEntityOperation.Delete ? null : edition.Change))];

    private static Guid NativeAppFrameOperation(DirectNativePlaylistFrame frame) => frame.Editions.FirstOrDefault()?.Key.OperationId ?? frame.Records![0].Key.OperationId;

    private static Outcome<T> HeldAppRecordUnavailable<T>() => new Outcome<T>.Conflict("direct-native-app-record-review-stale", null);
}
