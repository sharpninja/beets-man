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

/// <summary>Reads the proof already observed by a backend that can verify its own app-stream bypass.</summary>
/// <remarks>2026-12-27: Bind the exact active stream and current request under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public interface IPlaybackOutputProcessingProofSource : IPlaybackOutputEndpointSource
{
    /// <summary>Returns an observed proof and its original attempt, or null when there is no new evidence.</summary>
    /// <remarks>The read is nonblocking and does not open, configure or change the stream.</remarks>
    PlaybackOutputProcessingProof? ReadOutputProcessingProof(PlaybackOutputVerification attempt);
}

/// <summary>Signals that the selected native output or its proof can be read again.</summary>
/// <remarks>2026-12-30: Activate mounted Settings without a caller refresh for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
public interface IPlaybackOutputChangeSource
{
    /// <summary>Signals a completed output observation outside the renderer's control lock.</summary>
    event Action? OutputProcessingChanged;
}

/// <summary>Reads the durable local preference without treating it as backend proof.</summary>
/// <remarks>2026-12-27: Keep app intent independent of stream capability for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public interface IPlaybackOutputProcessingPreference
{
    /// <summary>Returns the app-local saved request with its repository revision.</summary>
    Task<Outcome<PlaybackOutputProcessingPreference>> ReadOutputProcessingPreferenceAsync(CancellationToken token);
}

/// <summary>Identifies saved output intent even when intervening edits restore the same switch value.</summary>
/// <remarks>2026-12-27: Reject proof from an older saved request under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public readonly record struct PlaybackOutputProcessingPreference(bool Enabled, long Revision);

/// <summary>Identifies one concrete application audio stream, independent of display labels.</summary>
/// <remarks>2026-12-27: Fence backend, physical endpoint and stream changes for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public sealed record PlaybackOutputEndpoint(string BackendId, string EndpointId, Guid StreamId, string DisplayName, bool SupportsBypass);

/// <summary>States what the current output has proved about this application's processing.</summary>
/// <remarks>2026-12-27: Distinguish the saved request from the verified result for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public enum PlaybackOutputProcessingState { Unavailable, Disabled, Requested, Active }

/// <summary>Captures a capability check for the exact current stream and request generation.</summary>
/// <remarks>2026-12-27: Reject both late success and late failure for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
/// <remarks>2026-12-27: Carry the persisted revision for stream-owned proof under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public sealed record PlaybackOutputVerification(PlaybackOutputEndpoint Endpoint, long Generation, long PreferenceRevision = 0);

/// <summary>Contains the backend's observed result and the exact attempt it actually verified.</summary>
/// <remarks>2026-12-27: Reject stale proof from another stream or request under FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
public sealed record PlaybackOutputProcessingProof(PlaybackOutputVerification Attempt, bool Verified);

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
    private long preferenceRevision;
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

    /// <summary>Accepts the saved preference revision and returns a proof request only for a supported stream.</summary>
    /// <remarks>2026-12-27: Fence an Off and On between observations for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-30: Retain a current negative result until a new result or request arrives for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    public PlaybackOutputVerification? Request(bool enabled, long revision = 0)
    {
        lock (lane)
        {
            if (requested == enabled && preferenceRevision == revision)
                return null;
            requested = enabled;
            preferenceRevision = revision;
            generation = checked(generation + 1);
            verification = null;
            return Pending();
        }
    }

    /// <summary>Accepts only the active backend's result for this exact request and stream.</summary>
    /// <remarks>2026-12-27: Reject mismatched durable preference revisions for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    public bool Complete(PlaybackOutputVerification attempt, bool verified)
    {
        lock (lane)
        {
            if (Pending() is not { } current || current.Generation != attempt.Generation ||
                current.PreferenceRevision != attempt.PreferenceRevision || !SameScope(current.Endpoint, attempt.Endpoint))
                return false;
            verification = verified;
            return true;
        }
    }

    /// <summary>Captures the current supported request so a backend can return proof that still belongs to it.</summary>
    /// <remarks>2026-12-27: Leave repeat observation available for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    public PlaybackOutputVerification? CaptureVerification()
    {
        lock (lane)
            return Pending();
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
    /// <remarks>2026-12-27: Bind the verification attempt to its saved preference revision for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    private PlaybackOutputVerification? Pending() =>
        requested && selected is { SupportsBypass: true } endpoint ? new(endpoint, generation, preferenceRevision) : null;
}
