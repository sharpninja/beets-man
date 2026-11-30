using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Identifies the locally admitted transfer and the authenticated peer's reviewed content.</summary>
/// <remarks>2026-11-30: Bind bytes, catalog version and receiving root for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerIncomingAudio(Guid AgreementId, Guid TransferId, Guid LibraryId, Guid SourceId, Guid TrackId,
    DirectPeerVersionId Version, Guid ReceivingRootId, string RelativePath, DirectPeerAudioContent Content);

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Resolves the exact committed track and current permission to send its audio to the authenticated peer.</summary>
    /// <remarks>2026-11-30: Fence offers and every outgoing range for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal Task<Outcome<DirectPeerCatalogTarget>> ReadDirectPeerAudioSourceAsync(DirectPeerAudioDescribe request, DirectPeerPublicIdentity source,
        DirectPeerPublicIdentity destination, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectPeerCatalogTarget>(repository =>
    {
        var agreement = repository.Find(request.AgreementId);
        if (agreement is null || !agreement.AllowsPeer(request.AgreementId, source, destination, request.ScopeDigest) ||
            !AllowsSourceAudio(agreement, source.InstanceId) ||
            repository.ReadBaseline(request.AgreementId) is not { Stage: DirectPeerSyncStage.Incremental, PeerConfirmed: true,
                BoundCatalogId: Guid catalog, Manifest: { } manifest })
            return new Outcome<DirectPeerCatalogTarget>.Invalid([new("direct-peer-audio-authority-unavailable")]);
        var track = ReadDirectTrack(repository, manifest, request.TrackId);
        if (track is not { HasConflict: false, Change.Entity: ReplicaTrack item } || track.Version != request.Version ||
            !DirectPeerAudioDestination.IsSafeRelativePath(item.RelativePath))
            return new Outcome<DirectPeerCatalogTarget>.Conflict("direct-peer-audio-version-changed", track.Revision);
        return new Outcome<DirectPeerCatalogTarget>.Success(new(request.AgreementId, catalog));
    }, token), token);

    /// <summary>Verifies private staged bytes and advances the exact transfer receipt for each flushed range.</summary>
    /// <remarks>2026-11-30: Resume after interruption and fence new effects after revocation for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal async Task<Outcome<DirectPeerAudioOffset>> ReceiveDirectPeerAudioAsync(DirectPeerIncomingAudio offer, DirectPeerPublicIdentity source,
        string termsDigest, FileStream staging, Func<DirectPeerAudioOffset, IAsyncEnumerable<DirectPeerAudioRange>> readRanges, CancellationToken token)
    {
        try
        {
            var admitted = await UpdateDirectPeerAudioAsync(offer, source, termsDigest, null, null, token).ConfigureAwait(false);
            if (admitted is not Outcome<DirectPeerAudioOffset>.Success { Value: var checkpoint })
                return admitted;
            using var stage = await DirectPeerAudioStage.OpenAsync(staging, offer.Content, checkpoint, token).ConfigureAwait(false);
            await foreach (var range in readRanges(checkpoint).WithCancellation(token).ConfigureAwait(false))
            {
                var before = stage.Offset;
                var ready = await UpdateDirectPeerAudioAsync(offer, source, termsDigest, before, null, token).ConfigureAwait(false);
                if (ready is not Outcome<DirectPeerAudioOffset>.Success)
                    return ready;
                var next = await stage.AppendAsync(range, token).ConfigureAwait(false);
                var saved = await UpdateDirectPeerAudioAsync(offer, source, termsDigest, before, next, token).ConfigureAwait(false);
                if (saved is not Outcome<DirectPeerAudioOffset>.Success)
                    return saved;
            }
            return new Outcome<DirectPeerAudioOffset>.Success(stage.Offset);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<DirectPeerAudioOffset>.Cancelled(); }
        catch (InvalidDataException) { return new Outcome<DirectPeerAudioOffset>.Invalid([new("direct-peer-audio-staging-invalid")]); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new Outcome<DirectPeerAudioOffset>.DependencyFailure("direct-peer-audio-staging-unavailable", true); }
    }

    /// <summary>Checks or creates the durable offer before probing the local destination or requesting bytes.</summary>
    /// <remarks>2026-11-30: Let a verified existing file bypass transfer for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal Task<Outcome<DirectPeerAudioOffset>> AdmitDirectPeerAudioAsync(DirectPeerIncomingAudio offer, DirectPeerPublicIdentity source,
        string termsDigest, CancellationToken token) => UpdateDirectPeerAudioAsync(offer, source, termsDigest, null, null, token);

    /// <summary>Admits or advances a transfer in the same transaction that verifies its current authority.</summary>
    /// <remarks>2026-11-30: Use the exact original scope and expected offset for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    private Task<Outcome<DirectPeerAudioOffset>> UpdateDirectPeerAudioAsync(DirectPeerIncomingAudio offer, DirectPeerPublicIdentity source,
        string termsDigest, DirectPeerAudioOffset? expected, DirectPeerAudioOffset? next, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<DirectPeerAudioOffset>(repository =>
        {
            if (ValidateIncomingAudio<DirectPeerAudioOffset>(repository, offer, source, termsDigest) is { } denied)
                return denied;

            var transfers = database.GetCollection<BsonDocument>("direct_peer_transfers");
            var key = AudioScopeKey(offer.AgreementId, offer.TransferId);
            var row = transfers.FindById(key);
            if (row is null)
            {
                if (expected is not null)
                    return new Outcome<DirectPeerAudioOffset>.Invalid([new("direct-peer-audio-transfer-unavailable")]);
                transfers.Insert(WriteAudioTransfer(key, offer));
                return new Outcome<DirectPeerAudioOffset>.Success(DirectPeerAudioOffset.Empty);
            }

            if (!MatchesAudioOffer(row, offer))
                return new Outcome<DirectPeerAudioOffset>.Conflict("direct-peer-audio-offer-changed", null);
            var current = new DirectPeerAudioOffset(row["VerifiedBytes"].AsInt64, row["VerifiedPrefixDigest"].AsString);
            if (current.VerifiedBytes < 0 || current.VerifiedBytes > offer.Content.Length || !DirectPeerAudioStage.IsDigest(current.PrefixDigest))
                throw new InvalidDataException("Invalid stored direct peer audio transfer.");
            if (expected is null || current == next)
                return new Outcome<DirectPeerAudioOffset>.Success(current);
            if (current != expected || next is not null && (next.VerifiedBytes <= current.VerifiedBytes || next.VerifiedBytes > offer.Content.Length ||
                next.VerifiedBytes - current.VerifiedBytes > DirectPeerAudioStage.MaximumRangeBytes || !DirectPeerAudioStage.IsDigest(next.PrefixDigest)))
                return new Outcome<DirectPeerAudioOffset>.Conflict("direct-peer-audio-offset-changed", current.VerifiedBytes);
            if (next is null)
                return new Outcome<DirectPeerAudioOffset>.Success(current);

            row["VerifiedBytes"] = next.VerifiedBytes;
            row["VerifiedPrefixDigest"] = next.PrefixDigest;
            row["State"] = DirectPeerAudioStatus.Staging.ToString();
            transfers.Update(row);
            return new Outcome<DirectPeerAudioOffset>.Success(next);
        }, token), token);

    private static bool AllowsSourceAudio(DirectPeerAgreementState consent, Guid source) => consent.Transcript.Terms.AudioDirections.HasFlag(
        source == consent.Transcript.Initiator.InstanceId ? DirectPeerDirections.InitiatorToResponder : DirectPeerDirections.ResponderToInitiator);

    /// <summary>Validates the current incoming scope for staging and destination publication.</summary>
    /// <remarks>2026-11-30: Apply one authorization rule for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    private Outcome<T>? ValidateIncomingAudio<T>(DirectPeerAgreements repository, DirectPeerIncomingAudio offer, DirectPeerPublicIdentity source,
        string termsDigest)
    {
        if (offer.TransferId == Guid.Empty || offer.ReceivingRootId == Guid.Empty || offer.TrackId == Guid.Empty || offer.SourceId != source.InstanceId ||
            offer.Content.Length <= 0 || !DirectPeerAudioStage.IsDigest(offer.Content.Digest) || !DirectPeerAudioDestination.IsSafeRelativePath(offer.RelativePath))
            return new Outcome<T>.Invalid([new("direct-peer-audio-offer-invalid")]);
        var identity = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
        var consent = repository.Find(offer.AgreementId);
        if (identity is null || consent is null || !consent.AllowsPeer(offer.AgreementId, ReadDirectIdentity(identity).Identity, source, termsDigest) ||
            consent.Transcript.Terms.LibraryId != offer.LibraryId || !AllowsSourceAudio(consent, source.InstanceId) ||
            repository.ReadBaseline(offer.AgreementId) is not { Stage: DirectPeerSyncStage.Incremental, PeerConfirmed: true, Manifest: { } manifest } progress ||
            progress.Job.Request.ReceivingRootId != offer.ReceivingRootId)
            return new Outcome<T>.Invalid([new("direct-peer-audio-authority-unavailable")]);
        var selected = ReadDirectTrack(repository, manifest, offer.TrackId);
        return selected is { HasConflict: false, Change.Entity: ReplicaTrack track } && selected.Version == offer.Version &&
            string.Equals(track.RelativePath, offer.RelativePath, StringComparison.Ordinal) ? null :
            new Outcome<T>.Conflict("direct-peer-audio-version-changed", selected.Revision);
    }

    private static string AudioScopeKey(Guid agreement, Guid id) => $"{agreement:N}/{id:N}";

    private static bool MatchesAudioOffer(BsonDocument row, DirectPeerIncomingAudio offer) =>
        row["AgreementId"].AsGuid == offer.AgreementId && row["TransferId"].AsGuid == offer.TransferId && row["LibraryId"].AsGuid == offer.LibraryId &&
        row["SourceInstanceId"].AsGuid == offer.SourceId && row["TrackId"].AsGuid == offer.TrackId && row["VersionOriginId"].AsGuid == offer.Version.OriginId &&
        row["VersionOperationId"].AsGuid == offer.Version.OperationId && row["ReceivingRootId"].AsGuid == offer.ReceivingRootId &&
        row["TotalBytes"].AsInt64 == offer.Content.Length && string.Equals(row["RelativePath"].AsString, offer.RelativePath, StringComparison.Ordinal) &&
        string.Equals(row["ContentDigest"].AsString, offer.Content.Digest, StringComparison.Ordinal);

    private static BsonDocument WriteAudioTransfer(string key, DirectPeerIncomingAudio offer) => new()
    {
        ["_id"] = key, ["AgreementId"] = offer.AgreementId, ["TransferId"] = offer.TransferId, ["LibraryId"] = offer.LibraryId,
        ["SourceInstanceId"] = offer.SourceId, ["TrackId"] = offer.TrackId, ["VersionOriginId"] = offer.Version.OriginId,
        ["VersionOperationId"] = offer.Version.OperationId, ["ReceivingRootId"] = offer.ReceivingRootId, ["RelativePath"] = offer.RelativePath,
        ["PendingFileKey"] = $"{offer.AgreementId:N}-{offer.TransferId:N}", ["TotalBytes"] = offer.Content.Length,
        ["ContentDigest"] = offer.Content.Digest, ["VerifiedBytes"] = 0L, ["VerifiedPrefixDigest"] = DirectPeerAudioOffset.Empty.PrefixDigest,
        ["State"] = "Offered"
    };
}
