using System.Net.Http.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Uses the current registered HTTPS credentials to exchange exact baseline-scoped metadata.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment validates all authenticated replies before forwarding them to the owning Desktop lane.</remarks>
internal sealed class HttpRegisteredNativeEditsHost(HttpClient client, Uri host, Guid library, Guid origin,
    IRegisteredHostTokenProvider credentials)
{
    /// <summary>Submits the immutable approved outbox operation with stable Album identity.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation replays the same operation when its response did not arrive.</remarks>
    internal Task<Outcome<RegisteredNativeEditReceipt>> SubmitAsync(SubmitRegisteredNativeEdit submission, CancellationToken token)
    {
        var json = RegisteredNativeEditJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeEditRoutes.SubmitPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeEditReceipt, RegisteredNativeEditReceipt>(
            client, credentials, library,
            new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(submission, json.SubmitRegisteredNativeEdit) },
            origin, "registered-native-edit-submit", "registered-native-edit-author-receipt-mismatch",
            receipt => RegisteredNativeEditWire.IsAuthorReceipt(submission, origin, receipt) ? receipt : null, token,
            responseType: json.RegisteredNativeEditReceipt);
    }

    /// <summary>Uploads one exact range to the committed original author operation.</summary>
    internal Task<Outcome<RegisteredNativeEditMediaProgress>> UploadMediaRangeAsync(UploadRegisteredNativeEditMediaRange request,
        CancellationToken token)
    {
        var json = RegisteredNativeEditMediaJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeEditMediaProtocol.UploadPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeEditMediaProgress, RegisteredNativeEditMediaProgress>(client, credentials, library,
            new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.UploadRegisteredNativeEditMediaRange) },
            origin, "registered-edit-media-upload", "registered-edit-media-upload-mismatch", progress =>
                RegisteredNativeEditMediaProtocol.IsProgress(request.Reference, progress) &&
                progress.VerifiedBytes >= request.Offset + request.Bytes.Length ? progress : null,
            token, responseType: json.RegisteredNativeEditMediaProgress);
    }

    /// <summary>Reads one exact Host-owned range and independently verifies scope, bytes and digest.</summary>
    internal Task<Outcome<RegisteredNativeEditMediaRange>> ReadMediaRangeAsync(ReadRegisteredNativeEditMediaRange request, CancellationToken token)
    {
        var json = RegisteredNativeEditMediaJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeEditMediaProtocol.RangePath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeEditMediaRange, RegisteredNativeEditMediaRange>(client, credentials, library,
            new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.ReadRegisteredNativeEditMediaRange) },
            origin, "registered-edit-media-range", "registered-edit-media-range-mismatch", range =>
                range.Reference == request.Reference && range.Offset == request.Offset &&
                RegisteredNativeEditMediaProtocol.IsRange(range.Reference, range.Offset, range.Bytes, range.Sha256) ? range : null,
            token, responseType: json.RegisteredNativeEditMediaRange);
    }

    /// <summary>Reads one contiguous authenticated effect after the owning Desktop's committed transport position.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate accepts each addressed reply only for the exact scope and requested opaque position.</remarks>
    internal Task<Outcome<RegisteredNativeEditPage>> ReadAsync(ReadRegisteredNativeEdit query, CancellationToken token)
    {
        var json = RegisteredNativeEditJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeEditRoutes.ReadPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeEditPage, RegisteredNativeEditPage>(
            client, credentials, library,
            new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(query, json.ReadRegisteredNativeEdit) },
            origin, "registered-native-edit-read", "registered-native-edit-feed-mismatch",
            page => RegisteredNativeEditWire.IsPage(query.Access, origin, query.AfterPosition, page) ? page : null, token,
            responseType: json.RegisteredNativeEditPage);
    }

    /// <summary>Reads the exact author's held Host evidence from its current approved native baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation checks the original operation, position and digest before exposing observed values.</remarks>
    internal Task<Outcome<RegisteredNativeEditConflictReadback>> ReadConflictAsync(ReadRegisteredNativeEditConflict query, CancellationToken token)
    {
        var json = RegisteredNativeEditJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeEditRoutes.ConflictPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeEditConflictReadback, RegisteredNativeEditConflictReadback>(
            client, credentials, library, new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(query, json.ReadRegisteredNativeEditConflict) },
            origin, "registered-native-edit-conflict", "registered-native-edit-conflict-response-mismatch",
            result => RegisteredNativeEditWire.IsConflictReadback(query, origin, result) ? result : null, token,
            responseType: json.RegisteredNativeEditConflictReadback);
    }

    /// <summary>Reads the exact competing Host native edition for one authorized settlement review.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment checks every response coordinate before exposing an opposing native edition.</remarks>
    internal Task<Outcome<RegisteredNativeMetadataHostReview>> ReadMetadataSettlementAsync(ReadRegisteredNativeMetadataSettlement query,
        CancellationToken token)
    {
        var json = RegisteredNativeMetadataSettlementJson.Default;
        var uri = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeMetadataSettlementProtocol.ReviewPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeMetadataHostReview, RegisteredNativeMetadataHostReview>(client, credentials, library,
            new(HttpMethod.Post, uri) { Content = JsonContent.Create(query, json.ReadRegisteredNativeMetadataSettlement) },
            origin, "registered-native-metadata-settlement-review", "registered-native-metadata-settlement-review-mismatch", response =>
                response.Access == query.Access && response.Original == query.Original && response.Position == query.Position &&
                response.OriginalApprovalDigest == query.OriginalApprovalDigest && response.StableEntityId != Guid.Empty &&
                NativeReplicaEnrollmentProtocol.IsScopeDigest(response.SourceProofDigest) &&
                RegisteredNativeMetadataSettlementProtocol.IsEdition(response.Host, response.Kind) &&
                (response.Lineage is null || query.Location == RegisteredNativeMetadataConflictLocation.DesktopRecipient &&
                    response.Lineage.OriginalPublicationDigest == response.SourceProofDigest &&
                    RegisteredNativeMetadataSettlementProtocol.IsLineage(response.Lineage, query.Position, response.Host)) ? response : null,
            token, responseType: json.RegisteredNativeMetadataHostReview);
    }

    /// <summary>Submits the immutable approved decision and accepts only its authenticated typed originating receipt.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation lost responses can be retried without altering the original approval.</remarks>
    internal Task<Outcome<RegisteredNativeMetadataSettlementReceipt>> ResolveMetadataSettlementAsync(ResolveRegisteredNativeMetadataSettlement request,
        CancellationToken token)
    {
        var json = RegisteredNativeMetadataSettlementJson.Default;
        var uri = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeMetadataSettlementProtocol.SubmitPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeMetadataSettlementReceipt, RegisteredNativeMetadataSettlementReceipt>(client, credentials, library,
            new(HttpMethod.Post, uri) { Content = JsonContent.Create(request, json.ResolveRegisteredNativeMetadataSettlement) },
            origin, "registered-native-metadata-settlement-resolve", "registered-native-metadata-settlement-receipt-mismatch",
            response => request.Review.RecipientInstanceId == origin && RegisteredNativeMetadataSettlementProtocol.IsReceipt(request, response) ? response : null,
            token, responseType: json.RegisteredNativeMetadataSettlementReceipt);
    }

    /// <summary>Submits the exact completed local rating through the authenticated native replica route.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-rating-batch and FR-LIBRARYREPLICA-001#ac-durable-reconciliation send only approved author effects and match the resulting receipt.</remarks>
    internal Task<Outcome<RegisteredNativeRatingReceipt>> SubmitRatingAsync(SubmitRegisteredNativeRating request, CancellationToken token)
    {
        var json = NativeRatingDeliveryJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, NativeRatingDeliveryProtocol.RegisteredSubmitPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeRatingReceipt, RegisteredNativeRatingReceipt>(
            client, credentials, library, new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.SubmitRegisteredNativeRating) },
            origin, "registered-native-rating-submit", "registered-native-rating-receipt-mismatch",
            receipt => NativeRatingDeliveryProtocol.IsReceipt(request.Rating, receipt) && receipt.HostPosition > request.Access.StartingCheckpoint ? receipt : null,
            token, responseType: json.RegisteredNativeRatingReceipt);
    }

    internal Task<Outcome<RegisteredNativeRatingCompetition>> ReadRatingConflictAsync(ReadRegisteredNativeRatingConflict request, CancellationToken token)
    {
        var json = RegisteredNativeRatingConflictJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeRatingConflictJson.ReadPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeRatingCompetition, RegisteredNativeRatingCompetition>(
            client, credentials, library, new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.ReadRegisteredNativeRatingConflict) },
            origin, "registered-native-rating-conflict-read", "registered-native-rating-conflict-response-mismatch",
            review => RegisteredNativeRatingConflictJson.IsReview(review) && review.Original == request.Original ? review : null, token,
            responseType: json.RegisteredNativeRatingCompetition);
    }

    internal Task<Outcome<RegisteredNativeRatingSettlement>> ResolveRatingConflictAsync(ResolveRegisteredNativeRatingCompetition request, CancellationToken token)
    {
        var json = RegisteredNativeRatingConflictJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeRatingConflictJson.ResolvePath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeRatingSettlement, RegisteredNativeRatingSettlement>(
            client, credentials, library, new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.ResolveRegisteredNativeRatingCompetition) },
            origin, "registered-native-rating-conflict-resolve", "registered-native-rating-settlement-mismatch",
            result => RegisteredNativeRatingConflictJson.IsSettlement(request, origin, result) ? result : null, token,
            responseType: json.RegisteredNativeRatingSettlement);
    }

    /// <summary>Submits one previously committed current-scope native favorite or play with exact replay proof.</summary>
    internal Task<Outcome<RegisteredNativeListenerReceipt>> SubmitListenerAsync(SubmitRegisteredNativeListener request, CancellationToken token)
    {
        var json = RegisteredNativeListenerJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeListenerJson.SubmitPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeListenerReceipt, RegisteredNativeListenerReceipt>(
            client, credentials, library, new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.SubmitRegisteredNativeListener) },
            origin, "registered-native-listener-submit", "registered-native-listener-receipt-mismatch",
            receipt => RegisteredNativeListenerJson.IsReceipt(request.Delivery, receipt) ? receipt : null, token,
            responseType: json.RegisteredNativeListenerReceipt);
    }

    /// <summary>Delivers the exact prepared favorite decision and verifies its original scoped Host result.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation deliberately reuses approval after a lost response.</remarks>
    internal Task<Outcome<RegisteredNativeFavoriteResolutionReceipt>> ResolveFavoriteAsync(SubmitRegisteredNativeFavoriteResolution request, CancellationToken token)
    {
        var json = RegisteredNativeFavoriteResolutionJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativeFavoriteResolutionJson.SubmitPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativeFavoriteResolutionReceipt, RegisteredNativeFavoriteResolutionReceipt>(
            client, credentials, library, new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.SubmitRegisteredNativeFavoriteResolution) },
            origin, "registered-native-favorite-resolution", "registered-native-favorite-resolution-receipt-mismatch",
            receipt => RegisteredNativeFavoriteResolutionJson.IsReceipt(request, receipt) ? receipt : null,
            token, responseType: json.RegisteredNativeFavoriteResolutionReceipt);
    }

    /// <summary>Submits the completed whole playlist group through the current authenticated native replica.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation verifies the exact original local effect when a Host reply is retried.</remarks>
    internal Task<Outcome<RegisteredNativePlaylistReceipt>> SubmitPlaylistAsync(SubmitRegisteredNativePlaylist request, CancellationToken token)
    {
        var json = RegisteredNativePlaylistJson.Default;
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativePlaylistProtocol.SubmitPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativePlaylistReceipt, RegisteredNativePlaylistReceipt>(
            client, credentials, library, new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request, json.SubmitRegisteredNativePlaylist) },
            origin, "registered-native-playlist-submit", "registered-native-playlist-receipt-mismatch",
            receipt => RegisteredNativePlaylistProtocol.IsReceipt(request.Delivery, receipt) &&
                receipt.HostPosition > request.Access.StartingCheckpoint ? receipt : null, token, responseType: json.RegisteredNativePlaylistReceipt);
    }

    /// <summary>Reads the exact competing Host editions for the current original author group.</summary>
    internal Task<Outcome<RegisteredNativePlaylistCompetition>> ReadPlaylistCompetitionAsync(ReadRegisteredNativePlaylistConflict request, CancellationToken token)
    {
        var json = RegisteredNativePlaylistConflictJson.Default;
        var uri = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativePlaylistConflictProtocol.ReadPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativePlaylistCompetition, RegisteredNativePlaylistCompetition>(client, credentials, library,
            new(HttpMethod.Post, uri) { Content = JsonContent.Create(request, json.ReadRegisteredNativePlaylistConflict) },
            origin, "registered-native-playlist-conflict-read", "registered-native-playlist-review-mismatch",
            response => RegisteredNativePlaylistConflictProtocol.IsReview(request.Original, response) ? response : null,
            token, responseType: json.RegisteredNativePlaylistCompetition);
    }

    /// <summary>Submits the exact whole-group resolution and accepts only its verified durable receipt.</summary>
    internal Task<Outcome<RegisteredNativePlaylistSettlement>> ResolvePlaylistCompetitionAsync(ResolveRegisteredNativePlaylistCompetition request,
        CancellationToken token)
    {
        var json = RegisteredNativePlaylistConflictJson.Default;
        var uri = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativePlaylistConflictProtocol.ResolvePath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativePlaylistSettlement, RegisteredNativePlaylistSettlement>(client, credentials, library,
            new(HttpMethod.Post, uri) { Content = JsonContent.Create(request, json.ResolveRegisteredNativePlaylistCompetition) },
            origin, "registered-native-playlist-conflict-resolve", "registered-native-playlist-resolution-mismatch",
            response => RegisteredNativePlaylistConflictProtocol.IsSettlement(request, response) ? response : null,
            token, responseType: json.RegisteredNativePlaylistSettlement);
    }

    internal Task<Outcome<RegisteredNativePlaylistRecipientReview>> ReadPlaylistRecipientCompetitionAsync(
        ReadRegisteredNativePlaylistRecipientConflict request, CancellationToken token)
    {
        var json = RegisteredNativePlaylistRecipientJson.Default;
        var uri = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativePlaylistRecipientJson.ReadPath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativePlaylistRecipientReview, RegisteredNativePlaylistRecipientReview>(
            client, credentials, library,
            new(HttpMethod.Post, uri) { Content = JsonContent.Create(request, json.ReadRegisteredNativePlaylistRecipientConflict) },
            origin, "registered-native-playlist-recipient-read", "registered-native-playlist-recipient-review-mismatch",
            response => RegisteredNativePlaylistRecipientJson.IsReview(response) && response.Original == request.Original ? response : null,
            token, responseType: json.RegisteredNativePlaylistRecipientReview);
    }

    internal Task<Outcome<RegisteredNativePlaylistRecipientReceipt>> ResolvePlaylistRecipientCompetitionAsync(
        ResolveRegisteredNativePlaylistRecipientConflict request, CancellationToken token)
    {
        var json = RegisteredNativePlaylistRecipientJson.Default;
        var uri = RegisteredHostEndpoint.Resolve(host, library, RegisteredNativePlaylistRecipientJson.ResolvePath);
        return RegisteredHostEndpoint.SendAsync<RegisteredNativePlaylistRecipientReceipt, RegisteredNativePlaylistRecipientReceipt>(
            client, credentials, library,
            new(HttpMethod.Post, uri) { Content = JsonContent.Create(request, json.ResolveRegisteredNativePlaylistRecipientConflict) },
            origin, "registered-native-playlist-recipient-resolve", "registered-native-playlist-recipient-receipt-mismatch",
            response => request.RecipientInstanceId == origin && RegisteredNativePlaylistRecipientJson.IsSettlement(request, response) ? response : null,
            token, responseType: json.RegisteredNativePlaylistRecipientReceipt);
    }
}
