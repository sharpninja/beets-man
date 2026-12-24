using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Starts or resumes audio for the exact already published Registered Host metadata baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume preserves metadata readiness when file transfer is incomplete.</remarks>
public sealed record StartRegisteredNativeReplicaAudio(NativeReplicaEnrollmentSnapshot Reviewed, Guid SnapshotId,
    Guid LocalCatalogId) : ICommand<RegisteredNativeReplicaAudioProgress>;

/// <summary>Reports current independently observed audio and identifies the complete authorized manifest.</summary>
public sealed record RegisteredNativeReplicaAudioProgress(string ManifestDigest, bool AudioComplete,
    ImmutableArray<NativeReplicaMediaReadback> Files);

/// <summary>Owns verified per-file receiving progress for the exact registered metadata receipt.</summary>
public interface IRegisteredNativeReplicaAudioWorkspace
{
    Task<Outcome<RegisteredNativeReplicaAudioProgress>> StartAsync(StartRegisteredNativeReplicaAudio command, CancellationToken token);
}

/// <summary>Dispatches registered audio only under its exact authenticated Desktop context.</summary>
public sealed class RegisteredNativeReplicaAudioHandlers(Guid library, Guid origin, IRegisteredNativeReplicaAudioWorkspace? workspace)
    : ICommandHandler<StartRegisteredNativeReplicaAudio, RegisteredNativeReplicaAudioProgress>
{
    /// <summary>Registers the guarded audio acquisition and restart path.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) =>
        builder.RegisterCommand<StartRegisteredNativeReplicaAudio, RegisteredNativeReplicaAudioProgress>(this);

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeReplicaAudioProgress>> HandleAsync(StartRegisteredNativeReplicaAudio command,
        CommandContext context, CancellationToken token)
    {
        if (!RegisteredNativeReplicaBaselineHandlers.IsAuthorized(command.Reviewed, library, origin) ||
            context.Request.DirectCatalog is not null || context.Request.OriginInstanceId != origin || context.OperationId == Guid.Empty ||
            command.LocalCatalogId == Guid.Empty || command.SnapshotId == Guid.Empty)
            return Task.FromResult<Outcome<RegisteredNativeReplicaAudioProgress>>(
                new Outcome<RegisteredNativeReplicaAudioProgress>.Invalid([new("invalid-registered-native-audio-admission")]));
        return workspace?.StartAsync(command, token) ??
            Task.FromResult<Outcome<RegisteredNativeReplicaAudioProgress>>(
                new Outcome<RegisteredNativeReplicaAudioProgress>.DependencyFailure("native-replica-host-unconfigured", true));
    }
}
