using System.Collections.Immutable;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Host.Adapters.Persistence;

internal sealed record RegisteredMetadataHostLineage(RegisteredNativeMetadataEdition Current, RegisteredNativeMetadataLineage? Lineage);

public sealed partial class LiteDbHostPlaylistStore
{
    /// <summary>Reconstructs the current authoritative edition of the original held entity from its immutable Host history.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves the original cursor and authenticates every later same-entity position without pinning unrelated events to the approval.</remarks>
    private HostOutcome<RegisteredMetadataHostLineage> ReadRegisteredMetadataLineage(Guid library, long original, Guid stable,
        NativeEntityKind kind, string originalProof, RegisteredNativeMetadataEdition initial, CancellationToken token)
    {
        var revisions = database.GetCollection<BsonDocument>("revision_changes");
        var rows = revisions.Find(Query.And(Query.EQ("LibraryId", library), Query.GT("Revision", original)))
            .OrderBy(row => row["Revision"].IsInt64 ? row["Revision"].AsInt64 : long.MinValue);
        var links = ImmutableArray.CreateBuilder<RegisteredNativeMetadataLineageLink>();
        var latest = initial;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (!row["Revision"].IsInt64 || !row["Changes"].IsArray)
                return new HostOutcome<RegisteredMetadataHostLineage>.Unavailable("registered-native-metadata-lineage-publication-unavailable");
            var position = row["Revision"].AsInt64;
            var kindOfEffect = row["Changes"].AsArray.Where(effect => effect.IsDocument)
                .Select(effect => Text(effect.AsDocument, "Kind"))
                .FirstOrDefault(value => value is RegisteredNativeEditFeedKind or RegisteredMetadataSettlementFeedKind);
            if (kindOfEffect is null)
                continue;
            RegisteredNativeMetadataPublicationStep effect;
            if (kindOfEffect == RegisteredNativeEditFeedKind && ReadRegisteredNativeEditPublication(row, library, position) is { } ordinary)
            {
                var intent = ordinary.HostApproval.Intent;
                if (NativeApplyJournalStorage.NativeEffectFailure(ordinary.HostApproval,
                        new(intent.Key, ordinary.HostApproval.ApprovedIntentDigest, ordinary.HostReadback)) is not null)
                    return InvalidRegisteredMetadataLineage();
                effect = new(intent.StableEntityId, intent.TargetKind,
                    RegisteredHostPriorMetadataEdition(intent, ordinary.Author.BeforeAlbumContextId), RegisteredHostMetadataEdition(ordinary),
                    ordinary.Receipt.OriginInstanceId, ordinary.Receipt.OperationId, RegisteredNativeMetadataSettlementProtocol.Digest(ordinary));
            }
            else if (kindOfEffect == RegisteredMetadataSettlementFeedKind && ReadRegisteredMetadataSettlementFeed(row, library, position) is { } settlement)
            {
                if (settlement.Proof == RegisteredNativeMetadataSettlementProof.Applied &&
                    (settlement is not { HostApproval: { } approval, HostReadback: { } actual } ||
                        NativeApplyJournalStorage.NativeEffectFailure(approval, new(approval.Intent.Key, approval.ApprovedIntentDigest, actual)) is not null))
                    return InvalidRegisteredMetadataLineage();
                effect = new(settlement.StableEntityId, settlement.Kind, settlement.Previous, settlement.Accepted,
                    settlement.OriginInstanceId, settlement.OperationId, RegisteredNativeMetadataSettlementProtocol.Digest(settlement));
            }
            else
            {
                return InvalidRegisteredMetadataLineage();
            }
            if (effect.Stable != stable || effect.Kind != kind)
                continue;
            if (effect.Before.NativeRevision < latest.NativeRevision ||
                effect.Accepted.NativeRevision < effect.Before.NativeRevision ||
                !(effect.Before with { NativeRevision = latest.NativeRevision }).Matches(latest))
                return InvalidRegisteredMetadataLineage();
            var accepted = RegisteredNativeMetadataSettlementProtocol.Digest(effect.Accepted);
            links.Add(new(position, effect.Origin, effect.Operation, effect.SourceProof, accepted));
            latest = effect.Accepted;
        }
        var lineage = links.Count == 0 ? null : new RegisteredNativeMetadataLineage(original, originalProof, links.ToImmutable());
        return RegisteredNativeMetadataSettlementProtocol.IsLineage(lineage, original, latest)
            ? new HostOutcome<RegisteredMetadataHostLineage>.Success(new(latest, lineage)) : InvalidRegisteredMetadataLineage();
    }

    private static HostOutcome<RegisteredMetadataHostLineage> InvalidRegisteredMetadataLineage() =>
        new HostOutcome<RegisteredMetadataHostLineage>.Rejected("registered-native-metadata-lineage-conflict", Conflict: true);

    private sealed record RegisteredNativeMetadataPublicationStep(Guid Stable, NativeEntityKind Kind, RegisteredNativeMetadataEdition Before,
        RegisteredNativeMetadataEdition Accepted, Guid Origin, Guid Operation, string SourceProof);
}
