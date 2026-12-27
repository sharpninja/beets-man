using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Binds the native Library workflows to each selected catalog, batch and local file owner.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag, ac-bulk-review and ac-native-update-write compose the approved native management requests in every desktop mode.</remarks>
internal sealed class NativeIntakeComposition(IMetadataLookup metadata, MediaJobCoordinator mediaJobs,
    INativeImportSourcePicker? picker, ILogger logger, Guid metadataListener)
{
    /// <summary>Registers the commands against the selected owner, batch and stock worker.</summary>
    internal void Register(RequestDispatcher.Builder routes, LiteDbDesktopPlaylistStore store,
        INativeLibraryWorker worker, LiteDbCatalogReader catalog, LibraryBatchHandlers batches)
    {
        var files = new NativeImportFiles(new NativeImportTagReader(logger), new NativeImportReplacementFileOwner());
        var intake = new NativeGuidedImportHandlers(catalog, store, worker, metadata, files, store, mediaJobs.HandleAsync,
            picker, _ => batches, logger, defaults: store, metadataListener: metadataListener);
        intake.Register(routes);
        var tags = new NativeTagEffectHandlers(catalog, store, worker, store, new DesktopNativeTagEffectFiles(logger), _ => batches);
        tags.Register(routes);
        var reviews = new NativeMaintenanceReviewStore(store);
        var effects = new NativeMaintenanceEffects(store, worker, reviews, new NativeLocalAudioFileOwner(), logger);
        var selection = new RequestDispatcher.Builder().RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(catalog)
            .Build(typeof(ResolveMusicGridSelection));
        var maintenance = new NativeMaintenanceHandlers(catalog, selection, reviews, effects, batches);
        maintenance.Register(routes);
        batches.UseNativeManagement(new NativeManagementBatchPublication(intake, tags, maintenance));
    }
}
