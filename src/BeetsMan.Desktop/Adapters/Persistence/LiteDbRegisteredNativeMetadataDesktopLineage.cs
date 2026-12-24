using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record RegisteredMetadataDesktopLineage(Guid ResolutionOperationId, Guid StableEntityId, NativeEntityKind Kind,
    RegisteredNativeMetadataEdition Verified, bool OwnEcho);

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Finds an exact position defended by an explicitly resolved recipient conflict and independently verified local owner.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation separates the original settled position from one authorized descendant.</remarks>
    internal Task<Outcome<RegisteredMetadataDesktopLineage?>> ReadRegisteredMetadataLineageAsync(RegisteredNativeEditAuthority owner,
        RegisteredNativeEditPage page, CancellationToken token) => OnLaneAsync(() => ReadRegisteredMetadataLineage(owner, page, token), token);

    /// <summary>Commits only this exact descendant with current local native evidence and registered playlist lineage on the same lane.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories the cursor advances by one only and is the durable consumption marker.</remarks>
    internal Task<Outcome<ReplicationState>> CommitRegisteredMetadataLineageAsync(RegisteredNativeEditAuthority owner,
        RegisteredNativeEditPage page, RegisteredMetadataDesktopLineage expected, RegisteredNativeMetadataEdition observed, CancellationToken token) =>
        OnLaneAsync(() => Transact<ReplicationState>(() =>
        {
            var read = ReadRegisteredMetadataLineage(owner, page, token);
            if (read is not Outcome<RegisteredMetadataDesktopLineage?>.Success { Value: var actual })
                return NativeBaselineFailure<RegisteredMetadataDesktopLineage?, ReplicationState>(read);
            if (actual is null || actual.ResolutionOperationId != expected.ResolutionOperationId || actual.StableEntityId != expected.StableEntityId ||
                actual.Kind != expected.Kind || actual.OwnEcho != expected.OwnEcho || !actual.Verified.Matches(expected.Verified) ||
                !actual.Verified.Matches(observed) || !MatchesRegisteredMetadataLocalEdition(owner, actual.StableEntityId, actual.Kind, observed))
                return RegisteredMetadataDesktopChanged<ReplicationState>();
            var checkpoint = CatalogCheckpoint(page.LibraryId);
            var result = SaveReplicaCheckpoint(page.LibraryId, owner.Recipient, page.ThroughPosition, snapshotRequired: false, checkpoint);
            if (result is not Outcome<ReplicationState>.Success)
                return result;
            var closed = FinishPlaylistRecipientLineage(owner, page);
            return closed is Outcome<bool>.Success ? result : NativeBaselineFailure<bool, ReplicationState>(closed);
        }, token), token);

    /// <summary>Checks one exact retained source and one resolution's local edition before recognizing a future position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation requires complete authorized source evidence, not editable value equivalence.</remarks>
    private Outcome<RegisteredMetadataDesktopLineage?> ReadRegisteredMetadataLineage(RegisteredNativeEditAuthority requested,
        RegisteredNativeEditPage page, CancellationToken token)
    {
        var scoped = CheckRegisteredNativeEditAuthority(requested);
        if (scoped is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return NativeBaselineFailure<RegisteredNativeEditAuthority, RegisteredMetadataDesktopLineage?>(scoped);
        if (!RegisteredNativeEditWire.IsPage(owner.Access, owner.Recipient, owner.Position, page))
            return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopLineage?>();
        var source = ReadRegisteredLineageSource(page);
        if (source is null)
            return SuccessRecord<RegisteredMetadataDesktopLineage?>(null);
        RegisteredMetadataDesktopLineage? applicable = null;
        foreach (var row in PendingRecords().Find(Query.And(Query.EQ("LibraryId", page.LibraryId), Query.EQ("AgreementId", owner.Access.Enrollment.AgreementId),
                     Query.EQ("OriginInstanceId", owner.Recipient), Query.EQ("CommandType", RegisteredMetadataDesktopSettlement), Query.EQ("State", "Completed"))))
        {
            token.ThrowIfCancellationRequested();
            if (ReadRegisteredMetadataDesktopWork(owner, row) is not Outcome<RegisteredMetadataDesktopWork>.Success { Value: { Receipt: { } receipt } work })
                return RegisteredMetadataDesktopUnavailable<RegisteredMetadataDesktopLineage?>();
            var approved = work.Decision.Command.Review.Token;
            if (approved.Lineage is not { } line || approved.Location != RegisteredNativeMetadataConflictLocation.DesktopRecipient ||
                receipt.DesktopThrough != line.OriginalPosition || owner.Position < line.OriginalPosition)
                continue;
            if (!RegisteredNativeMetadataSettlementProtocol.IsLineage(line, line.OriginalPosition, approved.Host))
                return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopLineage?>();
            if (page.ThroughPosition > (receipt.Host?.PublishedHostPosition ?? line.Later[^1].HostPosition))
                continue;
            var step = line.Later.SingleOrDefault(link => link.HostPosition == page.ThroughPosition);
            var ownsLast = receipt.Host?.PublishedHostPosition == page.ThroughPosition;
            if (step is null && !ownsLast)
            {
                if (source.Stable == approved.StableEntityId && source.Kind == approved.Kind)
                    return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopLineage?>();
                continue;
            }
            var matches = ownsLast ? page.MetadataSettlement is { } echo && OwnRegisteredMetadataSettlementEcho(owner, echo) :
                step is not null && step.OriginInstanceId == source.Origin && step.OperationId == source.Operation &&
                step.PublicationDigest == source.SourceDigest && step.AcceptedEditionDigest == RegisteredNativeMetadataSettlementProtocol.Digest(source.Edition);
            if (!matches || source.Stable != approved.StableEntityId || source.Kind != approved.Kind || applicable is not null)
                return RegisteredMetadataDesktopChanged<RegisteredMetadataDesktopLineage?>();
            applicable = new(receipt.ResolutionOperationId, source.Stable, source.Kind, receipt.Desktop.Verified, ownsLast);
        }
        return SuccessRecord<RegisteredMetadataDesktopLineage?>(applicable);
    }

    /// <summary>Projects the same exact authoritative edition and proof as the Host source reader.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract reconciles original metadata and typed settlement frames without mixing their operation proofs.</remarks>
    private static RegisteredMetadataLineageSource? ReadRegisteredLineageSource(RegisteredNativeEditPage page)
    {
        if (page.MetadataSettlement is { } successor)
            return new(successor.StableEntityId, successor.Kind, successor.OriginInstanceId, successor.OperationId,
                RegisteredNativeMetadataSettlementProtocol.Digest(successor), successor.Accepted);
        if (page.Native is not { } ordinary)
            return null;
        var intent = ordinary.HostApproval.Intent;
        var proof = ordinary.HostReadback;
        var edition = new RegisteredNativeMetadataEdition(ordinary.Receipt.HostNativeRevision, proof.NativeKey,
            proof.Record?.IdentityDigest ?? intent.Before?.IdentityDigest, proof.Record is null ? null : ordinary.Author.AcceptedAlbumContextId, proof.Record);
        return new(intent.StableEntityId, intent.TargetKind, ordinary.Receipt.OriginInstanceId, ordinary.Receipt.OperationId,
            RegisteredNativeMetadataSettlementProtocol.Digest(ordinary), edition);
    }

    private sealed record RegisteredMetadataLineageSource(Guid Stable, NativeEntityKind Kind, Guid Origin, Guid Operation, string SourceDigest,
        RegisteredNativeMetadataEdition Edition);
}
