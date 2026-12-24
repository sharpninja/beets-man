using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Downloads and independently verifies a Registered Host baseline before the local native owner publishes it.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume pins manifest bytes, resume position, local owner and starting checkpoint.</remarks>
internal sealed class RegisteredNativeReplicaBaselineWorkspace(LiteDbDesktopPlaylistStore store,
    IRegisteredNativeReplicaEnrollmentHost enrollment, HttpRegisteredNativeReplicaBaselineHost source, INativeLibraryWorker worker,
    string stageRoot, Func<CancellationToken, Task<Outcome<NativeLibraryActivation>>>? activate = null) : IRegisteredNativeReplicaBaselineWorkspace
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly SemaphoreSlim lane = new(1, 1);
    private readonly RegisteredNativeReplicaManifestReader manifests = new(source);

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeReplicaBaselineReceipt>> StartAsync(StartRegisteredNativeReplicaBaseline command,
        Guid operation, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var authorized = await ObserveAuthorityAsync(store, enrollment, command.Reviewed, token).ConfigureAwait(false);
            if (authorized is not Outcome<NativeReplicaEnrollmentSnapshot>.Success)
                return Forward<NativeReplicaEnrollmentSnapshot, RegisteredNativeReplicaBaselineReceipt>(authorized);
            var admitted = await store.AdmitRegisteredNativeBaselineAsync(command, operation, token).ConfigureAwait(false);
            if (admitted is not Outcome<RegisteredNativeReplicaBaselineJob>.Success { Value: var job })
                return Forward<RegisteredNativeReplicaBaselineJob, RegisteredNativeReplicaBaselineReceipt>(admitted);
            if (job.Receipt is { } receipt)
                return await ActivateAsync(receipt, token).ConfigureAwait(false);

            var basePath = Path.Combine(stageRoot, command.Reviewed.Terms.AgreementId.ToString("N"), operation.ToString("N"));
            if (!IsPhysical(basePath) || !IsPhysical(job.MusicRoot) || Overlaps(job.MusicRoot, stageRoot))
                return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Invalid([new("native-replica-receiving-path-unapproved")]);
            Directory.CreateDirectory(basePath);
            var downloaded = await manifests.DownloadAsync(job.Enrollment, job.SnapshotId, Path.Combine(basePath, "baseline.json"),
                existingOnly: false, token).ConfigureAwait(false);
            if (downloaded is not Outcome<NativeReplicaBaselineManifest>.Success { Value: var manifest })
                return Forward<NativeReplicaBaselineManifest, RegisteredNativeReplicaBaselineReceipt>(downloaded);
            return await MaterializeAsync(job, basePath, manifest, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Cancelled();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure("native-replica-stage-unavailable", true);
        }
        finally { lane.Release(); }
    }

    /// <summary>Rechecks current dual consent and records verified remote revocations as local fences.</summary>
    internal static async Task<Outcome<NativeReplicaEnrollmentSnapshot>> ObserveAuthorityAsync(LiteDbDesktopPlaylistStore store,
        IRegisteredNativeReplicaEnrollmentHost enrollment, NativeReplicaEnrollmentSnapshot reviewed, CancellationToken token)
    {
        var status = await enrollment.ReadAsync(reviewed.Terms, token).ConfigureAwait(false);
        if (status is not Outcome<NativeReplicaEnrollmentSnapshot>.Success { Value: var current })
            return status;
        if (current.State == NativeReplicaEnrollmentState.Revoked)
        {
            var fence = await ((IRegisteredNativeReplicaRevocationStore)store).RecordRegisteredNativeReplicaRevocationAsync(current,
                CancellationToken.None).ConfigureAwait(false);
            return fence switch
            {
                Outcome<bool>.Success { Value: true } =>
                    new Outcome<NativeReplicaEnrollmentSnapshot>.Invalid([new("native-replica-baseline-authority-revoked")]),
                Outcome<bool>.Success =>
                    new Outcome<NativeReplicaEnrollmentSnapshot>.DependencyFailure("native-replica-revocation-not-retained", true),
                _ => Forward<bool, NativeReplicaEnrollmentSnapshot>(fence)
            };
        }
        return current == reviewed && current.State == NativeReplicaEnrollmentState.Active ? status
            : new Outcome<NativeReplicaEnrollmentSnapshot>.Conflict("native-replica-agreement-changed", current.AgreementRevision);
    }

    private async Task<Outcome<RegisteredNativeReplicaBaselineReceipt>> MaterializeAsync(RegisteredNativeReplicaBaselineJob job, string root,
        NativeReplicaBaselineManifest manifest, CancellationToken token)
    {
        var paths = new NativeLibraryLocations(Path.Combine(root, "beets.yaml"),
            NativeReplicaProvisioning.CatalogPath(root, manifest.Scope, job.LocalCatalogId), job.MusicRoot);
        if (!IsPhysical(paths.ConfigurationPath) || !IsPhysical(paths.CatalogPath))
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Invalid([new("native-replica-receiving-path-unapproved")]);

        // The JSON object is also valid YAML and encodes only the locally approved absolute paths.
        using var configuration = new MemoryStream();
        using (var json = new Utf8JsonWriter(configuration))
        {
            json.WriteStartObject();
            json.WriteString("directory", paths.MusicRoot);
            json.WriteString("library", paths.CatalogPath);
            json.WriteEndObject();
        }
        if (!await RegisteredNativeReplicaManifestReader.RetainExactFileAsync(paths.ConfigurationPath, configuration.ToArray(), token)
            .ConfigureAwait(false))
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Conflict("native-replica-receiving-configuration-changed", null);

        var intent = new NativeReplicaProvisioningIntent(1, manifest.Scope, job.LocalCatalogId, NativeReplicaBaselineProtocol.Digest(manifest),
            manifest.StartingCheckpoint, root, paths, manifest.Records);
        var approval = new NativeApprovedReplicaBaseline(intent, NativeReplicaProvisioning.ComputeDigest(intent));
        var provisioned = await worker.ExecuteAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, paths, Baseline: approval), token)
            .ConfigureAwait(false);
        if (provisioned.Status != NativeWorkerStatus.Success)
            return WorkerFailure(provisioned);
        var verified = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadReplicaBaseline, paths, Baseline: approval), token)
            .ConfigureAwait(false);
        if (verified is not { Status: NativeWorkerStatus.Success, Baseline: { } readback } || readback.Locations != paths)
            return WorkerFailure(verified);
        var observed = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, paths), token).ConfigureAwait(false);
        if (observed is not { Status: NativeWorkerStatus.Success, Inspection: { Capabilities: { ReadCatalog: true, CreateMetadataOnly: true } capabilities } inspected } ||
            !string.Equals(Path.TrimEndingDirectorySeparator(inspected.Options.MusicRoot), paths.MusicRoot, PathComparison))
            return WorkerFailure(observed);

        var authorized = await ObserveAuthorityAsync(store, enrollment, job.Enrollment, token).ConfigureAwait(false);
        if (authorized is not Outcome<NativeReplicaEnrollmentSnapshot>.Success)
            return Forward<NativeReplicaEnrollmentSnapshot, RegisteredNativeReplicaBaselineReceipt>(authorized);
        await using var catalog = File.OpenRead(paths.CatalogPath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(catalog, token).ConfigureAwait(false));
        if (!string.Equals(hash, readback.CatalogSha256, StringComparison.Ordinal))
            return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Conflict("native-replica-stage-changed", null);
        var published = await store.PublishRegisteredNativeBaselineAsync(job, approval, manifest, readback, capabilities.CapabilityDigest, token)
            .ConfigureAwait(false);
        return published is Outcome<RegisteredNativeReplicaBaselineReceipt>.Success { Value: var receipt }
            ? await ActivateAsync(receipt, token).ConfigureAwait(false) : published;
    }

    internal static bool IsPhysical(string path) => Path.IsPathFullyQualified(path) && string.Equals(
        Path.GetFullPath(path), DesktopBootstrapEnvironment.ResolvePhysicalPath(path), PathComparison);

    internal static bool Overlaps(string first, string second)
    {
        var one = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
        var two = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second));
        return string.Equals(one, two, PathComparison) ||
            one.StartsWith(Path.EndsInDirectorySeparator(two) ? two : two + Path.DirectorySeparatorChar, PathComparison) ||
            two.StartsWith(Path.EndsInDirectorySeparator(one) ? one : one + Path.DirectorySeparatorChar, PathComparison);
    }

    private async Task<Outcome<RegisteredNativeReplicaBaselineReceipt>> ActivateAsync(RegisteredNativeReplicaBaselineReceipt receipt,
        CancellationToken token)
    {
        if (activate is null) return new Outcome<RegisteredNativeReplicaBaselineReceipt>.Success(receipt);
        var result = await activate(token).ConfigureAwait(false);
        return result switch
        {
            Outcome<NativeLibraryActivation>.Success { Value: { Active: true, Binding: { } binding } }
                when binding.LibraryId == receipt.LibraryId && binding.LocalCatalogId == receipt.LocalCatalogId =>
                new Outcome<RegisteredNativeReplicaBaselineReceipt>.Success(receipt),
            Outcome<NativeLibraryActivation>.Success =>
                new Outcome<RegisteredNativeReplicaBaselineReceipt>.Conflict("native-registered-activation-selection-mismatch", null),
            _ => Forward<NativeLibraryActivation, RegisteredNativeReplicaBaselineReceipt>(result)
        };
    }

    private static Outcome<RegisteredNativeReplicaBaselineReceipt> WorkerFailure(NativeWorkerReply result) => result.Status switch
    {
        NativeWorkerStatus.Invalid or NativeWorkerStatus.Unsupported =>
            new Outcome<RegisteredNativeReplicaBaselineReceipt>.Invalid([new(result.Code ?? "native-replica-baseline-incompatible")]),
        NativeWorkerStatus.Conflict or NativeWorkerStatus.Stale =>
            new Outcome<RegisteredNativeReplicaBaselineReceipt>.Conflict(result.Code ?? "native-replica-baseline-changed", null),
        _ => new Outcome<RegisteredNativeReplicaBaselineReceipt>.DependencyFailure(result.Code ?? "native-replica-baseline-unavailable", true)
    };

    private static Outcome<TResult> Forward<T, TResult>(Outcome<T> failure) => failure switch
    {
        Outcome<T>.Invalid invalid => new Outcome<TResult>.Invalid(invalid.Issues),
        Outcome<T>.Conflict conflict => new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.Cancelled => new Outcome<TResult>.Cancelled(),
        Outcome<T>.DependencyFailure dependency => new Outcome<TResult>.DependencyFailure(dependency.Code, dependency.Retryable),
        _ => throw new InvalidOperationException("A successful baseline result cannot be forwarded as a failure.")
    };
}
