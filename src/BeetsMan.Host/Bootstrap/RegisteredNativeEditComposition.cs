using BeetsMan.Host.Adapters.Beets;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.DependencyInjection;

namespace BeetsMan.Host.Bootstrap;

internal static class RegisteredNativeEditComposition
{
    /// <summary>Composes the actual Host native worker and owning registered metadata repository.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation uses the same private Host native configuration as baseline capture.</remarks>
    internal static void AddRegisteredNativeEdits(this IServiceCollection services, LibraryHostOptions options)
    {
        services.AddSingleton<IHostRegisteredNativeEditStore>(provider => provider.GetRequiredService<LiteDbHostPlaylistStore>());
        services.AddSingleton<IHostRegisteredEditMediaStore>(provider => provider.GetRequiredService<LiteDbHostPlaylistStore>());
        services.AddSingleton(provider => new HostRegisteredEditMedia(options.PrivateStageRoot, provider.GetRequiredService<IHostRegisteredEditMediaStore>()));
        var locations = options.Beets is { ConfigurationPath: { } config } native
            ? new NativeLibraryLocations(config, native.CatalogPath, options.MusicRoot) : null;
        services.AddSingleton(provider => new HostRegisteredNativeEdits(options.LibraryId, locations,
            provider.GetRequiredService<INativeLibraryWorker>(), provider.GetRequiredService<IHostRegisteredNativeEditStore>()));
        if (locations is not null)
            services.AddHostedService<RegisteredNativeEditRecoveryService>();
    }
}
