using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectNativeAppRecordReviewCommand = "ResolveDirectNativeAppRecordConflict";
    private const string DirectNativePlaylistOwnerLink = "DirectNativePlaylistOwnerLink";

    internal Task<Outcome<DirectNativeAppRecordResolutionReceipt>> ResolveDirectNativeAppRecordConflictAsync(
        ResolveDirectNativeAppRecordConflict command, Guid local, Guid operation, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeAppRecordResolutionReceipt>(repository =>
        {
            var expected = command.Expected;
            var authorized = ResolveDirectNativeCatalog(repository, command.Target, writable: true, token);
            if (authorized is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: { } selected })
                return authorized is Outcome<SelectedDirectNativeCatalog?>.Success ? NativePlaylistDenied<DirectNativeAppRecordResolutionReceipt>() :
                    NativeBaselineFailure<SelectedDirectNativeCatalog?, DirectNativeAppRecordResolutionReceipt>(authorized);
            if (ResolveDirectNativeAppRecordScope(repository, command.Target, local, selected) is not { } scope || scope != expected.Scope ||
                expected.LocalCatalogId != selected.Binding.LocalCatalogId || expected.IncomingRevision <= expected.PreviousRevision ||
                expected.PreviousRevision < 0 || expected.OriginalOperationId == Guid.Empty || !IsNativeDigest(expected.FrameSha256) ||
                !IsNativeDigest(expected.LocalGroupSha256) || operation == Guid.Empty ||
                command.Choice is not (DirectNativeMetadataChoice.KeepLocal or DirectNativeMetadataChoice.KeepPeer))
                return NativePlaylistDenied<DirectNativeAppRecordResolutionReceipt>();

            var resolutions = PendingRecords();
            var key = DirectNativeAppRecordResolutionId(scope, operation);
            if (resolutions.FindById(key) is { } prior)
            {
                var existing = ReadDirectNativeAppResolutionReceipt(prior);
                return existing is not null && existing.Expected == expected && existing.Choice == command.Choice && existing.ResolutionOperationId == operation
                    ? new Outcome<DirectNativeAppRecordResolutionReceipt>.Success(existing) : HeldAppRecordUnavailable<DirectNativeAppRecordResolutionReceipt>();
            }
            var pending = ReadHeldDirectNativeAppRecord(scope, selected.Binding, active: true);
            if (pending is not Outcome<HeldDirectNativeAppRecord?>.Success { Value: { } held } || held.Review.Token != expected ||
                !CanReviewNativeAppResolution(held, command.Choice) ||
                !CanApplyNativeAppGroup(selected.Binding.LocalCatalogId, held.Frame, held.Review.Local, held.Review.Peer))
                return HeldAppRecordUnavailable<DirectNativeAppRecordResolutionReceipt>();

            var resolution = new DirectNativeAppRecordResolutionReceipt(operation, expected, command.Choice, command.Choice == DirectNativeMetadataChoice.KeepPeer
                ? DirectNativeAppRecordResolutionState.PeerApplied : DirectNativeAppRecordResolutionState.AwaitingAuthor);
            if (command.Choice == DirectNativeMetadataChoice.KeepPeer && !ApplyHeldPeerAppGroup(held, token))
                return new Outcome<DirectNativeAppRecordResolutionReceipt>.DependencyFailure("direct-native-app-record-owner-readback-failed", true);
            resolutions.Insert(WriteDirectNativeAppResolutionReceipt(key, resolution, held.Review.Local));
            held.Row["ResolutionOperationId"] = operation;
            held.Row["State"] = command.Choice == DirectNativeMetadataChoice.KeepPeer ? "Resolved" : "AwaitingAuthor";
            return resolutions.Update(held.Row) ? new Outcome<DirectNativeAppRecordResolutionReceipt>.Success(resolution) :
                new Outcome<DirectNativeAppRecordResolutionReceipt>.DependencyFailure("direct-native-app-record-resolution-unavailable", true);
        }, token), token);

    private static bool CanReviewNativeAppResolution(HeldDirectNativeAppRecord held, DirectNativeMetadataChoice choice) =>
        held.Row["ResolutionOperationId"].IsNull || choice == DirectNativeMetadataChoice.KeepPeer &&
        held.Review.ReviewState == DirectNativeConflictReviewState.AuthorCompeting &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(held.Review.Token.AuthorCompetitionSha256);

    private bool ApplyHeldPeerAppGroup(HeldDirectNativeAppRecord held, CancellationToken token)
    {
        var frame = held.Frame;
        var scope = frame.Scope;
        var original = held.Review.Local;
        var revision = AdvanceLocalCatalogRevision(scope.LibraryId, original.Max(edition => edition.OwnerRevision));
        for (var index = 0; index < original.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var incoming = held.Review.Peer[index];
            var before = original[index];
            if (incoming.Kind == CatalogEntityKind.Playlist)
            {
                var source = incoming.Playlist!;
                var winner = source with { Version = source.Version with { Revision = (before.Playlist?.Version.Revision ?? 0) + 1 } };
                if (!WriteResolvedNativeAppOwner(scope.LibraryId, revision, incoming with { Playlist = winner }) ||
                    !SaveNativePlaylistContinuation(scope, before.RecordId, source, winner, revision))
                    return false;
            }
            else if (incoming.Kind != CatalogEntityKind.Play || before.Listener is null)
            {
                if (!WriteResolvedNativeAppOwner(scope.LibraryId, revision, incoming))
                    return false;
            }
        }
        SaveNativePlaylistProgress(new(scope, frame.PreviousRevision, frame.CatalogRevision, held.Review.Token.FrameSha256), NativePlaylistReceived);
        return true;
    }

    private bool CanApplyNativeAppGroup(Guid catalog, DirectNativePlaylistFrame frame, ImmutableArray<DirectNativeAppRecordEdition> current,
        ImmutableArray<DirectNativeAppRecordEdition> incoming) => frame.Editions.All(edition =>
            DesktopPlaylistOccurrencesResolve(frame.Scope.LibraryId, catalog, edition.Playlist.Entries)) &&
        (frame.Records ?? []).All(edition => NativeListenerTrackExists(frame.Scope.LibraryId, catalog, edition.TrackId)) &&
        current.Length == incoming.Length && current.Zip(incoming).All(pair => pair.First.Kind == pair.Second.Kind && pair.First.RecordId == pair.Second.RecordId &&
            pair.First.OwnerRevision is >= 0 and < long.MaxValue && pair.First.Playlist?.Version.Revision is null or < long.MaxValue &&
            (pair.First.Kind != CatalogEntityKind.Play || pair.First.Listener is null || pair.First.Listener == pair.Second.Listener));

    private bool WriteResolvedNativeAppOwner(Guid library, long revision, DirectNativeAppRecordEdition winner)
    {
        var change = winner.Kind == CatalogEntityKind.Playlist && winner.Playlist is { } playlist
            ? new CatalogFeedChange(winner.Kind, CatalogEntityOperation.Upsert, winner.RecordId,
                new ReplicaPlaylist(playlist.Name, playlist.Version.Revision, [.. playlist.Entries.Select(entry =>
                    new PlaylistEntryData(entry.EntryId, entry.TrackId, entry.AlbumContextId))]))
            : winner.Listener ?? new CatalogFeedChange(winner.Kind, CatalogEntityOperation.Delete, winner.RecordId, null);
        if (!ApplyCatalogChange(library, revision, change))
            return false;
        if (winner.Kind == CatalogEntityKind.Playlist && winner.Playlist is null)
            return CatalogProjectionTable(winner.Kind).FindById(winner.RecordId) is null;
        var readback = ReadDirectNativeAppOwner(library, winner.Kind, winner.RecordId);
        return readback.OwnerRevision == revision && (winner.Playlist is { } expected
            ? readback.Playlist is { } observed && DirectNativePlaylistJson.FingerprintEdition(observed) == DirectNativePlaylistJson.FingerprintEdition(expected)
            : readback.Playlist is null && readback.Listener == winner.Listener);
    }

    private bool MatchesNativePlaylistContinuation(DirectNativeEditScope scope, PublishedPlaylist current, NativeDirectPlaylistDelivery incoming,
        long ownerRevision)
    {
        var id = NativePlaylistContinuationKey(scope, current.Version.PlaylistId);
        var link = PendingRecords().FindById(id);
        return link is not null && incoming.Before is { } source && RegisteredRevocationText(link, "CommandType", DirectNativePlaylistOwnerLink) &&
            NativeBaselineGuid(link["LibraryId"], scope.LibraryId) && NativeBaselineGuid(link["DirectAgreementId"], scope.AgreementId) &&
            NativeBaselineGuid(link["OriginInstanceId"], scope.AuthorInstanceId) && link["SourceVersion"].IsInt64 && link["SourceVersion"].AsInt64 == source.Revision &&
            incoming.PreviousSha256 is { } digest && RegisteredRevocationText(link, "SourceDigest", digest) &&
            link["LocalRevision"].IsInt64 && link["LocalRevision"].AsInt64 == ownerRevision &&
            RegisteredRevocationText(link, "LocalDigest", DirectNativePlaylistJson.FingerprintEdition(current));
    }

    private bool SaveNativePlaylistContinuation(DirectNativeEditScope scope, Guid id, PublishedPlaylist source, PublishedPlaylist local, long ownerRevision) =>
        UpsertNativePlaylistContinuation(new BsonDocument
        {
            ["_id"] = NativePlaylistContinuationKey(scope, id), ["CommandType"] = DirectNativePlaylistOwnerLink, ["LibraryId"] = scope.LibraryId,
            ["DirectAgreementId"] = scope.AgreementId, ["OriginInstanceId"] = scope.AuthorInstanceId, ["SourceVersion"] = source.Version.Revision,
            ["SourceDigest"] = DirectNativePlaylistJson.FingerprintEdition(source), ["LocalRevision"] = ownerRevision,
            ["LocalDigest"] = DirectNativePlaylistJson.FingerprintEdition(local)
        });

    private bool UpsertNativePlaylistContinuation(BsonDocument row)
    {
        var rows = PendingRecords();
        rows.Upsert(row);
        return rows.FindById(row["_id"]) is { } saved && saved.Equals(row);
    }

    private static string NativePlaylistContinuationKey(DirectNativeEditScope scope, Guid id) =>
        $"{NativePlaylistProgressId(scope, DirectNativePlaylistOwnerLink)}/{id:N}";

    private static string DirectNativeAppRecordResolutionId(DirectNativeEditScope scope, Guid operation) =>
        $"{NativePlaylistProgressId(scope, DirectNativeAppRecordReviewCommand)}/{operation:N}";

    private static BsonDocument WriteDirectNativeAppResolutionReceipt(string key, DirectNativeAppRecordResolutionReceipt receipt,
        ImmutableArray<DirectNativeAppRecordEdition> local) => new()
    {
        ["_id"] = key, ["CommandType"] = DirectNativeAppRecordReviewCommand, ["LibraryId"] = receipt.Expected.Scope.LibraryId,
        ["DirectAgreementId"] = receipt.Expected.Scope.AgreementId, ["OriginInstanceId"] = receipt.Expected.Scope.RecipientInstanceId,
        ["OperationId"] = receipt.ResolutionOperationId, ["State"] = receipt.State.ToString(),
        ["Payload"] = JsonSerializer.Serialize(receipt, DirectNativeAppRecordConflictJson.Default.DirectNativeAppRecordResolutionReceipt),
        ["LocalGroup"] = JsonSerializer.Serialize(local, DirectNativeAppRecordConflictJson.Default.Editions)
    };

    private static DirectNativeAppRecordResolutionReceipt? ReadDirectNativeAppResolutionReceipt(BsonDocument row)
    {
        if (!RegisteredRevocationText(row, "CommandType", DirectNativeAppRecordReviewCommand) || !row["Payload"].IsString)
            return null;
        try
        {
            var receipt = JsonSerializer.Deserialize(row["Payload"].AsString, DirectNativeAppRecordConflictJson.Default.DirectNativeAppRecordResolutionReceipt);
            return receipt is { Expected.Scope: { } scope } && RegisteredRevocationText(row, "_id", DirectNativeAppRecordResolutionId(scope, receipt.ResolutionOperationId)) &&
                NativeBaselineGuid(row["LibraryId"], scope.LibraryId) && NativeBaselineGuid(row["DirectAgreementId"], scope.AgreementId) &&
                NativeBaselineGuid(row["OriginInstanceId"], scope.RecipientInstanceId) && NativeBaselineGuid(row["OperationId"], receipt.ResolutionOperationId) &&
                RegisteredRevocationText(row, "State", receipt.State.ToString()) ? receipt : null;
        }
        catch (JsonException) { return null; }
    }
}
