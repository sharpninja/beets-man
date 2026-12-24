using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record DirectNativePlaylistApply(DirectNativePlaylistAck? Acknowledgment, Guid? CompetingPlaylistId = null,
    Guid? CompetingListenerRecordId = null);

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativePlaylistReceived = "DirectNativePlaylistReceived";
    private const string NativePlaylistAcknowledged = "DirectNativePlaylistAcknowledged";
    private const string NativePlaylistConflict = "DirectNativePlaylistConflict";

    /// <summary>Reads playlist progress independently of the recipient's beets metadata positions.</summary>
    internal Task<Outcome<DirectNativePlaylistProgress>> ReadNativePlaylistProgressAsync(DirectNativeEditScope scope, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectNativePlaylistProgress>(repository =>
        DirectNativeEditDirection(scope, source, local) && ResolveDirectNativeEditBinding(repository, scope, local, source) is not null
            ? ReadNativePlaylistProgress(scope, NativePlaylistReceived) : NativePlaylistDenied<DirectNativePlaylistProgress>(), token), token);

    /// <summary>Offers the next full authored playlist approval after confirming the stored recipient position.</summary>
    internal Task<Outcome<DirectNativePlaylistFrame?>> ReadNextNativePlaylistFrameAsync(DirectNativePlaylistPoll request,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativePlaylistFrame?>(repository =>
        {
            var scope = request.Scope;
            if (!DirectNativeEditDirection(scope, author, recipient) || ResolveDirectNativeEditBinding(repository, scope, author, recipient) is not { } owner)
                return NativePlaylistDenied<DirectNativePlaylistFrame?>();
            if (request.LatestAcknowledgment is { } acknowledged)
            {
                if (acknowledged.Scope != scope || acknowledged.CatalogRevision != request.ReceivedThrough)
                    return NativePlaylistDenied<DirectNativePlaylistFrame?>();
                var saved = AcknowledgeNativePlaylistFrame(repository, owner, acknowledged, author, recipient, token);
                if (saved is not Outcome<bool>.Success)
                    return NativeBaselineFailure<bool, DirectNativePlaylistFrame?>(saved);
            }
            var progress = ReadNativePlaylistProgress(scope, NativePlaylistAcknowledged);
            if (progress is not Outcome<DirectNativePlaylistProgress>.Success { Value: var current })
                return NativeBaselineFailure<DirectNativePlaylistProgress, DirectNativePlaylistFrame?>(progress);
            if (current.ThroughRevision != request.ReceivedThrough || current.LatestSupersession != request.LatestSupersession)
                return new Outcome<DirectNativePlaylistFrame?>.Conflict("native-playlist-delivery-position-changed", current.ThroughRevision);
            return NextNativePlaylistFrame(repository, owner, scope, author, request.ReceivedThrough, token);
        }, token), token);

    /// <summary>Retains the authenticated acknowledgment only for the author's exact next commit.</summary>
    internal Task<Outcome<bool>> AcknowledgeNativePlaylistFrameAsync(DirectNativePlaylistAck ack, DirectPeerPublicIdentity author,
        DirectPeerPublicIdentity recipient, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
        DirectNativeEditDirection(ack.Scope, author, recipient) && ResolveDirectNativeEditBinding(repository, ack.Scope, author, recipient) is { } owner
            ? AcknowledgeNativePlaylistFrame(repository, owner, ack, author, recipient, token) : NativePlaylistDenied<bool>(), token), token);

    /// <summary>Applies, verifies and acknowledges the complete group in one local app-store transaction.</summary>
    internal Task<Outcome<DirectNativePlaylistApply>> ApplyNativePlaylistFrameAsync(DirectNativePlaylistFrame frame, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectNativePlaylistApply>(repository =>
        {
            var scope = frame.Scope;
            if (!DirectNativeEditDirection(scope, source, local) || ResolveDirectNativeEditBinding(repository, scope, local, source) is not { } owner ||
                !ValidNativePlaylistFrame(frame))
                return NativePlaylistDenied<DirectNativePlaylistApply>();
            var progress = ReadNativePlaylistProgress(scope, NativePlaylistReceived);
            if (progress is not Outcome<DirectNativePlaylistProgress>.Success { Value: var current })
                return NativeBaselineFailure<DirectNativePlaylistProgress, DirectNativePlaylistApply>(progress);
            var receipt = new DirectNativePlaylistAck(scope, frame.PreviousRevision, frame.CatalogRevision, DirectNativePlaylistJson.Fingerprint(frame));
            if (current.LatestAcknowledgment == receipt)
                return new Outcome<DirectNativePlaylistApply>.Success(new(receipt));
            if (current.ThroughRevision != frame.PreviousRevision)
                return new Outcome<DirectNativePlaylistApply>.Conflict("native-playlist-receive-position-changed", current.ThroughRevision);

            var held = PendingRecords().FindById(NativePlaylistConflictId(scope, frame.CatalogRevision));
            if (held is not null)
                return held["IntentDigest"].AsString == receipt.FrameSha256
                    ? new Outcome<DirectNativePlaylistApply>.Success(HeldNativeAppRecord(
                        held["StableEntityId"].AsGuid, held["EntityKind"].AsString != nameof(CatalogEntityKind.Playlist) && held["EntityKind"].IsString))
                    : new Outcome<DirectNativePlaylistApply>.Conflict("native-playlist-conflict-operation-reused", null);
            var candidate = CheckNativePlaylistFrame(owner.Binding.LocalCatalogId, frame);
            if (candidate is { } conflict)
                return RetainNativePlaylistConflict(frame, receipt, conflict);

            var records = frame.Records ?? [];
            var baseline = frame.Editions.Select(edition =>
                ReadLocalPlaylist(scope.LibraryId, edition.Playlist.Version.PlaylistId)?["SourceRevision"].AsInt64 ?? 0)
                .Concat(records.Select(edition =>
                    CatalogProjectionTable(edition.Change.Kind).FindById(edition.Change.RecordId)?["SourceRevision"].AsInt64 ?? 0)).Max();
            var revision = AdvanceLocalCatalogRevision(scope.LibraryId, baseline);
            foreach (var edition in frame.Editions)
            {
                token.ThrowIfCancellationRequested();
                var accepted = edition.Playlist;
                var ownerState = ReadDirectNativeAppOwner(scope.LibraryId, CatalogEntityKind.Playlist, accepted.Version.PlaylistId);
                var linked = ownerState.Playlist is { } previous && MatchesNativePlaylistContinuation(scope, previous, edition, ownerState.OwnerRevision);
                if (linked)
                {
                    if (ownerState.Playlist!.Version.Revision == long.MaxValue)
                        return new Outcome<DirectNativePlaylistApply>.Conflict("native-playlist-local-revision-exhausted", current.ThroughRevision);
                    accepted = accepted with { Version = accepted.Version with { Revision = ownerState.Playlist.Version.Revision + 1 } };
                }
                var change = new CatalogFeedChange(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, accepted.Version.PlaylistId,
                    new ReplicaPlaylist(accepted.Name, accepted.Version.Revision, [.. accepted.Entries.Select(entry =>
                        new PlaylistEntryData(entry.EntryId, entry.TrackId, entry.AlbumContextId))]));
                if (!ApplyCatalogChange(scope.LibraryId, revision, change) ||
                    ReadNativePlaylistEdition(scope.LibraryId, accepted.Version.PlaylistId) is not { } observed ||
                    DirectNativePlaylistJson.FingerprintEdition(observed) != DirectNativePlaylistJson.FingerprintEdition(accepted) ||
                    linked && !SaveNativePlaylistContinuation(scope, accepted.Version.PlaylistId, edition.Playlist, observed, revision))
                    return new Outcome<DirectNativePlaylistApply>.DependencyFailure("native-playlist-receive-readback-failed", true);
            }
            foreach (var edition in records)
            {
                token.ThrowIfCancellationRequested();
                var change = edition.Change;
                if (change.Kind == CatalogEntityKind.Play && ReadNativeListenerEdition(scope.LibraryId, change.Kind, change.RecordId) == change)
                    continue;
                if (!ApplyCatalogChange(scope.LibraryId, revision, change) ||
                    ReadNativeListenerEdition(scope.LibraryId, change.Kind, change.RecordId) !=
                        (change.Operation == CatalogEntityOperation.Delete ? null : change))
                    return new Outcome<DirectNativePlaylistApply>.DependencyFailure("native-listener-receive-readback-failed", true);
            }
            SaveNativePlaylistProgress(receipt, NativePlaylistReceived);
            return new Outcome<DirectNativePlaylistApply>.Success(new(receipt));
        }, token), token);

    private Outcome<DirectNativePlaylistFrame?> NextNativePlaylistFrame(DirectPeerAgreements repository, DirectNativeEditAuthority owner,
        DirectNativeEditScope scope, DirectPeerPublicIdentity author, long after, CancellationToken token)
    {
        var agreement = repository.Find(scope.AgreementId)!;
        var selected = new SelectedDirectNativeCatalog(owner.Binding, scope.BaselineSnapshotId, author.InstanceId, owner.IsBaselineSource, true);
        var playlists = new List<NativeDirectPlaylistDelivery>();
        var records = new List<NativeDirectListenerDelivery>();
        foreach (var row in PendingRecords().Find(Query.EQ("DirectAgreementId", scope.AgreementId)))
        {
            token.ThrowIfCancellationRequested();
            if (RegisteredRevocationText(row, "CommandType", NativeDirectPlaylistDeliveryCommand))
            {
                var edition = ReadNativeDirectPlaylistDelivery(row, selected, agreement);
                if (edition is null)
                    return new Outcome<DirectNativePlaylistFrame?>.DependencyFailure("native-playlist-delivery-receipt-unavailable", false);
                if (edition.CatalogRevision > after)
                    playlists.Add(edition);
            }
            if (RegisteredRevocationText(row, "CommandType", NativeDirectListenerWrite))
            {
                var edition = ReadDirectNativeListenerDelivery(row, selected, agreement);
                if (edition is null)
                    return new Outcome<DirectNativePlaylistFrame?>.DependencyFailure("native-listener-delivery-receipt-unavailable", false);
                if (edition.CatalogRevision > after)
                    records.Add(edition);
            }
        }
        if (playlists.Count == 0 && records.Count == 0)
            return new Outcome<DirectNativePlaylistFrame?>.Success(null);
        var next = playlists.Select(row => row.CatalogRevision).Concat(records.Select(row => row.CatalogRevision)).Min();
        var editions = records.Where(row => row.CatalogRevision == next).OrderBy(row => row.Change.Kind).ThenBy(row => row.Change.RecordId).ToArray();
        var frame = new DirectNativePlaylistFrame(scope, after, next,
            [.. playlists.Where(row => row.CatalogRevision == next).OrderBy(row => row.Playlist.Version.PlaylistId)],
            editions.Length == 0 ? null : editions);
        return ValidNativePlaylistFrame(frame) ? new Outcome<DirectNativePlaylistFrame?>.Success(frame)
            : new Outcome<DirectNativePlaylistFrame?>.DependencyFailure("native-app-record-delivery-invalid", false);
    }

    private Outcome<bool> AcknowledgeNativePlaylistFrame(DirectPeerAgreements repository, DirectNativeEditAuthority owner, DirectNativePlaylistAck ack,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, CancellationToken token)
    {
        if (recipient.InstanceId != ack.Scope.RecipientInstanceId || !IsNativeDigest(ack.FrameSha256))
            return NativePlaylistDenied<bool>();
        var progress = ReadNativePlaylistProgress(ack.Scope, NativePlaylistAcknowledged);
        if (progress is not Outcome<DirectNativePlaylistProgress>.Success { Value: var current })
            return NativeBaselineFailure<DirectNativePlaylistProgress, bool>(progress);
        if (current.LatestAcknowledgment == ack)
            return new Outcome<bool>.Success(true);
        if (current.ThroughRevision != ack.PreviousRevision)
            return new Outcome<bool>.Conflict("native-playlist-acknowledgment-position-changed", current.ThroughRevision);
        var offered = NextNativePlaylistFrame(repository, owner, ack.Scope, author, ack.PreviousRevision, token);
        if (offered is not Outcome<DirectNativePlaylistFrame?>.Success { Value: { } frame } || frame.CatalogRevision != ack.CatalogRevision ||
            DirectNativePlaylistJson.Fingerprint(frame) != ack.FrameSha256)
            return new Outcome<bool>.Conflict("native-playlist-acknowledgment-mismatch", current.ThroughRevision);
        SaveNativePlaylistProgress(ack, NativePlaylistAcknowledged);
        return new Outcome<bool>.Success(true);
    }

    private Outcome<DirectNativePlaylistProgress> ReadNativePlaylistProgress(DirectNativeEditScope scope, string operation)
    {
        var stored = PendingRecords().FindById(NativePlaylistProgressId(scope, operation));
        if (stored is null)
            return new Outcome<DirectNativePlaylistProgress>.Success(new(0, null));
        if (!RegisteredRevocationText(stored, "CommandType", operation) ||
            !NativeBaselineGuid(stored["LibraryId"], scope.LibraryId) || !NativeBaselineGuid(stored["DirectAgreementId"], scope.AgreementId) ||
            !NativeBaselineGuid(stored["OriginInstanceId"], scope.AuthorInstanceId))
            return InvalidNativePlaylistProgress();
        if (stored["Supersession"].IsString && stored["Result"].IsNull)
            return ReadNativeAppSupersession(scope, operation, stored["Supersession"].AsString);
        if (!stored["Result"].IsString || !stored["Supersession"].IsNull)
            return InvalidNativePlaylistProgress();
        DirectNativePlaylistAck? acknowledgment;
        try
        {
            acknowledgment = JsonSerializer.Deserialize(stored["Result"].AsString, DirectNativePlaylistJson.Default.DirectNativePlaylistAck);
        }
        catch (JsonException)
        {
            return InvalidNativePlaylistProgress();
        }
        return acknowledgment is not null && acknowledgment.Scope == scope && acknowledgment.CatalogRevision > acknowledgment.PreviousRevision &&
            acknowledgment.PreviousRevision >= 0 && IsNativeDigest(acknowledgment.FrameSha256)
            ? new Outcome<DirectNativePlaylistProgress>.Success(new(acknowledgment.CatalogRevision, acknowledgment))
            : InvalidNativePlaylistProgress();
    }

    private static Outcome<DirectNativePlaylistProgress> InvalidNativePlaylistProgress() =>
        new Outcome<DirectNativePlaylistProgress>.DependencyFailure("native-playlist-progress-invalid", false);

    private void SaveNativePlaylistProgress(DirectNativePlaylistAck ack, string operation) => PendingRecords().Upsert(new BsonDocument
    {
        ["_id"] = NativePlaylistProgressId(ack.Scope, operation), ["LibraryId"] = ack.Scope.LibraryId,
        ["DirectAgreementId"] = ack.Scope.AgreementId, ["OriginInstanceId"] = ack.Scope.AuthorInstanceId,
        ["CommandType"] = operation, ["Result"] = JsonSerializer.Serialize(ack, DirectNativePlaylistJson.Default.DirectNativePlaylistAck)
    });

    private (CatalogEntityKind Kind, Guid Id)? CheckNativePlaylistFrame(Guid localCatalog, DirectNativePlaylistFrame frame)
    {
        foreach (var edition in frame.Editions)
        {
            var id = edition.Playlist.Version.PlaylistId;
            var owner = ReadDirectNativeAppOwner(frame.Scope.LibraryId, CatalogEntityKind.Playlist, id);
            var previous = owner.Playlist;
            var original = previous?.Version == edition.Before && (previous is null ||
                DirectNativePlaylistJson.FingerprintEdition(previous) == edition.PreviousSha256);
            if (!original && (previous is null || !MatchesNativePlaylistContinuation(frame.Scope, previous, edition, owner.OwnerRevision)) ||
                !DesktopPlaylistOccurrencesResolve(frame.Scope.LibraryId, localCatalog, edition.Playlist.Entries))
                return (CatalogEntityKind.Playlist, id);
        }
        foreach (var edition in frame.Records ?? [])
        {
            var change = edition.Change;
            var previous = ReadNativeListenerEdition(frame.Scope.LibraryId, change.Kind, change.RecordId);
            if (!NativeListenerTrackExists(frame.Scope.LibraryId, localCatalog, edition.TrackId) ||
                previous != edition.Before && (change.Kind != CatalogEntityKind.Play || previous != change))
                return (change.Kind, change.RecordId);
        }
        return null;
    }

    private Outcome<DirectNativePlaylistApply> RetainNativePlaylistConflict(DirectNativePlaylistFrame frame, DirectNativePlaylistAck ack,
        (CatalogEntityKind Kind, Guid Id) competing)
    {
        var scope = frame.Scope;
        var id = NativePlaylistConflictId(scope, frame.CatalogRevision);
        var events = PendingRecords();
        var listener = competing.Kind != CatalogEntityKind.Playlist;
        string? localJson = null;
        if (listener && ReadNativeListenerEdition(scope.LibraryId, competing.Kind, competing.Id) is { } record)
            localJson = JsonSerializer.Serialize(record, DirectNativePlaylistJson.Default.CatalogFeedChange);
        if (!listener && ReadNativePlaylistEdition(scope.LibraryId, competing.Id) is { } playlist)
            localJson = JsonSerializer.Serialize(playlist, DirectNativePlaylistJson.Default.PublishedPlaylist);
        events.Insert(new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = scope.LibraryId, ["DirectAgreementId"] = scope.AgreementId, ["OriginInstanceId"] = scope.AuthorInstanceId,
            ["CommandType"] = NativePlaylistConflict, ["StableEntityId"] = competing.Id, ["EntityKind"] = competing.Kind.ToString(), ["IntentDigest"] = ack.FrameSha256,
            ["Payload"] = JsonSerializer.Serialize(frame, DirectNativePlaylistJson.Default.DirectNativePlaylistFrame),
            ["Result"] = localJson is null ? BsonValue.Null : new BsonValue(localJson)
        });
        return new Outcome<DirectNativePlaylistApply>.Success(HeldNativeAppRecord(competing.Id, listener));
    }

    private static DirectNativePlaylistApply HeldNativeAppRecord(Guid id, bool listener) =>
        listener ? new(null, CompetingListenerRecordId: id) : new(null, id);

    private static bool ValidNativePlaylistFrame(DirectNativePlaylistFrame frame)
    {
        var scope = frame.Scope;
        if (frame.PreviousRevision < 0 || frame.CatalogRevision <= frame.PreviousRevision || frame.Editions is null ||
            (frame.Editions.Length == 0 && frame.Records is not { Length: > 0 }))
            return false;
        NativeReplicaOperationKey? operation = null;
        var localCatalog = Guid.Empty;
        Guid? preceding = null;
        foreach (var edition in frame.Editions)
        {
            if (edition is not { Key: { } key, Playlist: { Version: { } version } playlist } || key.LibraryId != scope.LibraryId ||
                key.AgreementId != scope.AgreementId || key.OriginInstanceId != scope.AuthorInstanceId || key.OperationId == Guid.Empty ||
                edition.SnapshotId != scope.BaselineSnapshotId || edition.RecipientInstanceId != scope.RecipientInstanceId ||
                edition.ApprovalRevision != scope.AgreementRevision || edition.ScopeDigest != scope.ScopeDigest ||
                edition.CatalogRevision != frame.CatalogRevision || edition.LocalCatalogId == Guid.Empty || version.PlaylistId == Guid.Empty ||
                operation is not null && (key != operation || edition.LocalCatalogId != localCatalog) ||
                preceding is { } previousId && previousId.CompareTo(version.PlaylistId) >= 0 || !ValidLocalPlaylist(playlist.Name, playlist.Entries))
                return false;
            if (edition.Before is { } before ? before.PlaylistId != version.PlaylistId || before.Revision <= 0 || version.Revision <= 1 ||
                version.Revision - 1 != before.Revision || edition.PreviousSha256 is not { } sha || !IsNativeDigest(sha)
                : version.Revision != 1 || edition.PreviousSha256 is not null)
                return false;
            preceding = version.PlaylistId;
            operation = key;
            localCatalog = edition.LocalCatalogId;
        }
        (CatalogEntityKind Kind, Guid Id)? precedingRecord = null;
        foreach (var edition in frame.Records ?? [])
        {
            if (edition is not { Key: { } key, Change: { } change } || key.LibraryId != scope.LibraryId ||
                key.AgreementId != scope.AgreementId || key.OriginInstanceId != scope.AuthorInstanceId || key.OperationId == Guid.Empty ||
                edition.SnapshotId != scope.BaselineSnapshotId || edition.RecipientInstanceId != scope.RecipientInstanceId ||
                edition.ApprovalRevision != scope.AgreementRevision || edition.ScopeDigest != scope.ScopeDigest ||
                edition.CatalogRevision != frame.CatalogRevision || edition.LocalCatalogId == Guid.Empty ||
                operation is not null && (key != operation || edition.LocalCatalogId != localCatalog) || !ValidNativeListenerDelivery(edition))
                return false;
            var record = (change.Kind, change.RecordId);
            if (precedingRecord is { } previous && previous.CompareTo(record) >= 0)
                return false;
            precedingRecord = record;
            operation = key;
            localCatalog = edition.LocalCatalogId;
        }
        return true;
    }

    private static bool ValidNativeListenerDelivery(NativeDirectListenerDelivery edition)
    {
        var change = edition.Change;
        var track = edition.TrackId;
        if (track == Guid.Empty || change.RecordId == Guid.Empty)
            return false;
        if (change.Kind == CatalogEntityKind.Play)
            return edition.Before is null && change is { Operation: CatalogEntityOperation.Upsert, Entity: ReplicaPlay play } &&
                play.TrackId == track && play.PlayedAtUtc.Offset == TimeSpan.Zero && play.PlayedAtUtc.UtcTicks > 0;

        return change.Kind == CatalogEntityKind.Favorite && change.RecordId == LibraryRecordIdentity.Favorite(edition.Key.LibraryId, track) &&
            (change switch
            {
                { Operation: CatalogEntityOperation.Upsert, Entity: ReplicaFavorite favorite } => favorite.TrackId == track,
                { Operation: CatalogEntityOperation.Delete, Entity: null } => true,
                _ => false
            }) &&
            (edition.Before is null || edition.Before ==
                new CatalogFeedChange(change.Kind, CatalogEntityOperation.Upsert, change.RecordId, new ReplicaFavorite(track)));
    }

    private static string NativePlaylistProgressId(DirectNativeEditScope scope, string operation) =>
        FormattableString.Invariant($"direct-native-listener/{operation}/{scope.LibraryId:N}/{scope.AgreementId:N}/{scope.BaselineSnapshotId:N}/{scope.AuthorInstanceId:N}/{scope.RecipientInstanceId:N}");

    private static string NativePlaylistConflictId(DirectNativeEditScope scope, long revision) =>
        FormattableString.Invariant($"{NativePlaylistProgressId(scope, NativePlaylistConflict)}/{revision}");
}
