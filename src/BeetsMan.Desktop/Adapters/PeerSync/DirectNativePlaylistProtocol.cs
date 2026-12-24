using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Requests the next complete app-owned commit in an admitted Direct replica scope.</summary>
internal sealed record DirectNativePlaylistPoll(DirectNativeEditScope Scope, long ReceivedThrough, DirectNativePlaylistAck? LatestAcknowledgment,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectNativeAppSupersession? LatestSupersession = null);

/// <summary>Preserves app-owned editions from one local transaction and its predecessor in this stream.</summary>
internal sealed record DirectNativePlaylistFrame(DirectNativeEditScope Scope, long PreviousRevision, long CatalogRevision,
    NativeDirectPlaylistDelivery[] Editions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeDirectListenerDelivery[]? Records = null);

/// <summary>Identifies a playlist commit independently verified by the receiving desktop.</summary>
internal sealed record DirectNativePlaylistAck(DirectNativeEditScope Scope, long PreviousRevision, long CatalogRevision, string FrameSha256);

/// <summary>Describes the durable position and its original independent readback for reconnect.</summary>
internal sealed record DirectNativePlaylistProgress(long ThroughRevision, DirectNativePlaylistAck? LatestAcknowledgment,
    DirectNativeAppSupersession? LatestSupersession = null);

[JsonSerializable(typeof(DirectNativePlaylistPoll))]
[JsonSerializable(typeof(DirectNativePlaylistFrame))]
[JsonSerializable(typeof(DirectNativePlaylistAck))]
[JsonSerializable(typeof(PublishedPlaylist))]
[JsonSerializable(typeof(NativeDirectListenerDelivery))]
[JsonSerializable(typeof(CatalogFeedChange))]
internal sealed partial class DirectNativePlaylistJson : JsonSerializerContext
{
    internal static string Fingerprint(DirectNativePlaylistFrame frame) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(frame, Default.DirectNativePlaylistFrame)));

    internal static string FingerprintEdition(PublishedPlaylist playlist) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(playlist, Default.PublishedPlaylist)));
}
