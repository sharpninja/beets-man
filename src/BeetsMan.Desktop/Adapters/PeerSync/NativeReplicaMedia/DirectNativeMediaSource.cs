using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Describes audio only from the receiver-acknowledged pinned source snapshot under live Direct consent.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume retains the first complete authenticated media description before serving source ranges.</remarks>
internal sealed class DirectNativeMediaSource(LiteDbDesktopPlaylistStore store, string sourceStageRoot) : IDirectNativeMediaSource
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly ConcurrentDictionary<NativeReplicaMediaScope, NativeApprovedReplicaMedia> retained = new();

    /// <inheritdoc />
    public async Task<DirectNativeMediaSourceAdmission?> ReadAsync(DirectNativeMediaRequest request, string? expectedManifestDigest,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token)
    {
        var approved = await store.ReadDirectNativeMediaSourcePlanAsync(request, local, recipient, token).ConfigureAwait(false);
        if (approved is not Outcome<DirectNativeMediaSourcePlan>.Success { Value: var plan })
            return await ReadEditAsync(request, expectedManifestDigest, local, recipient, token).ConfigureAwait(false);
        if (expectedManifestDigest is not null && !string.Equals(expectedManifestDigest, plan.ManifestDigest, StringComparison.Ordinal)) return null;
        if (plan.ManifestDigest is not null && retained.TryGetValue(request.Scope, out var cached) &&
            string.Equals(cached.ApprovedManifestDigest, plan.ManifestDigest, StringComparison.Ordinal)) return new(plan.ApprovedRoot, cached);

        var key = request.Scope.Baseline;
        var file = Path.Combine(sourceStageRoot, $"{key.AgreementId:N}-{key.OperationId:N}.native-media");
        if (!IsPhysical(file)) return null;
        if (!File.Exists(file))
        {
            if (plan.ManifestDigest is not null) return null;
            var metadata = await ReadSourceBaselineAsync(request, recipient, token).ConfigureAwait(false);
            if (metadata is null) return null;
            var captured = await NativeReplicaMediaOwner.CaptureManifestAsync(plan.ApprovedRoot, request.Scope, metadata.Records, token).ConfigureAwait(false);
            var approval = await store.ReadDirectNativeMediaSourcePlanAsync(request, local, recipient, token).ConfigureAwait(false);
            if (approval is not Outcome<DirectNativeMediaSourcePlan>.Success { Value: var confirmed } ||
                !string.Equals(confirmed.ApprovedRoot, plan.ApprovedRoot, PathComparison)) return null;
            await RetainManifestAsync(file, captured, token).ConfigureAwait(false);
        }

        var observed = await ReadSourceManifestAsync(file, request, token).ConfigureAwait(false);
        if (observed is null || plan.ManifestDigest is not null && !string.Equals(observed.ApprovedManifestDigest, plan.ManifestDigest, StringComparison.Ordinal))
            return null;
        if (await store.PinDirectNativeMediaSourceManifestAsync(request, plan.ApprovedRoot, observed.ApprovedManifestDigest,
            observed.Manifest.Files.Length, local, recipient, token).ConfigureAwait(false) is not Outcome<bool>.Success { Value: true }) return null;
        retained[request.Scope] = observed;
        return new(plan.ApprovedRoot, observed);
    }

    /// <inheritdoc />
    public async Task<bool> AllowsAsync(DirectNativeMediaRequest request, string approvedManifestDigest, string approvedRoot,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token)
    {
        var baseline = await store.ReadDirectNativeMediaSourceRootAsync(request, approvedManifestDigest, local, recipient, token).ConfigureAwait(false);
        if (baseline is Outcome<string>.Success { Value: var root })
            return string.Equals(root, approvedRoot, PathComparison);
        return await ReadEditAsync(request, approvedManifestDigest, local, recipient, token).ConfigureAwait(false) is { } edit &&
            string.Equals(edit.ApprovedRoot, approvedRoot, PathComparison);
    }

    /// <summary>Rechecks authored edit authority in the live store before the existing file serving lane opens or sends bytes.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation does not carry approval across revoked agreements or changed source generations.</remarks>
    private async Task<DirectNativeMediaSourceAdmission?> ReadEditAsync(DirectNativeMediaRequest request, string? digest,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) =>
        await store.ReadDirectNativeEditMediaAsync(request, digest, local, recipient, token).ConfigureAwait(false) is
            Outcome<DirectNativeMediaSourceAdmission?>.Success { Value: var edit } ? edit : null;

    /// <summary>Reads the exact previous native metadata snapshot without capturing a new version for a media request.</summary>
    private async Task<NativeReplicaBaselineManifest?> ReadSourceBaselineAsync(DirectNativeMediaRequest request, DirectPeerPublicIdentity recipient,
        CancellationToken token)
    {
        var key = request.Scope.Baseline;
        var file = Path.Combine(sourceStageRoot, $"{key.AgreementId:N}-{key.OperationId:N}.native-baseline");
        if (!IsPhysical(file) || !File.Exists(file)) return null;
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)), request.Scope.SourceManifestDigest,
            StringComparison.Ordinal)) return null;
        input.Position = 0;
        var baseline = await JsonSerializer.DeserializeAsync(input, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest, token).ConfigureAwait(false);
        return NativeReplicaBaselineProtocol.IsValid(baseline) && baseline!.Scope == key && baseline.RecipientInstanceId == recipient.InstanceId &&
            string.Equals(baseline.ApprovedScopeDigest, request.ApprovedScopeDigest, StringComparison.Ordinal) &&
            string.Equals(NativeReplicaBaselineProtocol.Digest(baseline), request.Scope.SourceManifestDigest, StringComparison.Ordinal) ? baseline : null;
    }

    private static async Task<NativeApprovedReplicaMedia?> ReadSourceManifestAsync(string path, DirectNativeMediaRequest request, CancellationToken token)
    {
        if (!IsPhysical(path) || !File.Exists(path)) return null;
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var approval = await JsonSerializer.DeserializeAsync(input, NativeReplicaMediaJson.Default.NativeApprovedReplicaMedia, token).ConfigureAwait(false);
        return NativeReplicaMedia.IsApproved(approval) && approval!.Manifest.Scope == request.Scope ? approval : null;
    }

    private static async Task RetainManifestAsync(string path, NativeApprovedReplicaMedia approval, CancellationToken token)
    {
        var candidate = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(output, approval, NativeReplicaMediaJson.Default.NativeApprovedReplicaMedia, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            File.Move(candidate, path, overwrite: false);
        }
        catch (IOException) when (File.Exists(path)) { }
        finally { File.Delete(candidate); }
    }

    private static bool IsPhysical(string path) => Path.IsPathFullyQualified(path) &&
        string.Equals(Path.GetFullPath(path), DesktopBootstrapEnvironment.ResolvePhysicalPath(path), PathComparison);
}

/// <summary>Identifies the authenticated source root and the already retained media manifest, if present.</summary>
internal sealed record DirectNativeMediaSourcePlan(string ApprovedRoot, string? ManifestDigest);
