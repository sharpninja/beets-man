using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Explicitly approves applying the reviewed peer value to the selected local native catalog.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation pins the competing local value before an owning write.</remarks>
public sealed record KeepDirectNativePeerMetadata(DirectPeerCatalogTarget Target, DirectNativeMetadataConflictToken Expected)
    : ICommand<DirectNativeMetadataResolutionReceipt>;

/// <summary>Identifies the recipient's owning write and the accepted original incoming operation.</summary>
public sealed record DirectNativeMetadataResolutionReceipt(NativeReplicaOperationKey LocalResolutionOperation, DirectNativeEditAck Acknowledgment);

/// <summary>Resolves Keep Peer only after an explicit approval in the current admitted Direct replica.</summary>
public interface IDirectNativeMetadataConflictResolver
{
    /// <summary>Applies or reopens the verified native resolution and original author acknowledgment.</summary>
    Task<Outcome<DirectNativeMetadataResolutionReceipt>> KeepPeerAsync(KeepDirectNativePeerMetadata command,
        Guid localInstanceId, CancellationToken token);
}

/// <summary>Admits a reviewed peer value against only the exact target and Direct identity.</summary>
public sealed class DirectNativeMetadataResolutionHandler(IDirectNativeMetadataConflictResolver resolver)
    : ICommandHandler<KeepDirectNativePeerMetadata, DirectNativeMetadataResolutionReceipt>
{
    /// <inheritdoc />
    public Task<Outcome<DirectNativeMetadataResolutionReceipt>> HandleAsync(KeepDirectNativePeerMetadata command,
        CommandContext context, CancellationToken token)
    {
        if (context.OperationId == Guid.Empty || context.Request.OriginInstanceId is not { } local || local == Guid.Empty ||
            command.Target.LocalCatalogId == Guid.Empty || command.Target.AgreementId == Guid.Empty ||
            context.Request.DirectCatalog is { } selected && selected != command.Target ||
            command.Expected is not { ConflictId: var conflictId, Scope: { } scope } || conflictId == Guid.Empty || !scope.IsValid() ||
            scope.AgreementId != command.Target.AgreementId || scope.RecipientInstanceId != local || command.Expected.LocalCatalogId != command.Target.LocalCatalogId)
            return Task.FromResult<Outcome<DirectNativeMetadataResolutionReceipt>>(new Outcome<DirectNativeMetadataResolutionReceipt>.Invalid(
                [new("direct-native-conflict-scope-invalid")]));
        return resolver.KeepPeerAsync(command, local, token);
    }
}
