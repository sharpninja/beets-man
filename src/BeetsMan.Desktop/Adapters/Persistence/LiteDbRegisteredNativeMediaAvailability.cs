using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Projects receipt-backed local audio separately from the already activated Registered Host metadata catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-native-pending-track and ac-mutual-enrollment retain verified local audio after revocation.</remarks>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track uses the import generation only for a Registered catalog and preserves ordinary standalone file resolution.</remarks>
    internal (TrackAvailability Availability, string? FullPath)? ReadRegisteredNativeMediaAvailability(NativeLibraryBinding binding,
        Guid track, string? path, bool verifyContent)
    {
        var selected = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindOne(Query.And(
            Query.EQ("LocalCatalogId", binding.LocalCatalogId), Query.EQ("Transport", nameof(NativeApplyRoute.RegisteredHost))));
        if (selected is null)
            return null;
        if (ReadNativeImportGenerationAvailability(binding, track, path, verifyContent) is { } imported)
            return imported;
        if (!NativeReplicaMedia.IsSafeRelativePath(path))
            return (TrackAvailability.Unavailable, null);
        var receipt = ReadRegisteredNativeAudioReceipt(binding, selected, track, path!);
        if (receipt is null)
            return (TrackAvailability.Pending, null);
        try
        {
            using var destination = DirectPeerAudioDestination.Open(receipt.Root, receipt.RelativePath, createDirectories: false);
            var matches = verifyContent
                ? destination.CheckExisting(receipt.Content) == DirectPeerAudioStatus.Existing
                : destination.HasExpectedLength(receipt.Content.Length);
            return matches ? (TrackAvailability.Downloaded, destination.LocalPath) : (TrackAvailability.Unavailable, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (TrackAvailability.Unavailable, null);
        }
    }

    private DirectPeerReceivedAudio? ReadRegisteredNativeAudioReceipt(NativeLibraryBinding binding, BsonDocument selected, Guid track, string path)
    {
        if ((!RegisteredRevocationText(selected, "State", "Active") && !RegisteredRevocationText(selected, "State", "Revoked")) ||
            !selected["_id"].IsDocument || !NativeBaselineGuid(selected["_id"]["LibraryId"], binding.LibraryId) ||
            !selected["_id"]["AgreementId"].IsGuid || !selected["PeerInstanceId"].IsGuid || !selected["ApprovalRevision"].IsInt64)
            return null;
        var receipt = database.GetCollection<BsonDocument>(RegisteredAudioFiles).FindById(RegisteredAudioFileKey(binding.LibraryId,
            binding.LocalCatalogId, track));
        if (receipt is null || !receipt["Owner"].IsDocument || !receipt["FileId"].IsGuid || !receipt["ReceivingRootId"].IsGuid ||
            !receipt["ManifestDigest"].IsString || !IsNativeDigest(receipt["ManifestDigest"].AsString) ||
            !receipt["Length"].IsInt64 || receipt["Length"].AsInt64 <= 0 ||
            !receipt["Sha256"].IsString || !IsNativeDigest(receipt["Sha256"].AsString) ||
            !RegisteredRevocationText(receipt, "RelativePath", path))
            return null;
        var owner = receipt["Owner"].AsDocument;
        var agreement = selected["_id"]["AgreementId"].AsGuid;
        if (!NativeBaselineGuid(owner["LibraryId"], binding.LibraryId) || !NativeBaselineGuid(owner["LocalCatalogId"], binding.LocalCatalogId) ||
            !NativeBaselineGuid(owner["AgreementId"], agreement) || !owner["SnapshotId"].IsGuid || !owner["DesktopInstanceId"].IsGuid)
            return null;
        var snapshot = owner["SnapshotId"].AsGuid;
        var instance = owner["DesktopInstanceId"].AsGuid;
        var source = selected["PeerInstanceId"].AsGuid;

        var admission = database.GetCollection<BsonDocument>(RegisteredAudioAdmissions).FindById(owner);
        if (admission is null || !admission["Version"].IsInt32 || admission["Version"].AsInt32 != 1 ||
            !NativeBaselineGuid(admission["SourceInstanceId"], source) || !admission["AgreementRevision"].IsInt64 ||
            selected["ApprovalRevision"].AsInt64 - (RegisteredRevocationText(selected, "State", "Revoked") ? 1 : 0) != admission["AgreementRevision"].AsInt64 ||
            !selected["ApprovedScopeDigest"].IsString || !RegisteredRevocationText(admission, "ScopeDigest", selected["ApprovedScopeDigest"].AsString) ||
            !RegisteredRevocationText(admission, "ManifestDigest", receipt["ManifestDigest"].AsString) ||
            !NativeBaselineGuid(admission["ReceivingRootId"], receipt["ReceivingRootId"].AsGuid) ||
            !admission["SourceManifestDigest"].IsString || !admission["MetadataApprovalDigest"].IsString ||
            !admission["MusicRoot"].IsString || !SameAudioRoot(admission["MusicRoot"].AsString, binding.MusicRoot))
            return null;
        var baseline = PendingRecords().FindById(OperationId(new(instance, snapshot)));
        if (!RegisteredLocalMediaMatchesBaseline(baseline, admission, binding, agreement, snapshot, instance, source))
            return null;
        var scope = new NativeReplicaMediaScope(new(binding.LibraryId, agreement, source, snapshot), binding.LocalCatalogId,
            admission["SourceManifestDigest"].AsString, admission["MetadataApprovalDigest"].AsString);
        if (!MediaTrackOwned(scope, track) || receipt["FileId"].AsGuid != NativeReplicaMedia.FileId(scope, path) ||
            AudioRoots().FindById(receipt["ReceivingRootId"].AsGuid) is not { } rootRow ||
            !SameAudioRoot(ReadAudioRoot(rootRow).AbsolutePath, binding.MusicRoot))
            return null;

        var transfer = database.GetCollection<BsonDocument>(RegisteredAudioTransfers).FindById(RegisteredAudioTransferKey(owner, receipt["FileId"].AsGuid));
        if (transfer is null || !RegisteredRevocationText(transfer, "State", "Available") || !transfer["Identity"].IsDocument)
            return null;
        var identity = transfer["Identity"].AsDocument;
        if (!identity["Owner"].IsDocument || !identity["Owner"].AsDocument.Equals(owner) ||
            !NativeBaselineGuid(identity["FileId"], receipt["FileId"].AsGuid) ||
            !RegisteredRevocationText(identity, "ManifestDigest", receipt["ManifestDigest"].AsString) ||
            !RegisteredRevocationText(identity, "RelativePath", path) || !RegisteredRevocationText(identity, "Sha256", receipt["Sha256"].AsString) ||
            !identity["Length"].IsInt64 || identity["Length"].AsInt64 != receipt["Length"].AsInt64 ||
            !identity["StableItemIds"].IsArray || !identity["StableItemIds"].AsArray.Any(item => NativeBaselineGuid(item, track)))
            return null;
        return new(binding.MusicRoot, path, new(receipt["Length"].AsInt64, receipt["Sha256"].AsString), RecordHistory: true);
    }

    private static bool RegisteredLocalMediaMatchesBaseline(BsonDocument? baseline, BsonDocument admission, NativeLibraryBinding binding,
        Guid agreement, Guid snapshot, Guid instance, Guid source)
    {
        if (baseline is null || !RegisteredRevocationText(baseline, "CommandType", RegisteredNativeBaselineCommand) ||
            !RegisteredRevocationText(baseline, "State", "Accepted") || !RegisteredRevocationText(baseline, "IntentDigest", admission["ScopeDigest"].AsString) ||
            !NativeBaselineGuid(baseline["LibraryId"], binding.LibraryId) || !NativeBaselineGuid(baseline["AgreementId"], agreement) ||
            !NativeBaselineGuid(baseline["OriginInstanceId"], instance) || !NativeBaselineGuid(baseline["OperationId"], snapshot) ||
            !baseline["Payload"].IsDocument || !baseline["BaselineReceipt"].IsDocument)
            return false;
        var payload = baseline["Payload"].AsDocument;
        var receipt = baseline["BaselineReceipt"].AsDocument;
        return payload["Version"].IsInt32 && payload["Version"].AsInt32 == 1 &&
            NativeBaselineGuid(payload["LocalCatalogId"], binding.LocalCatalogId) && NativeBaselineGuid(payload["SourceInstanceId"], source) &&
            NativeBaselineGuid(payload["ReceivingRootId"], admission["ReceivingRootId"].AsGuid) &&
            payload["AgreementRevision"].IsInt64 && payload["AgreementRevision"].AsInt64 == admission["AgreementRevision"].AsInt64 &&
            receipt["Version"].IsInt32 && receipt["Version"].AsInt32 == 1 &&
            RegisteredRevocationText(receipt, "ManifestDigest", admission["SourceManifestDigest"].AsString) &&
            RegisteredRevocationText(receipt, "ApprovalDigest", admission["MetadataApprovalDigest"].AsString);
    }
}
