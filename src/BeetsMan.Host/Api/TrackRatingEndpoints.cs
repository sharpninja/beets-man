using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BeetsMan.Host.Api;

/// <summary>Serves the authenticated desktop rating command.</summary>
/// <remarks>2026-11-27: Expose the versioned write for FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
internal static class TrackRatingEndpoints
{
    /// <summary>Maps the catalog-only rating write to the existing library authentication boundary.</summary>
    internal static void MapTrackRatings(this IEndpointRouteBuilder routes)
    {
        routes.MapGet(TrackRatingRoutes.Pattern, ReadAsync);
        routes.MapPost(TrackRatingRoutes.Pattern, SetAsync);
    }

    private static async Task<IResult> ReadAsync(Guid libraryId, Guid trackId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostTrackRatings ratings, CancellationToken token)
    {
        const string operation = "track-rating";
        var (caller, failure) = await HostLibraryMutation.AuthorizeAsync(libraryId, context, verifier, operation, token).ConfigureAwait(false);
        if (failure is not null)
            return failure;
        context.Response.Headers.CacheControl = "no-store";
        var result = await ratings.ReadAsync(libraryId, trackId, caller!, token).ConfigureAwait(false);
        return result is HostOutcome<TrackRatingSnapshot>.Rejected { Code: "library-track-unavailable" } missing
            ? Results.NotFound(new { missing.Code }) : HostLibraryMutation.ToHttpResult(result, operation);
    }

    private static Task<IResult> SetAsync(Guid libraryId, Guid trackId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostTrackRatings ratings, CancellationToken token) => HostLibraryMutation.RunAsync<SetTrackRatingRequest, SetTrackRatingReceipt>(libraryId,
        context, verifier, (id, caller, request, ct) => ratings.SetAsync(id, trackId, caller, request, ct), "track-rating", token, "library-track-unavailable");
}
