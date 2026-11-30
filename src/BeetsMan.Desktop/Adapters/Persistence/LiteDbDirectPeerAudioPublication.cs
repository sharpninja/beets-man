using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Locates one received file within the local root selected for the agreement.</summary>
/// <remarks>2026-11-30: Read the exact published file receipt for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerReceivedAudio(string Root, string RelativePath, DirectPeerAudioContent Content, bool RecordHistory);

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Durably pins the approved destination and publishes only exact bytes under current agreement authority.</summary>
    /// <remarks>2026-11-30: Resume an interrupted publish and preserve conflicting local audio for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal async Task<Outcome<DirectPeerAudioAdmission>> PublishDirectPeerAudioAsync(DirectPeerIncomingAudio offer, DirectPeerPublicIdentity source,
        string termsDigest, string approvedRoot, FileStream staging, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(approvedRoot))
            return new Outcome<DirectPeerAudioAdmission>.Invalid([new("direct-peer-audio-root-invalid")]);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedRoot));
        if (!Directory.Exists(root))
            return new Outcome<DirectPeerAudioAdmission>.Invalid([new("direct-peer-audio-root-invalid")]);
        var prepared = await OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
        {
            if (ValidateIncomingAudio<bool>(repository, offer, source, termsDigest) is { } denied)
                return denied;
            var transfers = database.GetCollection<BsonDocument>("direct_peer_transfers");
            var transfer = transfers.FindById(AudioScopeKey(offer.AgreementId, offer.TransferId));
            if (transfer is null || !MatchesAudioOffer(transfer, offer))
                return new Outcome<bool>.Invalid([new("direct-peer-audio-transfer-unavailable")]);
            if (transfer["ReceivingRootPath"].IsString && !SameAudioRoot(transfer["ReceivingRootPath"].AsString, root))
                return new Outcome<bool>.Conflict("direct-peer-audio-root-changed", null);
            transfer["ReceivingRootPath"] = root;
            if (!transfer["PublishedAs"].IsString)
                transfer["State"] = DirectPeerAudioStatus.Publishing.ToString();
            transfers.Update(transfer);
            return new Outcome<bool>.Success(true);
        }, token), token).ConfigureAwait(false);
        if (prepared is not Outcome<bool>.Success)
            return DirectCatalogFailure<bool, DirectPeerAudioAdmission>(prepared);

        // Current consent, the filesystem operation and the local receipt serialize on the same store lane.
        return await OnLaneAsync(() => TransactPeerAgreement<DirectPeerAudioAdmission>(repository =>
        {
            if (ValidateIncomingAudio<DirectPeerAudioAdmission>(repository, offer, source, termsDigest) is { } denied)
                return denied;
            var transfers = database.GetCollection<BsonDocument>("direct_peer_transfers");
            var transfer = transfers.FindById(AudioScopeKey(offer.AgreementId, offer.TransferId));
            if (transfer is null || !MatchesAudioOffer(transfer, offer) || !SameAudioRoot(transfer["ReceivingRootPath"].AsString, root))
                return new Outcome<DirectPeerAudioAdmission>.Invalid([new("direct-peer-audio-transfer-unavailable")]);
            var complete = transfer["VerifiedBytes"].AsInt64 == offer.Content.Length &&
                string.Equals(transfer["VerifiedPrefixDigest"].AsString, offer.Content.Digest, StringComparison.Ordinal);
            DirectPeerAudioStatus? previous = null;
            if (transfer["PublishedAs"].IsString)
            {
                if (!Enum.TryParse<DirectPeerAudioStatus>(transfer["PublishedAs"].AsString, out var accepted) ||
                    accepted is not (DirectPeerAudioStatus.Available or DirectPeerAudioStatus.Existing))
                    return new Outcome<DirectPeerAudioAdmission>.DependencyFailure("direct-peer-audio-receipt-invalid", false);
                previous = accepted;
            }
            try
            {
                using var destination = DirectPeerAudioDestination.Open(root, offer.RelativePath, createDirectories: complete);
                var status = complete ? destination.Publish(staging, offer.Content) : destination.CheckExisting(offer.Content);
                if (status == DirectPeerAudioStatus.Staging)
                    return IncompleteAudio();
                if (status == DirectPeerAudioStatus.DestinationConflict)
                {
                    transfer["State"] = status.ToString();
                    transfers.Update(transfer);
                    return new Outcome<DirectPeerAudioAdmission>.Success(AudioAdmission(offer, status, transfer["VerifiedBytes"].AsInt64));
                }

                status = previous ?? status;
                transfer["PublishedAs"] = status.ToString();
                transfer["State"] = DirectPeerAudioStatus.Available.ToString();
                transfers.Update(transfer);
                database.GetCollection<BsonDocument>("direct_peer_files").Upsert(WriteReceivedAudio(offer, root));
                return new Outcome<DirectPeerAudioAdmission>.Success(AudioAdmission(offer, status, offer.Content.Length));
            }
            catch (DirectoryNotFoundException) when (!complete) { return IncompleteAudio(); }
            catch (InvalidDataException) { return new Outcome<DirectPeerAudioAdmission>.Invalid([new("direct-peer-audio-destination-invalid")]); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { return new Outcome<DirectPeerAudioAdmission>.DependencyFailure("direct-peer-audio-destination-unavailable", true); }
        }, token), token).ConfigureAwait(false);
    }

    /// <summary>Reads an available receipt only for the selected agreement, local catalog, track and version.</summary>
    /// <remarks>2026-11-30: Preserve received audio after revocation while keeping it separate from private tracks.</remarks>
    internal Task<Outcome<DirectPeerReceivedAudio?>> ReadDirectReceivedAudioAsync(DirectPeerCatalogTarget target, Guid track, CancellationToken token) =>
        InDirectCatalogAsync<DirectPeerReceivedAudio?>(target, false, (repository, local, progress) =>
        {
            var manifest = progress.Manifest!;
            var selected = ReadDirectTrack(repository, manifest, track);
            if (FindDirectReceivedAudio(target, progress, track, selected) is not { } received)
                return new Outcome<DirectPeerReceivedAudio?>.Success(null);
            var recordPlay = DirectPeerRecordJournal.ResolveCatalogInTransaction(repository, target, local, true, CatalogEntityKind.Play)
                is Outcome<DirectPeerBaselineProgress>.Success;
            return new Outcome<DirectPeerReceivedAudio?>.Success(received with { RecordHistory = recordPlay });
        }, token, CatalogEntityKind.Track);

    /// <summary>Reads the publication receipt matching the same version used for playback and Library views.</summary>
    /// <remarks>2026-11-30: Keep displayed availability scoped to FR-PEERSYNC-001#ac-missing-audio.</remarks>
    private DirectPeerReceivedAudio? FindDirectReceivedAudio(DirectPeerCatalogTarget target, DirectPeerBaselineProgress progress, Guid track,
        DirectPeerSelectedRecord selected)
    {
        var row = database.GetCollection<BsonDocument>("direct_peer_files").FindById(AudioScopeKey(target.AgreementId, track));
        if (row is null || selected is not { HasConflict: false, Change.Entity: ReplicaTrack item, Version: { } version } ||
            row["AgreementId"].AsGuid != target.AgreementId || row["TrackId"].AsGuid != track || row["LibraryId"].AsGuid != progress.Manifest!.LibraryId ||
            row["ReceivingRootId"].AsGuid != progress.Job.Request.ReceivingRootId || row["VersionOriginId"].AsGuid != version.OriginId ||
            row["VersionOperationId"].AsGuid != version.OperationId || !string.Equals(row["LocalPathKey"].AsString, item.RelativePath, StringComparison.Ordinal) ||
            !string.Equals(row["State"].AsString, "Available", StringComparison.Ordinal))
            return null;
        return new(row["ReceivingRootPath"].AsString, item.RelativePath, new(row["TotalBytes"].AsInt64, row["ContentDigest"].AsString), false);
    }

    private static bool SameAudioRoot(string left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static Outcome<DirectPeerAudioAdmission>.Invalid IncompleteAudio() => new([new("direct-peer-audio-stage-incomplete")]);

    private static DirectPeerAudioAdmission AudioAdmission(DirectPeerIncomingAudio offer, DirectPeerAudioStatus status, long bytes) =>
        new(offer.AgreementId, offer.TrackId, offer.TransferId, status, bytes, offer.Content.Length, offer.Content.Digest);

    private static BsonDocument WriteReceivedAudio(DirectPeerIncomingAudio offer, string root) => new()
    {
        ["_id"] = AudioScopeKey(offer.AgreementId, offer.TrackId), ["AgreementId"] = offer.AgreementId, ["TrackId"] = offer.TrackId,
        ["TransferId"] = offer.TransferId, ["LibraryId"] = offer.LibraryId, ["ReceivingRootId"] = offer.ReceivingRootId, ["ReceivingRootPath"] = root,
        ["VersionOriginId"] = offer.Version.OriginId, ["VersionOperationId"] = offer.Version.OperationId, ["LocalPathKey"] = offer.RelativePath,
        ["TotalBytes"] = offer.Content.Length, ["ContentDigest"] = offer.Content.Digest, ["State"] = "Available"
    };
}
