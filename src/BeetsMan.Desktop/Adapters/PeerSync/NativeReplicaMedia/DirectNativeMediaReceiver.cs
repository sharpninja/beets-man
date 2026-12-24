using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Binds the native audio exchange to the locally approved, durably confirmed metadata owner.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume preserves exact metadata scope, durable audio prefixes and file receipts across reconnects.</remarks>
internal sealed class DirectNativeMediaReceiver(LiteDbDesktopPlaylistStore store, NativeApprovedReplicaBaseline baseline) : IDirectNativeMediaReceiver
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Reopens the exact worker-owned approval after restart without opening the native database.</summary>
    internal static async Task<NativeApprovedReplicaBaseline?> ReadBaselineApprovalAsync(DirectNativeMediaJob job, CancellationToken token)
    {
        var path = job.ApprovalPath;
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !string.Equals(path, DesktopBootstrapEnvironment.ResolvePhysicalPath(path), PathComparison)) return null;
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var saved = await JsonSerializer.DeserializeAsync(input, NativeWorkerJson.Default.NativeApprovedReplicaBaseline, token).ConfigureAwait(false);
        return saved?.Intent is not null && NativeReplicaMedia.ScopeFor(saved) == job.Request.Scope &&
            string.Equals(saved.ApprovedIntentDigest, NativeReplicaProvisioning.ComputeDigest(saved.Intent), StringComparison.Ordinal) ? saved : null;
    }

    /// <inheritdoc />
    public async Task<bool> AllowsManifestAsync(DirectNativeMediaRequest request, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source,
        CancellationToken token) => Matches(request) && await store.ReadDirectNativeMediaReceiverRootAsync(request, local, source, token).ConfigureAwait(false) is
            Outcome<string>.Success { Value: var root } && string.Equals(root, baseline.Intent.Locations.MusicRoot, PathComparison);

    /// <inheritdoc />
    public Task<Outcome<NativeApprovedReplicaMedia>> AdmitManifestAsync(DirectNativeMediaRequest request, NativeApprovedReplicaMedia approval,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) =>
        Matches(request) && NativeReplicaMedia.MatchesBaseline(approval, baseline)
            ? store.AdmitDirectNativeMediaManifestAsync(request, approval, local, source, token) : Mismatch<NativeApprovedReplicaMedia>();

    /// <summary>Reopens the durably approved media manifest and independently verifies its complete metadata membership.</summary>
    internal async Task<Outcome<NativeApprovedReplicaMedia?>> ReadManifestAsync(DirectNativeMediaRequest request, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token)
    {
        if (!Matches(request)) return await Mismatch<NativeApprovedReplicaMedia?>().ConfigureAwait(false);
        var result = await store.ReadDirectNativeMediaManifestAsync(request, local, source, token).ConfigureAwait(false);
        return result is Outcome<NativeApprovedReplicaMedia?>.Success { Value: { } retained } && !NativeReplicaMedia.MatchesBaseline(retained, baseline)
            ? new Outcome<NativeApprovedReplicaMedia?>.Conflict("native-media-baseline-mismatch", null) : result;
    }

    /// <inheritdoc />
    public Task<Outcome<DirectNativeMediaFileAdmission>> ReadFileAsync(DirectNativeMediaFileRequest request, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token) => Matches(request.Baseline)
        ? store.ReadDirectNativeMediaFileAsync(request, local, source, token) : Mismatch<DirectNativeMediaFileAdmission>();

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaMediaCheckpoint>> SaveCheckpointAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
        NativeReplicaMediaCheckpoint next, DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, CancellationToken token) => Matches(request.Baseline)
        ? store.SaveDirectNativeMediaCheckpointAsync(request, expected, next, local, source, token) : Mismatch<NativeReplicaMediaCheckpoint>();

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaMediaReadback>> CommitFileAsync(DirectNativeMediaFileRequest request, NativeReplicaMediaCheckpoint expected,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source, Func<string, NativeReplicaMediaReadback> observeOnOwnerLane, CancellationToken token) =>
        Matches(request.Baseline) ? store.CommitDirectNativeMediaFileAsync(request, expected, local, source, observeOnOwnerLane, token)
            : Mismatch<NativeReplicaMediaReadback>();

    private bool Matches(DirectNativeMediaRequest request) => request.Scope == NativeReplicaMedia.ScopeFor(baseline);

    private static Task<Outcome<T>> Mismatch<T>() => Task.FromResult<Outcome<T>>(new Outcome<T>.Conflict("native-media-baseline-mismatch", null));
}

/// <summary>Identifies a still-authorized media job and its local immutable metadata approval path.</summary>
internal sealed record DirectNativeMediaJob(DirectNativeMediaRequest Request, DirectPeerPublicIdentity Local,
    DirectPeerPublicIdentity Source, string ApprovalPath);
