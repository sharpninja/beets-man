using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Controls the successive render streams that consume one SoundFlow mixer.</summary>
/// <remarks>2026-12-27: Preserve a single mixer and bind proof to the actual stream and revision for FR-PLAYBACKPROFILE-001#ac-system-processing and TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
/// <remarks>2027-01-01: Require read-only RAW eligibility before opening a client for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
/// <param name="open">Initializes an ordinary or RAW stream on the selected endpoint.</param>
/// <param name="supportsRaw">Reads declared and compatible RAW support without opening a stream.</param>
internal sealed class WindowsPlaybackRenderRoute(Func<string, bool, IWindowsPlaybackRenderStream?> open,
    Func<string, bool> supportsRaw) : IDisposable
{
    private IWindowsPlaybackRenderStream? current;
    private PlaybackOutputProcessingPreference preference;
    private string? evaluatedEndpoint;
    private bool evaluated;
    private bool rawCapable;
    private bool usesVerifiedRevision;
    private bool rawStartRejected;

    /// <summary>Returns the current output, with proof from a started RAW stream only.</summary>
    internal (PlaybackOutputEndpoint Endpoint, long? VerifiedRevision)? Read()
    {
        if (current is not { IsRunning: true } stream ||
            !string.Equals(evaluatedEndpoint, stream.EndpointId, StringComparison.Ordinal))
            return null;
        return (new("WASAPI", stream.EndpointId, stream.StreamId, stream.DisplayName, rawCapable),
            stream.Raw && usesVerifiedRevision ? preference.Revision : null);
    }

    /// <summary>Reads a result belonging to the selected app stream and the current saved request.</summary>
    /// <remarks>2026-12-30: Report actual RAW start rejection on a capable endpoint with a running ordinary fallback for TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback.</remarks>
    internal PlaybackOutputProcessingProof? ReadProof(PlaybackOutputVerification attempt)
    {
        if (!preference.Enabled || preference.Revision != attempt.PreferenceRevision ||
            Read() is not { Endpoint.SupportsBypass: true } actual ||
            actual.Endpoint.StreamId != attempt.Endpoint.StreamId ||
            !string.Equals(actual.Endpoint.EndpointId, attempt.Endpoint.EndpointId, StringComparison.Ordinal) ||
            !string.Equals(actual.Endpoint.BackendId, attempt.Endpoint.BackendId, StringComparison.Ordinal))
            return null;
        if (actual.VerifiedRevision == attempt.PreferenceRevision)
            return new(attempt, true);
        return rawStartRejected ? new(attempt, false) : null;
    }

    /// <summary>Applies the newest persisted request at the current endpoint on the serialized control path.</summary>
    /// <remarks>2026-12-27: Invalidate replaced or failed streams and leave deck state in the shared mixer for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    /// <remarks>2026-12-27: Establish endpoint capability while playing through ordinary output without starting a RAW client for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    /// <remarks>2027-01-01: Read capability without initializing RAW and preserve ordinary playback on an ineligible endpoint.</remarks>
    internal bool Apply(string? endpoint, PlaybackOutputProcessingPreference intent)
    {
        if (evaluated && intent.Revision < preference.Revision)
            return current?.IsRunning == true;
        var sameEndpoint = string.Equals(evaluatedEndpoint, endpoint, StringComparison.Ordinal);
        if (evaluated && sameEndpoint && intent == preference && current is { IsRunning: true })
            return true;

        var previousIntent = preference;
        preference = intent;
        evaluated = true;
        evaluatedEndpoint = endpoint;
        usesVerifiedRevision = false;
        rawStartRejected = false;
        rawCapable = endpoint is not null && supportsRaw(endpoint);
        if (endpoint is null)
        {
            Retire();
            return false;
        }
        if (intent.Enabled && rawCapable)
        {
            var raw = Replace(endpoint, raw: true);
            rawCapable = raw != Replacement.Unavailable;
            if (raw == Replacement.Started)
            {
                usesVerifiedRevision = true;
                return true;
            }
            rawStartRejected = raw == Replacement.StartRejected;
        }
        var ordinary = current is { IsRunning: true, Raw: false } existing &&
            string.Equals(existing.EndpointId, endpoint, StringComparison.Ordinal);
        if (ordinary || Replace(endpoint, raw: false) == Replacement.Started)
            return true;
        // Keep ordinary audio whenever possible. An obsolete RAW stream must never
        // continue to render after an Off request, a re-request, or a route change.
        if (!sameEndpoint || previousIntent != intent || current is not { IsRunning: true, Raw: false })
            Retire();
        return current?.IsRunning == true;
    }

    /// <summary>Prepares a silent candidate, then stops the old renderer before starting the candidate.</summary>
    /// <remarks>2026-12-30: Distinguish unavailable RAW initialization from an initialized client that rejects Start for TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback.</remarks>
    private Replacement Replace(string endpoint, bool raw)
    {
        var candidate = open(endpoint, raw);
        if (candidate is null)
            return Replacement.Unavailable;
        var previous = current;
        previous?.Stop();
        if (!candidate.Start())
        {
            candidate.Dispose();
            if (previous is { Raw: false } && string.Equals(previous.EndpointId, endpoint, StringComparison.Ordinal))
                previous.Start();
            return Replacement.StartRejected;
        }
        current = candidate;
        previous?.Dispose();
        return Replacement.Started;
    }

    /// <summary>Identifies the result of replacing an application render stream.</summary>
    /// <remarks>2026-12-30: Keep the startup result explicit for TEST-PLAYBACKPROFILE-001#ac-native-raw-failure-fallback.</remarks>
    private enum Replacement { Unavailable, StartRejected, Started }

    /// <summary>Releases the stream before another backend may consume the same mixer.</summary>
    private void Retire()
    {
        current?.Dispose();
        current = null;
    }

    /// <inheritdoc />
    public void Dispose() => Retire();
}

/// <summary>Represents one initialized render stream on one native endpoint.</summary>
/// <remarks>2026-12-27: Separate initialization, start, and readback for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
internal interface IWindowsPlaybackRenderStream : IDisposable
{
    /// <summary>Gets the exact Windows render endpoint identifier.</summary>
    string EndpointId { get; }
    /// <summary>Gets the endpoint name for presentation.</summary>
    string DisplayName { get; }
    /// <summary>Gets this native client incarnation identifier.</summary>
    Guid StreamId { get; }
    /// <summary>Gets whether the client was initialized with RAW.</summary>
    bool Raw { get; }
    /// <summary>Gets whether the render stream successfully started and is current.</summary>
    bool IsRunning { get; }
    /// <summary>Starts rendering and reports the actual result.</summary>
    bool Start();
    /// <summary>Stops rendering and waits until callbacks have finished.</summary>
    void Stop();
}
