using System.Net.Http.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Publishes a direct rating to the registered library host and validates the committed receipt.</summary>
/// <remarks>2026-11-27: Preserve the original operation and track revision for FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
public sealed class HttpTrackRatingWriter(HttpClient client, Uri host, Guid library, IRegisteredHostTokenProvider credentials)
    : ITrackRatingWriter, ITrackRatingReader
{
    /// <inheritdoc />
    public Task<Outcome<TrackRatingState>> ReadRatingAsync(LibraryBatchScope scope, Guid track, CancellationToken token)
    {
        if (scope.LibraryId != library)
            return Task.FromResult<Outcome<TrackRatingState>>(new Outcome<TrackRatingState>.Invalid([new("track-rating-library-mismatch")]));
        var request = new HttpRequestMessage(HttpMethod.Get, RegisteredHostEndpoint.Resolve(host, library, id => TrackRatingRoutes.Path(id, track)));
        return RegisteredHostEndpoint.SendAsync<TrackRatingSnapshot, TrackRatingState>(client, credentials, library, request, scope.OriginInstanceId,
            "track-rating", "track-rating-snapshot-mismatch", snapshot => snapshot.LibraryId == library && snapshot.TrackId == track &&
            snapshot.TrackRevision > 0 ? new(track, snapshot.Rating, snapshot.TrackRevision) : null, token, "library-track-unavailable");
    }

    /// <inheritdoc />
    public Task<Outcome<TrackRatingState>> WriteRatingAsync(LibraryBatchScope scope, SetTrackRating edit, Guid operation, CancellationToken token)
    {
        if (scope.LibraryId != library)
            return Task.FromResult<Outcome<TrackRatingState>>(new Outcome<TrackRatingState>.Invalid([new("track-rating-library-mismatch")]));
        var endpoint = RegisteredHostEndpoint.Resolve(host, library, id => TrackRatingRoutes.Path(id, edit.TrackId));
        var intent = new SetTrackRatingRequest(scope.OriginInstanceId, operation, edit.ExpectedTrackRevision, edit.Rating);
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(intent) };
        return RegisteredHostEndpoint.SendAsync<SetTrackRatingReceipt, TrackRatingState>(client, credentials, library, request, scope.OriginInstanceId,
            "track-rating", "track-rating-receipt-mismatch", receipt => receipt.LibraryId == library && receipt.OriginInstanceId == scope.OriginInstanceId &&
            receipt.OperationId == operation && receipt.TrackId == edit.TrackId && receipt.Rating == edit.Rating && receipt.TrackRevision > edit.ExpectedTrackRevision
            ? new(receipt.TrackId, receipt.Rating, receipt.TrackRevision) : null, token, "library-track-unavailable");
    }
}
