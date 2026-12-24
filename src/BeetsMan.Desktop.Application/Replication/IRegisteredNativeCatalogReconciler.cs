using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Resumes the owning registered native catalog after its separately approved baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes the active native workspace from a legacy projected replica.</remarks>
public interface IRegisteredNativeCatalogReconciler
{
    Task<Outcome<RegisteredNativeCatalogRefresh?>> RefreshAsync(ReplicationState current, CancellationToken token);
    Task<Outcome<bool>> HasBaselineAsync(CancellationToken token);
}

/// <summary>Returns the actual committed state and last authenticated Host observation from native reconciliation.</summary>
/// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate distinguishes the verified local cursor from the current Host head.</remarks>
public sealed record RegisteredNativeCatalogRefresh(ReplicationState State, long LatestHostPosition);
