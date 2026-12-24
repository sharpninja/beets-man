using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BeetsMan.Host.Api;

/// <summary>Exposes scoped native baseline audio through the registered HTTPS authorization boundary.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment requires the current complete agreement on every file request.</remarks>
internal static class RegisteredNativeReplicaAudioEndpoints
{
    /// <summary>Maps immutable registered audio offers and their individually verified ranges.</summary>
    internal static void MapRegisteredNativeAudio(this IEndpointRouteBuilder routes)
    {
        routes.MapPost(RegisteredNativeReplicaAudioRoutes.ManifestPattern, ReadManifestAsync);
        routes.MapPost(RegisteredNativeReplicaAudioRoutes.RangePattern, ReadRangeAsync);
    }

    private static Task<IResult> ReadManifestAsync(Guid libraryId, Guid snapshotId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeReplicaAudio audio, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<RegisteredNativeReplicaAudioRequest, NativeApprovedReplicaMedia>(
            libraryId, context, verifier, (library, caller, request, cancellation) => audio.ReadManifestAsync(library, snapshotId, caller, request, cancellation),
            "native-replica-audio-manifest", token);
    }

    private static Task<IResult> ReadRangeAsync(Guid libraryId, Guid snapshotId, Guid fileId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostRegisteredNativeReplicaAudio audio, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<RegisteredNativeReplicaAudioRangeRead, NativeReplicaMediaRange>(
            libraryId, context, verifier, (library, caller, request, cancellation) => audio.ReadRangeAsync(library, snapshotId, fileId, caller, request, cancellation),
            "native-replica-audio-range", token, observeActivity: false);
    }
}
