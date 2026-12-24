using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BeetsMan.Host.Api;

internal static class RegisteredNativeEditEndpoints
{
    /// <summary>Exposes exact native edit submission and ordered read through authenticated HTTPS only.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment delegates to current baseline and agreement ownership before returning any native fields.</remarks>
    internal static void MapRegisteredNativeEdits(this IEndpointRouteBuilder routes)
    {
        routes.MapPost(RegisteredNativeEditRoutes.SubmitPattern, SubmitAsync);
        routes.MapRegisteredNativeEditMedia();
        routes.MapPost(RegisteredNativeEditRoutes.ReadPattern, ReadAsync);
        routes.MapPost(RegisteredNativeEditRoutes.ConflictPattern, ReadConflictAsync);
        routes.MapPost(RegisteredNativeMetadataSettlementProtocol.ReviewPattern, ReadMetadataSettlementAsync);
        routes.MapPost(RegisteredNativeMetadataSettlementProtocol.SubmitPattern, ResolveMetadataSettlementAsync);
        routes.MapPost(NativeRatingDeliveryProtocol.RegisteredSubmitPattern, SubmitRatingAsync);
        routes.MapPost(RegisteredNativeRatingConflictJson.ReadPattern, ReadRatingConflictAsync);
        routes.MapPost(RegisteredNativeRatingConflictJson.ResolvePattern, ResolveRatingConflictAsync);
        routes.MapPost(RegisteredNativeListenerJson.SubmitPattern, SubmitListenerAsync);
        routes.MapPost(RegisteredNativeFavoriteResolutionJson.SubmitPattern, ResolveFavoriteAsync);
        routes.MapPost(RegisteredNativePlaylistProtocol.SubmitPattern, SubmitPlaylistAsync);
        routes.MapPost(RegisteredNativePlaylistConflictProtocol.ReadPattern, ReadPlaylistCompetitionAsync);
        routes.MapPost(RegisteredNativePlaylistConflictProtocol.ResolvePattern, ResolvePlaylistCompetitionAsync);
        routes.MapPost(RegisteredNativePlaylistRecipientJson.ReadPattern, ReadPlaylistRecipientCompetitionAsync);
        routes.MapPost(RegisteredNativePlaylistRecipientJson.ResolvePattern, ResolvePlaylistRecipientCompetitionAsync);
    }

    private static Task<IResult> SubmitAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<SubmitRegisteredNativeEdit, RegisteredNativeEditReceipt>(
            libraryId, context, verifier, edits.SubmitAsync, "registered-native-edit-submit", token);
    }

    private static Task<IResult> ReadAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ReadRegisteredNativeEdit, RegisteredNativeEditPage>(
            libraryId, context, verifier, edits.ReadAsync, "registered-native-edit-read", token);
    }

    /// <summary>Reads the caller's private conflict evidence through the authenticated Registered Host boundary.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment limits the opposing values to their exact original approved author.</remarks>
    private static Task<IResult> ReadConflictAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ReadRegisteredNativeEditConflict, RegisteredNativeEditConflictReadback>(
            libraryId, context, verifier, edits.ReadConflictAsync, "registered-native-edit-conflict", token);
    }

    private static Task<IResult> ReadMetadataSettlementAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ReadRegisteredNativeMetadataSettlement, RegisteredNativeMetadataHostReview>(
            libraryId, context, verifier, edits.ReadMetadataSettlementAsync, "registered-native-metadata-settlement-review", token);
    }

    private static Task<IResult> ResolveMetadataSettlementAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ResolveRegisteredNativeMetadataSettlement, RegisteredNativeMetadataSettlementReceipt>(
            libraryId, context, verifier, edits.ResolveMetadataSettlementAsync, "registered-native-metadata-settlement-resolve", token);
    }

    /// <summary>Authenticates one exact native rating publication from the current approved Desktop.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment uses the same registered actor scope as the native metadata feed.</remarks>
    private static Task<IResult> SubmitRatingAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<SubmitRegisteredNativeRating, RegisteredNativeRatingReceipt>(
            libraryId, context, verifier, edits.SubmitRatingAsync, "registered-native-rating-submit", token);
    }

    private static Task<IResult> ReadRatingConflictAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ReadRegisteredNativeRatingConflict, RegisteredNativeRatingCompetition>(
            libraryId, context, verifier, edits.ReadRatingConflictAsync, "registered-native-rating-conflict-read", token);
    }

    private static Task<IResult> ResolveRatingConflictAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ResolveRegisteredNativeRatingCompetition, RegisteredNativeRatingSettlement>(
            libraryId, context, verifier, edits.ResolveRatingConflictAsync, "registered-native-rating-conflict-resolve", token);
    }

    /// <summary>Accepts one scoped listener publication from its authenticated native author.</summary>
    private static Task<IResult> SubmitListenerAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<SubmitRegisteredNativeListener, RegisteredNativeListenerReceipt>(
            libraryId, context, verifier, edits.SubmitListenerAsync, "registered-native-listener-submit", token);
    }

    /// <summary>Applies one exact approved native favorite resolution through the current authenticated Registered scope.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation protects held evidence and both reviewed choices.</remarks>
    private static Task<IResult> ResolveFavoriteAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<SubmitRegisteredNativeFavoriteResolution, RegisteredNativeFavoriteResolutionReceipt>(
            libraryId, context, verifier, edits.ResolveFavoriteAsync, "registered-native-favorite-resolution", token);
    }

    /// <summary>Accepts one exact, locally completed playlist group from the authenticated Registered author.</summary>
    private static Task<IResult> SubmitPlaylistAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<SubmitRegisteredNativePlaylist, RegisteredNativePlaylistReceipt>(
            libraryId, context, verifier, edits.SubmitPlaylistAsync, "registered-native-playlist-submit", token);
    }

    private static Task<IResult> ReadPlaylistCompetitionAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ReadRegisteredNativePlaylistConflict, RegisteredNativePlaylistCompetition>(
            libraryId, context, verifier, edits.ReadPlaylistCompetitionAsync, "registered-native-playlist-conflict-read", token);
    }

    private static Task<IResult> ResolvePlaylistCompetitionAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ResolveRegisteredNativePlaylistCompetition, RegisteredNativePlaylistSettlement>(
            libraryId, context, verifier, edits.ResolvePlaylistCompetitionAsync, "registered-native-playlist-conflict-resolve", token);
    }

    private static Task<IResult> ReadPlaylistRecipientCompetitionAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ReadRegisteredNativePlaylistRecipientConflict, RegisteredNativePlaylistRecipientReview>(
            libraryId, context, verifier, edits.ReadPlaylistRecipientCompetitionAsync, "registered-native-playlist-recipient-read", token);
    }

    private static Task<IResult> ResolvePlaylistRecipientCompetitionAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeEdits edits, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<ResolveRegisteredNativePlaylistRecipientConflict, RegisteredNativePlaylistRecipientReceipt>(
            libraryId, context, verifier, edits.ResolvePlaylistRecipientCompetitionAsync, "registered-native-playlist-recipient-resolve", token);
    }
}
