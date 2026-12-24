using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Pins the exact local catalog and registered snapshot at favorite review time.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review constrains approval to the selected native library.</remarks>
public sealed record RegisteredNativeListenerSelection(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId, long BindingRevision);

/// <summary>Identifies active Registered native selection for normal listener changes.</summary>
public interface IRegisteredNativeListenerRecords : ILibraryListenerRecords
{
    Task<Outcome<RegisteredNativeListenerSelection?>> ReadNativeSelectionAsync(LibraryRecordScope scope, Guid track, CancellationToken token);
}

/// <summary>Preflights the already sealed selected Registered native favorites before any physical batch effect.</summary>
public interface IRegisteredNativeFavoriteBatchStore
{
    Task<Outcome<long>> PrepareRegisteredNativeFavoritesAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operation, CancellationToken token);
}
