using System.Net.Http.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Pulls one authenticated range of an immutable Registered Host baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-mutual-enrollment pin peer identities, baseline and offset on each request.</remarks>
internal sealed class HttpRegisteredNativeReplicaBaselineHost(HttpClient client, Uri host, Guid library, Guid origin,
    IRegisteredHostTokenProvider credentials)
{
    internal Task<Outcome<RegisteredNativeReplicaBaselineChunk>> ReadAsync(NativeReplicaEnrollmentSnapshot approved, Guid snapshotId,
        long offset, CancellationToken token, bool existingOnly = false)
    {
        if (!RegisteredNativeReplicaBaselineHandlers.IsAuthorized(approved, library, origin) || snapshotId == Guid.Empty || offset < 0)
            return Task.FromResult<Outcome<RegisteredNativeReplicaBaselineChunk>>(
                new Outcome<RegisteredNativeReplicaBaselineChunk>.Invalid([new("invalid-registered-native-baseline-range")]));
        var json = RegisteredNativeReplicaBaselineJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, scope => existingOnly
            ? RegisteredNativeReplicaBaselineRoute.RecoveryPath(scope, snapshotId)
            : RegisteredNativeReplicaBaselineRoute.Path(scope, snapshotId));
        var request = new RegisteredNativeReplicaBaselineRead(approved.Terms.AgreementId, approved.AgreementRevision, approved.ScopeDigest, offset);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeReplicaBaselineChunk, RegisteredNativeReplicaBaselineChunk>(
            client, credentials, library,
            new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.RegisteredNativeReplicaBaselineRead) },
            origin, "native-replica-baseline", "native-replica-source-range-mismatch",
            reply => IsExpectedRange(approved, snapshotId, offset, reply) ? reply : null, token, responseType: json.RegisteredNativeReplicaBaselineChunk);
    }

    private static bool IsExpectedRange(NativeReplicaEnrollmentSnapshot approved, Guid snapshotId, long offset,
        RegisteredNativeReplicaBaselineChunk chunk)
    {
        var terms = approved.Terms;
        return chunk is { Version: 1, TotalBytes: > 0, StartingCheckpoint: >= 0, Bytes: not null } &&
            chunk.Scope == new NativeReplicaOperationKey(terms.LibraryId, terms.AgreementId, terms.OperatorInstanceId, snapshotId) &&
            chunk.RecipientInstanceId == terms.DesktopInstanceId && chunk.AgreementRevision == approved.AgreementRevision &&
            string.Equals(chunk.ScopeDigest, approved.ScopeDigest, StringComparison.Ordinal) &&
            chunk.Offset == offset && offset <= chunk.TotalBytes && NativeReplicaEnrollmentProtocol.IsScopeDigest(chunk.ManifestDigest) &&
            chunk.Bytes.Length == Math.Min(RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes, chunk.TotalBytes - offset);
    }
}
