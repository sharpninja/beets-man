using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Schedules application-driven state changes on the presentation thread.</summary>
/// <remarks>2026-11-24: Establish the scheduler seam for FR-DISPATCH-001#ac-update and TEST-DISPATCH-001.</remarks>
public interface IUiScheduler
{
    /// <summary>Applies a callback on the presentation thread and observes its completion.</summary>
    Task PostAsync(Action apply, CancellationToken cancellationToken);
}

/// <summary>Identifies the lifetime of one presentation owner.</summary>
public readonly record struct PresentationScope(Guid OwnerId, long Epoch);

/// <summary>Identifies an application attempt within its owning projection.</summary>
public readonly record struct RequestStamp(PresentationScope Scope, Guid CorrelationId, long Sequence);

/// <summary>Shares the application entry points and presentation write gates across ViewModels.</summary>
public sealed class PresentationServices(IRequestDispatcher dispatcher, IUiScheduler scheduler, Guid? originInstanceId = null,
    ILogger? logger = null)
{
    private readonly HashSet<Guid> writes = [];

    /// <summary>Gets the typed application dispatcher supplied by the composition root.</summary>
    public IRequestDispatcher Dispatcher { get; } = dispatcher;

    /// <summary>Gets the scheduler for bound state.</summary>
    public IUiScheduler Scheduler { get; } = scheduler;

    /// <summary>Gets the configured desktop identity sent with application requests.</summary>
    /// <remarks>2026-12-31: Use the request origin for the disc metadata listener under FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001#ac-disc-desktop-metadata-listener.</remarks>
    internal Guid? OriginInstanceId => originInstanceId;

    /// <summary>Gets the active desktop diagnostics logger for presentation failures.</summary>
    /// <remarks>2026-11-26: Preserve scoped exceptions for FR-CONFIG-001#ac-logs.</remarks>
    internal ILogger Logger { get; } = logger ?? NullLogger.Instance;

    internal event Action<Guid>? WriteChanged;
    internal event Action<LibraryBatchMode, DirectPeerCatalogTarget?>? BatchModeChanged;
    internal event Action<LibraryBatchStageReceipt>? BatchStageAccepted;

    /// <summary>Shares the latest projected batch mode with library command owners on the UI thread.</summary>
    /// <remarks>2026-11-25: Keep the offline mutation controls aligned with FR-LIBRARY-002#ac-batch-local.</remarks>
    /// <remarks>2026-12-15: FR-LIBRARYREPLICA-001#ac-local-review publishes the Direct target so observers can separate replicas with the same logical library ID.</remarks>
    internal void PresentBatchMode(LibraryBatchMode mode, DirectPeerCatalogTarget? catalog) => BatchModeChanged?.Invoke(mode, catalog);

    /// <summary>Shares the accepted stage position and revision with the workspace batch owner on the scheduler.</summary>
    /// <remarks>2026-11-25: Enable current review immediately after a local stage for FR-LIBRARY-002#ac-batch-review.</remarks>
    internal void PresentBatchStage(LibraryBatchStageReceipt stage) => BatchStageAccepted?.Invoke(stage);

    internal RequestContext NewRequest() => new(Guid.NewGuid(), OriginInstanceId);
    internal bool HasWrite(Guid owner) => writes.Contains(owner);

    internal bool TryEnterWrite(Guid owner)
    {
        if (!writes.Add(owner))
            return false;
        try { WriteChanged?.Invoke(owner); }
        catch
        {
            writes.Remove(owner);
            throw;
        }
        return true;
    }

    internal void LeaveWrite(Guid owner)
    {
        writes.Remove(owner);
        WriteChanged?.Invoke(owner);
    }
}
