using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Reads the active playback backend's stream and its saved app-local processing request.</summary>
/// <remarks>2026-12-27: Project exact capability for FR-PLAYBACKPROFILE-001#ac-system-processing without opening a device.</remarks>
public sealed record GetPlaybackOutputProcessing : IQuery<PlaybackOutputProcessingSnapshot>;

/// <summary>Read-only adapter seam for a currently running application stream.</summary>
/// <remarks>2026-12-27: Retain exact output provenance for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public interface IPlaybackOutputEndpointSource
{
    /// <summary>Gets the current stream and capability, or null when there is no identified active stream.</summary>
    PlaybackOutputEndpoint? ReadOutputEndpoint();
}

/// <summary>Reads the durable local preference without treating it as backend proof.</summary>
/// <remarks>2026-12-27: Keep app intent independent of stream capability for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public interface IPlaybackOutputProcessingPreference
{
    /// <summary>Returns the app-local saved request.</summary>
    Task<Outcome<bool>> ReadOutputProcessingPreferenceAsync(CancellationToken token);
}

/// <summary>Identifies one concrete application audio stream, independent of display labels.</summary>
/// <remarks>2026-12-27: Fence backend, physical endpoint and stream changes for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public sealed record PlaybackOutputEndpoint(string BackendId, string EndpointId, Guid StreamId, string DisplayName, bool SupportsBypass);

/// <summary>States what the current output has proved about this application's processing.</summary>
/// <remarks>2026-12-27: Distinguish the saved request from the verified result for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public enum PlaybackOutputProcessingState { Unavailable, Disabled, Requested, Active }

/// <summary>Captures a capability check for the exact current stream and request generation.</summary>
/// <remarks>2026-12-27: Reject both late success and late failure for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed record PlaybackOutputVerification(PlaybackOutputEndpoint Endpoint, long Generation);

/// <summary>Provides the requested preference and the last verified state of the current application stream.</summary>
/// <remarks>2026-12-27: Project reported capability in Playback Settings for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public sealed record PlaybackOutputProcessingSnapshot(PlaybackOutputEndpoint? Endpoint, bool Requested,
    PlaybackOutputProcessingState State, bool VerificationFailed);

/// <summary>Serializes the advisory stream request and rejects all proofs from replaced output sessions.</summary>
/// <remarks>2026-12-27: Keep verification local to the active backend generation under TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public sealed class PlaybackOutputProcessing
{
    private readonly Lock lane = new();
    private PlaybackOutputEndpoint? selected;
    private bool requested;
    private long generation;
    private bool? verification;

    /// <summary>Replaces the current native stream and returns any current request the new backend may verify.</summary>
    public PlaybackOutputVerification? Select(PlaybackOutputEndpoint? endpoint)
    {
        if (endpoint is not null && (endpoint.StreamId == Guid.Empty || string.IsNullOrWhiteSpace(endpoint.BackendId) ||
            string.IsNullOrWhiteSpace(endpoint.EndpointId)))
            throw new ArgumentException("A backend, endpoint and stream are required.", nameof(endpoint));

        lock (lane)
        {
            if (SameScope(selected, endpoint) && selected?.SupportsBypass == endpoint?.SupportsBypass)
            {
                selected = endpoint;
                return null;
            }
            selected = endpoint;
            generation = checked(generation + 1);
            verification = null;
            return Pending();
        }
    }

    /// <summary>Accepts the saved preference and returns a proof request only for a supported stream.</summary>
    public PlaybackOutputVerification? Request(bool enabled)
    {
        lock (lane)
        {
            if (requested == enabled && verification != false)
                return null;
            requested = enabled;
            generation = checked(generation + 1);
            verification = null;
            return Pending();
        }
    }

    /// <summary>Accepts only the active backend's result for this exact request and stream.</summary>
    public bool Complete(PlaybackOutputVerification attempt, bool verified)
    {
        lock (lane)
        {
            if (Pending() is not { } current || current.Generation != attempt.Generation || !SameScope(current.Endpoint, attempt.Endpoint))
                return false;
            verification = verified;
            return true;
        }
    }

    /// <summary>Returns the truthful state without changing app leveling or EQ controls.</summary>
    public PlaybackOutputProcessingSnapshot Read()
    {
        lock (lane)
        {
            var effective = selected switch
            {
                null or { SupportsBypass: false } => PlaybackOutputProcessingState.Unavailable,
                _ when !requested => PlaybackOutputProcessingState.Disabled,
                _ when verification == true => PlaybackOutputProcessingState.Active,
                _ => PlaybackOutputProcessingState.Requested
            };
            return new(selected, requested, effective, verification == false);
        }
    }

    /// <summary>Compares stream identity separately from the endpoint's current display label.</summary>
    private static bool SameScope(PlaybackOutputEndpoint? first, PlaybackOutputEndpoint? second) => first is null || second is null
        ? first is null && second is null
        : first.StreamId == second.StreamId && string.Equals(first.BackendId, second.BackendId, StringComparison.Ordinal) &&
            string.Equals(first.EndpointId, second.EndpointId, StringComparison.Ordinal);

    /// <summary>Builds a proof request only while the control lane has the exact current endpoint.</summary>
    private PlaybackOutputVerification? Pending() =>
        requested && selected is { SupportsBypass: true } endpoint ? new(endpoint, generation) : null;
}
