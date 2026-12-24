using System.Net.Http.Json;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Requests and independently validates exact Registered Host file identities and each range.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract uses the existing authenticated Host transport and a typed media contract.</remarks>
internal sealed class HttpRegisteredNativeReplicaAudioHost(HttpClient client, Uri host, Guid library, Guid origin,
    IRegisteredHostTokenProvider credentials)
{
    internal Task<Outcome<NativeApprovedReplicaMedia>> ReadManifestAsync(NativeReplicaEnrollmentSnapshot reviewed,
        RegisteredNativeReplicaAudioRequest request, CancellationToken token)
    {
        if (!Matches(reviewed, request))
            return Task.FromResult<Outcome<NativeApprovedReplicaMedia>>(new Outcome<NativeApprovedReplicaMedia>.Invalid(
                [new("invalid-registered-native-audio-admission")]));
        var endpoint = RegisteredHostEndpoint.Resolve(host, library,
            scope => RegisteredNativeReplicaAudioRoutes.ManifestPath(scope, request.Scope.Baseline.OperationId));
        var json = RegisteredNativeReplicaAudioJson.Default;
        return RegisteredHostEndpoint.SendAsync<NativeApprovedReplicaMedia, NativeApprovedReplicaMedia>(client, credentials, library,
            new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.RegisteredNativeReplicaAudioRequest) },
            origin, "native-replica-audio-manifest", "native-replica-audio-manifest-mismatch",
            reply => NativeReplicaMedia.IsApproved(reply) && reply.Manifest.Scope == request.Scope && reply.Manifest.Files.All(file =>
                file.FileId == NativeReplicaMedia.FileId(request.Scope, file.RelativePath)) ? reply : null,
            token, responseType: json.NativeApprovedReplicaMedia);
    }

    internal Task<Outcome<NativeReplicaMediaRange>> ReadRangeAsync(NativeReplicaEnrollmentSnapshot reviewed,
        RegisteredNativeReplicaAudioRequest request, string manifestDigest, NativeReplicaMediaFile file, long offset, CancellationToken token)
    {
        if (!Matches(reviewed, request) || !NativeReplicaMedia.IsDigest(manifestDigest) ||
            file.FileId != NativeReplicaMedia.FileId(request.Scope, file.RelativePath) || offset < 0 || offset >= file.Length ||
            offset % NativeReplicaMedia.RangeBytes != 0)
            return Task.FromResult<Outcome<NativeReplicaMediaRange>>(new Outcome<NativeReplicaMediaRange>.Invalid(
                [new("invalid-registered-native-audio-range")]));
        var key = new NativeReplicaMediaFileKey(request.Scope, manifestDigest, file.FileId);
        var range = new RegisteredNativeReplicaAudioRangeRead(request, manifestDigest, offset);
        var endpoint = RegisteredHostEndpoint.Resolve(host, library,
            scope => RegisteredNativeReplicaAudioRoutes.RangePath(scope, request.Scope.Baseline.OperationId, file.FileId));
        var json = RegisteredNativeReplicaAudioJson.Default;
        return RegisteredHostEndpoint.SendAsync<NativeReplicaMediaRange, NativeReplicaMediaRange>(client, credentials, library,
            new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(range, json.RegisteredNativeReplicaAudioRangeRead) },
            origin, "native-replica-audio-range", "native-replica-audio-range-mismatch",
            reply => reply is { Bytes.IsDefaultOrEmpty: false } && reply.File == key && reply.Offset == offset &&
                reply.Bytes.Length == Math.Min(file.Length - offset, NativeReplicaMedia.RangeBytes) &&
                string.Equals(Convert.ToHexString(SHA256.HashData(reply.Bytes.AsSpan())), reply.Sha256, StringComparison.Ordinal) ? reply : null,
            token, responseType: json.NativeReplicaMediaRange);
    }

    private bool Matches(NativeReplicaEnrollmentSnapshot reviewed, RegisteredNativeReplicaAudioRequest request) =>
        RegisteredNativeReplicaBaselineHandlers.IsAuthorized(reviewed, library, origin) &&
        request.Scope.Baseline.LibraryId == library && request.Scope.Baseline.AgreementId == reviewed.Terms.AgreementId &&
        request.Scope.Baseline.OriginInstanceId == reviewed.Terms.OperatorInstanceId && request.Scope.Baseline.OperationId != Guid.Empty &&
        request.Scope.LocalCatalogId != Guid.Empty && request.AgreementRevision == reviewed.AgreementRevision &&
        string.Equals(request.ScopeDigest, reviewed.ScopeDigest, StringComparison.Ordinal) &&
        NativeReplicaMedia.IsDigest(request.Scope.SourceManifestDigest) && NativeReplicaMedia.IsDigest(request.Scope.MetadataApprovalDigest);
}
