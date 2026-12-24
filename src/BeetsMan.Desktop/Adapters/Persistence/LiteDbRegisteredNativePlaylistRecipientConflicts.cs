using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string RegisteredPlaylistRecipientConflict = "RegisteredNativePlaylistRecipientConflict";
    private static RegisteredNativePlaylistRecipientJson PlaylistRecipientJson => RegisteredNativePlaylistRecipientJson.Default;

    /// <summary>Reopens only the next scoped foreign playlist group and the currently observed local editions.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation does not depend on the original recipient having its own author operation.</remarks>
    internal Task<Outcome<(RegisteredNativePlaylistRecipientSource Original, RegisteredPlaylistIncumbent[] Local)?>> ReadRegisteredPlaylistRecipientConflictAsync(
        RegisteredNativeEditAuthority requested, CancellationToken token) =>
        OnLaneAsync<(RegisteredNativePlaylistRecipientSource Original, RegisteredPlaylistIncumbent[] Local)?>(() =>
        {
            var checkedAuthority = CheckRegisteredNativeEditAuthority(requested);
            if (checkedAuthority is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, (RegisteredNativePlaylistRecipientSource, RegisteredPlaylistIncumbent[])?>(checkedAuthority);
            var held = ReadNextRegisteredPlaylistRecipientHold(owner);
            return new Outcome<(RegisteredNativePlaylistRecipientSource, RegisteredPlaylistIncumbent[])?>.Success(held is not { Receipt: null } ? null :
                (held.Source, ObservePlaylistRecipientIncumbents(owner.Binding.LibraryId, held.Changes)));
        }, token);

    internal Task<Outcome<ResolveRegisteredNativePlaylistRecipientConflict?>> ReadPreparedPlaylistRecipientDecisionAsync(
        RegisteredNativeEditAuthority requested, CancellationToken token) => OnLaneAsync<ResolveRegisteredNativePlaylistRecipientConflict?>(() =>
    {
        var checkedAuthority = CheckRegisteredNativeEditAuthority(requested);
        if (checkedAuthority is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, ResolveRegisteredNativePlaylistRecipientConflict?>(checkedAuthority);
        var held = ReadNextRegisteredPlaylistRecipientHold(owner);
        return new Outcome<ResolveRegisteredNativePlaylistRecipientConflict?>.Success(held is { Receipt: null } ? held.Decision : null);
    }, token);

    /// <summary>Persists one exact approved decision before its network request and prevents changed local content on a retry.</summary>
    internal Task<Outcome<ResolveRegisteredNativePlaylistRecipientConflict>> PreparePlaylistRecipientDecisionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativePlaylistRecipientConflict request, CancellationToken token) => OnLaneAsync(() =>
        Transact<ResolveRegisteredNativePlaylistRecipientConflict>(() =>
        {
            var checkedAuthority = CheckRegisteredNativeEditAuthority(requested);
            if (checkedAuthority is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, ResolveRegisteredNativePlaylistRecipientConflict>(checkedAuthority);
            if (!RegisteredNativePlaylistRecipientJson.IsDecision(request) || request.Access != owner.Access ||
                request.RecipientInstanceId != owner.Recipient || ReadNextRegisteredPlaylistRecipientHold(owner) is not { } held ||
                request.Review.Original != held.Source || request.Review.Original.HostInstanceId != owner.Host ||
                !RegisteredNativePlaylistConflictProtocol.SameEditions(request.Local, ObservePlaylistRecipientIncumbents(owner.Binding.LibraryId, held.Changes)))
                return StalePlaylistRecipientDecision<ResolveRegisteredNativePlaylistRecipientConflict>(owner);
            var prior = held.Decision;
            if (prior is not null)
                return SamePlaylistRecipientRequest(prior, request)
                    ? new Outcome<ResolveRegisteredNativePlaylistRecipientConflict>.Success(prior)
                    : StalePlaylistRecipientDecision<ResolveRegisteredNativePlaylistRecipientConflict>(owner);
            if (held.Receipt is not null || !PlaylistRecipientGroupAvailable(owner, held.Changes))
                return StalePlaylistRecipientDecision<ResolveRegisteredNativePlaylistRecipientConflict>(owner);
            held.Row["ResolutionRequest"] = JsonSerializer.Serialize(request, PlaylistRecipientJson.ResolveRegisteredNativePlaylistRecipientConflict);
            return PendingRecords().Update(held.Row) ? new Outcome<ResolveRegisteredNativePlaylistRecipientConflict>.Success(request) :
                new Outcome<ResolveRegisteredNativePlaylistRecipientConflict>.DependencyFailure("registered-native-playlist-recipient-prepare-unavailable", true);
        }, token), token);

    internal Task<Outcome<bool>> RejectPlaylistRecipientDecisionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativePlaylistRecipientConflict request, CancellationToken token) => OnLaneAsync(() => Transact<bool>(() =>
    {
        var checkedAuthority = CheckRegisteredNativeEditAuthority(requested);
        if (checkedAuthority is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, bool>(checkedAuthority);
        var held = ReadNextRegisteredPlaylistRecipientHold(owner);
        if (held is not { Receipt: null, Decision: { } prepared } || !SamePlaylistRecipientRequest(prepared, request))
            return StalePlaylistRecipientDecision<bool>(owner);
        held.Row.Remove("ResolutionRequest");
        return PendingRecords().Update(held.Row) ? new Outcome<bool>.Success(true) : StalePlaylistRecipientDecision<bool>(owner);
    }, token), token);

    /// <summary>Writes the chosen group and durable receipt together after verifying both owners and every occurrence.</summary>
    internal Task<Outcome<RegisteredNativePlaylistRecipientReceipt>> CompletePlaylistRecipientDecisionAsync(RegisteredNativeEditAuthority requested,
        ResolveRegisteredNativePlaylistRecipientConflict request, RegisteredNativePlaylistRecipientReceipt receipt, CancellationToken token) =>
        OnLaneAsync(() => Transact<RegisteredNativePlaylistRecipientReceipt>(() =>
        {
            var checkedAuthority = CheckRegisteredNativeEditAuthority(requested);
            if (checkedAuthority is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
                return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredNativePlaylistRecipientReceipt>(checkedAuthority);
            if (request.Access != owner.Access || request.RecipientInstanceId != owner.Recipient ||
                !RegisteredNativePlaylistRecipientJson.IsSettlement(request, receipt) ||
                PendingRecords().FindById(PlaylistRecipientHoldKey(RegisteredPlaylistScope(owner), request.Review.Original.HostPosition)) is not { } row ||
                ReadRegisteredPlaylistRecipientHold(owner, row) is not { Decision: { } prepared } held ||
                !SamePlaylistRecipientRequest(prepared, request))
                return StalePlaylistRecipientDecision<RegisteredNativePlaylistRecipientReceipt>(owner);
            if (held.Receipt is { } previous)
                return SamePlaylistRecipientReceipt(previous, receipt)
                    ? new Outcome<RegisteredNativePlaylistRecipientReceipt>.Success(previous)
                    : StalePlaylistRecipientDecision<RegisteredNativePlaylistRecipientReceipt>(owner);
            if (owner.Position != held.Source.HostPosition - 1 || !PlaylistRecipientGroupAvailable(owner, held.Changes) ||
                !RegisteredNativePlaylistConflictProtocol.SameEditions(request.Local, ObservePlaylistRecipientIncumbents(owner.Binding.LibraryId, held.Changes)))
                return StalePlaylistRecipientDecision<RegisteredNativePlaylistRecipientReceipt>(owner);

            var library = owner.Binding.LibraryId;
            var accepted = receipt.Accepted.Select(item => item.Edition!).ToArray();
            if (accepted.Any(item => !RecipientPlaylistOccurrencesResolve(RegisteredPlaylistScope(owner), item)))
                return StalePlaylistRecipientDecision<RegisteredNativePlaylistRecipientReceipt>(owner);
            var before = request.Local.Max(value => ReadLocalPlaylist(library, value.PlaylistId)?["SourceRevision"].AsInt64 ?? 0L);
            var revision = AdvanceLocalCatalogRevision(library, Math.Max(before, receipt.HostPosition));
            foreach (var edition in accepted)
            {
                if (!ApplyRegisteredPlaylistEdition(library, revision, edition))
                    return new Outcome<RegisteredNativePlaylistRecipientReceipt>.DependencyFailure("registered-native-playlist-recipient-apply-unavailable", true);
            }
            row["ResolutionReceipt"] = JsonSerializer.Serialize(receipt, PlaylistRecipientJson.RegisteredNativePlaylistRecipientReceipt);
            row["State"] = "AwaitingFeed";
            row["Lineage"] = JsonSerializer.Serialize(Array.Empty<RegisteredPlaylistIncumbent>(), PlaylistRecipientJson.RegisteredPlaylistIncumbentArray);
            return PendingRecords().Update(row) ? new Outcome<RegisteredNativePlaylistRecipientReceipt>.Success(receipt) :
                new Outcome<RegisteredNativePlaylistRecipientReceipt>.DependencyFailure("registered-native-playlist-recipient-apply-unavailable", true);
        }, token), token);

    private Outcome<bool> HoldPlaylistRecipientGroup(RegisteredNativeEditAuthority owner, RegisteredNativePlaylistRecipientSource source,
        RegisteredNativePlaylistChange[] changes, string serializedPublication, bool replacement)
    {
        if (!RegisteredNativePlaylistRecipientJson.IsSource(source) || source.HostPosition - 1 != owner.Position ||
            source.HostInstanceId != owner.Host || source.Operation.LibraryId != owner.Binding.LibraryId || source.Operation.OriginInstanceId == owner.Recipient ||
            !PlaylistRecipientGroupAvailable(owner, changes))
            return StalePlaylistRecipientDecision<bool>(owner);
        var scope = RegisteredPlaylistScope(owner);
        var id = PlaylistRecipientHoldKey(scope, source.HostPosition);
        var pending = PendingRecords();
        if (pending.FindById(id) is { } existing)
            return ReadRegisteredPlaylistRecipientHold(owner, existing) is { } prior && prior.Source == source &&
                string.Equals(EncodePlaylistRecipientChanges(prior.Changes), EncodePlaylistRecipientChanges(changes), StringComparison.Ordinal)
                ? new Outcome<bool>.Success(false) : StalePlaylistRecipientDecision<bool>(owner);
        var observed = ObservePlaylistRecipientIncumbents(scope.LibraryId, changes);
        pending.Insert(new BsonDocument
        {
            ["_id"] = id, ["LibraryId"] = scope.LibraryId, ["AgreementId"] = scope.AgreementId, ["OriginInstanceId"] = scope.OriginInstanceId,
            ["OperationId"] = source.Operation.OperationId, ["CommandType"] = RegisteredPlaylistRecipientConflict, ["State"] = "Held",
            ["IntentDigest"] = source.PublicationDigest, ["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(scope),
            ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["HostPosition"] = source.HostPosition,
                ["Source"] = JsonSerializer.Serialize(source, PlaylistRecipientJson.RegisteredNativePlaylistRecipientSource),
                ["Publication"] = serializedPublication, ["IsReplacement"] = replacement,
                ["Observed"] = JsonSerializer.Serialize(observed, PlaylistRecipientJson.RegisteredPlaylistIncumbentArray)
            }
        });
        return new Outcome<bool>.Success(false);
    }

    private bool PlaylistRecipientGroupAvailable(RegisteredNativeEditAuthority owner, RegisteredNativePlaylistChange[] changes)
    {
        var pending = ReadRegisteredPlaylistOutbox(RegisteredPlaylistScope(owner));
        return pending is not null && pending.All(row => row.Receipt is { } receipt && receipt.HostPosition <= owner.Position ||
            row.Delivery.Changes.All(candidate => changes.All(item => item.Accepted.PlaylistId != candidate.Accepted.PlaylistId)));
    }

    private RegisteredPlaylistIncumbent[] ObservePlaylistRecipientIncumbents(Guid library, RegisteredNativePlaylistChange[] changes) =>
        [.. changes.Select(change =>
        {
            var id = change.Accepted.PlaylistId;
            var owner = ReadNativePlaylistEdition(library, id);
            return new RegisteredPlaylistIncumbent(id, owner is null ? null : ToRegisteredPlaylistEdition(owner));
        })];

    private static bool SamePlaylistRecipientRequest(ResolveRegisteredNativePlaylistRecipientConflict left, ResolveRegisteredNativePlaylistRecipientConflict right) =>
        string.Equals(RegisteredNativePlaylistRecipientJson.Fingerprint(left), RegisteredNativePlaylistRecipientJson.Fingerprint(right), StringComparison.Ordinal);

    private static bool SamePlaylistRecipientReceipt(RegisteredNativePlaylistRecipientReceipt left, RegisteredNativePlaylistRecipientReceipt right) =>
        string.Equals(JsonSerializer.Serialize(left, PlaylistRecipientJson.RegisteredNativePlaylistRecipientReceipt),
            JsonSerializer.Serialize(right, PlaylistRecipientJson.RegisteredNativePlaylistRecipientReceipt), StringComparison.Ordinal);

    private static string EncodePlaylistRecipientChanges(RegisteredNativePlaylistChange[] changes) =>
        JsonSerializer.Serialize(changes, PlaylistRecipientJson.RegisteredNativePlaylistChangeArray);

    private bool RecipientPlaylistOccurrencesResolve(RegisteredNativePlaylistScope scope, RegisteredNativePlaylistEdition edition) =>
        RegisteredOccurrencesResolve(scope, [.. edition.Entries.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId, entry.AlbumContextId))]);

    private static string PlaylistRecipientHoldKey(RegisteredNativePlaylistScope scope, long position) =>
        FormattableString.Invariant($"{RegisteredPlaylistNamespace(scope)}/playlist-recipient-held/{position}");

    private static Outcome<T> StalePlaylistRecipientDecision<T>(RegisteredNativeEditAuthority owner) =>
        new Outcome<T>.Conflict("registered-native-playlist-recipient-review-changed", owner.Position);
}
