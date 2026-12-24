using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Owns the desktop's native setup, migration and activation handlers for one workspace lifetime.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract composes the same worker and owning app repository for startup and CQRS.</remarks>
internal sealed class NativeDesktopConfiguration(NativeReferenceMigrationScope scope, LiteDbDesktopPlaylistStore store,
    INativeLibraryWorker worker, LiteDbCatalogReader reader, Guid origin) : IDisposable
{
    private readonly NativeLibraryHandlers selection = new(scope.ProfileId, scope.LegacyLibraryId, store, worker,
        token => store.ReadSelectedRegisteredNativeBindingAsync(scope.LegacyLibraryId, origin, token),
        store, origin, () => reader.ActiveNativeLocalCatalogId);
    private readonly NativeReferenceMigrationHandlers migration = new(scope, store, store, worker);
    private readonly NativeConfiguredItemWriteHandlers configuredWrites = new(origin, new NativeConfiguredItemWorkspace(scope, store, worker, reader, origin));
    private readonly NativeCatalogActivation activation = new(scope, store, store, new(store, worker), reader,
        token => store.ReadSelectedRegisteredNativeReplicaAsync(scope.LegacyLibraryId, origin, token));

    /// <summary>Reopens the selected binding at workspace startup before playback or the Library sees its catalog.</summary>
    internal Task<Outcome<NativeLibraryActivation>> OpenAsync(CancellationToken token) => activation.RefreshAsync(token);

    internal void UseLibraryBatch(LibraryBatchHandlers handlers) => configuredWrites.UseLibraryBatch(handlers);

    /// <summary>Registers the native setup and reference migration requests for the active profile.</summary>
    internal void Register(RequestDispatcher.Builder routes)
    {
        reader.UseRegisteredNativeReadback(activation.RefreshAsync);
        selection.Register(routes);
        migration.Register(routes);
        configuredWrites.Register(routes);
        routes.RegisterCommand<RefreshNativeLibraryCatalog, NativeLibraryActivation>(activation);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        activation.Dispose();
        migration.Dispose();
        selection.Dispose();
        configuredWrites.Dispose();
    }
}
