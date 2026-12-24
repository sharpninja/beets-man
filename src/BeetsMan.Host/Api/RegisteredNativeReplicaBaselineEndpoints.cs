using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BeetsMan.Host.Api;

/// <summary>Exposes the registered complete metadata baseline over the existing authenticated Host boundary.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-baseline-resume require the exact live approved scope per range.</remarks>
internal static class RegisteredNativeReplicaBaselineEndpoints
{
    /// <summary>Maps the authenticated snapshot capture and range replay route.</summary>
    internal static void MapRegisteredNativeBaseline(this IEndpointRouteBuilder routes)
    {
        routes.MapPost(RegisteredNativeReplicaBaselineRoute.Pattern, ReadBaselineAsync);
        routes.MapPost(RegisteredNativeReplicaBaselineRoute.RecoveryPattern, ReadRecoveryAsync);
        routes.MapRegisteredNativeAudio();
    }

    private static Task<IResult> ReadBaselineAsync(Guid libraryId, Guid snapshotId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostNativeReplicaBaseline baseline, CancellationToken token) => ReadAsync(libraryId, snapshotId, context, verifier, baseline, false, token);

    private static Task<IResult> ReadRecoveryAsync(Guid libraryId, Guid snapshotId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostNativeReplicaBaseline baseline, CancellationToken token) => ReadAsync(libraryId, snapshotId, context, verifier, baseline, true, token);

    private static Task<IResult> ReadAsync(Guid libraryId, Guid snapshotId, HttpContext context, IHostAccessTokenVerifier verifier,
        HostNativeReplicaBaseline baseline, bool existingOnly, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync<RegisteredNativeReplicaBaselineRead, RegisteredNativeReplicaBaselineChunk>(
            libraryId, context, verifier, (library, caller, read, cancellation) => baseline.ReadAsync(library, snapshotId, caller, read, cancellation, existingOnly),
            "native-replica-baseline", token, observeActivity: !existingOnly);
    }
}
