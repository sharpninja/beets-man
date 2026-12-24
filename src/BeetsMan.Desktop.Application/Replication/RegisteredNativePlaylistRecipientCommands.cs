using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Shows the whole authenticated foreign group, its local incumbents, and the independently read Host editions.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation exposes held inbound changes even when the author outbox is empty.</remarks>
public sealed record RegisteredNativePlaylistRecipientConflictReview(RegisteredNativePlaylistRecipientReview Review,
    RegisteredPlaylistIncumbent[] Local);

public sealed record GetRegisteredNativePlaylistRecipientConflict : IQuery<RegisteredNativePlaylistRecipientConflictReview?>;

public sealed record ResolveRegisteredNativePlaylistRecipientCompetition(RegisteredNativePlaylistRecipientConflictReview Review,
    RegisteredNativeAppConflictChoice Choice) : ICommand<RegisteredNativePlaylistRecipientReceipt>;
