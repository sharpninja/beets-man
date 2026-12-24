using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Describes independently approved audio or opens its exact authorized receiver stage.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume reuses scoped file handles, prefix verification and no-replacement publication from Direct Sync.</remarks>
internal static class NativeReplicaMediaOwner
{
    private static readonly Guid OwnerNamespace = new("ddfc6898-0ee0-4326-ba37-fa7cda360cad");
    private static readonly Guid BytesNamespace = new("1517eec2-20c5-498d-be31-d05f47bc0604");

    /// <summary>Reads every native item member's exact approved source file without creating any local state.</summary>
    /// <remarks>The caller must admit the exact baseline and authenticate the source root before invoking the file owner.</remarks>
    internal static async Task<NativeApprovedReplicaMedia> CaptureManifestAsync(string approvedRoot, NativeApprovedReplicaBaseline baseline,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (baseline.Intent is not { Version: 1, Records: { } records } || records.Any(entry => entry?.Record is null) ||
            !string.Equals(NativeReplicaProvisioning.ComputeDigest(baseline.Intent), baseline.ApprovedIntentDigest, StringComparison.Ordinal))
            throw new InvalidDataException("The approved metadata baseline is invalid.");

        var approval = await CaptureManifestAsync(approvedRoot, NativeReplicaMedia.ScopeFor(baseline), records, token).ConfigureAwait(false);
        return NativeReplicaMedia.MatchesBaseline(approval, baseline) ? approval :
            throw new InvalidDataException("The approved native item membership is incomplete or has conflicting paths.");
    }

    /// <summary>Describes the authenticated source's pinned baseline rows without acquiring any receiver-local filesystem paths.</summary>
    /// <remarks>The source resolves these exact rows from its authorized source-manifest digest. Its receiver later verifies the full target approval.</remarks>
    internal static async Task<NativeApprovedReplicaMedia> CaptureManifestAsync(string approvedRoot, NativeReplicaMediaScope scope,
        IReadOnlyList<NativeReplicaBaselineEntry> records, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (records.Any(entry => entry?.Record is null)) throw new InvalidDataException("A pinned native source row is missing.");
        var files = new List<NativeReplicaMediaFile>();
        var groups = records.Where(entry => entry.Record.Kind == NativeEntityKind.Item && entry.Record.RelativeAudioPath is not null)
            .GroupBy(entry => entry.Record.RelativeAudioPath!, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            using var source = DirectPeerAudioDestination.Open(approvedRoot, group.Key, createDirectories: false);
            using var file = source.OpenExisting() ?? throw new FileNotFoundException("An approved source audio file is unavailable.");
            var length = file.Length;
            if (length <= 0) throw new InvalidDataException("An approved source audio file is empty.");
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            if (file.Length != length || file.Position != length)
                throw new InvalidDataException("An approved source audio file changed while being described.");
            files.Add(new NativeReplicaMediaFile(NativeReplicaMedia.FileId(scope, group.Key), group.Key, length, digest,
                group.Select(entry => entry.StableEntityId).Order().ToArray()));
        }
        var manifest = new NativeReplicaMediaManifest(1, scope, files.ToArray());
        var approval = new NativeApprovedReplicaMedia(manifest, NativeReplicaMedia.ComputeDigest(manifest));
        return NativeReplicaMedia.IsApproved(approval) ? approval :
            throw new InvalidDataException("The approved native item membership is incomplete or has conflicting paths.");
    }

    /// <summary>Opens the exact approved source file read-only and pins its original bytes for bounded range delivery.</summary>
    /// <remarks>The authenticated caller rechecks current agreement authority for every requested range.</remarks>
    internal static Task<NativeReplicaMediaSource> OpenSourceAsync(string approvedRoot, NativeApprovedReplicaMedia approval, Guid fileId,
        CancellationToken token)
    {
        var source = Bind(approval, fileId);
        return NativeReplicaMediaSource.OpenAsync(approvedRoot, source.Key, source.File, token);
    }

    /// <summary>Checks for matching resident bytes without creating a directory, owner or checkpoint.</summary>
    internal static NativeReplicaMediaReadback Preview(string approvedRoot, NativeApprovedReplicaMedia approval, Guid fileId)
    {
        var (key, file) = Bind(approval, fileId);
        return Preview(approvedRoot, key, file);
    }

    /// <summary>Admits an occupied import destination only while the previously verified generation still owns it.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume preserves unrelated resident audio during exact replacement.</remarks>
    internal static NativeReplicaMediaReadback PreviewImported(string approvedRoot, NativeApprovedReplicaMedia approval, Guid fileId,
        NativeImportMediaDestination admitted)
    {
        var (key, file) = Bind(approval, fileId);
        return PreviewImported(approvedRoot, key, file, admitted);
    }

    /// <summary>Opens a private stage for this imported generation without replacing the retained baseline stage.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume lets a newer committed file resume beside older verified prefixes.</remarks>
    internal static Task<NativeReplicaMediaStageAdmission> OpenImportedStageAsync(string approvedRoot, NativeApprovedReplicaMedia approval,
        NativeReplicaMediaCheckpoint checkpoint, NativeImportMediaDestination destination, CancellationToken token)
    {
        var (key, file) = Bind(approval, checkpoint.File.FileId);
        return OpenStageAsync(approvedRoot, key, file, checkpoint, token, destination);
    }

    /// <summary>Claims the exact receiver path and independently verifies its durable prefix before opening a resume session.</summary>
    /// <remarks>The caller supplies an approved root and an authoritative checkpoint from the currently admitted file.</remarks>
    internal static async Task<NativeReplicaMediaStageAdmission> OpenStageAsync(string approvedRoot, NativeApprovedReplicaMedia approval,
        NativeReplicaMediaCheckpoint checkpoint, CancellationToken token)
    {
        var (key, file) = Bind(approval, checkpoint.File.FileId);
        return await OpenStageAsync(approvedRoot, key, file, checkpoint, token).ConfigureAwait(false);
    }

    /// <summary>Opens a receiver file already validated by its immutable admission and checked in the owning store.</summary>
    internal static async Task<NativeReplicaMediaStageAdmission> OpenStageAsync(string approvedRoot, NativeReplicaMediaFileKey key,
        NativeReplicaMediaFile file, NativeReplicaMediaCheckpoint checkpoint, CancellationToken token, NativeImportMediaDestination? imported = null)
    {
        token.ThrowIfCancellationRequested();
        if (file.FileId != key.FileId || checkpoint.File != key || checkpoint.VerifiedBytes < 0 || checkpoint.VerifiedBytes > file.Length ||
            !NativeReplicaMedia.IsDigest(checkpoint.PrefixSha256) || checkpoint.VerifiedBytes == 0 && checkpoint != NativeReplicaMedia.Start(key) ||
            checkpoint.VerifiedBytes == file.Length && !string.Equals(checkpoint.PrefixSha256, file.Sha256, StringComparison.Ordinal))
            return new(new NativeReplicaMediaReadback(key, NativeReplicaMediaStatus.Invalid, 0, null, "native-media-checkpoint-invalid"));

        var existing = imported is null ? Preview(approvedRoot, key, file) : PreviewImported(approvedRoot, key, file, imported);
        if (existing.Status != NativeReplicaMediaStatus.Missing) return new(existing);

        try { return await ClaimStageAsync(approvedRoot, key, file, checkpoint, token, imported).ConfigureAwait(false); }
        catch (InvalidDataException)
        { return new(new NativeReplicaMediaReadback(key, NativeReplicaMediaStatus.Invalid, 0, null, "native-media-stage-invalid")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new(new NativeReplicaMediaReadback(key, NativeReplicaMediaStatus.Unavailable, 0, null, "native-media-stage-unavailable")); }
    }

    /// <summary>Claims a private filesystem slot before opening the audio bytes.</summary>
    private static async Task<NativeReplicaMediaStageAdmission> ClaimStageAsync(string approvedRoot, NativeReplicaMediaFileKey key,
        NativeReplicaMediaFile file, NativeReplicaMediaCheckpoint checkpoint, CancellationToken token, NativeImportMediaDestination? imported)
    {
        var slot = imported is null ? PathSlot(file.RelativePath) : file.FileId;
        using var ownership = DirectPeerAudioDestination.OpenStaging(approvedRoot, OwnerNamespace, slot);
        using var bytes = DirectPeerAudioDestination.OpenStaging(approvedRoot, BytesNamespace, slot);
        var marker = Ownership(key);
        var markerContent = new DirectPeerAudioContent(marker.Length, Convert.ToHexString(SHA256.HashData(marker)));
        var status = ownership.CheckExisting(markerContent);
        if (status == DirectPeerAudioStatus.Staging)
        {
            if (checkpoint.VerifiedBytes != 0)
                return new(new NativeReplicaMediaReadback(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-stage-owner-missing"));
            using var foreign = bytes.OpenExisting();
            if (foreign is not null)
                return new(new NativeReplicaMediaReadback(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-stage-owner-missing"));
            using var expected = new MemoryStream(marker, writable: false);
            status = ownership.Publish(expected, markerContent);
        }
        if (status is not (DirectPeerAudioStatus.Available or DirectPeerAudioStatus.Existing))
            return new(new NativeReplicaMediaReadback(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-stage-owner-conflict"));

        var staging = bytes.OpenStagingStream();
        try
        {
            var stage = await DirectPeerAudioStage.OpenAsync(staging, Content(file), new(checkpoint.VerifiedBytes, checkpoint.PrefixSha256), token)
                .ConfigureAwait(false);
            return new(new NativeReplicaMediaReadback(key, NativeReplicaMediaStatus.Partial, checkpoint.VerifiedBytes, checkpoint.PrefixSha256),
                new NativeReplicaMediaStage(approvedRoot, key, file, staging, stage, slot, imported?.Previous));
        }
        catch (InvalidDataException)
        {
            staging.Dispose();
            return new(new NativeReplicaMediaReadback(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-prefix-conflict"));
        }
        catch { staging.Dispose(); throw; }
    }

    /// <summary>Confirms that publication still uses the exact root slot admitted before bytes were received.</summary>
    internal static bool OwnsStage(string approvedRoot, string relativePath, NativeReplicaMediaFileKey key) =>
        OwnsStage(approvedRoot, PathSlot(relativePath), key);

    /// <summary>Verifies the exact marker in the selected baseline or import slot.</summary>
    internal static bool OwnsStage(string approvedRoot, Guid slot, NativeReplicaMediaFileKey key)
    {
        using var owner = DirectPeerAudioDestination.OpenStaging(approvedRoot, OwnerNamespace, slot, createDirectories: false);
        var marker = Ownership(key);
        return owner.CheckExisting(new DirectPeerAudioContent(marker.Length, Convert.ToHexString(SHA256.HashData(marker)))) == DirectPeerAudioStatus.Existing;
    }

    /// <summary>Uses the protected replacement owner only after a full readback of the scoped predecessor.</summary>
    private static NativeReplicaMediaReadback PreviewImported(string root, NativeReplicaMediaFileKey key, NativeReplicaMediaFile file,
        NativeImportMediaDestination imported)
    {
        var current = Preview(root, key, file);
        if (current.Status != NativeReplicaMediaStatus.Conflict || imported.Previous is not { } before ||
            !string.Equals(before.RelativePath, file.RelativePath, StringComparison.Ordinal))
            return current;
        try
        {
            using var destination = DirectPeerAudioDestination.Open(root, file.RelativePath, createDirectories: false);
            using var existing = destination.OpenExisting();
            if (existing is null)
                return new(key, NativeReplicaMediaStatus.Missing, 0, null);
            var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(existing);
            return existing.Length == before.Size && string.Equals(identity.Identity, before.FileIdentity, StringComparison.Ordinal) &&
                string.Equals(Convert.ToHexString(SHA256.HashData(existing)), before.Sha256, StringComparison.Ordinal) &&
                identity == DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(existing)
                ? new(key, NativeReplicaMediaStatus.Missing, 0, null) : current;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return current;
        }
    }

    /// <summary>Releases the guarded predecessor only after the new playback generation has been durably acknowledged.</summary>
    internal static Task<Outcome<bool>> CompleteImportedAsync(string root, NativeReplicaMediaFileKey key, NativeReplicaMediaFile file,
        NativeImportAudioStamp predecessor, CancellationToken token) =>
        new NativeImportReplacementFileOwner().CompleteAsync(ImportReplacement(root, key, file, predecessor), token);

    /// <summary>Opens the same destination and privately named candidate that belong to this exact applied import.</summary>
    internal static NativeImportFileReplacement ImportReplacement(string root, NativeReplicaMediaFileKey key, NativeReplicaMediaFile file,
        NativeImportAudioStamp predecessor)
    {
        var name = file.RelativePath.LastIndexOf('/');
        var folder = name < 0 ? string.Empty : file.RelativePath[..(name + 1)];
        return new(key.Scope.Baseline.LibraryId, key.Scope.LocalCatalogId, key.Scope.Baseline.OperationId, file.FileId, root,
            predecessor, $"{folder}.beetsman-replica-{file.FileId:N}.candidate", file.Length, file.Sha256);
    }

    internal static DirectPeerAudioContent Content(NativeReplicaMediaFile file) => new(file.Length, file.Sha256);

    /// <summary>Rechecks a file identity supplied by an already acquired verified owning store lease.</summary>
    internal static NativeReplicaMediaReadback Preview(string approvedRoot, NativeReplicaMediaFileKey key, NativeReplicaMediaFile file)
    {
        if (!Path.IsPathFullyQualified(approvedRoot) || !Directory.Exists(approvedRoot))
            return new(key, NativeReplicaMediaStatus.Unavailable, 0, null, "native-media-root-unavailable");
        try
        {
            using var destination = DirectPeerAudioDestination.Open(approvedRoot, file.RelativePath, createDirectories: false);
            return destination.CheckExisting(Content(file)) switch
            {
                DirectPeerAudioStatus.Existing => new(key, NativeReplicaMediaStatus.Reused, file.Length, file.Sha256),
                DirectPeerAudioStatus.DestinationConflict => new(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-destination-conflict"),
                _ => new(key, NativeReplicaMediaStatus.Missing, 0, null)
            };
        }
        catch (DirectoryNotFoundException) { return new(key, NativeReplicaMediaStatus.Missing, 0, null); }
        catch (InvalidDataException) { return new(key, NativeReplicaMediaStatus.Invalid, 0, null, "native-media-destination-invalid"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new(key, NativeReplicaMediaStatus.Unavailable, 0, null, "native-media-destination-unavailable"); }
    }

    private static (NativeReplicaMediaFileKey Key, NativeReplicaMediaFile File) Bind(NativeApprovedReplicaMedia approval, Guid id)
    {
        if (!NativeReplicaMedia.IsApproved(approval) || approval.Manifest.Files.FirstOrDefault(file => file.FileId == id) is not { } file)
            throw new InvalidDataException("The requested file is outside the approved replica media manifest.");
        return (new NativeReplicaMediaFileKey(approval.Manifest.Scope, approval.ApprovedManifestDigest, id), file);
    }

    private static byte[] Ownership(NativeReplicaMediaFileKey key) =>
        JsonSerializer.SerializeToUtf8Bytes(key, NativeReplicaMediaJson.Default.NativeReplicaMediaFileKey);

    private static Guid PathSlot(string path) => new(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())).AsSpan(0, 16), bigEndian: true);
}

/// <summary>Distinguishes one import generation from a baseline transfer and retains its exact replaceable local predecessor.</summary>
internal sealed record NativeImportMediaDestination(NativeImportAudioStamp? Previous);
