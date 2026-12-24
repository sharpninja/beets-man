using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Bootstrap;

public sealed partial class DesktopStartup
{
    /// <summary>Composes an authenticated owning native delta once a Registered Host baseline is active.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation integrates native receipts with existing automatic and manual replica refresh.</remarks>
    private RegisteredNativeMetadataReconciler? RegisterRegisteredNativeEdits(RequestDispatcher.Builder routes,
        LiteDbDesktopPlaylistStore store, LiteDbCatalogReader catalog, INativeLibraryWorker worker)
    {
        if (host is not { } connected)
            return null;
        var transport = new HttpRegisteredNativeEditsHost(connected.Client, connected.Endpoint, library, origin, connected.Credentials);
        new RegisteredNativePlaylistCompetitions(library, origin, store, transport,
            selection => catalog.UsesNativeSelection(selection.LocalCatalogId, selection.AgreementId, selection.SnapshotId)).Register(routes);
        new RegisteredNativePlaylistRecipientCompetitions(library, origin, store, transport,
            selection => catalog.UsesNativeSelection(selection.LocalCatalogId, selection.AgreementId, selection.SnapshotId)).Register(routes);
        return new RegisteredNativeMetadataReconciler(library, origin, store, transport, worker,
            selection => catalog.UsesNativeSelection(selection.Binding.LocalCatalogId, selection.Access.Enrollment.AgreementId, selection.Access.SnapshotId),
            FaultLogger);
    }
}
