using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Independently verifies the same authenticated native metadata ranges for activation and read-only recovery.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-recovery-snapshot reuses verification without requesting a new host capture.</remarks>
internal sealed class RegisteredNativeReplicaManifestReader(HttpRegisteredNativeReplicaBaselineHost source)
{
    /// <summary>Resumes at the existing byte length and verifies the complete canonical manifest before worker admission.</summary>
    internal async Task<Outcome<NativeReplicaBaselineManifest>> DownloadAsync(NativeReplicaEnrollmentSnapshot approved,
        Guid snapshotId, string path, bool existingOnly, CancellationToken token)
    {
        var headerPath = path + ".authority";
        if (!RegisteredNativeReplicaBaselineWorkspace.IsPhysical(path) || !RegisteredNativeReplicaBaselineWorkspace.IsPhysical(headerPath))
            return new Outcome<NativeReplicaBaselineManifest>.Invalid([new("native-replica-staged-manifest-path-invalid")]);
        var priorLength = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (priorLength > 0 && !File.Exists(headerPath))
            return new Outcome<NativeReplicaBaselineManifest>.Conflict("native-replica-staged-manifest-owner-missing", null);

        var initial = await source.ReadAsync(approved, snapshotId, priorLength, token, existingOnly).ConfigureAwait(false);
        if (initial is not Outcome<RegisteredNativeReplicaBaselineChunk>.Success { Value: var first })
            return Forward<RegisteredNativeReplicaBaselineChunk, NativeReplicaBaselineManifest>(initial);
        var header = FormattableString.Invariant(
            $"{first.Scope.LibraryId:N}/{first.Scope.AgreementId:N}/{first.Scope.OriginInstanceId:N}/{first.Scope.OperationId:N}/{first.RecipientInstanceId:N}/{first.AgreementRevision}/{first.ScopeDigest}/{first.StartingCheckpoint}/{first.TotalBytes}/{first.ManifestDigest}");
        if (!await RetainExactFileAsync(headerPath, Encoding.UTF8.GetBytes(header), token).ConfigureAwait(false))
            return new Outcome<NativeReplicaBaselineManifest>.Conflict("native-replica-staged-manifest-owner-changed", null);
        await using var staged = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            RegisteredNativeReplicaBaselineRoute.MaximumChunkBytes, useAsync: true);
        if (staged.Length != priorLength)
            return new Outcome<NativeReplicaBaselineManifest>.Conflict("native-replica-staging-position-changed", null);
        staged.Position = priorLength;
        await AppendRangeAsync(staged, first.Bytes, token).ConfigureAwait(false);
        while (staged.Position < first.TotalBytes)
        {
            var pulled = await source.ReadAsync(approved, snapshotId, staged.Position, token, existingOnly).ConfigureAwait(false);
            if (pulled is not Outcome<RegisteredNativeReplicaBaselineChunk>.Success { Value: var chunk })
                return Forward<RegisteredNativeReplicaBaselineChunk, NativeReplicaBaselineManifest>(pulled);
            if (chunk.TotalBytes != first.TotalBytes || chunk.StartingCheckpoint != first.StartingCheckpoint ||
                !string.Equals(chunk.ManifestDigest, first.ManifestDigest, StringComparison.Ordinal))
                return new Outcome<NativeReplicaBaselineManifest>.Conflict("native-replica-staged-manifest-owner-changed", null);
            await AppendRangeAsync(staged, chunk.Bytes, token).ConfigureAwait(false);
        }
        staged.Position = 0;
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(staged, token).ConfigureAwait(false));
        if (!string.Equals(digest, first.ManifestDigest, StringComparison.Ordinal))
            return new Outcome<NativeReplicaBaselineManifest>.Conflict("native-replica-staged-manifest-digest-mismatch", null);
        staged.Position = 0;
        var manifest = await JsonSerializer.DeserializeAsync(staged, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest, token)
            .ConfigureAwait(false);
        return NativeReplicaBaselineProtocol.IsValid(manifest) && manifest!.Scope == first.Scope &&
            manifest.RecipientInstanceId == first.RecipientInstanceId && manifest.AgreementRevision == first.AgreementRevision &&
            manifest.StartingCheckpoint == first.StartingCheckpoint &&
            string.Equals(manifest.ApprovedScopeDigest, first.ScopeDigest, StringComparison.Ordinal) &&
            string.Equals(NativeReplicaBaselineProtocol.Digest(manifest), digest, StringComparison.Ordinal)
            ? new Outcome<NativeReplicaBaselineManifest>.Success(manifest)
            : new Outcome<NativeReplicaBaselineManifest>.Invalid([new("native-replica-source-manifest-invalid")]);
    }

    private static async Task AppendRangeAsync(FileStream stage, byte[] bytes, CancellationToken token)
    {
        if (bytes.Length == 0)
            return;
        await stage.WriteAsync(bytes, token).ConfigureAwait(false);
        stage.Flush(flushToDisk: true);
    }

    internal static async Task<bool> RetainExactFileAsync(string path, byte[] expected, CancellationToken token)
    {
        if (File.Exists(path))
            return (await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)).AsSpan().SequenceEqual(expected);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(expected, token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path))
            {
                return (await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)).AsSpan().SequenceEqual(expected);
            }
            return true;
        }
        finally { File.Delete(temporary); }
    }

    private static Outcome<TResult> Forward<T, TResult>(Outcome<T> failure) => failure switch
    {
        Outcome<T>.Invalid invalid => new Outcome<TResult>.Invalid(invalid.Issues),
        Outcome<T>.Conflict conflict => new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.Cancelled => new Outcome<TResult>.Cancelled(),
        Outcome<T>.DependencyFailure dependency => new Outcome<TResult>.DependencyFailure(dependency.Code, dependency.Retryable),
        _ => throw new InvalidOperationException("A successful baseline result cannot be forwarded as a failure.")
    };
}
