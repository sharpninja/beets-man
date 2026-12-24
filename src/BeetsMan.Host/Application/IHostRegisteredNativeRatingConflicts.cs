using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Owns current Registered rating reviews and distinct scoped Host settlements.</summary>
internal interface IHostRegisteredNativeRatingConflicts
{
    Task<HostOutcome<RegisteredNativeRatingCompetition>> ReadRatingConflictAsync(Guid library, AuthenticatedHostInstance caller,
        ReadRegisteredNativeRatingConflict query, CancellationToken token);

    Task<HostOutcome<RegisteredNativeRatingSettlement>> ResolveRatingConflictAsync(Guid library, AuthenticatedHostInstance caller,
        ResolveRegisteredNativeRatingCompetition request, CancellationToken token);
}
