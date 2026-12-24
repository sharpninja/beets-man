using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Reopens the local baseline admission and any verified receipt under the exact approved Registered enrollment.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume preserves the original operation and receiving catalog across restart.</remarks>
public sealed record GetRegisteredNativeReplicaSetup(NativeReplicaEnrollmentSnapshot Reviewed) : IQuery<RegisteredNativeReplicaSetup?>;

/// <summary>Identifies the locally approved root, the resumable native catalog, and the verified baseline when present.</summary>
public sealed record RegisteredNativeReplicaSetup(Guid LibraryId, Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId,
    Guid ReceivingRootId, string MusicRoot, RegisteredNativeReplicaBaselineReceipt? Baseline)
{
    /// <summary>Gets the last durably verified counts for the exact admitted audio manifest, when available.</summary>
    public RegisteredNativeReplicaAudioSummary? Audio { get; init; }
}

/// <summary>Identifies the admitted manifest and its last independently verified file receipts.</summary>
public sealed record RegisteredNativeReplicaAudioSummary(string ManifestDigest, int VerifiedFiles, int ExpectedFiles);

/// <summary>Reads the existing local setup admission without starting or resuming any transfer.</summary>
public interface IRegisteredNativeReplicaSetupReader
{
    Task<Outcome<RegisteredNativeReplicaSetup?>> ReadSetupAsync(NativeReplicaEnrollmentSnapshot reviewed, CancellationToken token);
}

/// <summary>Returns local setup state to the exact recipient of the reviewed complete agreement.</summary>
public sealed class RegisteredNativeReplicaSetupHandler(Guid library, Guid recipient, IRegisteredNativeReplicaSetupReader reader)
    : IQueryHandler<GetRegisteredNativeReplicaSetup, RegisteredNativeReplicaSetup?>
{
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) =>
        routes.RegisterQuery<GetRegisteredNativeReplicaSetup, RegisteredNativeReplicaSetup?>(this);

    public Task<Outcome<RegisteredNativeReplicaSetup?>> HandleAsync(GetRegisteredNativeReplicaSetup query, RequestContext context,
        CancellationToken token) => context.OriginInstanceId == recipient && context.CorrelationId != Guid.Empty &&
        context.DirectCatalog is null && RegisteredNativeReplicaBaselineHandlers.IsAuthorized(query.Reviewed, library, recipient)
            ? reader.ReadSetupAsync(query.Reviewed, token)
            : Task.FromResult<Outcome<RegisteredNativeReplicaSetup?>>(new Outcome<RegisteredNativeReplicaSetup?>.Invalid(
                [new("invalid-registered-native-setup-scope")]));
}
