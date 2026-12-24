using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    internal Task<Outcome<PreparedRegisteredRatingResolution?>> ReadPreparedRegisteredRatingResolutionAsync(RegisteredNativeEditAuthority requested,
        CancellationToken token) => OnLaneAsync<PreparedRegisteredRatingResolution?>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, PreparedRegisteredRatingResolution?>(scope);
        var held = ReadRegisteredRatingHold(owner);
        return new Outcome<PreparedRegisteredRatingResolution?>.Success(held is null ? null : ReadRegisteredRatingResolution(owner, held.Row));
    }, token);

    internal Task<Outcome<PreparedRegisteredRatingResolution>> PrepareRegisteredRatingResolutionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativeRatingConflict command, Guid decision, CancellationToken token) => OnLaneAsync(() => Transact<PreparedRegisteredRatingResolution>(() =>
    {
        var scope = CheckRegisteredNativeEditAuthority(requested);
        if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, PreparedRegisteredRatingResolution>(scope);
        if (command.Expected.Scope != owner.Access || command.Expected.Host is not { } host ||
            !RegisteredNativeRatingConflictJson.IsReview(host) || host.Original != command.Expected.Original)
            return StaleDesktopRatingReview<PreparedRegisteredRatingResolution>();
        var key = RegisteredRatingHoldKey(owner, command.Expected.Original);
        var rows = PendingRecords();
        var row = rows.FindById(key);
        if (row is not null && ReadRegisteredRatingResolution(owner, row) is { } previous)
            return previous.Request.DecisionId == decision && previous.Request.Choice == command.Choice &&
                previous.Request.Local == command.Expected.Local && previous.Request.Review == host &&
                (!command.Expected.IsAwaitingHost && command.Expected.PreparedDecision is null ||
                    command.Expected.PreparedDecision == new PreparedRegisteredRatingChoice(decision, command.Choice))
                ? new Outcome<PreparedRegisteredRatingResolution>.Success(previous) : StaleDesktopRatingReview<PreparedRegisteredRatingResolution>();
        if (command.Expected.IsAwaitingHost || command.Expected.PreparedDecision is not null ||
            row is not null && !row[RegisteredRatingResolutionRequestField].IsNull)
            return StaleDesktopRatingReview<PreparedRegisteredRatingResolution>();
        var held = ReadRegisteredRatingHold(owner);
        if (held is null || held.Review != command.Expected || !RegisteredRevocationText(held.Row, "_id", key))
            return StaleDesktopRatingReview<PreparedRegisteredRatingResolution>();

        var request = new ResolveRegisteredNativeRatingCompetition(owner.Access, host, held.Review.Local, decision, command.Choice);
        if (!RegisteredNativeRatingConflictJson.IsDecision(request) || !IsRegisteredRatingLocalChoiceCurrent(owner, request.Review.Original.Author))
            return StaleDesktopRatingReview<PreparedRegisteredRatingResolution>();
        held.Row[RegisteredRatingResolutionRequestField] = JsonSerializer.Serialize(request, RegisteredNativeRatingConflictJson.Default.ResolveRegisteredNativeRatingCompetition);
        return rows.Update(held.Row) ? new Outcome<PreparedRegisteredRatingResolution>.Success(new(request, null)) :
            new Outcome<PreparedRegisteredRatingResolution>.DependencyFailure("registered-native-rating-resolution-unavailable", true);
    }, token), token);

    internal Task<Outcome<RegisteredNativeRatingSettlement>> CompleteRegisteredRatingResolutionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativeRatingCompetition request, RegisteredNativeRatingSettlement receipt, CancellationToken token) => OnLaneAsync(() =>
        Transact<RegisteredNativeRatingSettlement>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativeRatingSettlement>(scope);
            if (request.Access != owner.Access || !RegisteredNativeRatingConflictJson.IsSettlement(request, owner.Recipient, receipt))
                return StaleDesktopRatingReview<RegisteredNativeRatingSettlement>();
            var rows = PendingRecords();
            var original = request.Review.Original;
            if (rows.FindById(RegisteredRatingHoldKey(owner, original)) is not { } row || ReadRegisteredRatingResolution(owner, row) is not { } saved ||
                saved.Request != request)
                return StaleDesktopRatingReview<RegisteredNativeRatingSettlement>();
            if (saved.Receipt is { } replay)
                return replay == receipt ? new Outcome<RegisteredNativeRatingSettlement>.Success(replay) : StaleDesktopRatingReview<RegisteredNativeRatingSettlement>();
            if (ReadRegisteredRatingHold(owner) is not { Review.IsAwaitingHost: true } held || held.Review.Original != original ||
                held.Review.Local != request.Local || !IsRegisteredRatingLocalChoiceCurrent(owner, original.Author))
                return StaleDesktopRatingReview<RegisteredNativeRatingSettlement>();

            var written = WriteResolvedDirectNativeRating(owner.Binding, held.Mapping, receipt.Accepted.Accepted);
            if (written is not Outcome<DirectNativeRatingConflictOwner>.Success)
                return NativeBaselineFailure<DirectNativeRatingConflictOwner, RegisteredNativeRatingSettlement>(written);
            var encoded = JsonSerializer.Serialize(receipt, RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingSettlement);
            if (original.Author is { } author)
            {
                var current = NextRegisteredRatingAuthor(owner);
                if (current is null || current.Delivery != author)
                    return StaleDesktopRatingReview<RegisteredNativeRatingSettlement>();
                current.Row[RegisteredRatingSupersededField] = encoded;
                if (!rows.Update(current.Row))
                    return new Outcome<RegisteredNativeRatingSettlement>.DependencyFailure("registered-native-rating-resolution-unavailable", true);
            }
            row[RegisteredRatingResolutionReceiptField] = encoded;
            row["State"] = "Resolved";
            return rows.Update(row) ? new Outcome<RegisteredNativeRatingSettlement>.Success(receipt) :
                new Outcome<RegisteredNativeRatingSettlement>.DependencyFailure("registered-native-rating-resolution-unavailable", true);
        }, token), token);

    internal Task<Outcome<bool>> RejectRegisteredRatingResolutionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativeRatingCompetition request, CancellationToken token) => OnLaneAsync(() => Transact<bool>(() =>
        {
            var scope = CheckRegisteredNativeEditAuthority(requested);
            if (scope is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, bool>(scope);
            var rows = PendingRecords();
            if (rows.FindById(RegisteredRatingHoldKey(owner, request.Review.Original)) is not { } row ||
                ReadRegisteredRatingResolution(owner, row) is not { Receipt: null } prepared || prepared.Request != request)
                return StaleDesktopRatingReview<bool>();
            row.Remove(RegisteredRatingResolutionRequestField);
            return rows.Update(row) ? new Outcome<bool>.Success(true) : StaleDesktopRatingReview<bool>();
        }, token), token);

    private Outcome<bool> ApplyRegisteredRatingResolutionPublication(RegisteredNativeEditAuthority owner, RegisteredNativeRatingResolutionPublication publication)
    {
        if (!RegisteredNativeRatingConflictJson.IsPublication(publication, owner.Binding.LibraryId, owner.Position + 1) || publication.HostInstanceId != owner.Host ||
            ReadDirectNativeEditMapping(owner.Binding, NativeEntityKind.Item, publication.StableTrackId) is not { } item)
            return StaleDesktopRatingReview<bool>();
        if (publication.Settlement.Decision.OriginInstanceId == owner.Recipient)
            return ReadRegisteredRatingHoldRows(owner).Any(row => ReadRegisteredRatingResolution(owner, row) is { } saved && saved.Receipt == publication.Settlement)
                ? new Outcome<bool>.Success(true) : StaleDesktopRatingReview<bool>();
        if (RegisteredRatingWasResolved(owner, publication.Settlement.HostPosition, publication.Settlement.Decision.OperationId))
            return new Outcome<bool>.Success(true);
        if (ReadAcceptedNativeTrackRating(owner.Binding.LibraryId, item.StableEntityId) != publication.Before.Accepted)
            return HoldRegisteredRatingPublication(owner, publication.StableTrackId, incoming: null, replacement: publication);
        var readback = WriteResolvedDirectNativeRating(owner.Binding, item, publication.Settlement.Accepted.Accepted);
        return readback is Outcome<DirectNativeRatingConflictOwner>.Success
            ? new Outcome<bool>.Success(true) : NativeBaselineFailure<DirectNativeRatingConflictOwner, bool>(readback);
    }

    private Outcome<bool> HoldRegisteredRatingPublication(RegisteredNativeEditAuthority owner, Guid track, RegisteredNativeRatingPublication? incoming,
        RegisteredNativeRatingResolutionPublication? replacement = null)
    {
        var queued = NextRegisteredRatingAuthor(owner)?.Delivery;
        var original = new RegisteredNativeRatingConflictReference(track, queued?.StableTrackId == track ? queued : null, incoming, replacement);
        var hold = HoldRegisteredRating(owner, original);
        return hold is Outcome<RegisteredNativeRatingConflictReview>.Success ? new Outcome<bool>.Success(false) :
            NativeBaselineFailure<RegisteredNativeRatingConflictReview, bool>(hold);
    }

    private bool RegisteredRatingWasResolved(RegisteredNativeEditAuthority owner, long position, Guid operation) =>
        ReadRegisteredRatingHoldRows(owner).Any(row => ReadRegisteredRatingResolution(owner, row) is { Receipt: not null } resolution &&
            resolution.Request.Review.Original.IncomingPosition == position && resolution.Request.Review.Original.IncomingOperationId == operation);

    private bool IsRegisteredRatingLocalChoiceCurrent(RegisteredNativeEditAuthority owner, NativeRatingDelivery? author) =>
        author is null || NextRegisteredRatingAuthor(owner)?.Delivery == author;

    private NativeRatingDeliveryRow? NextRegisteredRatingAuthor(RegisteredNativeEditAuthority owner) =>
        NativeRatingDeliveries(owner.Binding.LibraryId, owner.Access.Enrollment.AgreementId, owner.Recipient).FirstOrDefault(item =>
            ReadRegisteredRatingAcknowledgment(item.Row) is null && !RegisteredRatingHasSupersession(owner, item));

    private bool RegisteredRatingHasSupersession(RegisteredNativeEditAuthority owner, NativeRatingDeliveryRow item)
    {
        var proof = ReadPersistedNativeRating(item.Row[RegisteredRatingSupersededField], RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingSettlement);
        return proof is not null && ReadRegisteredRatingHoldRows(owner).Any(row => ReadRegisteredRatingResolution(owner, row) is { } resolved &&
            resolved.Request.Review.Original.Author == item.Delivery && resolved.Receipt == proof);
    }

    private bool RegisteredRatingWriteIsHeld(NativeTrackRatingSelection selected, Guid origin) => PendingRecords()
        .Find(Query.And(Query.EQ("LibraryId", selected.Track.LibraryId), Query.EQ("OriginInstanceId", origin))).Any(row =>
            RegisteredRevocationText(row, "CommandType", RegisteredRatingHoldType) && RegisteredRevocationText(row, "State", "Held") &&
            selected.AgreementId is { } agreement && NativeBaselineGuid(row["AgreementId"], agreement) &&
            NativeBaselineGuid(row["StableEntityId"], selected.Track.StableTrackId) && row["Payload"].IsDocument &&
            selected.SnapshotId is { } snapshot && NativeBaselineGuid(row["Payload"]["SnapshotId"], snapshot) &&
            NativeBaselineGuid(row["Payload"]["LocalCatalogId"], selected.Track.LocalCatalogId) && !row[RegisteredRatingResolutionRequestField].IsNull);

    private static PreparedRegisteredRatingResolution? ReadRegisteredRatingResolution(RegisteredNativeEditAuthority owner, BsonDocument row)
    {
        var request = ReadPersistedNativeRating(row[RegisteredRatingResolutionRequestField], RegisteredNativeRatingConflictJson.Default.ResolveRegisteredNativeRatingCompetition);
        if (!RegisteredNativeRatingConflictJson.IsDecision(request) || request!.Access != owner.Access || request.Review.HostInstanceId != owner.Host ||
            !RegisteredRevocationText(row, "_id", RegisteredRatingHoldKey(owner, request.Review.Original)))
            return null;
        var receipt = ReadPersistedNativeRating(row[RegisteredRatingResolutionReceiptField], RegisteredNativeRatingConflictJson.Default.RegisteredNativeRatingSettlement);
        return receipt is null && RegisteredRevocationText(row, "State", "Held") ||
            receipt is not null && RegisteredRevocationText(row, "State", "Resolved") && RegisteredNativeRatingConflictJson.IsSettlement(request, owner.Recipient, receipt)
            ? new(request, receipt) : null;
    }
}

internal sealed record PreparedRegisteredRatingResolution(ResolveRegisteredNativeRatingCompetition Request, RegisteredNativeRatingSettlement? Receipt);
