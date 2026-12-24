using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Owns verified read-only recovery projections as private files outside LiteDB and the writable native catalog.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-recovery-snapshot exposes no catalog path, activation, write, or peer publication port.</remarks>
internal sealed class FileNativeRecoverySnapshots(Guid library, Guid recipient, string root, RegisteredNativeReplicaManifestReader? source)
    : INativeRecoverySnapshotWorkspace
{
    private static readonly NativeRecoverySnapshotJson Json = NativeRecoverySnapshotJson.Default;
    private const UnixFileMode WriteBits = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    /// <inheritdoc />
    public Task<Outcome<NativeRecoverySnapshot>> OpenAsync(OpenNativeRecoverySnapshot command, Guid snapshotId, CancellationToken token) =>
        RunAsync<NativeRecoverySnapshot>(snapshotId, path => OpenFileAsync(command, snapshotId, path, token), token);

    /// <inheritdoc />
    public Task<Outcome<NativeRecoverySnapshot?>> ReadAsync(Guid snapshotId, CancellationToken token) =>
        RunAsync<NativeRecoverySnapshot?>(snapshotId, async path => new Outcome<NativeRecoverySnapshot?>.Success(await ReadFileAsync(path, snapshotId, token)
            .ConfigureAwait(false)), token);

    /// <inheritdoc />
    public Task<Outcome<bool>> CloseAsync(Guid snapshotId, CancellationToken token) => RunAsync<bool>(snapshotId, async path =>
    {
        if (await ReadFileAsync(path, snapshotId, token).ConfigureAwait(false) is null)
            return new Outcome<bool>.Success(false);
        token.ThrowIfCancellationRequested();
        DeleteOwnedFile(path);
        return new Outcome<bool>.Success(true);
    }, token);

    private async Task<Outcome<NativeRecoverySnapshot>> OpenFileAsync(OpenNativeRecoverySnapshot command, Guid snapshotId, string path,
        CancellationToken token)
    {
        if (!RegisteredNativeReplicaBaselineHandlers.IsAuthorized(command.Reviewed, library, recipient) || command.SourceSnapshotId == Guid.Empty)
            return new Outcome<NativeRecoverySnapshot>.Invalid([new("invalid-native-recovery-scope")]);
        if (await ReadFileAsync(path, snapshotId, token).ConfigureAwait(false) is { } existing)
            return Replay(command, existing);
        if (source is null)
            return new Outcome<NativeRecoverySnapshot>.DependencyFailure("native-recovery-host-unconfigured", true);

        var directory = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var incoming = Path.Combine(directory, $"{Guid.NewGuid():N}.download");
        try
        {
            var downloaded = await source.DownloadAsync(command.Reviewed, command.SourceSnapshotId, incoming, existingOnly: true, token)
                .ConfigureAwait(false);
            if (downloaded is not Outcome<NativeReplicaBaselineManifest>.Success { Value: var manifest })
                return Forward(downloaded);
            var tracks = manifest.Records.Where(entry => entry.Record.Kind == NativeEntityKind.Item)
                .Select(entry => new NativeRecoverySnapshotTrack(entry.StableEntityId, entry.Record.Title ?? string.Empty,
                    entry.Record.Artist ?? string.Empty, entry.Record.Album ?? string.Empty))
                .ToImmutableArray();
            var receipt = new NativeRecoverySnapshotReceipt(snapshotId, manifest.Scope, command.Reviewed.Terms.SourceNativeCatalogId,
                manifest.RecipientInstanceId, manifest.AgreementRevision, manifest.ApprovedScopeDigest, manifest.StartingCheckpoint,
                NativeReplicaBaselineProtocol.Digest(manifest), ProjectionDigest(tracks));
            var projection = new NativeRecoverySnapshot(1, receipt, tracks);
            return await PublishAsync(path, command, projection, token).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(incoming);
            File.Delete(incoming + ".authority");
        }
    }

    private async Task<Outcome<NativeRecoverySnapshot>> PublishAsync(string path, OpenNativeRecoverySnapshot command,
        NativeRecoverySnapshot projection, CancellationToken token)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                created = true;
                await JsonSerializer.SerializeAsync(stream, projection, Json.NativeRecoverySnapshot, token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            MakeReadOnly(temporary);
            if (await ReadFileAsync(temporary, projection.Receipt.SnapshotId, token).ConfigureAwait(false) is not { } observed)
                return new Outcome<NativeRecoverySnapshot>.DependencyFailure("native-recovery-projection-missing", true);
            token.ThrowIfCancellationRequested();
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path))
            {
                return await ReadFileAsync(path, projection.Receipt.SnapshotId, token).ConfigureAwait(false) is { } competing
                    ? Replay(command, competing)
                    : new Outcome<NativeRecoverySnapshot>.Conflict("native-recovery-projection-changed", null);
            }
            return new Outcome<NativeRecoverySnapshot>.Success(observed);
        }
        finally
        {
            if (created)
                DeleteOwnedFile(temporary);
        }
    }

    private async Task<NativeRecoverySnapshot?> ReadFileAsync(string path, Guid snapshotId, CancellationToken token)
    {
        if (!RegisteredNativeReplicaBaselineWorkspace.IsPhysical(path) || Directory.Exists(path))
            throw new InvalidDataException("The recovery projection path is not a local file.");
        if (!File.Exists(path))
            return null;
        if (!IsReadOnly(path))
            throw new InvalidDataException("The recovery projection is writable.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var saved = await JsonSerializer.DeserializeAsync(stream, Json.NativeRecoverySnapshot, token).ConfigureAwait(false);
        if (saved is not { Version: 1, Receipt: { SourceScope: { } scope } receipt } || receipt.SnapshotId != snapshotId || scope.LibraryId != library ||
            scope.AgreementId == Guid.Empty || scope.OperationId == Guid.Empty || scope.OriginInstanceId == Guid.Empty ||
            scope.OriginInstanceId == recipient || receipt.SourceNativeCatalogId != library || receipt.RecipientInstanceId != recipient ||
            receipt.AgreementRevision <= 0 || receipt.StartingCheckpoint < 0 || !NativeReplicaEnrollmentProtocol.IsScopeDigest(receipt.ScopeDigest) ||
            !NativeReplicaEnrollmentProtocol.IsScopeDigest(receipt.ManifestDigest) || saved.Tracks.IsDefault ||
            !string.Equals(receipt.ProjectionDigest, ProjectionDigest(saved.Tracks), StringComparison.Ordinal))
            throw new InvalidDataException("The recovery projection receipt does not match its payload or scope.");
        return saved;
    }

    private async Task<Outcome<TResult>> RunAsync<TResult>(Guid snapshotId, Func<string, Task<Outcome<TResult>>> handle, CancellationToken token)
    {
        if (snapshotId == Guid.Empty || library == Guid.Empty || recipient == Guid.Empty)
            return new Outcome<TResult>.Invalid([new("invalid-native-recovery-scope")]);
        var path = Path.Combine(root, recipient.ToString("N"), library.ToString("N"), $"{snapshotId:N}.snapshot.json");
        try
        {
            token.ThrowIfCancellationRequested();
            if (!RegisteredNativeReplicaBaselineWorkspace.IsPhysical(path))
                return new Outcome<TResult>.Invalid([new("native-recovery-path-unapproved")]);
            return await handle(path).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<TResult>.Cancelled(); }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            return new Outcome<TResult>.Conflict("native-recovery-projection-changed", null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new Outcome<TResult>.DependencyFailure("native-recovery-storage-unavailable", true);
        }
    }

    private static Outcome<NativeRecoverySnapshot> Replay(OpenNativeRecoverySnapshot command, NativeRecoverySnapshot existing)
    {
        var receipt = existing.Receipt;
        var terms = command.Reviewed.Terms;
        return receipt.SourceScope == new NativeReplicaOperationKey(terms.LibraryId, terms.AgreementId, terms.OperatorInstanceId, command.SourceSnapshotId) &&
            receipt.SourceNativeCatalogId == terms.SourceNativeCatalogId && receipt.RecipientInstanceId == terms.DesktopInstanceId &&
            receipt.AgreementRevision == command.Reviewed.AgreementRevision && string.Equals(receipt.ScopeDigest, command.Reviewed.ScopeDigest, StringComparison.Ordinal)
            ? new Outcome<NativeRecoverySnapshot>.Success(existing)
            : new Outcome<NativeRecoverySnapshot>.Conflict("native-recovery-operation-reused", null);
    }

    private static string ProjectionDigest(ImmutableArray<NativeRecoverySnapshotTrack> tracks) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(tracks, Json.ImmutableArrayNativeRecoverySnapshotTrack)));

    private static bool IsReadOnly(string path) => OperatingSystem.IsWindows() ? (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0
        : (File.GetUnixFileMode(path) & WriteBits) == 0;

    private static void MakeReadOnly(string path)
    {
        if (OperatingSystem.IsWindows())
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead);
    }

    private static void DeleteOwnedFile(string path)
    {
        if (!RegisteredNativeReplicaBaselineWorkspace.IsPhysical(path) || !File.Exists(path))
            return;
        if (OperatingSystem.IsWindows())
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }

    private static Outcome<NativeRecoverySnapshot> Forward(Outcome<NativeReplicaBaselineManifest> failure) => failure switch
    {
        Outcome<NativeReplicaBaselineManifest>.Invalid result => new Outcome<NativeRecoverySnapshot>.Invalid(result.Issues),
        Outcome<NativeReplicaBaselineManifest>.Conflict result => new Outcome<NativeRecoverySnapshot>.Conflict(result.Code, result.ActualRevision),
        Outcome<NativeReplicaBaselineManifest>.Cancelled => new Outcome<NativeRecoverySnapshot>.Cancelled(),
        Outcome<NativeReplicaBaselineManifest>.DependencyFailure result => new Outcome<NativeRecoverySnapshot>.DependencyFailure(result.Code, result.Retryable),
        _ => throw new InvalidOperationException("A successful manifest cannot be forwarded as a recovery failure.")
    };
}

/// <summary>Serializes the scoped file projection without reflection.</summary>
[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(NativeRecoverySnapshot))]
[JsonSerializable(typeof(ImmutableArray<NativeRecoverySnapshotTrack>), TypeInfoPropertyName = "ImmutableArrayNativeRecoverySnapshotTrack")]
internal sealed partial class NativeRecoverySnapshotJson : JsonSerializerContext;
