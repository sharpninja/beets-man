using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;

namespace BeetsMan.Desktop.Bootstrap;

public sealed partial class DesktopStartup
{
    /// <summary>Binds the registered scope's Sync queries and commands to the same authenticated host adapter.</summary>
    /// <remarks>2026-11-25: Compose FR-FILESYNC-001#ac-mirror, ac-layouts, ac-safety and ac-playlist-drop before binding screens.</remarks>
    /// <remarks>2026-11-26: Expose a typed unavailable result to standalone consumers for FR-DISPATCH-001#ac-responsive.</remarks>
    private IAndroidArrivalHost? RegisterMediaSync(RequestDispatcher.Builder routes)
    {
        if (host is not { } registered)
        {
            routes.RegisterQuery<GetMediaSyncState, MediaSyncState>(new StandaloneMediaState());
            return null;
        }
        var media = new HttpDevicePlaylistExportHost(registered.Client, registered.Endpoint, library, registered.Credentials);
        var queries = new DeviceExportQueryHandlers(media);
        routes.RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(queries)
            .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(queries)
            .RegisterCommand<StagePlaylistForDevice, DeviceExportPlan>(new StagePlaylistForDeviceHandler(media));
        new DeviceSyncListEditHandlers(media).Register(routes);
        new DeviceExportCommandHandlers(media).Register(routes);
        new DeviceExportTransferHandlers(media).Register(routes);
        new MediaMirrorHandlers(media).Register(routes);
        return media;
    }

    /// <summary>Returns the desktop's lack of a registered media host as a normal dependency result.</summary>
    private sealed class StandaloneMediaState : IQueryHandler<GetMediaSyncState, MediaSyncState>
    {
        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<MediaSyncState>>(token.IsCancellationRequested ? new Outcome<MediaSyncState>.Cancelled() :
                new Outcome<MediaSyncState>.DependencyFailure("media-sync-host-required", false));
    }
}
