using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Starts or resumes one authorized Registered Host metadata baseline into the selected approved local receiving root.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume uses the operation identity to continue the exact isolated receiving catalog.</remarks>
public sealed record StartRegisteredNativeReplicaBaseline(NativeReplicaEnrollmentSnapshot Reviewed, Guid LocalCatalogId,
    Guid ReceivingRootId) : ICommand<RegisteredNativeReplicaBaselineReceipt>;

/// <summary>Identifies the verified local native owner and checkpoint after atomic activation.</summary>
public sealed record RegisteredNativeReplicaBaselineReceipt(Guid LibraryId, Guid AgreementId, Guid SnapshotId,
    Guid LocalCatalogId, Guid ProfileId, long StartingCheckpoint, string ManifestDigest, string ApprovalDigest, string CatalogSha256);

/// <summary>Transfers and publishes an authorized Registered Host complete metadata baseline.</summary>
public interface IRegisteredNativeReplicaBaselineWorkspace
{
    Task<Outcome<RegisteredNativeReplicaBaselineReceipt>> StartAsync(StartRegisteredNativeReplicaBaseline command, Guid operation,
        CancellationToken token);
}

/// <summary>Binds registered baseline admission to the authenticated Desktop and explicit current enrollment.</summary>
public sealed class RegisteredNativeReplicaBaselineHandlers(Guid library, Guid origin, IRegisteredNativeReplicaBaselineWorkspace? workspace)
    : ICommandHandler<StartRegisteredNativeReplicaBaseline, RegisteredNativeReplicaBaselineReceipt>
{
    /// <summary>Registers the initial metadata acquisition and its same-operation retry.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) =>
        builder.RegisterCommand<StartRegisteredNativeReplicaBaseline, RegisteredNativeReplicaBaselineReceipt>(this);

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeReplicaBaselineReceipt>> HandleAsync(StartRegisteredNativeReplicaBaseline command,
        CommandContext context, CancellationToken token)
    {
        if (!IsAuthorized(command.Reviewed, library, origin) || context.Request.DirectCatalog is not null ||
            context.Request.OriginInstanceId != origin || context.OperationId == Guid.Empty || command.LocalCatalogId == Guid.Empty ||
            command.ReceivingRootId == Guid.Empty)
            return Task.FromResult<Outcome<RegisteredNativeReplicaBaselineReceipt>>(
                new Outcome<RegisteredNativeReplicaBaselineReceipt>.Invalid([new("invalid-registered-native-baseline-admission")]));
        return workspace?.StartAsync(command, context.OperationId, token) ??
            Task.FromResult<Outcome<RegisteredNativeReplicaBaselineReceipt>>(
                new Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure("native-replica-host-unconfigured", true));
    }

    /// <summary>Recognizes only the exact complete dual-consent terms for this registered source and recipient.</summary>
    public static bool IsAuthorized(NativeReplicaEnrollmentSnapshot? reviewed, Guid library, Guid origin) =>
        reviewed is { State: NativeReplicaEnrollmentState.Active, Terms: { } terms } &&
        terms.LibraryId == library && terms.SourceNativeCatalogId == library && terms.DesktopInstanceId == origin &&
        RegisteredNativeReplicaEnrollmentResponse.Matches(reviewed, terms);
}
