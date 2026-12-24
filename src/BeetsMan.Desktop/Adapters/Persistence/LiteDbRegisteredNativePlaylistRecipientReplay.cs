using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private sealed record HeldPlaylistRecipientGroup(BsonDocument Row, RegisteredNativePlaylistRecipientSource Source,
        RegisteredNativePlaylistChange[] Changes, ResolveRegisteredNativePlaylistRecipientConflict? Decision,
        RegisteredNativePlaylistRecipientReceipt? Receipt, RegisteredPlaylistIncumbent[]? Lineage);

    private HeldPlaylistRecipientGroup? ReadNextRegisteredPlaylistRecipientHold(RegisteredNativeEditAuthority owner) =>
        owner.Position == long.MaxValue || PendingRecords().FindById(PlaylistRecipientHoldKey(RegisteredPlaylistScope(owner), owner.Position + 1)) is not { } row
            ? null : ReadRegisteredPlaylistRecipientHold(owner, row);

    private IEnumerable<HeldPlaylistRecipientGroup> AwaitingPlaylistRecipientGroups(RegisteredNativeEditAuthority owner)
    {
        var scope = RegisteredPlaylistScope(owner);
        foreach (var row in PendingRecords().Find(Query.EQ("LibraryId", scope.LibraryId)).ToArray())
        {
            if (!RegisteredRevocationText(row, "CommandType", RegisteredPlaylistRecipientConflict) ||
                !RegisteredRevocationText(row, "State", "AwaitingFeed") || ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) != scope)
                continue;
            if (ReadRegisteredPlaylistRecipientHold(owner, row) is not { Receipt: not null, Lineage: not null } held)
                throw new IOException("The registered playlist resolution receipt is unreadable.");
            yield return held;
        }
    }

    private HeldPlaylistRecipientGroup? ReadRegisteredPlaylistRecipientHold(RegisteredNativeEditAuthority owner, BsonDocument row)
    {
        var scope = RegisteredPlaylistScope(owner);
        if (!RegisteredRevocationText(row, "CommandType", RegisteredPlaylistRecipientConflict) ||
            ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) != scope ||
            !NativeBaselineGuid(row["LibraryId"], scope.LibraryId) || !NativeBaselineGuid(row["AgreementId"], scope.AgreementId) ||
            !NativeBaselineGuid(row["OriginInstanceId"], scope.OriginInstanceId) || !row["Payload"].IsDocument)
            return null;
        var payload = row["Payload"].AsDocument;
        if (!payload["Version"].IsInt32 || payload["Version"].AsInt32 != 1 || !payload["HostPosition"].IsInt64 ||
            !payload["IsReplacement"].IsBoolean || ReadPersistedNativeRating(payload["Source"], PlaylistRecipientJson.RegisteredNativePlaylistRecipientSource) is not { } source ||
            !RegisteredNativePlaylistRecipientJson.IsSource(source) || source.HostInstanceId != owner.Host || source.Operation.LibraryId != scope.LibraryId ||
            source.Operation.OriginInstanceId == scope.OriginInstanceId || source.HostPosition != payload["HostPosition"].AsInt64 ||
            !NativeBaselineGuid(row["OperationId"], source.Operation.OperationId) || !RegisteredRevocationText(row, "IntentDigest", source.PublicationDigest) ||
            !RegisteredRevocationText(row, "_id", PlaylistRecipientHoldKey(scope, source.HostPosition)))
            return null;

        var changes = DecodePlaylistRecipientPublication(payload, source);
        var observed = ReadPersistedNativeRating(payload["Observed"], PlaylistRecipientJson.RegisteredPlaylistIncumbentArray);
        if (changes is null || observed is null || !MatchingPlaylistRecipientMembership(changes, observed))
            return null;
        var decision = ReadPersistedNativeRating(row["ResolutionRequest"], PlaylistRecipientJson.ResolveRegisteredNativePlaylistRecipientConflict);
        if (!row["ResolutionRequest"].IsNull && (decision is null || !RegisteredNativePlaylistRecipientJson.IsDecision(decision) || decision.Access != owner.Access ||
            decision.RecipientInstanceId != owner.Recipient || decision.Review.Original != source || !MatchingPlaylistRecipientMembership(changes, decision.Local)))
            return null;
        if (RegisteredRevocationText(row, "State", "Held"))
            return row["ResolutionReceipt"].IsNull && row["Lineage"].IsNull ? new(row, source, changes, decision, null, null) : null;
        var receipt = ReadPersistedNativeRating(row["ResolutionReceipt"], PlaylistRecipientJson.RegisteredNativePlaylistRecipientReceipt);
        var lineage = ReadPersistedNativeRating(row["Lineage"], PlaylistRecipientJson.RegisteredPlaylistIncumbentArray);
        if (decision is null || !RegisteredNativePlaylistRecipientJson.IsSettlement(decision, receipt) ||
            (RegisteredRevocationText(row, "State", "AwaitingFeed") ? lineage is null || !ValidPlaylistRecipientLineage(changes, lineage) :
                !RegisteredRevocationText(row, "State", "Reconciled") || lineage is not null))
            return null;
        return new(row, source, changes, decision, receipt, lineage);
    }

    private static RegisteredNativePlaylistChange[]? DecodePlaylistRecipientPublication(BsonDocument payload, RegisteredNativePlaylistRecipientSource source)
    {
        if (payload["IsReplacement"].AsBoolean)
        {
            var replacement = ReadPersistedNativeRating(payload["Publication"], PlaylistRecipientJson.RegisteredNativePlaylistRecipientPublication);
            return RegisteredNativePlaylistRecipientJson.IsPublication(replacement, source.Operation.LibraryId, source.HostPosition) &&
                RegisteredNativePlaylistRecipientJson.Identify(replacement!) == source ? replacement!.Receipt.Published : null;
        }
        var original = ReadPersistedNativeRating(payload["Publication"], RegisteredNativePlaylistJson.Default.RegisteredNativePlaylistPublication);
        return RegisteredNativePlaylistProtocol.IsPublication(original) && RegisteredNativePlaylistRecipientJson.Identify(original!) == source
            ? original!.Resolution?.Result.Published ?? original!.Delivery.Changes : null;
    }

    private static bool MatchingPlaylistRecipientMembership(RegisteredNativePlaylistChange[] changes, RegisteredPlaylistIncumbent[] observed) =>
        observed.Length == changes.Length && observed.Zip(changes).All(pair => pair.First is { } incumbent && incumbent.PlaylistId == pair.Second.Accepted.PlaylistId &&
            (incumbent.Edition is null || incumbent.Edition.PlaylistId == incumbent.PlaylistId && RegisteredNativePlaylistProtocol.ValidEdition(incumbent.Edition)));

    private static bool ValidPlaylistRecipientLineage(RegisteredNativePlaylistChange[] changes, RegisteredPlaylistIncumbent[] lineage) =>
        lineage.Length == 0 || MatchingPlaylistRecipientMembership(changes, lineage);

    /// <summary>Applies an exact foreign typed group and retains a genuine competing recipient owner for review.</summary>
    private Outcome<bool> ApplyForeignRegisteredPlaylistGroup(RegisteredNativeEditAuthority owner, RegisteredNativePlaylistRecipientSource source,
        RegisteredNativePlaylistChange[] changes, string encoded, bool replacement, Func<Guid, Outcome<bool>>? authorConflict)
    {
        var scope = RegisteredPlaylistScope(owner);
        var replayOwners = AwaitingPlaylistRecipientGroups(owner).ToArray();
        var effects = new List<RegisteredNativePlaylistChange>();
        foreach (var change in changes)
        {
            var id = change.Accepted.PlaylistId;
            var resolving = replayOwners.Where(group => group.Changes.Any(item => item.Accepted.PlaylistId == id)).ToArray();
            if (resolving.Length > 1)
                return StalePlaylistRecipientDecision<bool>(owner);
            if (resolving.Length == 1)
                continue;
            if (IsRegisteredPlaylistSettlementCovered(scope, id, source.HostPosition))
                continue;
            if (!RegisteredPlaylistBeforeMatches(scope.LibraryId, change))
                return PlaylistRecipientGroupAvailable(owner, changes) && replayOwners.All(group => group.Changes.All(item =>
                        changes.All(incoming => incoming.Accepted.PlaylistId != item.Accepted.PlaylistId)))
                    ? HoldPlaylistRecipientGroup(owner, source, changes, encoded, replacement)
                    : authorConflict?.Invoke(id) ?? StalePlaylistRecipientDecision<bool>(owner);
            if (!RecipientPlaylistOccurrencesResolve(scope, change.Accepted))
                return new Outcome<bool>.Conflict("native-playlist-occurrence-unavailable", owner.Position);
            effects.Add(change);
        }
        var lineage = RecordPlaylistRecipientLineage(owner, source, changes, replayOwners);
        if (lineage is not Outcome<bool>.Success)
            return lineage;
        foreach (var effect in effects)
        {
            if (!ApplyRegisteredPlaylistEdition(scope.LibraryId, source.HostPosition, effect.Accepted))
                return new Outcome<bool>.Conflict("registered-native-playlist-write-unavailable", owner.Position);
        }
        return new Outcome<bool>.Success(true);
    }

    private Outcome<bool> ApplyRegisteredPlaylistRecipientPublication(RegisteredNativeEditAuthority owner,
        RegisteredNativePlaylistRecipientPublication publication)
    {
        var position = owner.Position + 1;
        if (!RegisteredNativePlaylistRecipientJson.IsPublication(publication, owner.Binding.LibraryId, position) ||
            publication.Original.HostInstanceId != owner.Host)
            return StalePlaylistRecipientDecision<bool>(owner);
        var source = RegisteredNativePlaylistRecipientJson.Identify(publication);
        if (publication.Receipt.Decision.OriginInstanceId == owner.Recipient)
        {
            var original = AwaitingPlaylistRecipientGroups(owner).Where(group => group.Source == publication.Original).Take(2).ToArray();
            return original is [{ Receipt: { } receipt }] && SamePlaylistRecipientReceipt(receipt, publication.Receipt)
                ? RecordPlaylistRecipientLineage(owner, source, publication.Receipt.Published, original)
                : StalePlaylistRecipientDecision<bool>(owner);
        }
        return ApplyForeignRegisteredPlaylistGroup(owner, source, publication.Receipt.Published,
            JsonSerializer.Serialize(publication, PlaylistRecipientJson.RegisteredNativePlaylistRecipientPublication), true, null);
    }

    private Outcome<bool> RecordPlaylistRecipientLineage(RegisteredNativeEditAuthority owner, RegisteredNativePlaylistRecipientSource publication,
        RegisteredNativePlaylistChange[] changes, HeldPlaylistRecipientGroup[] owners)
    {
        foreach (var group in owners)
        {
            var affected = changes.Where(change => group.Changes.Any(expected => expected.Accepted.PlaylistId == change.Accepted.PlaylistId)).ToArray();
            if (affected.Length == 0)
                continue;
            var prior = group.Lineage!;
            if (publication.HostPosition == group.Source.HostPosition)
            {
                if (group.Source != publication || prior.Length != 0 ||
                    !string.Equals(EncodePlaylistRecipientChanges(group.Changes), EncodePlaylistRecipientChanges(affected), StringComparison.Ordinal))
                    return StalePlaylistRecipientDecision<bool>(owner);
                prior = [.. affected.Select(item => new RegisteredPlaylistIncumbent(item.Accepted.PlaylistId, item.Accepted))];
            }
            else
            {
                if (publication.HostPosition > group.Receipt!.HostPosition || prior.Length == 0 ||
                    affected.Any(item => !RegisteredNativePlaylistConflictProtocol.MatchesBefore(
                        prior.Single(value => value.PlaylistId == item.Accepted.PlaylistId).Edition, item)))
                    return StalePlaylistRecipientDecision<bool>(owner);
                prior = [.. prior.Select(item =>
                {
                    var replacement = affected.SingleOrDefault(change => change.Accepted.PlaylistId == item.PlaylistId);
                    return replacement is null ? item : new RegisteredPlaylistIncumbent(item.PlaylistId, replacement.Accepted);
                })];
            }
            group.Row["Lineage"] = JsonSerializer.Serialize(prior, PlaylistRecipientJson.RegisteredPlaylistIncumbentArray);
            if (!PendingRecords().Update(group.Row))
                return new Outcome<bool>.DependencyFailure("registered-native-playlist-recipient-lineage-unavailable", true);
        }
        return new Outcome<bool>.Success(true);
    }

    /// <summary>Consumes legacy ordinary edits with their existing typed scope and an independently retained consecutive playlist version.</summary>
    private Outcome<ImmutableHashSet<Guid>> RecordOrdinaryPlaylistRecipientLineage(RegisteredNativeEditAuthority owner, CatalogFeedRevision page)
    {
        var ignored = ImmutableHashSet.CreateBuilder<Guid>();
        var changes = page.Changes.Where(item => item.Kind == CatalogEntityKind.Playlist).ToArray();
        foreach (var group in AwaitingPlaylistRecipientGroups(owner))
        {
            var prior = group.Lineage!;
            foreach (var change in changes)
            {
                if (!group.Changes.Any(item => item.Accepted.PlaylistId == change.RecordId))
                    continue;
                var index = Array.FindIndex(prior, item => item.PlaylistId == change.RecordId);
                if (index < 0 || page.Revision >= group.Receipt!.HostPosition && group.Decision!.Choice == RegisteredNativeAppConflictChoice.KeepLocal ||
                    !ignored.Add(change.RecordId))
                    return StalePlaylistRecipientDecision<ImmutableHashSet<Guid>>(owner);
                var previous = prior[index].Edition;
                if (change.Entity is ReplicaPlaylist accepted)
                {
                    if (previous?.Revision == long.MaxValue || accepted.PlaylistRevision != (previous?.Revision ?? 0) + 1)
                        return StalePlaylistRecipientDecision<ImmutableHashSet<Guid>>(owner);
                    var edition = new RegisteredNativePlaylistEdition(change.RecordId, accepted.PlaylistRevision, accepted.Name, [.. accepted.Entries]);
                    if (!RegisteredNativePlaylistProtocol.ValidEdition(edition) ||
                        !RecipientPlaylistOccurrencesResolve(RegisteredPlaylistScope(owner), edition))
                        return StalePlaylistRecipientDecision<ImmutableHashSet<Guid>>(owner);
                    prior[index] = new(change.RecordId, edition);
                }
                else if (change.Operation != CatalogEntityOperation.Delete || previous is null)
                    return StalePlaylistRecipientDecision<ImmutableHashSet<Guid>>(owner);
                else
                    prior[index] = new(change.RecordId, null);
            }
            group.Row["Lineage"] = JsonSerializer.Serialize(prior, PlaylistRecipientJson.RegisteredPlaylistIncumbentArray);
            if (!PendingRecords().Update(group.Row))
                return new Outcome<ImmutableHashSet<Guid>>.DependencyFailure("registered-native-playlist-recipient-lineage-unavailable", true);
        }
        return new Outcome<ImmutableHashSet<Guid>>.Success(ignored.ToImmutable());
    }

    /// <summary>Closes only an independently read-back group at the exact resolved Host feed position.</summary>
    private Outcome<bool> FinishPlaylistRecipientLineage(RegisteredNativeEditAuthority owner, RegisteredNativeEditPage page)
    {
        foreach (var group in AwaitingPlaylistRecipientGroups(owner))
        {
            var receipt = group.Receipt!;
            if (page.ThroughPosition < receipt.HostPosition)
                continue;
            if (receipt.HostPosition != page.ThroughPosition ||
                !RegisteredNativePlaylistConflictProtocol.SameEditions(receipt.Accepted, group.Lineage!) ||
                !RegisteredNativePlaylistConflictProtocol.SameEditions(receipt.Accepted,
                    ObservePlaylistRecipientIncumbents(owner.Binding.LibraryId, group.Changes)) ||
                group.Decision!.Choice == RegisteredNativeAppConflictChoice.KeepLocal &&
                    (page.PlaylistRecipientSettlement is not { } publication || publication.Original != group.Source ||
                        !SamePlaylistRecipientReceipt(publication.Receipt, receipt)))
                return StalePlaylistRecipientDecision<bool>(owner);
            group.Row.Remove("Lineage");
            group.Row["State"] = "Reconciled";
            if (!PendingRecords().Update(group.Row))
                return new Outcome<bool>.DependencyFailure("registered-native-playlist-recipient-lineage-unavailable", true);
        }
        return new Outcome<bool>.Success(true);
    }

    private bool RegisteredPlaylistRecipientDecisionOwnsEdit(RegisteredNativePlaylistScope scope, IEnumerable<Guid> playlists) =>
        PendingRecords().Find(Query.EQ("LibraryId", scope.LibraryId)).Any(row =>
            RegisteredRevocationText(row, "CommandType", RegisteredPlaylistRecipientConflict) &&
            ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) == scope &&
            (RegisteredRevocationText(row, "State", "Held") || RegisteredRevocationText(row, "State", "AwaitingFeed")) &&
            ReadPersistedNativeRating(row["ResolutionRequest"], PlaylistRecipientJson.ResolveRegisteredNativePlaylistRecipientConflict) is { } decision &&
            RegisteredNativePlaylistRecipientJson.IsDecision(decision) && playlists.Any(id => decision.Local.Any(item => item.PlaylistId == id)));
}
