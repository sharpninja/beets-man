using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeetsMan.Host.Bootstrap;

/// <summary>Composes the registered metadata baseline with the verified local Host configuration.</summary>
internal static class RegisteredNativeReplicaBaselineComposition
{
    /// <summary>Registers the private capture owner without exposing beets paths to the receiver.</summary>
    internal static void AddRegisteredNativeBaseline(this IServiceCollection services, LibraryHostOptions options)
    {
        services.TryAddSingleton<INativeLibraryWorker, NativeLibraryProcessClient>();
        services.AddSingleton<IHostNativeReplicaBaselineStore>(provider => provider.GetRequiredService<LiteDbHostPlaylistStore>());
        var locations = options.Beets is { ConfigurationPath: { } config } native
            ? new NativeLibraryLocations(config, native.CatalogPath, options.MusicRoot) : null;
        services.AddSingleton(provider => new HostNativeReplicaBaseline(options.LibraryId, locations, options.PrivateStageRoot,
            provider.GetRequiredService<INativeLibraryWorker>(), provider.GetRequiredService<IHostNativeReplicaBaselineStore>()));
        services.AddSingleton<IHostRegisteredNativeReplicaAudioStore>(provider => provider.GetRequiredService<LiteDbHostPlaylistStore>());
        services.AddSingleton(provider => new HostRegisteredNativeReplicaAudio(options.LibraryId, options.MusicRoot,
            provider.GetRequiredService<HostNativeReplicaBaseline>(), provider.GetRequiredService<IHostRegisteredNativeReplicaAudioStore>(),
            provider.GetService<HostRegisteredEditMedia>()));
    }
}
