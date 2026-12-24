using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Combines exact durable author intent with the local incumbents read for review.</summary>
public sealed record RegisteredNativePlaylistLocalCompetition(RegisteredNativePlaylistDelivery Original, RegisteredPlaylistIncumbent[] Local);

/// <summary>Shows the full local and Host values that an operator can approve as one decision.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation presents ordered occurrence identities and both destination versions for every competing playlist.</remarks>
public sealed record RegisteredNativePlaylistConflictReview(RegisteredNativePlaylistLocalCompetition Local, RegisteredNativePlaylistCompetition Host);

public sealed record GetRegisteredNativePlaylistConflict : IQuery<RegisteredNativePlaylistConflictReview?>;

public sealed record ResolveRegisteredNativePlaylistConflict(RegisteredNativePlaylistConflictReview Review, RegisteredNativeAppConflictChoice Choice)
    : ICommand<RegisteredNativePlaylistSettlement>;
