using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Authenticates the complete replica authority, verifies the native stage, and publishes its app-owned binding.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-baseline-resume keep the old catalog usable until the native baseline and checkpoint are both durable.</remarks>
internal sealed class DirectNativeBaselinePublisher(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker)
{
    /// <summary>Builds or reopens the approved stage, then publishes only independently read-back metadata.</summary>
    internal async Task<Outcome<DirectNativeBaselineReceipt>> PublishAsync(DirectNativeBaselineAuthority authority,
        NativeApprovedReplicaBaseline approval, NativeReplicaBaselineManifest manifest, CancellationToken token)
    {
        var intent = approval.Intent;
        if (!NativeReplicaBaselineProtocol.IsValid(manifest) || manifest.Scope != intent.Key ||
            manifest.RecipientInstanceId != authority.Local.InstanceId || manifest.AgreementRevision != authority.AgreementRevision ||
            !string.Equals(manifest.ApprovedScopeDigest, authority.TermsDigest, StringComparison.Ordinal) ||
            manifest.StartingCheckpoint != intent.StartingCheckpoint ||
            !string.Equals(NativeReplicaBaselineProtocol.Digest(manifest), intent.SourceManifestDigest, StringComparison.Ordinal) ||
            !SameRecords(manifest.Records, intent.Records))
            return new Outcome<DirectNativeBaselineReceipt>.Invalid([new("native-replica-source-manifest-invalid")]);
        var previous = await store.ReadDirectNativeBaselineReceiptAsync(authority, approval, token).ConfigureAwait(false);
        if (previous is not Outcome<DirectNativeBaselineReceipt?>.Success { Value: var receipt })
            return Forward(previous);
        if (receipt is not null)
            return new Outcome<DirectNativeBaselineReceipt>.Success(receipt);

        var provisioned = await worker.ExecuteAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, intent.Locations,
            Baseline: approval), token).ConfigureAwait(false);
        if (provisioned.Status != NativeWorkerStatus.Success)
            return WorkerFailure(provisioned);
        var verified = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadReplicaBaseline, intent.Locations,
            Baseline: approval), token).ConfigureAwait(false);
        if (verified is not { Status: NativeWorkerStatus.Success, Baseline: { } readback })
            return WorkerFailure(verified);
        var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, intent.Locations), token).ConfigureAwait(false);
        if (inspected is not { Status: NativeWorkerStatus.Success, Inspection.Capabilities: { ReadCatalog: true, CreateMetadataOnly: true } capabilities })
            return WorkerFailure(inspected);

        try
        {
            // Keep the verified private stage open while committing its local owner and starting position.
            await using var catalog = File.OpenRead(readback.Locations.CatalogPath);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(catalog, token).ConfigureAwait(false));
            if (!string.Equals(hash, readback.CatalogSha256, StringComparison.Ordinal))
                return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-stage-changed", null);
            return await store.PublishDirectNativeBaselineAsync(authority, approval, manifest, readback, capabilities.CapabilityDigest, token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new Outcome<DirectNativeBaselineReceipt>.DependencyFailure("native-replica-stage-unavailable", true);
        }
    }

    private static bool SameRecords(NativeReplicaBaselineEntry[] observed, NativeReplicaBaselineEntry[] expected) =>
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(observed, NativeReplicaBaselineJson.Default.NativeReplicaBaselineEntryArray).AsSpan()
            .SequenceEqual(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(expected, NativeReplicaBaselineJson.Default.NativeReplicaBaselineEntryArray));

    private static Outcome<DirectNativeBaselineReceipt> WorkerFailure(NativeWorkerReply result) => result.Status switch
    {
        NativeWorkerStatus.Invalid or NativeWorkerStatus.Unsupported =>
            new Outcome<DirectNativeBaselineReceipt>.Invalid([new(result.Code ?? "native-replica-baseline-incompatible")]),
        NativeWorkerStatus.Conflict or NativeWorkerStatus.Stale =>
            new Outcome<DirectNativeBaselineReceipt>.Conflict(result.Code ?? "native-replica-baseline-changed", null),
        _ => new Outcome<DirectNativeBaselineReceipt>.DependencyFailure(result.Code ?? "native-replica-baseline-unavailable", true)
    };

    private static Outcome<DirectNativeBaselineReceipt> Forward(Outcome<DirectNativeBaselineReceipt?> failure) => failure switch
    {
        Outcome<DirectNativeBaselineReceipt?>.Invalid invalid => new Outcome<DirectNativeBaselineReceipt>.Invalid(invalid.Issues),
        Outcome<DirectNativeBaselineReceipt?>.Conflict conflict => new Outcome<DirectNativeBaselineReceipt>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<DirectNativeBaselineReceipt?>.Cancelled => new Outcome<DirectNativeBaselineReceipt>.Cancelled(),
        Outcome<DirectNativeBaselineReceipt?>.DependencyFailure dependency => new Outcome<DirectNativeBaselineReceipt>.DependencyFailure(dependency.Code, dependency.Retryable),
        _ => throw new InvalidOperationException("The native baseline receipt read did not report a failure.")
    };
}

/// <summary>Carries the authenticated participants and locally approved destination for a received baseline.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract binds the expected consent revision, scope, profile and receiving root before any worker invocation.</remarks>
internal sealed record DirectNativeBaselineAuthority(DirectPeerPublicIdentity Local, DirectPeerPublicIdentity Source, long AgreementRevision,
    string TermsDigest, Guid ProfileId, string StagingRoot, string ConfigurationPath, string MusicRoot);

/// <summary>Identifies the verified native catalog and starting metadata checkpoint published together.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume allows native metadata to be ready while audio transfer is pending.</remarks>
internal sealed record DirectNativeBaselineReceipt(Guid LibraryId, Guid AgreementId, Guid LocalCatalogId, Guid SnapshotId, Guid ProfileId,
    long StartingCheckpoint, string ApprovalDigest, string CatalogSha256);
