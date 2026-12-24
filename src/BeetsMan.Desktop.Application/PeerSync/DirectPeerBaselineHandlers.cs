using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Admits local sync intent and reads the activated catalog through desktop CQRS.</summary>
/// <remarks>2026-11-29: Bind FR-PEERSYNC-001#ac-library-baseline to the normal desktop workspace.</remarks>
public sealed partial class DirectPeerWorkspaceHandlers : ICommandHandler<StartDirectPeerSync, DirectPeerSyncAdmission>,
    IQueryHandler<GetDirectPeerCatalogPage, ImmutableArray<CatalogSnapshotRecord>>, IQueryHandler<GetDirectPeerConflicts, DirectPeerConflictPage>,
    ICommandHandler<ResolveDirectPeerConflict, DirectPeerResolutionReceipt>
{
    /// <inheritdoc />
    public Task<Outcome<DirectPeerSyncAdmission>> HandleAsync(StartDirectPeerSync command, CommandContext context, CancellationToken token) =>
        context.Request.CorrelationId == Guid.Empty
            ? Task.FromResult<Outcome<DirectPeerSyncAdmission>>(new Outcome<DirectPeerSyncAdmission>.Invalid([new("direct-peer-baseline-admission-invalid")]))
            : WithLocalIdentityAsync(async local =>
            {
                var scope = await agreements.ReadAsync(command.AgreementId, token).ConfigureAwait(false);
                if (scope is not Outcome<DirectPeerAgreementState?>.Success scoped)
                    return LibraryBatchHandlers.CopyFailure<DirectPeerAgreementState?, DirectPeerSyncAdmission>(scope);
                if (scoped.Value?.Transcript.Terms.IsCompleteNativeReplica != true)
                    return await baseline.AdmitAsync(local, command, context.OperationId, token).ConfigureAwait(false);
                return nativeBaseline is null
                    ? new Outcome<DirectPeerSyncAdmission>.DependencyFailure("direct-peer-native-baseline-unavailable", true)
                    : await nativeBaseline.AdmitAsync(local, command, context.OperationId, token).ConfigureAwait(false);
            }, token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<CatalogSnapshotRecord>>> HandleAsync(GetDirectPeerCatalogPage query, RequestContext context, CancellationToken token) =>
        WithLocalIdentityAsync(local => records.ReadCatalogAsync(query, local, token), token);

    /// <inheritdoc />
    public Task<Outcome<DirectPeerConflictPage>> HandleAsync(GetDirectPeerConflicts query, RequestContext context, CancellationToken token) =>
        WithLocalIdentityAsync(local => records.ReadConflictsAsync(query, local, token), token);

    /// <inheritdoc />
    public Task<Outcome<DirectPeerResolutionReceipt>> HandleAsync(ResolveDirectPeerConflict command, CommandContext context, CancellationToken token) =>
        context.Request.CorrelationId == Guid.Empty
            ? Task.FromResult<Outcome<DirectPeerResolutionReceipt>>(new Outcome<DirectPeerResolutionReceipt>.Invalid([new("direct-peer-conflict-review-invalid")]))
            : WithLocalIdentityAsync(local => records.ResolveAsync(command, local, context.OperationId, token), token);

    private async Task<Outcome<T>> WithLocalIdentityAsync<T>(Func<DirectPeerPublicIdentity, Task<Outcome<T>>> action, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed)
                return WorkspaceClosed<T>();
            var remembered = await identities.ReadRememberedAsync(token).ConfigureAwait(false);
            if (remembered is not Outcome<DirectPeerIdentityRecord?>.Success saved)
                return LibraryBatchHandlers.CopyFailure<DirectPeerIdentityRecord?, T>(remembered);
            return saved.Value is { Identity: var identity } ? await action(identity).ConfigureAwait(false) :
                new Outcome<T>.Invalid([new("direct-peer-baseline-authority-unavailable")]);
        }
        finally { lane.Release(); }
    }
}
