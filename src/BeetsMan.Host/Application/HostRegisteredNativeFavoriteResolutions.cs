using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

internal interface IHostRegisteredNativeFavoriteResolutionStore
{
    Task<HostOutcome<RegisteredNativeFavoriteResolutionReceipt>> ResolveRegisteredNativeFavoriteAsync(Guid library,
        AuthenticatedHostInstance caller, SubmitRegisteredNativeFavoriteResolution request, CancellationToken token);
}

internal static class HostRegisteredNativeFavoriteResolutions
{
    /// <summary>Resolves the explicitly reviewed favorite only through the same current authenticated native owner.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation require original exact Registered authorization.</remarks>
    internal static Task<HostOutcome<RegisteredNativeFavoriteResolutionReceipt>> ResolveFavoriteAsync(Guid library, IHostRegisteredNativeEditStore store,
        Guid requestedLibrary, AuthenticatedHostInstance caller, SubmitRegisteredNativeFavoriteResolution request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library
            ? store is IHostRegisteredNativeFavoriteResolutionStore resolution ? resolution.ResolveRegisteredNativeFavoriteAsync(library, caller, request, token)
                : Task.FromResult<HostOutcome<RegisteredNativeFavoriteResolutionReceipt>>(new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Unavailable(
                    "registered-native-favorite-resolution-unavailable"))
            : Task.FromResult<HostOutcome<RegisteredNativeFavoriteResolutionReceipt>>(new HostOutcome<RegisteredNativeFavoriteResolutionReceipt>.Forbidden());
}
