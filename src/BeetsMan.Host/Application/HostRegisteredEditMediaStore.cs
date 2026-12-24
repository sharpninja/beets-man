using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Retains authoritative uploaded range progress and the physical Host spool identity.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation resumes an original media upload independently of its committed metadata.</remarks>
internal sealed record HostRegisteredEditMediaCheckpoint(RegisteredNativeEditMediaProgress Progress, string? FileIdentity, byte[] RangeDigests)
{
    internal bool Matches(HostRegisteredEditMediaCheckpoint other) => Progress == other.Progress &&
        string.Equals(FileIdentity, other.FileIdentity, StringComparison.Ordinal) && RangeDigests.AsSpan().SequenceEqual(other.RangeDigests);

    internal bool HasRangeCount() => RangeDigests.Length % 32 == 0 && RangeDigests.Length / 32 ==
        Progress.VerifiedBytes / NativeReplicaMedia.RangeBytes + (Progress.VerifiedBytes % NativeReplicaMedia.RangeBytes == 0 ? 0 : 1);
}

/// <summary>Resolves audio authorization under the same current registered baselines as native edit metadata.</summary>
internal interface IHostRegisteredEditMediaStore
{
    Task<HostOutcome<HostRegisteredEditMediaCheckpoint>> ReadAsync(RegisteredNativeEditAccess access, RegisteredNativeEditMediaReference reference,
        AuthenticatedHostInstance caller, bool author, CancellationToken token);

    Task<HostOutcome<IReadOnlyList<HostRegisteredEditMediaCheckpoint>>> ReadBaselineSourcesAsync(RegisteredNativeReplicaAudioRequest request,
        long checkpoint, AuthenticatedHostInstance caller, CancellationToken token);

    Task<HostOutcome<HostRegisteredEditMediaCheckpoint>> SaveAsync(RegisteredNativeEditAccess access, RegisteredNativeEditMediaReference reference,
        AuthenticatedHostInstance caller, HostRegisteredEditMediaCheckpoint before, HostRegisteredEditMediaCheckpoint after, CancellationToken token);
}
