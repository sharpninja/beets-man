using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Extensions;

/// <summary>Owns worker activation, failure, and retirement independently of navigation and playback.</summary>
/// <remarks>2026-11-25: Supervise exact trusted versions, detach failed contributions, and suppress activation in recovery for FR-PLUGINS-001#ac-recovery.</remarks>
/// <remarks>2026-11-26: Correlate observed failures and scope explicit worker replacements for SCR24 and FR-PLUGINS-001#ac-recovery.</remarks>
public sealed partial class PluginWorkerSupervisor(IPluginWorkerFactory factory, bool recoveryMode = false,
    Action<PluginPackage, PluginWorkerFailure>? reportFailure = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<(string Id, string Version), WorkerEntry> entries = new();
    private readonly Dictionary<string, Task> retirements = new(StringComparer.Ordinal);
    private PluginRegistrySnapshot registry = new(0, []);
    private long revision;
    private Task? shutdown;

    /// <summary>Reconciles the latest registry and returns the current filtered runtime projection.</summary>
    public PluginState Observe(PluginRegistrySnapshot snapshot, string? id = null, string? version = null)
    {
        lock (gate)
        {
            Reconcile(snapshot);
            return Project(id, version);
        }
    }

    /// <summary>Checks live processes against the last committed registry without reading persistence again.</summary>
    public PluginState? Poll(long previousRevision)
    {
        lock (gate)
        {
            Reconcile(registry);
            return revision == previousRevision ? null : Project(null, null);
        }
    }

    /// <summary>Retires any current instance of a trusted version and queues a fresh verification.</summary>
    /// <remarks>2026-11-26: Permit exact-package recovery and keep the last observed failure for FR-PLUGINS-001#ac-recovery.</remarks>
    public Outcome<PluginState> Restart(PluginRegistrySnapshot snapshot, string id, string version)
    {
        lock (gate)
        {
            Reconcile(snapshot);
            if (shutdown is not null || recoveryMode)
                return new Outcome<PluginState>.Invalid([new("plugin-workers-disabled")]);
            var package = registry.Versions.FirstOrDefault(item => Key(item.Package) == (id, version));
            if (package is null || !CanRun(package))
                return new Outcome<PluginState>.Invalid([new("plugin-worker-not-authorized")]);
            if (entries.Remove((id, version), out var previous))
                Retire(previous);
            QueueStart(package, previous);
            Advance();
            return new Outcome<PluginState>.Success(Project(null, null));
        }
    }

    /// <summary>Cancels startup attempts and joins all owned child cleanup before closing the workspace.</summary>
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (shutdown is null)
            {
                foreach (var entry in entries.Values)
                    Retire(entry);
                entries.Clear();
                shutdown = Task.WhenAll(retirements.Values);
            }
            return new(shutdown);
        }
    }

    private void Reconcile(PluginRegistrySnapshot snapshot)
    {
        if (shutdown is not null)
            return;
        foreach (var key in retirements.Where(item => item.Value.IsCompletedSuccessfully).Select(item => item.Key).ToArray())
            retirements.Remove(key);
        if (snapshot.Revision > registry.Revision)
        {
            registry = snapshot;
            revision = Math.Max(checked(revision + 1), snapshot.Revision);
        }
        if (recoveryMode)
            return;
        var allowed = registry.Versions.Where(CanRun).ToDictionary(item => Key(item.Package));
        foreach (var (key, entry) in entries.ToArray())
        {
            if (!allowed.TryGetValue(key, out var item) || item.Package.ArchiveSha256 != entry.Package.ArchiveSha256)
            {
                entries.Remove(key);
                Retire(entry);
            }
        }
        foreach (var (key, item) in allowed)
        {
            if (entries.TryGetValue(key, out var entry))
                ObserveEntry(entry);
            else
                QueueStart(item);
        }
    }

    /// <summary>Starts a new activation and carries diagnostics and visualization eligibility through an explicit restart of the same archive.</summary>
    /// <remarks>2026-11-26: Verify each activation afresh for FR-PLUGINS-001#ac-recovery.</remarks>
    private void QueueStart(InstalledPluginPackage item, WorkerEntry? previous = null)
    {
        var entry = new WorkerEntry(item.Package);
        entry.RestartLineage = entry.ActivationId;
        if (previous is not null && previous.Package.ArchiveSha256 == item.Package.ArchiveSha256)
        {
            entry.RestartLineage = previous.RestartLineage;
            entry.LastResponseAt = previous.Worker?.LastResponseAt ?? previous.LastResponseAt;
            entry.LastFailure = previous.LastFailure;
        }
        var prior = retirements.GetValueOrDefault(item.Package.PluginId) ?? Task.CompletedTask;
        entry.Attempt = Task.Run(async () =>
        {
            await prior.WaitAsync(entry.Lifetime.Token).ConfigureAwait(false);
            return await factory.StartAsync(item, entry.Lifetime.Token).ConfigureAwait(false);
        });
        entries.Add(Key(item.Package), entry);
    }

    /// <summary>Observes worker readiness or records the last response and failure on exit.</summary>
    /// <remarks>2026-11-26: Keep SCR24 evidence when its worker stops for FR-PLUGINS-001#ac-recovery.</remarks>
    private void ObserveEntry(WorkerEntry entry)
    {
        if (entry.Status == PluginWorkerStatus.Starting && entry.Attempt.IsCompleted)
        {
            if (entry.Attempt.IsCompletedSuccessfully && entry.Attempt.Result is Outcome<IPluginWorker>.Success active)
            {
                entry.Worker = active.Value;
                entry.Status = PluginWorkerStatus.Ready;
                Advance();
            }
            else
            {
                var outcome = entry.Attempt.IsCompletedSuccessfully ? entry.Attempt.Result : null;
                _ = entry.Attempt.Exception;
                Fail(entry, outcome switch
                {
                    Outcome<IPluginWorker>.DependencyFailure failed => failed.Code,
                    Outcome<IPluginWorker>.Invalid invalid => invalid.Issues.FirstOrDefault()?.Code ?? "plugin-worker-start-failed",
                    _ => "plugin-worker-start-failed"
                });
            }
        }
        if (entry.Worker is { HasExited: true } exited)
        {
            entry.LastResponseAt = exited.LastResponseAt ?? entry.LastResponseAt;
            entry.Worker = null;
            exited.Dispose();
            Fail(entry, exited.FailureCode ?? "plugin-worker-exited");
        }
    }

    /// <summary>Records and reports one failure with a common correlation ID.</summary>
    /// <remarks>2026-11-26: Match the SCR24 failure and ILogger event for FR-PLUGINS-001#ac-recovery.</remarks>
    private void Fail(WorkerEntry entry, string code)
    {
        entry.Status = PluginWorkerStatus.Failed;
        var failure = new PluginWorkerFailure(code, Guid.NewGuid(), DateTimeOffset.UtcNow);
        entry.LastFailure = failure;
        Advance();
        reportFailure?.Invoke(entry.Package, failure);
    }

    private void Retire(WorkerEntry entry)
    {
        var prior = retirements.GetValueOrDefault(entry.Package.PluginId) ?? Task.CompletedTask;
        retirements[entry.Package.PluginId] = Task.Run(async () =>
        {
            await entry.Lifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                if (entry.Status == PluginWorkerStatus.Starting && await entry.Attempt.ConfigureAwait(false) is Outcome<IPluginWorker>.Success pending)
                    pending.Value.Dispose();
                else
                    entry.Worker?.Dispose();
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException) { }
            finally { entry.Lifetime.Dispose(); }
            await prior.ConfigureAwait(false);
        });
    }

    /// <summary>Projects the installed declaration separately from the worker's negotiated contributions.</summary>
    /// <remarks>2026-11-26: Include the stopped package in SCR23 review for FR-PLUGINS-001#ac-manage.</remarks>
    /// <remarks>2026-11-26: Project observed activity and failure for SCR24 and FR-PLUGINS-001#ac-recovery.</remarks>
    private PluginState Project(string? id, string? version) => new(revision,
        [.. registry.Versions.Where(item => (id is null || item.Package.PluginId == id) && (version is null || item.Package.Version == version))
            .OrderBy(item => item.Package.PluginId, StringComparer.Ordinal).ThenBy(item => item.Package.Version, StringComparer.Ordinal)
            .Select(item =>
            {
                var live = entries.GetValueOrDefault(Key(item.Package));
                return new PluginInfo(item.Package.PluginId, item.Package.Version, item.Trust, item.Enabled, live?.Status ?? PluginWorkerStatus.Stopped,
                    live?.Worker?.Contributions ?? [], live?.CurrentFailure, item.Package.Compatible, live?.Worker is not null ? live.ActivationId : null,
                    live?.Worker?.Visualizations ?? [])
                {
                    VerifiedPackage = item.Package,
                    LastResponseAt = live?.Worker?.LastResponseAt ?? live?.LastResponseAt,
                    LastFailure = live?.LastFailure
                };
            })], recoveryMode);

    /// <summary>Returns live support for an offered visualization and the activation it belongs to.</summary>
    /// <remarks>2026-11-25: Keep telemetry within the exact approved worker for FR-PLUGINS-001#ac-visualize.</remarks>
    /// <remarks>2026-11-26: Identify explicitly restarted activations separately for FR-PLUGINS-001#ac-recovery.</remarks>
    internal (Guid? Activation, IPluginWorker? Worker, string? Failure, Guid? RestartLineage) FindVisualization(string id, string version, string contribution)
    {
        lock (gate)
        {
            Reconcile(registry);
            var entry = entries.GetValueOrDefault((id, version));
            return entry?.Worker is { } worker && worker.Visualizations.Contains(contribution)
                ? (entry.ActivationId, worker, null, entry.RestartLineage) : (null, null, entry?.CurrentFailure, null);
        }
    }

    private static (string Id, string Version) Key(PluginPackage package) => (package.PluginId, package.Version);
    private static bool CanRun(InstalledPluginPackage item) => item is { Enabled: true, Trust: PluginTrust.Local, Package.Compatible: true };
    private void Advance() => revision = checked(revision + 1);

    /// <summary>Holds the identity and observations of one activation of an admitted archive.</summary>
    /// <remarks>2026-11-26: Preserve failure evidence and explicit restart identity for FR-PLUGINS-001#ac-recovery.</remarks>
    private sealed class WorkerEntry(PluginPackage package)
    {
        internal Guid ActivationId { get; } = Guid.NewGuid();
        internal Guid RestartLineage { get; set; }
        internal PluginPackage Package { get; } = package;
        internal CancellationTokenSource Lifetime { get; } = new();
        internal Task<Outcome<IPluginWorker>> Attempt { get; set; } = null!;
        internal PluginWorkerStatus Status { get; set; } = PluginWorkerStatus.Starting;
        internal IPluginWorker? Worker { get; set; }
        internal DateTimeOffset? LastResponseAt { get; set; }
        internal PluginWorkerFailure? LastFailure { get; set; }
        internal string? CurrentFailure => Status == PluginWorkerStatus.Failed ? LastFailure?.Code : null;
    }
}
