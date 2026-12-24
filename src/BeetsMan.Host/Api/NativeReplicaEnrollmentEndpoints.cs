using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BeetsMan.Host.Api;

/// <summary>Maps authenticated enrollment and consent commands for registered desktop complete replication.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment uses the existing scoped host verifier for each independent actor.</remarks>
internal static class NativeReplicaEnrollmentEndpoints
{
    /// <summary>Registers the offer, decision, status and revocation routes.</summary>
    internal static void MapNativeReplicaEnrollment(this IEndpointRouteBuilder routes)
    {
        routes.MapGet(NativeReplicaEnrollmentRoutes.DirectoryPattern, ListAsync);
        routes.MapGet(NativeReplicaEnrollmentRoutes.AgreementPattern, ReadAsync);
        routes.MapPost(NativeReplicaEnrollmentRoutes.AgreementPattern, OfferAsync);
        routes.MapPost(NativeReplicaEnrollmentRoutes.DecisionPattern, DecideAsync);
        routes.MapPost(NativeReplicaEnrollmentRoutes.RevokePattern, RevokeAsync);
    }

    private static async Task<IResult> ListAsync(Guid libraryId, HttpContext context, IHostAccessTokenVerifier verifier,
        IHostNativeReplicaEnrollment enrollment, CancellationToken token)
    {
        const string operation = "native-replica-enrollment-directory";
        context.Response.Headers.CacheControl = "no-store";
        var (caller, failure) = await HostLibraryMutation.AuthorizeAsync(libraryId, context, verifier, operation, token).ConfigureAwait(false);
        if (failure is not null)
            return failure;
        var result = await enrollment.ListAsync(libraryId, caller!, token).ConfigureAwait(false);
        return result is HostOutcome<NativeReplicaEnrollmentDirectory>.Success { Value: var directory }
            ? Results.Json(directory, NativeReplicaEnrollmentJson.Default.NativeReplicaEnrollmentDirectory)
            : HostLibraryMutation.ToHttpResult(result, operation);
    }

    private static async Task<IResult> ReadAsync(Guid libraryId, Guid agreementId, HttpContext context, IHostAccessTokenVerifier verifier,
        IHostNativeReplicaEnrollment enrollment, CancellationToken token)
    {
        const string operation = "native-replica-enrollment";
        context.Response.Headers.CacheControl = "no-store";
        var (caller, failure) = await HostLibraryMutation.AuthorizeAsync(libraryId, context, verifier, operation, token).ConfigureAwait(false);
        return failure ?? HostLibraryMutation.ToHttpResult(
            await enrollment.ReadAsync(libraryId, agreementId, caller!, token).ConfigureAwait(false), operation);
    }

    private static Task<IResult> OfferAsync(Guid libraryId, Guid agreementId, HttpContext context, IHostAccessTokenVerifier verifier,
        IHostNativeReplicaEnrollment enrollment, CancellationToken token) =>
        RunAsync<NativeReplicaEnrollmentOffer>(libraryId, context, verifier, (library, caller, offer, ct) =>
            enrollment.OfferAsync(library, agreementId, caller, offer, ct), "native-replica-offer", token);

    private static Task<IResult> DecideAsync(Guid libraryId, Guid agreementId, HttpContext context, IHostAccessTokenVerifier verifier,
        IHostNativeReplicaEnrollment enrollment, CancellationToken token) =>
        RunAsync<NativeReplicaEnrollmentDecision>(libraryId, context, verifier, (library, caller, decision, ct) =>
            enrollment.DecideAsync(library, agreementId, caller, decision, ct), "native-replica-decision", token);

    private static Task<IResult> RevokeAsync(Guid libraryId, Guid agreementId, HttpContext context, IHostAccessTokenVerifier verifier,
        IHostNativeReplicaEnrollment enrollment, CancellationToken token) =>
        RunAsync<NativeReplicaEnrollmentRevocation>(libraryId, context, verifier, (library, caller, revocation, ct) =>
            enrollment.RevokeAsync(library, agreementId, caller, revocation, ct), "native-replica-revocation", token);

    private static Task<IResult> RunAsync<TCommand>(Guid library, HttpContext context, IHostAccessTokenVerifier verifier,
        Func<Guid, AuthenticatedHostInstance, TCommand, CancellationToken, Task<HostOutcome<NativeReplicaEnrollmentSnapshot>>> execute,
        string operation, CancellationToken token) where TCommand : class
    {
        context.Response.Headers.CacheControl = "no-store";
        return HostLibraryMutation.RunAsync(library, context, verifier, execute, operation, token);
    }
}
