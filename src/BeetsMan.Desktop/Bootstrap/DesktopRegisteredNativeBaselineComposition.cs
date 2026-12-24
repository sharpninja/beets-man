using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Native;

namespace BeetsMan.Desktop.Bootstrap;

public sealed partial class DesktopStartup
{
    /// <summary>Registers the complete Host baseline using the existing private desktop store and authenticated host binding.</summary>
    private void RegisterRegisteredNativeBaseline(RequestDispatcher.Builder routes, LiteDbDesktopPlaylistStore store, BootstrapSettings settings,
        Func<CancellationToken, Task<Outcome<NativeLibraryActivation>>> activate)
    {
        IRegisteredNativeReplicaBaselineWorkspace? workspace = null;
        IRegisteredNativeReplicaAudioWorkspace? audio = null;
        if (host is { } connected)
        {
            var stage = Path.Combine(Path.GetDirectoryName(settings.DatabasePath)!, "native-replicas", "registered-receiving");
            if (storageEnvironment.IsPrivateTree(stage))
            {
                var enrollment = new HttpRegisteredNativeReplicaEnrollmentHost(connected.Client, connected.Endpoint, library, origin,
                    connected.Credentials);
                workspace = new RegisteredNativeReplicaBaselineWorkspace(store, enrollment,
                    new HttpRegisteredNativeReplicaBaselineHost(connected.Client, connected.Endpoint, library, origin, connected.Credentials),
                    new NativeLibraryProcessClient(), stage, activate);
                audio = new RegisteredNativeReplicaAudioWorkspace(store, enrollment,
                    new HttpRegisteredNativeReplicaAudioHost(connected.Client, connected.Endpoint, library, origin, connected.Credentials), stage);
            }
        }
        new RegisteredNativeReplicaBaselineHandlers(library, origin, workspace).Register(routes);
        new RegisteredNativeReplicaAudioHandlers(library, origin, audio).Register(routes);
        new RegisteredNativeReplicaSetupHandler(library, origin, store).Register(routes);
    }
}
