using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Accepts revision-pinned track ratings through the host's authenticated catalog write boundary.</summary>
/// <remarks>2026-11-27: Validate FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005 before updating the repository.</remarks>
internal sealed class HostTrackRatings(IHostTrackRatingRepository repository)
{
    /// <summary>Reads the current scoped track after a stale edit.</summary>
    internal Task<HostOutcome<TrackRatingSnapshot>> ReadAsync(Guid library, Guid track, AuthenticatedHostInstance caller, CancellationToken token) =>
        repository.ReadRatingAsync(library, track, caller, token);

    /// <summary>Validates the claimed origin, track, revision and nullable value before committing.</summary>
    internal Task<HostOutcome<SetTrackRatingReceipt>> SetAsync(Guid library, Guid track, AuthenticatedHostInstance caller,
        SetTrackRatingRequest request, CancellationToken token)
    {
        if (caller.LibraryId != library || caller.InstanceId != request.OriginInstanceId)
            return Task.FromResult<HostOutcome<SetTrackRatingReceipt>>(new HostOutcome<SetTrackRatingReceipt>.Forbidden());
        if (track == Guid.Empty || request.OperationId == Guid.Empty || request.ExpectedTrackRevision <= 0 || request.Rating is < 1 or > 5)
            return Task.FromResult<HostOutcome<SetTrackRatingReceipt>>(new HostOutcome<SetTrackRatingReceipt>.Rejected("invalid-track-rating"));
        return repository.SetRatingAsync(library, track, caller, request, token);
    }
}

/// <summary>Atomically commits the authoritative track rating, revision, operation receipt and peer deliveries.</summary>
/// <remarks>2026-11-27: Keep catalog and replay state together for FR-LIBRARY-003#ac-track-rating.</remarks>
internal interface IHostTrackRatingRepository
{
    /// <summary>Reads the current rating and track source revision.</summary>
    Task<HostOutcome<TrackRatingSnapshot>> ReadRatingAsync(Guid library, Guid track, AuthenticatedHostInstance caller, CancellationToken token);

    /// <summary>Writes the rating or returns the exact prior receipt for the same operation and request.</summary>
    Task<HostOutcome<SetTrackRatingReceipt>> SetRatingAsync(Guid library, Guid track, AuthenticatedHostInstance caller,
        SetTrackRatingRequest request, CancellationToken token);
}
