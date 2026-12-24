using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;

namespace BeetsMan.Desktop.Bootstrap;

public sealed partial class DesktopStartup
{
    /// <summary>Registers the private recovery projection for the configured desktop and library.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-recovery-snapshot keeps offline lookup independent of active native selection.</remarks>
    private void RegisterNativeRecoverySnapshots(RequestDispatcher.Builder routes, BootstrapSettings settings)
    {
        var root = Path.Combine(Path.GetDirectoryName(settings.DatabasePath)!, "native-replicas", "recovery");
        var source = host is { } connected
            ? new RegisteredNativeReplicaManifestReader(new(connected.Client, connected.Endpoint, library, origin, connected.Credentials))
            : null;
        var snapshots = storageEnvironment.IsPrivateTree(root) ? new FileNativeRecoverySnapshots(library, origin, root, source) : null;
        new NativeRecoverySnapshotHandlers(library, origin, snapshots).Register(routes);
    }
}
