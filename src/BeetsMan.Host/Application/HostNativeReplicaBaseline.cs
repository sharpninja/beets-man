using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Serves independently verified ranges of a private immutable native baseline capture.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume reuses the original bytes and rechecks live enrollment on every response.</remarks>
internal sealed class HostNativeReplicaBaseline(Guid library, NativeLibraryLocations? locations, string stageRoot,
    INativeLibraryWorker worker, IHostNativeReplicaBaselineStore store)
{
    private const int RangeSize = RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes;
    private readonly SemaphoreSlim captureLane = new(1, 1);

    /// <summary>Reopens the exact authorized private metadata manifest before resolving its audio memberships.</summary>
    internal async Task<HostOutcome<NativeReplicaBaselineManifest>> ReadPinnedManifestAsync(NativeReplicaEnrollmentAccess access,
        Guid snapshotId, AuthenticatedHostInstance caller, CancellationToken token)
    {
        var saved = await store.ReadNativeBaselinePinAsync(access, snapshotId, caller, token).ConfigureAwait(false);
        if (saved is not HostOutcome<HostNativeBaselinePin?>.Success { Value: var pin })
            return Forward<HostNativeBaselinePin?, NativeReplicaBaselineManifest>(saved);
        if (pin is null)
            return new HostOutcome<NativeReplicaBaselineManifest>.Rejected("native-replica-snapshot-unavailable", Conflict: true);
        await using var file = OpenSnapshot(SnapshotFile(SnapshotDirectory(create: false), pin), pin.Length);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        if (!string.Equals(hash, pin.Digest, StringComparison.Ordinal))
            return new HostOutcome<NativeReplicaBaselineManifest>.Unavailable("native-replica-snapshot-receipt-changed");
        file.Position = 0;
        var manifest = await JsonSerializer.DeserializeAsync(file, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest, token)
            .ConfigureAwait(false);
        return NativeReplicaBaselineProtocol.IsValid(manifest) && manifest!.Scope == pin.Scope && manifest.RecipientInstanceId == pin.RecipientInstanceId &&
            manifest.AgreementRevision == pin.AgreementRevision && manifest.StartingCheckpoint == pin.StartingCheckpoint &&
            string.Equals(manifest.ApprovedScopeDigest, pin.ScopeDigest, StringComparison.Ordinal) &&
            string.Equals(NativeReplicaBaselineProtocol.Digest(manifest), hash, StringComparison.Ordinal)
            ? new HostOutcome<NativeReplicaBaselineManifest>.Success(manifest)
            : new HostOutcome<NativeReplicaBaselineManifest>.Unavailable("native-replica-snapshot-manifest-invalid");
    }

    /// <summary>Captures at offset zero or replays one exact scope and previously captured byte offset.</summary>
    internal async Task<HostOutcome<RegisteredNativeReplicaBaselineChunk>> ReadAsync(Guid requestedLibrary, Guid snapshotId,
        AuthenticatedHostInstance caller, RegisteredNativeReplicaBaselineRead request, CancellationToken token, bool existingOnly = false)
    {
        if (requestedLibrary != library || caller.LibraryId != library)
            return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Forbidden();
        if (request is null || snapshotId == Guid.Empty || request.AgreementId == Guid.Empty || request.AgreementRevision <= 0 ||
            request.Offset < 0 || !NativeReplicaEnrollmentProtocol.IsScopeDigest(request.ScopeDigest))
            return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Rejected("invalid-native-replica-baseline-request");

        var access = new NativeReplicaEnrollmentAccess(library, request.AgreementId, request.AgreementRevision, request.ScopeDigest);
        try
        {
            var available = await store.ReadNativeBaselinePinAsync(access, snapshotId, caller, token).ConfigureAwait(false);
            if (available is not HostOutcome<HostNativeBaselinePin?>.Success { Value: var pin })
                return Forward<HostNativeBaselinePin?, RegisteredNativeReplicaBaselineChunk>(available);
            if (locations is null)
                return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Unavailable("native-replica-source-unconfigured");
            if (pin is null)
            {
                if (existingOnly || request.Offset != 0)
                    return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Rejected("native-replica-snapshot-unavailable", Conflict: true);
                var captured = await EnsureCaptureAsync(access, snapshotId, caller, locations, token).ConfigureAwait(false);
                if (captured is not HostOutcome<HostNativeBaselinePin>.Success { Value: var ready })
                    return Forward<HostNativeBaselinePin, RegisteredNativeReplicaBaselineChunk>(captured);
                pin = ready;
            }
            if (request.Offset > pin.Length)
                return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Rejected("invalid-native-replica-baseline-offset");

            var bytes = await ReadRangeAsync(pin, request.Offset, token).ConfigureAwait(false);
            var rechecked = await store.ReadNativeBaselinePinAsync(access, snapshotId, caller, token).ConfigureAwait(false);
            if (rechecked is not HostOutcome<HostNativeBaselinePin?>.Success { Value: var current })
                return Forward<HostNativeBaselinePin?, RegisteredNativeReplicaBaselineChunk>(rechecked);
            if (current is null || !SamePin(current, pin))
                return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Unavailable("native-replica-snapshot-receipt-changed");

            return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Success(new(1, pin.Scope, pin.RecipientInstanceId,
                pin.AgreementRevision, pin.ScopeDigest, pin.StartingCheckpoint, request.Offset, pin.Length, pin.Digest, bytes));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Cancelled();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new HostOutcome<RegisteredNativeReplicaBaselineChunk>.Unavailable("native-replica-snapshot-unavailable");
        }
    }

    private async Task<HostOutcome<HostNativeBaselinePin>> EnsureCaptureAsync(NativeReplicaEnrollmentAccess access, Guid snapshotId,
        AuthenticatedHostInstance caller, NativeLibraryLocations selected, CancellationToken token)
    {
        await captureLane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var available = await store.ReadNativeBaselinePinAsync(access, snapshotId, caller, token).ConfigureAwait(false);
            if (available is not HostOutcome<HostNativeBaselinePin?>.Success { Value: var existing })
                return Forward<HostNativeBaselinePin?, HostNativeBaselinePin>(available);
            if (existing is not null)
                return new HostOutcome<HostNativeBaselinePin>.Success(existing);

            var checkedScope = await store.ReadNativeBaselineFenceAsync(access, caller, token).ConfigureAwait(false);
            if (checkedScope is not HostOutcome<HostNativeBaselineFence>.Success { Value: var fence })
                return Forward<HostNativeBaselineFence, HostNativeBaselinePin>(checkedScope);
            var observed = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, selected), token).ConfigureAwait(false);
            if (observed is not { Status: NativeWorkerStatus.Success, Inspection: { Capabilities.ReadCatalog: true } inspection } ||
                !SameMusicRoot(inspection.Options.MusicRoot, selected.MusicRoot))
                return new HostOutcome<HostNativeBaselinePin>.Unavailable("native-replica-source-inspection-unavailable");

            var captured = await store.CaptureNativeBaselineAsync(access, snapshotId, caller, fence, inspection, token).ConfigureAwait(false);
            if (captured is not HostOutcome<NativeReplicaBaselineManifest>.Success { Value: var manifest })
                return Forward<NativeReplicaBaselineManifest, HostNativeBaselinePin>(captured);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest);
            var digests = ImmutableArray.CreateBuilder<string>();
            for (var offset = 0; offset < bytes.Length; )
            {
                token.ThrowIfCancellationRequested();
                var length = Math.Min(bytes.Length - offset, RangeSize);
                digests.Add(Hash(bytes.AsSpan(offset, length)));
                offset += length;
            }

            var pin = new HostNativeBaselinePin(manifest.Scope, manifest.RecipientInstanceId, manifest.AgreementRevision,
                manifest.ApprovedScopeDigest, manifest.StartingCheckpoint, bytes.LongLength, Hash(bytes), digests.ToImmutable());
            await PublishFileAsync(pin, bytes, token).ConfigureAwait(false);
            return await store.SaveNativeBaselinePinAsync(access, caller, pin, token).ConfigureAwait(false);
        }
        finally { captureLane.Release(); }
    }

    /// <summary>Installs complete bytes atomically in the private stage before committing their owning receipt.</summary>
    private async Task PublishFileAsync(HostNativeBaselinePin pin, byte[] bytes, CancellationToken token)
    {
        var directory = SnapshotDirectory(create: true);
        var path = SnapshotFile(directory, pin);
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }

            await using var stored = OpenSnapshot(path, pin.Length);
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(stored, token).ConfigureAwait(false));
            if (!string.Equals(digest, pin.Digest, StringComparison.Ordinal))
                throw new IOException("The private baseline has changed before publication.");
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>Checks every stored block touched by the requested range against its pinned digest.</summary>
    private async Task<byte[]> ReadRangeAsync(HostNativeBaselinePin pin, long offset, CancellationToken token)
    {
        var path = SnapshotFile(SnapshotDirectory(create: false), pin);
        await using var stream = OpenSnapshot(path, pin.Length);
        var output = new byte[(int)Math.Min(RangeSize, pin.Length - offset)];
        if (output.Length == 0)
            return output;

        var block = new byte[RangeSize];
        var index = offset / RangeSize;
        stream.Position = index * RangeSize;
        var copied = 0;
        for (var skip = (int)(offset % RangeSize); copied < output.Length; skip = 0)
        {
            var length = (int)Math.Min(RangeSize, pin.Length - stream.Position);
            await stream.ReadExactlyAsync(block.AsMemory(0, length), token).ConfigureAwait(false);
            if (!string.Equals(Hash(block.AsSpan(0, length)), pin.RangeDigests[(int)index], StringComparison.Ordinal))
                throw new IOException("The private baseline range failed verification.");
            var count = Math.Min(length - skip, output.Length - copied);
            block.AsSpan(skip, count).CopyTo(output.AsSpan(copied, count));
            copied += count;
            index++;
        }
        return output;
    }

    private string SnapshotDirectory(bool create)
    {
        var path = Path.Combine(stageRoot, "registered-native-baseline-v1");
        RequireOrdinaryAncestors(new DirectoryInfo(path));
        if (create)
            Directory.CreateDirectory(path);
        RequireOrdinaryAncestors(new DirectoryInfo(path));
        return path;
    }

    private static void RequireOrdinaryAncestors(DirectoryInfo directory)
    {
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
        {
            if (current.LinkTarget is not null || current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The private baseline stage must use ordinary directories.");
        }
    }

    private static string SnapshotFile(string directory, HostNativeBaselinePin pin) => Path.Combine(directory,
        $"{pin.Scope.LibraryId:N}-{pin.Scope.AgreementId:N}-{pin.RecipientInstanceId:N}-{pin.Scope.OperationId:N}-{pin.Digest}.json");

    private static FileStream OpenSnapshot(string path, long size)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("The private baseline is not an ordinary file.");

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        if (stream.Length == size)
            return stream;
        stream.Dispose();
        throw new IOException("The private baseline length has changed.");
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool SameMusicRoot(string observed, string configured) => string.Equals(
        Path.TrimEndingDirectorySeparator(observed), Path.TrimEndingDirectorySeparator(configured),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool SamePin(HostNativeBaselinePin first, HostNativeBaselinePin second) =>
        first.Scope == second.Scope && first.RecipientInstanceId == second.RecipientInstanceId &&
        first.AgreementRevision == second.AgreementRevision && first.StartingCheckpoint == second.StartingCheckpoint &&
        first.Length == second.Length && string.Equals(first.ScopeDigest, second.ScopeDigest, StringComparison.Ordinal) &&
        string.Equals(first.Digest, second.Digest, StringComparison.Ordinal) && first.RangeDigests.SequenceEqual(second.RangeDigests);

    private static HostOutcome<TResult> Forward<T, TResult>(HostOutcome<T> failure) => failure switch
    {
        HostOutcome<T>.Forbidden => new HostOutcome<TResult>.Forbidden(),
        HostOutcome<T>.Cancelled => new HostOutcome<TResult>.Cancelled(),
        HostOutcome<T>.Rejected rejected => new HostOutcome<TResult>.Rejected(rejected.Code, rejected.ActualRevision, rejected.Conflict),
        HostOutcome<T>.Unavailable unavailable => new HostOutcome<TResult>.Unavailable(unavailable.Code),
        _ => throw new InvalidOperationException("A successful baseline result cannot be forwarded as a failure.")
    };
}
