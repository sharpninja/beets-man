using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

internal sealed partial class RegisteredNativeMetadataSettlements
{
    /// <summary>Consumes one exact descendant of an explicit metadata decision using the unchanged verified local owning edition.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation still applies every intervening unrelated Host position normally.</remarks>
    internal async Task<Outcome<ReplicationState>?> ApplyReviewedLineageAsync(RegisteredNativeEditAuthority owner, RegisteredNativeEditPage page,
        CancellationToken token)
    {
        if (page.Native is null && page.MetadataSettlement is null)
            return null;
        var retained = await store.ReadRegisteredMetadataLineageAsync(owner, page, token).ConfigureAwait(false);
        if (retained is not Outcome<RegisteredMetadataDesktopLineage?>.Success { Value: var proof })
            return Failure<RegisteredMetadataDesktopLineage?, ReplicationState>(retained);
        if (proof is null)
            return null;
        var current = await ObserveAsync(owner, proof.StableEntityId, proof.Kind, requiredAlbum: null, token).ConfigureAwait(false);
        return current is Outcome<RegisteredMetadataObservation>.Success { Value.Edition: var actual }
            ? await store.CommitRegisteredMetadataLineageAsync(owner, page, proof, actual, token).ConfigureAwait(false)
            : Failure<RegisteredMetadataObservation, ReplicationState>(current);
    }
}
