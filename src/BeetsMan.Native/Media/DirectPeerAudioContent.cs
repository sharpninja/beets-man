namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Identifies immutable audio bytes and their declared length.</summary>
/// <remarks>2026-11-30: Pins the accepted content for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerAudioContent(long Length, string Digest);
