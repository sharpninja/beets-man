using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace BeetsMan.Host.Api;

/// <summary>Routes exact committed Registered edit audio through the existing authorized library boundary.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-mutual-enrollment revalidates the active source or receiver for each request.</remarks>
internal static class RegisteredNativeEditMediaEndpoints
{
    internal static void MapRegisteredNativeEditMedia(this IEndpointRouteBuilder routes)
    {
        routes.MapPost(RegisteredNativeEditMediaProtocol.UploadPattern, UploadAsync);
        routes.MapPost(RegisteredNativeEditMediaProtocol.RangePattern, ReadRangeAsync);
    }

    private static Task<IResult> UploadAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        CancellationToken token)
    {
        SetRangeRequestBounds(context);
        var media = context.RequestServices.GetService<HostRegisteredEditMedia>();
        return HostLibraryMutation.RunAsync<UploadRegisteredNativeEditMediaRange, RegisteredNativeEditMediaProgress>(
            libraryId, context, verifier, (library, caller, request, cancellation) => media?.UploadAsync(library, caller, request, cancellation) ??
                Task.FromResult<HostOutcome<RegisteredNativeEditMediaProgress>>(new HostOutcome<RegisteredNativeEditMediaProgress>.Unavailable("registered-edit-media-not-configured")),
            "registered-edit-media-upload", token, observeActivity: false);
    }

    private static Task<IResult> ReadRangeAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        CancellationToken token)
    {
        SetRangeRequestBounds(context);
        var media = context.RequestServices.GetService<HostRegisteredEditMedia>();
        return HostLibraryMutation.RunAsync<ReadRegisteredNativeEditMediaRange, RegisteredNativeEditMediaRange>(
            libraryId, context, verifier, (library, caller, request, cancellation) => media?.ReadRangeAsync(library, caller, request, cancellation) ??
                Task.FromResult<HostOutcome<RegisteredNativeEditMediaRange>>(new HostOutcome<RegisteredNativeEditMediaRange>.Unavailable("registered-edit-media-not-configured")),
            "registered-edit-media-range", token, observeActivity: false);
    }

    private static void SetRangeRequestBounds(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = Math.Min(size.MaxRequestBodySize ?? long.MaxValue, 4 * NativeReplicaMedia.RangeBytes);
    }
}
