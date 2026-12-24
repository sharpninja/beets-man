using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Resumes the separate rating stream from its verified recipient cursor and most recent durable receipt.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains the original rating operation and prevents publication gaps.</remarks>
internal sealed record DirectNativeRatingPoll(DirectNativeEditScope Scope, long ThroughPosition, DirectNativeRatingAck? LatestAcknowledgment,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectNativeRatingSupersession? LatestSupersession = null);

/// <summary>Acknowledges only the exact independently applied rating, in its original replica direction.</summary>
internal sealed record DirectNativeRatingAck(DirectNativeEditScope Scope, long Position, Guid OperationId, string DeliveryDigest);

/// <summary>Contains the recipient's durable native rating cursor, independently of metadata and playlists.</summary>
internal sealed record DirectNativeRatingProgress(long ThroughPosition, DirectNativeRatingAck? LatestAcknowledgment,
    DirectNativeRatingSupersession? LatestSupersession = null);

/// <summary>Encodes the optional next rating without using a changed-rating sentinel.</summary>
internal sealed record DirectNativeRatingReply(DirectNativeEditScope Scope, long ThroughPosition, NativeRatingDelivery? Delivery);

[JsonSerializable(typeof(DirectNativeRatingPoll))]
[JsonSerializable(typeof(DirectNativeRatingReply))]
[JsonSerializable(typeof(DirectNativeRatingAck))]
internal sealed partial class DirectNativeRatingJson : JsonSerializerContext;
