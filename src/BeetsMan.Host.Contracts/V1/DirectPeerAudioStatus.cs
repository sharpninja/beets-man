namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Reports the outcome of admission or durable file publication.</summary>
/// <remarks>2026-11-30: Distinguishes reuse, verified transfer, and conflicts for FR-PEERSYNC-001#ac-missing-audio.</remarks>
/// <remarks>2026-12-05: The native physical audio owner shares these established dispositions across transport implementations.</remarks>
public enum DirectPeerAudioStatus { Existing, Queued, Staging, Publishing, Available, DestinationConflict, Cancelled, Failed }
