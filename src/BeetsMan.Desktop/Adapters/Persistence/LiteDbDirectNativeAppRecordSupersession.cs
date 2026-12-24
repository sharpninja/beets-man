using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string AppResolutionAuthorReceipt = "DirectNativeAppResolutionAuthorReceipt";

    /// <summary>Reopens an exact previously approved Keep Local group for its authenticated original author.</summary>
    internal Task<Outcome<DirectNativeAppResolutionOffer?>> ReadPendingDirectNativeAppResolutionAsync(DirectNativeEditScope scope,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity author, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeAppResolutionOffer?>(repository =>
        {
            if (!DirectNativeEditDirection(scope, author, local) || ResolveDirectNativeEditBinding(repository, scope, local, author) is not { } owner)
                return NativePlaylistDenied<DirectNativeAppResolutionOffer?>();
            var held = ReadHeldDirectNativeAppRecord(scope, owner.Binding, active: true);
            if (held is not Outcome<HeldDirectNativeAppRecord?>.Success found)
                return NativeBaselineFailure<HeldDirectNativeAppRecord?, DirectNativeAppResolutionOffer?>(held);
            if (found.Value is not { } conflict || !RegisteredRevocationText(conflict.Row, "State", "AwaitingAuthor"))
                return new Outcome<DirectNativeAppResolutionOffer?>.Success(null);
            return ReadDirectNativeAppResolutionOffer(conflict) is { } offer
                ? new Outcome<DirectNativeAppResolutionOffer?>.Success(offer) : HeldAppRecordUnavailable<DirectNativeAppResolutionOffer?>();
        }, token), token);

    /// <summary>Independently applies the complete recipient choice only over the original author's still-current accepted group.</summary>
    internal Task<Outcome<DirectNativeAppResolutionResult>> ConfirmDirectNativeAppResolutionAsAuthorAsync(DirectNativeAppResolutionOffer offer,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeAppResolutionResult>(repository =>
        {
            if (!IsValidAppResolutionOffer(offer) || !DirectNativeEditDirection(offer.Expected.Scope, author, recipient) ||
                ResolveDirectNativeEditBinding(repository, offer.Expected.Scope, author, recipient) is not { } owner)
                return NativePlaylistDenied<DirectNativeAppResolutionResult>();
            var expected = offer.Expected;
            var scope = expected.Scope;
            var id = NativeAppAuthorResolutionKey(scope, expected.IncomingRevision);
            if (PendingRecords().FindById(id) is { } earlier)
            {
                var prior = ReadNativeAppResolutionResult(earlier);
                return prior is not null && DirectNativeAppResolutionJson.Matches(offer, prior)
                    ? new Outcome<DirectNativeAppResolutionResult>.Success(prior) : HeldAppRecordUnavailable<DirectNativeAppResolutionResult>();
            }
            var progress = ReadNativePlaylistProgress(scope, NativePlaylistAcknowledged);
            if (progress is not Outcome<DirectNativePlaylistProgress>.Success { Value.ThroughRevision: var through } || through != expected.PreviousRevision ||
                NextNativePlaylistFrame(repository, owner, scope, author, through, token) is not Outcome<DirectNativePlaylistFrame?>.Success
                    { Value: { } original } || original.CatalogRevision != expected.IncomingRevision || NativeAppFrameOperation(original) != expected.OriginalOperationId ||
                !string.Equals(DirectNativePlaylistJson.Fingerprint(original), expected.FrameSha256, StringComparison.Ordinal))
                return HeldAppRecordUnavailable<DirectNativeAppResolutionResult>();

            var before = ReadDirectNativeAppOwnerGroup(original);
            var authored = NativeAppPeerGroup(original);
            if (!ValidAppLocalChoice(owner.Binding.LocalCatalogId, original, offer.LocalGroup, authored))
                return NativePlaylistDenied<DirectNativeAppResolutionResult>();
            var unchanged = string.Equals(DirectNativeAppRecordConflictJson.Fingerprint(before), DirectNativeAppRecordConflictJson.Fingerprint(authored),
                StringComparison.Ordinal);
            if (unchanged && !ApplyAuthorNativeAppChoice(scope.LibraryId, before, offer.LocalGroup, token))
                return new Outcome<DirectNativeAppResolutionResult>.DependencyFailure("direct-native-app-record-owner-readback-failed", true);
            var result = new DirectNativeAppResolutionResult(1, offer.ResolutionOperationId, expected, DirectNativeAppResolutionJson.Digest(offer),
                unchanged ? DirectNativeAppRecordResolutionState.AuthorSuperseded : DirectNativeAppRecordResolutionState.Competing,
                unchanged ? ReadDirectNativeAppOwnerGroup(original) : before);
            if (unchanged && !AppResolutionMatchesChoice(offer.LocalGroup, authored, result.AuthorGroup))
                return HeldAppRecordUnavailable<DirectNativeAppResolutionResult>();
            PendingRecords().Insert(new BsonDocument
            {
                ["_id"] = id, ["CommandType"] = AppResolutionAuthorReceipt, ["LibraryId"] = scope.LibraryId, ["DirectAgreementId"] = scope.AgreementId,
                ["OriginInstanceId"] = scope.AuthorInstanceId, ["OperationId"] = offer.ResolutionOperationId,
                ["Result"] = JsonSerializer.Serialize(result, DirectNativeAppResolutionJson.Default.DirectNativeAppResolutionResult)
            });
            if (unchanged)
                SaveNativeAppSupersession(DirectNativeAppResolutionJson.Confirmation(result), NativePlaylistAcknowledged);
            return new Outcome<DirectNativeAppResolutionResult>.Success(result);
        }, token), token);

    /// <summary>Settles the recipient's whole group only after checking the original author's distinct authenticated proof.</summary>
    internal Task<Outcome<bool>> CompleteDirectNativeAppResolutionAsync(DirectNativeAppResolutionOffer offer, DirectNativeAppResolutionResult result,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity author, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
        {
            if (!IsValidAppResolutionOffer(offer) || !DirectNativeAppResolutionJson.Matches(offer, result) ||
                !DirectNativeEditDirection(offer.Expected.Scope, author, local) || ResolveDirectNativeEditBinding(repository, offer.Expected.Scope, local, author) is not { } owner ||
                owner.Binding.LocalCatalogId != offer.Expected.LocalCatalogId)
                return NativePlaylistDenied<bool>();
            var scope = offer.Expected.Scope;
            var rows = PendingRecords();
            var row = rows.FindById(DirectNativeAppRecordResolutionId(scope, offer.ResolutionOperationId));
            var receipt = row is null ? null : ReadDirectNativeAppResolutionReceipt(row);
            if (row is null || receipt is null || receipt.Expected != offer.Expected || receipt.Choice != DirectNativeMetadataChoice.KeepLocal)
                return HeldAppRecordUnavailable<bool>();
            if (ReadDirectNativeAppAuthorResult(row) is { } already)
                return string.Equals(DirectNativeAppResolutionJson.Digest(already), DirectNativeAppResolutionJson.Digest(result), StringComparison.Ordinal)
                    ? new Outcome<bool>.Success(true) : HeldAppRecordUnavailable<bool>();
            var pending = ReadHeldDirectNativeAppRecord(scope, owner.Binding, active: true);
            if (pending is not Outcome<HeldDirectNativeAppRecord?>.Success { Value: { } held } || ReadDirectNativeAppResolutionOffer(held,
                    requireCurrentValues: result.State == DirectNativeAppRecordResolutionState.AuthorSuperseded) is not { } saved ||
                !string.Equals(DirectNativeAppResolutionJson.Digest(saved), DirectNativeAppResolutionJson.Digest(offer), StringComparison.Ordinal))
                return HeldAppRecordUnavailable<bool>();
            var applied = result.State == DirectNativeAppRecordResolutionState.AuthorSuperseded;
            if (applied)
            {
                if (held.Review.Token != offer.Expected || !AppResolutionMatchesChoice(saved.LocalGroup, held.Review.Peer, result.AuthorGroup) ||
                    !SettleVerifiedAppRecipient(held, result.AuthorGroup, token))
                    return HeldAppRecordUnavailable<bool>();
                SaveNativeAppSupersession(DirectNativeAppResolutionJson.Confirmation(result), NativePlaylistReceived);
            }
            row["Payload"] = JsonSerializer.Serialize(receipt with { State = result.State },
                DirectNativeAppRecordConflictJson.Default.DirectNativeAppRecordResolutionReceipt);
            row["AuthorResult"] = JsonSerializer.Serialize(result, DirectNativeAppResolutionJson.Default.DirectNativeAppResolutionResult);
            row["State"] = result.State.ToString();
            held.Row["State"] = applied ? "Resolved" : "Competing";
            return rows.Update(row) && rows.Update(held.Row) ? new Outcome<bool>.Success(true) : HeldAppRecordUnavailable<bool>();
        }, token), token);

    private bool ApplyAuthorNativeAppChoice(Guid library, ImmutableArray<DirectNativeAppRecordEdition> current,
        ImmutableArray<DirectNativeAppRecordEdition> requested, CancellationToken token)
    {
        var revision = AdvanceLocalCatalogRevision(library, current.Max(edition => edition.OwnerRevision));
        foreach (var (before, after) in current.Zip(requested))
        {
            token.ThrowIfCancellationRequested();
            if (before.Kind == CatalogEntityKind.Play)
                continue;
            var selected = after.Playlist is { } playlist ? after with
            {
                Playlist = playlist with { Version = playlist.Version with { Revision = (before.Playlist?.Version.Revision ?? 0) + 1 } }
            } : after;
            if (!WriteResolvedNativeAppOwner(library, revision, selected))
                return false;
        }
        return true;
    }

    private bool SettleVerifiedAppRecipient(HeldDirectNativeAppRecord held, ImmutableArray<DirectNativeAppRecordEdition> author, CancellationToken token)
    {
        var scope = held.Frame.Scope;
        long? historyRevision = null;
        foreach (var (local, counterpart) in held.Review.Local.Zip(author))
        {
            token.ThrowIfCancellationRequested();
            if (local.Playlist is { } own && counterpart.Playlist is { } source &&
                !SaveNativePlaylistContinuation(scope, local.RecordId, source, own, local.OwnerRevision))
                return false;
            if (local.Kind == CatalogEntityKind.Play && local.Listener is null)
            {
                historyRevision ??= AdvanceLocalCatalogRevision(scope.LibraryId, held.Review.Local.Max(edition => edition.OwnerRevision));
                if (!WriteResolvedNativeAppOwner(scope.LibraryId, historyRevision.Value, counterpart))
                    return false;
            }
        }
        return true;
    }

    private bool ValidAppLocalChoice(Guid catalog, DirectNativePlaylistFrame frame, ImmutableArray<DirectNativeAppRecordEdition> chosen,
        ImmutableArray<DirectNativeAppRecordEdition> offered) => chosen.Length == offered.Length && chosen.Zip(offered).All(pair =>
            pair.First.Kind == pair.Second.Kind && pair.First.RecordId == pair.Second.RecordId && pair.First.OwnerRevision is >= 0 and < long.MaxValue &&
            pair.Second.OwnerRevision is >= 0 and < long.MaxValue && pair.Second.Playlist?.Version.Revision is null or < long.MaxValue &&
            (pair.First.Kind == CatalogEntityKind.Playlist ? pair.First.Listener is null && (pair.First.Playlist is not { } playlist ||
                playlist.Version.PlaylistId == pair.First.RecordId && ValidLocalPlaylist(playlist.Name, playlist.Entries) &&
                DesktopPlaylistOccurrencesResolve(frame.Scope.LibraryId, catalog, playlist.Entries)) :
                pair.First.Playlist is null && (pair.First.Listener is not { } listener || listener.Kind == pair.First.Kind &&
                    listener.RecordId == pair.First.RecordId && listener == pair.Second.Listener || pair.First.Kind == CatalogEntityKind.Favorite &&
                    listener.Kind == pair.First.Kind && listener.RecordId == pair.First.RecordId &&
                    ValidNativeFavoriteResolution(frame, listener))));

    private static bool ValidNativeFavoriteResolution(DirectNativePlaylistFrame frame, CatalogFeedChange change) =>
        change is { Kind: CatalogEntityKind.Favorite, Operation: CatalogEntityOperation.Upsert, Entity: ReplicaFavorite favorite } &&
            (frame.Records ?? []).Any(record => record.Change.Kind == change.Kind && record.Change.RecordId == change.RecordId && record.TrackId == favorite.TrackId);

    private static bool AppResolutionMatchesChoice(ImmutableArray<DirectNativeAppRecordEdition> selected,
        ImmutableArray<DirectNativeAppRecordEdition> originalAuthor, ImmutableArray<DirectNativeAppRecordEdition> observed) =>
        observed.Length == selected.Length && originalAuthor.Length == selected.Length && Enumerable.Range(0, selected.Length).All(index =>
        {
            var expected = selected[index];
            var actual = observed[index];
            if (expected.Kind != actual.Kind || expected.RecordId != actual.RecordId)
                return false;
            if (expected.Kind == CatalogEntityKind.Playlist && expected.Playlist is null)
                return actual is { OwnerRevision: 0, Playlist: null, Listener: null };
            if (actual.OwnerRevision <= 0)
                return false;
            if (expected.Playlist is { } selectedPlaylist && actual.Playlist is { } readback)
                return string.Equals(selectedPlaylist.Name, readback.Name, StringComparison.Ordinal) && selectedPlaylist.Entries.SequenceEqual(readback.Entries);
            return expected.Playlist is null && actual.Playlist is null && (expected.Kind == CatalogEntityKind.Play
                ? actual.Listener == originalAuthor[index].Listener && (expected.Listener is null || expected.Listener == actual.Listener)
                : actual.Listener == expected.Listener);
        });

    private DirectNativeAppResolutionOffer? ReadDirectNativeAppResolutionOffer(HeldDirectNativeAppRecord conflict, bool requireCurrentValues = true)
    {
        var scope = conflict.Frame.Scope;
        if (!conflict.Row["ResolutionOperationId"].IsGuid || PendingRecords().FindById(DirectNativeAppRecordResolutionId(scope,
                conflict.Row["ResolutionOperationId"].AsGuid)) is not { } row || ReadDirectNativeAppResolutionReceipt(row) is not
            { State: DirectNativeAppRecordResolutionState.AwaitingAuthor, Choice: DirectNativeMetadataChoice.KeepLocal } approved || !row["LocalGroup"].IsString)
            return null;
        try
        {
            var local = JsonSerializer.Deserialize(row["LocalGroup"].AsString, DirectNativeAppRecordConflictJson.Default.Editions);
            var offer = new DirectNativeAppResolutionOffer(1, approved.ResolutionOperationId, approved.Expected, local);
            var current = conflict.Review.Token;
            if (!requireCurrentValues)
                current = current with { LocalGroupSha256 = approved.Expected.LocalGroupSha256 };
            return IsValidAppResolutionOffer(offer) && approved.Expected == current ? offer : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsValidAppResolutionOffer(DirectNativeAppResolutionOffer? offer) => offer is { Version: 1, Expected.Scope: { } scope } &&
        scope.IsValid() && offer.ResolutionOperationId != Guid.Empty && offer.Expected.LocalCatalogId != Guid.Empty &&
        offer.Expected.OriginalOperationId != Guid.Empty && offer.Expected.PreviousRevision >= 0 && offer.Expected.IncomingRevision > offer.Expected.PreviousRevision &&
        IsNativeDigest(offer.Expected.FrameSha256) && !offer.LocalGroup.IsDefaultOrEmpty &&
        offer.LocalGroup.All(edition => edition is { RecordId: var id, OwnerRevision: >= 0 } && id != Guid.Empty) &&
        string.Equals(offer.Expected.LocalGroupSha256, DirectNativeAppRecordConflictJson.Fingerprint(offer.LocalGroup), StringComparison.Ordinal);

    private static string NativeAppAuthorResolutionKey(DirectNativeEditScope scope, long revision) =>
        FormattableString.Invariant($"{NativePlaylistProgressId(scope, AppResolutionAuthorReceipt)}/{revision}");

    private static DirectNativeAppResolutionResult? ReadNativeAppResolutionResult(BsonDocument row)
    {
        if (!row["Result"].IsString)
            return null;
        try { return JsonSerializer.Deserialize(row["Result"].AsString, DirectNativeAppResolutionJson.Default.DirectNativeAppResolutionResult); }
        catch (JsonException) { return null; }
    }

    private Outcome<DirectNativePlaylistProgress> ReadNativeAppSupersession(DirectNativeEditScope scope, string operation, string json)
    {
        try
        {
            var proof = JsonSerializer.Deserialize(json, DirectNativeAppResolutionJson.Default.DirectNativeAppSupersession);
            if (proof is not { } confirmed || confirmed.Scope != scope || confirmed.CatalogRevision <= confirmed.PreviousRevision ||
                confirmed.PreviousRevision < 0 || confirmed.ResolutionOperationId == Guid.Empty || !IsNativeDigest(confirmed.OriginalFrameSha256) ||
                !IsNativeDigest(confirmed.ResultSha256))
                return InvalidNativePlaylistProgress();
            var author = operation == NativePlaylistAcknowledged;
            var key = author ? NativeAppAuthorResolutionKey(scope, confirmed.CatalogRevision)
                : DirectNativeAppRecordResolutionId(scope, confirmed.ResolutionOperationId);
            var row = PendingRecords().FindById(key);
            if (row is null)
                return InvalidNativePlaylistProgress();
            var result = author ? ReadNativeAppResolutionResult(row) : ReadDirectNativeAppAuthorResult(row);
            return result is { State: DirectNativeAppRecordResolutionState.AuthorSuperseded } &&
                DirectNativeAppResolutionJson.Confirmation(result) == confirmed
                ? new Outcome<DirectNativePlaylistProgress>.Success(new(confirmed.CatalogRevision, null, confirmed)) : InvalidNativePlaylistProgress();
        }
        catch (JsonException) { return InvalidNativePlaylistProgress(); }
    }

    private static DirectNativeAppResolutionResult? ReadDirectNativeAppAuthorResult(BsonDocument row)
    {
        if (!row["AuthorResult"].IsString)
            return null;
        try { return JsonSerializer.Deserialize(row["AuthorResult"].AsString, DirectNativeAppResolutionJson.Default.DirectNativeAppResolutionResult); }
        catch (JsonException) { return null; }
    }

    private void SaveNativeAppSupersession(DirectNativeAppSupersession proof, string operation) => PendingRecords().Upsert(new BsonDocument
    {
        ["_id"] = NativePlaylistProgressId(proof.Scope, operation), ["LibraryId"] = proof.Scope.LibraryId,
        ["DirectAgreementId"] = proof.Scope.AgreementId, ["OriginInstanceId"] = proof.Scope.AuthorInstanceId,
        ["CommandType"] = operation, ["Supersession"] = JsonSerializer.Serialize(proof, DirectNativeAppResolutionJson.Default.DirectNativeAppSupersession)
    });
}
