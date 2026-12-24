using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reads local native audio availability on the selected Library's existing store lane.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-native-pending-track proves scoped receipts and contained file length before showing downloaded audio.</remarks>
    internal (TrackAvailability Availability, string? FullPath) ReadDirectNativeMediaAvailability(DirectPeerCatalogTarget target,
        Guid trackId, string? nativeRelativePath)
    {
        if (!NativeReplicaMedia.IsSafeRelativePath(nativeRelativePath)) return (TrackAvailability.Unavailable, null);
        if (FindDirectNativeImportGeneration(target, trackId, nativeRelativePath) is { } generation)
            return generation.Receipt is { } imported && ReadImportGenerationPath(imported, verifyContent: false) is { } newPath
                ? (TrackAvailability.Downloaded, newPath)
                : (generation.Receipt is null ? generation.Availability : TrackAvailability.Unavailable, null);
        var receipt = FindDirectNativeMediaReceipt(target, trackId, nativeRelativePath);
        if (receipt is null) return (TrackAvailability.Pending, null);
        var path = VerifyNativeMediaPath(receipt);
        return path is not null ? (TrackAvailability.Downloaded, path) : (TrackAvailability.Unavailable, null);
    }

    /// <summary>Reads the exact locally retained regular-file receipt so playback can verify its full bytes.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment preserves accepted local media after revocation without reopening the revoked exchange.</remarks>
    internal Task<Outcome<DirectPeerReceivedAudio?>> ReadDirectNativeReceivedAudioAsync(DirectPeerCatalogTarget target, Guid trackId,
        string? nativeRelativePath, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectPeerReceivedAudio?>(_ =>
        new Outcome<DirectPeerReceivedAudio?>.Success(ReadExpectedDirectNativeAudio(target, trackId, nativeRelativePath)), token), token);

    /// <summary>Returns the accepted new generation when present and never reuses a superseded baseline receipt.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track does not make old audio playable during replacement convergence.</remarks>
    private DirectPeerReceivedAudio? ReadExpectedDirectNativeAudio(DirectPeerCatalogTarget target, Guid trackId, string? relativePath)
    {
        var generation = FindDirectNativeImportGeneration(target, trackId, relativePath);
        var receipt = generation is { } expected ? expected.Receipt : FindDirectNativeMediaReceipt(target, trackId, relativePath);
        return receipt is not null && VerifyNativeMediaPath(receipt) is not null ? receipt : null;
    }

    private static string? VerifyNativeMediaPath(DirectPeerReceivedAudio receipt)
    {
        try
        {
            using var path = DirectPeerAudioDestination.Open(receipt.Root, receipt.RelativePath, createDirectories: false);
            return path.HasExpectedLength(receipt.Content.Length) ? path.LocalPath : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { return null; }
    }

    private DirectPeerReceivedAudio? FindDirectNativeMediaReceipt(DirectPeerCatalogTarget target, Guid trackId, string? nativeRelativePath)
    {
        if (target.AgreementId == Guid.Empty || target.LocalCatalogId == Guid.Empty || trackId == Guid.Empty ||
            !NativeReplicaMedia.IsSafeRelativePath(nativeRelativePath)) return null;
        var receipt = NativeMediaFiles().FindById(AudioScopeKey(target.AgreementId, trackId));
        if (receipt is null || !receipt["NativeReplica"].IsDocument || !receipt["NativeReplica"]["Scope"].IsDocument ||
            !string.Equals(receipt["LocalPathKey"].AsString, nativeRelativePath, StringComparison.Ordinal)) return null;
        var data = receipt["NativeReplica"].AsDocument;
        var scopeRow = data["Scope"].AsDocument;
        var request = ReadNativeMediaRequest(scopeRow);
        var scope = request.Scope;
        var key = scope.Baseline;
        if (key.AgreementId != target.AgreementId || scope.LocalCatalogId != target.LocalCatalogId || !MediaTrackOwned(scope, trackId) ||
            ReadNativeMediaOwner(scope.LocalCatalogId, key.LibraryId) is not { } binding ||
            database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device") is not { } identity ||
            ReadNativeMediaPublication(request, ReadDirectIdentity(identity).Identity.InstanceId) is not { } publication ||
            publication["ProfileId"].AsGuid != binding.ProfileId || AudioRoots().FindById(receipt["ReceivingRootId"].AsGuid) is not { } rootRow)
            return null;
        var root = ReadAudioRoot(rootRow);
        if (!SameAudioRoot(root.AbsolutePath, binding.MusicRoot)) return null;

        var file = new DirectNativeMediaFileRequest(request, scopeRow["MediaManifestDigest"].AsString, data["FileId"].AsGuid);
        var transfer = NativeMediaTransfers().FindById(AudioScopeKey(target.AgreementId, NativeMediaTransferId(file)));
        if (transfer is null || !NativeMediaTransferMatches(transfer, file, new NativeMediaGrant(root.AbsolutePath, root.Id)) ||
            !string.Equals(transfer["State"].AsString, "Available", StringComparison.Ordinal)) return null;
        var content = ReadNativeMediaFile(transfer);
        return content.StableItemIds.Contains(trackId) && string.Equals(content.RelativePath, nativeRelativePath, StringComparison.Ordinal) &&
            content.Length > 0 && IsNativeDigest(content.Sha256) && receipt.Equals(NativeMediaFileReceipt(file, transfer, content, trackId))
            ? new DirectPeerReceivedAudio(root.AbsolutePath, content.RelativePath, new(content.Length, content.Sha256), RecordHistory: true) : null;
    }
}
