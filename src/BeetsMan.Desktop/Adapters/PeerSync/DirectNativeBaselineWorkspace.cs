using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Runs the approved Direct metadata job through its authenticated source and private native owner.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume reuses the saved receiving catalog, source identity, and operation on reconnect.</remarks>
internal sealed class DirectNativeBaselineWorkspace(LiteDbDesktopPlaylistStore store, DirectNativeBaselinePublisher publisher, string stageRoot)
    : IDirectNativeBaselineWorkspace
{
    /// <inheritdoc />
    public Task<Outcome<DirectPeerSyncAdmission>> AdmitAsync(DirectPeerPublicIdentity local, StartDirectPeerSync request, Guid operationId,
        CancellationToken token) => store.AdmitDirectNativeBaselineAsync(local, request, operationId, token);

    /// <inheritdoc />
    public Task<Outcome<DirectNativeReplicaProgress?>> ReadProgressAsync(Guid agreementId, DirectPeerPublicIdentity local, CancellationToken token) =>
        store.ReadDirectNativeReplicaProgressAsync(agreementId, local, token);

    /// <summary>Lists previously approved jobs whose native metadata is still pending.</summary>
    internal Task<Outcome<IReadOnlyList<DirectNativeBaselineJob>>> ReadPendingAsync(DirectPeerPublicIdentity local, CancellationToken token) =>
        store.ReadPendingDirectNativeBaselinesAsync(local, token);

    /// <summary>Resumes the pinned manifest, then publishes its verified native stage.</summary>
    internal async Task TransferAsync(DirectPeerPairingSession session, DirectNativeBaselineJob job, CancellationToken token, CancellationToken durable)
    {
        var root = Path.Combine(stageRoot, job.AgreementId.ToString("N"), job.SnapshotId.ToString("N"));
        Directory.CreateDirectory(root);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(root, DesktopBootstrapEnvironment.ResolvePhysicalPath(root), comparison) ||
            !string.Equals(job.MusicRoot, DesktopBootstrapEnvironment.ResolvePhysicalPath(job.MusicRoot), comparison))
            return;
        var pull = new DirectNativeBaselinePull(job.AgreementId, job.ScopeDigest, job.SnapshotId, 0);
        var received = await session.PullNativeBaselineAsync(pull, Path.Combine(root, "baseline.json"), Publish, token, durable).ConfigureAwait(false);
        if (received is Outcome<DirectNativeBaselineReceipt>.Success { Value: var confirmed })
            await store.ConfirmDirectNativeBaselineReceivedAsync(job, confirmed, durable).ConfigureAwait(false);

        async Task<Outcome<DirectNativeBaselineReceipt>> Publish(NativeReplicaBaselineManifest manifest, CancellationToken cancellation)
        {
            if (manifest.Scope.LibraryId != job.LibraryId || manifest.AgreementRevision != job.AgreementRevision)
                return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-agreement-changed", job.AgreementRevision);
            var paths = new NativeLibraryLocations(Path.Combine(root, "beets.yaml"),
                NativeReplicaProvisioning.CatalogPath(root, manifest.Scope, job.LocalCatalogId), job.MusicRoot);
            if (!await EnsureConfigurationAsync(paths, comparison, cancellation).ConfigureAwait(false))
                return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-receiving-configuration-changed", null);
            var approval = new NativeReplicaProvisioningIntent(1, manifest.Scope, job.LocalCatalogId, NativeReplicaBaselineProtocol.Digest(manifest),
                manifest.StartingCheckpoint, root, paths, manifest.Records);
            var authority = new DirectNativeBaselineAuthority(job.Local, job.Source, job.AgreementRevision, job.ScopeDigest, job.LocalCatalogId,
                root, paths.ConfigurationPath, job.MusicRoot);
            return await publisher.PublishAsync(authority, new(approval, NativeReplicaProvisioning.ComputeDigest(approval)), manifest, cancellation)
                .ConfigureAwait(false);
        }
    }

    private static async Task<bool> EnsureConfigurationAsync(NativeLibraryLocations locations, StringComparison comparison, CancellationToken token)
    {
        var path = locations.ConfigurationPath;
        if (!string.Equals(path, DesktopBootstrapEnvironment.ResolvePhysicalPath(path), comparison))
            return false;
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            // JSON is valid YAML and preserves the selected absolute paths without interpolation into beets syntax.
            json.WriteStartObject();
            json.WriteString("directory", locations.MusicRoot);
            json.WriteString("library", locations.CatalogPath);
            json.WriteEndObject();
        }
        var expected = bytes.ToArray();
        if (File.Exists(path))
            return (await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)).AsSpan().SequenceEqual(expected);

        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await output.WriteAsync(expected, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return (await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)).AsSpan().SequenceEqual(expected);
        }
        finally { File.Delete(temporary); }
    }
}

/// <summary>Contains a receiver's durable local admission and exact authenticated source.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment never lets the remote source choose the receiving root or catalog identity.</remarks>
internal sealed record DirectNativeBaselineJob(Guid AgreementId, Guid LibraryId, Guid SnapshotId, Guid LocalCatalogId, string ScopeDigest,
    long AgreementRevision, DirectPeerPublicIdentity Local, DirectPeerPublicIdentity Source, string MusicRoot);
