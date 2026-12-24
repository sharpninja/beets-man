using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Retains one source file and each exact digest measured through its authorized physical handle.</summary>
internal sealed record RegisteredNativeAudioSourceFile(NativeReplicaMediaFile File, byte[] RangeDigests,
    RegisteredNativeEditedBaselineSource? Edited = null);

/// <summary>Returns one per-file verified owner expectation for a Registered Host range request.</summary>
internal sealed record RegisteredNativeAudioSourceRange(NativeReplicaMediaFile File, byte[] Digest,
    RegisteredNativeEditedBaselineSource? Edited = null);

/// <summary>Pins a baseline file to the exact immutable Host edit spool instead of an older live same-path recording.</summary>
internal sealed record RegisteredNativeEditedBaselineSource(RegisteredNativeEditMediaReference Reference, string FileIdentity);

/// <summary>Owns immutable audio admission and validates the current complete grant before returning source file evidence.</summary>
internal interface IHostRegisteredNativeReplicaAudioStore
{
    Task<HostOutcome<bool>> AuthorizeRegisteredAudioAsync(RegisteredNativeReplicaAudioRequest request, AuthenticatedHostInstance caller,
        CancellationToken token);
    Task<HostOutcome<NativeApprovedReplicaMedia?>> ReadRegisteredAudioManifestAsync(RegisteredNativeReplicaAudioRequest request,
        AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<NativeApprovedReplicaMedia>> SaveRegisteredAudioManifestAsync(RegisteredNativeReplicaAudioRequest request,
        AuthenticatedHostInstance caller, IReadOnlyList<RegisteredNativeAudioSourceFile> files, CancellationToken token);
    Task<HostOutcome<RegisteredNativeAudioSourceRange>> ReadRegisteredAudioRangeAsync(RegisteredNativeReplicaAudioRangeRead request,
        Guid fileId, AuthenticatedHostInstance caller, CancellationToken token);
}
