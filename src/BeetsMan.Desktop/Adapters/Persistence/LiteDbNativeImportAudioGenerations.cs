using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeImportAudioGenerationCommand = "NativeImportAudioGeneration";
    private const string LocalImportAudio = "Local";
    private const string DirectImportAudio = "Direct";
    private const string RegisteredImportAudio = "Registered";

    /// <summary>Pins the expected audio in the same local transaction as the independently applied Item.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track supersedes a same-path receipt as soon as the exact metadata is active.</remarks>
    private string? RecordNativeImportAudioGeneration(NativeLibraryBinding binding, NativeApplyIntent item, NativeImportedMedia media,
        string route, long position)
    {
        var operation = item.Key;
        if (binding.LibraryId != operation.LibraryId || binding.LocalCatalogId != item.LocalCatalogId || !media.Matches(item) ||
            (route == LocalImportAudio ? position != 0 : route is not (DirectImportAudio or RegisteredImportAudio) || position <= 0))
            return "native-import-audio-generation-invalid";
        var id = NativeImportAudioGenerationId(binding.LocalCatalogId, operation.LibraryId, item.StableEntityId);
        var state = route == LocalImportAudio ? "Available" : "Pending";
        var prior = route == LocalImportAudio ? null : CaptureNativeImportPredecessor(binding, item, media, route,
            PendingRecords().FindById(id));
        var saved = new BsonDocument
        {
            ["_id"] = id, ["CommandType"] = NativeImportAudioGenerationCommand, ["State"] = state,
            ["LibraryId"] = binding.LibraryId, ["LocalCatalogId"] = binding.LocalCatalogId, ["StableEntityId"] = item.StableEntityId,
            ["AgreementId"] = operation.AgreementId, ["OriginInstanceId"] = operation.OriginInstanceId, ["OperationId"] = operation.OperationId,
            ["Route"] = route, ["Position"] = position, ["MusicRoot"] = binding.MusicRoot, ["Media"] = WriteNativeImportedMedia(media)
        };
        if (prior is not null)
            saved["Predecessor"] = new BsonDocument
            {
                ["Path"] = prior.RelativePath, ["Length"] = prior.Size, ["Sha256"] = prior.Sha256, ["FileIdentity"] = prior.FileIdentity
            };
        PendingRecords().Upsert(saved);
        return null;
    }

    /// <summary>Independently observes the contained prior file and preserves its exact generation across coalesced replacements.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume protects any competing local bytes during audio reconciliation.</remarks>
    private NativeImportAudioStamp? CaptureNativeImportPredecessor(NativeLibraryBinding binding, NativeApplyIntent item,
        NativeImportedMedia incoming, string route, BsonDocument? retained)
    {
        if (incoming.PreviousSha256 is not { } expected)
            return null;
        try
        {
            using var destination = DirectPeerAudioDestination.Open(binding.MusicRoot, incoming.RelativePath, createDirectories: false);
            using var actual = destination.OpenExisting();
            if (actual is null || actual.Length <= 0)
                return null;
            var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(actual);
            var length = actual.Length;
            var digest = Convert.ToHexString(SHA256.HashData(actual));
            if (actual.Length != length || identity != DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(actual))
                return null;
            var previouslyAvailable = ReadNativeImportGeneration(binding, item.StableEntityId, incoming.RelativePath)?.Receipt ??
                ReadNativeImportBaselinePredecessor(binding, item, incoming.RelativePath, route);
            if (previouslyAvailable is not null && previouslyAvailable.Content.Length == length &&
                string.Equals(previouslyAvailable.Content.Digest, digest, StringComparison.Ordinal) &&
                string.Equals(digest, expected, StringComparison.Ordinal))
                return new(incoming.RelativePath, length, digest, identity.Identity);
            if (retained is not null && ReadNativeImportedMedia(retained["Media"]) is { } previous &&
                string.Equals(previous.RelativePath, incoming.RelativePath, StringComparison.Ordinal) &&
                string.Equals(previous.Sha256, expected, StringComparison.Ordinal) && ReadNativeImportPredecessor(retained) is { } owned &&
                owned.Size == length && string.Equals(owned.Sha256, digest, StringComparison.Ordinal) &&
                string.Equals(owned.FileIdentity, identity.Identity, StringComparison.Ordinal))
                return owned;
            return null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Reads only a scope-owned verified baseline receipt for the same stable Item and file path.</summary>
    private DirectPeerReceivedAudio? ReadNativeImportBaselinePredecessor(NativeLibraryBinding binding, NativeApplyIntent item,
        string path, string route)
    {
        if (string.Equals(route, DirectImportAudio, StringComparison.Ordinal))
            return FindDirectNativeMediaReceipt(new(item.Key.AgreementId, binding.LocalCatalogId), item.StableEntityId, path);
        var registered = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(
            NativeReplicaEnrollmentId(binding.LibraryId, item.Key.AgreementId));
        return registered is not null && registered["Transport"].IsString &&
            string.Equals(registered["Transport"].AsString, nameof(NativeApplyRoute.RegisteredHost), StringComparison.Ordinal)
            ? ReadRegisteredNativeAudioReceipt(binding, registered, item.StableEntityId, path) : null;
    }

    /// <summary>Reopens a safely pinned physical predecessor for this exact operation.</summary>
    private static NativeImportAudioStamp? ReadNativeImportPredecessor(BsonDocument generation)
    {
        var record = generation["Predecessor"];
        return record.IsDocument && record["Path"].IsString && NativeReplicaMedia.IsSafeRelativePath(record["Path"].AsString) &&
            record["Length"].IsInt64 && record["Length"].AsInt64 > 0 && record["Sha256"].IsString && IsNativeDigest(record["Sha256"].AsString) &&
            record["FileIdentity"].IsString && !string.IsNullOrEmpty(record["FileIdentity"].AsString)
            ? new(record["Path"].AsString, record["Length"].AsInt64, record["Sha256"].AsString, record["FileIdentity"].AsString) : null;
    }

    /// <summary>Discards the current generation pointer on an accepted physical path change or catalog removal.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains same-path generations through catalog-only edits and preserves the original journal.</remarks>
    private void ClearNativeImportAudioGeneration(NativeApplyIntent item)
    {
        if (item.TargetKind == NativeEntityKind.Item && item.Before is { } before &&
            !string.Equals(before.RelativeAudioPath, item.Accepted?.RelativeAudioPath, StringComparison.Ordinal))
            PendingRecords().Delete(NativeImportAudioGenerationId(item.LocalCatalogId, item.Key.LibraryId, item.StableEntityId));
    }

    /// <summary>Exposes the currently expected generation without falling back to an older recording at that path.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track treats only the current verified content as available.</remarks>
    internal (TrackAvailability Availability, string? FullPath)? ReadNativeImportGenerationAvailability(NativeLibraryBinding binding,
        Guid item, string? path, bool verifyContent)
    {
        var generation = ReadNativeImportGeneration(binding, item, path);
        if (generation is not { } current)
            return null;
        if (current.Receipt is not { } receipt)
            return (current.Availability, null);
        return ReadImportGenerationPath(receipt, verifyContent) is { } localPath
            ? (TrackAvailability.Downloaded, localPath) : (TrackAvailability.Unavailable, null);
    }

    /// <summary>Resolves playback using the current imported file proof or reports that the selected Item still needs its new bytes.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track rejects the receiver's baseline receipt for a changed same-path generation.</remarks>
    internal Task<Outcome<(bool HasGeneration, DirectPeerReceivedAudio? Receipt)>> ReadDirectNativeImportGenerationAsync(
        DirectPeerCatalogTarget target, Guid item, string? path, CancellationToken token) => OnLaneAsync(() =>
        {
            var current = FindDirectNativeImportGeneration(target, item, path);
            return new Outcome<(bool, DirectPeerReceivedAudio?)>.Success((current.HasValue, current?.Receipt));
        }, token);

    /// <summary>Reads the generation under the exact enrolled local catalog, including retained media after revocation.</summary>
    private (TrackAvailability Availability, DirectPeerReceivedAudio? Receipt)? FindDirectNativeImportGeneration(
        DirectPeerCatalogTarget target, Guid item, string? path)
    {
        var bindingRow = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LocalCatalogId", target.LocalCatalogId));
        if (bindingRow is null || ReadNativeBinding(bindingRow) is not { } binding || binding.LocalCatalogId != target.LocalCatalogId)
            return null;
        var enrollment = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(
            NativeReplicaEnrollmentId(binding.LibraryId, target.AgreementId));
        return enrollment is not null && enrollment["LocalCatalogId"].IsGuid &&
            enrollment["LocalCatalogId"].AsGuid == binding.LocalCatalogId && enrollment["Transport"].IsString &&
            string.Equals(enrollment["Transport"].AsString, DirectImportAudio, StringComparison.Ordinal) &&
            enrollment["State"].IsString && enrollment["State"].AsString is "Active" or "Revoked"
            ? ReadNativeImportGeneration(binding, item, path) : null;
    }

    /// <summary>Reads the current scoped generation and recognizes only its completed native audio receipt.</summary>
    private (TrackAvailability Availability, DirectPeerReceivedAudio? Receipt)? ReadNativeImportGeneration(NativeLibraryBinding binding,
        Guid item, string? path)
    {
        var row = PendingRecords().FindById(NativeImportAudioGenerationId(binding.LocalCatalogId, binding.LibraryId, item));
        if (row is null)
            return null;
        if (!row["CommandType"].IsString || !string.Equals(row["CommandType"].AsString, NativeImportAudioGenerationCommand, StringComparison.Ordinal) ||
            !NativeBaselineGuid(row["LibraryId"], binding.LibraryId) || !NativeBaselineGuid(row["LocalCatalogId"], binding.LocalCatalogId) ||
            !NativeBaselineGuid(row["StableEntityId"], item) || !row["MusicRoot"].IsString ||
            !SameAudioRoot(row["MusicRoot"].AsString, binding.MusicRoot) || ReadNativeImportedMedia(row["Media"]) is not { } media ||
            !row["State"].IsString)
            return (TrackAvailability.Unavailable, null);
        if (!string.Equals(media.RelativePath, path, StringComparison.Ordinal))
            return null;
        return row["State"].AsString switch
        {
            "Available" => (TrackAvailability.Downloaded,
                new DirectPeerReceivedAudio(binding.MusicRoot, media.RelativePath, new(media.Length, media.Sha256), RecordHistory: true)),
            "Pending" => (TrackAvailability.Pending, null),
            _ => (TrackAvailability.Unavailable, null)
        };
    }

    /// <summary>Independently verifies the currently expected content at playback or its length in the grid.</summary>
    private static string? ReadImportGenerationPath(DirectPeerReceivedAudio receipt, bool verifyContent)
    {
        try
        {
            using var destination = DirectPeerAudioDestination.Open(receipt.Root, receipt.RelativePath, createDirectories: false);
            return (verifyContent ? destination.CheckExisting(receipt.Content) == DirectPeerAudioStatus.Existing :
                destination.HasExpectedLength(receipt.Content.Length)) ? destination.LocalPath : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Writes the same explicit durable file facts for the generation and its author's outbox.</summary>
    private static BsonDocument WriteNativeImportedMedia(NativeImportedMedia media) => new()
    {
        ["RelativePath"] = media.RelativePath, ["Length"] = media.Length, ["Sha256"] = media.Sha256,
        ["PreviousSha256"] = media.PreviousSha256 is { } previous ? new BsonValue(previous) : BsonValue.Null
    };

    /// <summary>Rejects corrupt, unsafe or incomplete file facts before using a retained generation.</summary>
    private static NativeImportedMedia? ReadNativeImportedMedia(BsonValue media) =>
        media.IsDocument && media["RelativePath"].IsString && NativeReplicaMedia.IsSafeRelativePath(media["RelativePath"].AsString) &&
        media["Length"].IsInt64 && media["Length"].AsInt64 > 0 && media["Sha256"].IsString && IsNativeDigest(media["Sha256"].AsString) &&
        (media["PreviousSha256"].IsNull || media["PreviousSha256"].IsString && IsNativeDigest(media["PreviousSha256"].AsString))
        ? new(media["RelativePath"].AsString, media["Length"].AsInt64, media["Sha256"].AsString,
            media["PreviousSha256"].IsString ? media["PreviousSha256"].AsString : null) : null;

    /// <summary>Identifies the current expected recording generation inside one physical catalog.</summary>
    private static string NativeImportAudioGenerationId(Guid catalog, Guid library, Guid item) =>
        $"native-import-audio/{library:N}/{catalog:N}/{item:N}";
}
