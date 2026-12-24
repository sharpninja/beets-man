using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Bootstrap;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Classifies feedback from the current scoped attempt.</summary>
public enum PresentationFailureKind { Invalid, Conflict, Dependency }

/// <summary>Contains the typed information displayed for an unsuccessful application action.</summary>
public sealed record PresentationFailure(PresentationFailureKind Kind, RequestStamp Stamp, string? Code,
    IReadOnlyList<ValidationIssue> Issues, long? ActualRevision = null)
{
    internal Func<CancellationToken, Task>? Retry { get; init; }
    internal Type? RequestType { get; init; }

    /// <summary>Indicates whether the original typed intent can be submitted again.</summary>
    public bool CanRetry => Retry is not null;
}

/// <summary>Projects scoped CQRS results for generated Toolkit commands.</summary>
/// <remarks>2026-11-24: Route typed intents, reject superseded results and keep independent actions usable under FR-DISPATCH-001#ac-routing, ac-update and ac-responsive.</remarks>
public abstract class PresentationViewModel : ObservableObject, IDisposable
{
    private readonly Dictionary<string, long> latestQueries = new(StringComparer.Ordinal);
    private CancellationTokenSource lifetime = new();
    private long sequence;
    private bool active = true;
    private bool disposed;
    private bool isInteractionBlocked;
    private PresentationFailure? failure;

    protected PresentationViewModel(PresentationServices services, Guid ownerId)
    {
        Services = services;
        Scope = new(ownerId, 0);
        services.WriteChanged += HandleWriteChanged;
    }

    /// <summary>Gets the current scope used by independent jobs and notifications.</summary>
    public PresentationScope Scope { get; private set; }

    /// <summary>Gets whether the owning presentation still accepts commands and results.</summary>
    public bool IsActive => active;

    /// <summary>Gets whether a mutation is pending for the default write owner.</summary>
    public bool IsWriting => Services.HasWrite(WriteOwner);

    /// <summary>Gets whether the owning UI must show a system wait cursor while it is noninteractive.</summary>
    public bool IsInteractionBlocked
    {
        get => isInteractionBlocked;
        private set => SetProperty(ref isInteractionBlocked, value);
    }

    /// <summary>Gets the last failure accepted by this presentation scope.</summary>
    public PresentationFailure? Failure
    {
        get => failure;
        private set => SetProperty(ref failure, value);
    }

    protected PresentationServices Services { get; }
    protected virtual Guid WriteOwner => Scope.OwnerId;
    protected bool CanWrite => IsActive && !IsWriting;

    /// <summary>Gets the exact activated catalog owned by this projection, when it uses a shared catalog.</summary>
    /// <remarks>2026-11-30: Route scoped Toolkit requests for FR-PEERSYNC-001#ac-committed-records.</remarks>
    protected virtual DirectPeerCatalogTarget? CatalogForRequest(object request) => null;

    private RequestContext NewRequest(DirectPeerCatalogTarget? catalog) => Services.NewRequest() with { DirectCatalog = catalog };

    /// <summary>Starts a fresh presentation epoch on the owning UI thread.</summary>
    public void Activate(Guid ownerId)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Invalidate();
        lifetime.Dispose();
        lifetime = new();
        Scope = new(ownerId, Scope.Epoch + 1);
        active = true;
        OnPropertyChanged(nameof(Scope));
        OnPropertyChanged(nameof(IsActive));
        HandleWriteChanged(WriteOwner);
    }

    /// <summary>Stops accepting work and cancels pending scope-owned attempts on the UI thread.</summary>
    public void Deactivate() => Invalidate();

    /// <summary>Detaches the ViewModel from its presentation services.</summary>
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        Invalidate();
        Services.WriteChanged -= HandleWriteChanged;
        lifetime.Dispose();
        OnDisposed();
        GC.SuppressFinalize(this);
    }

    protected virtual void OnDisposed() { }
    protected virtual void OnWriteAvailabilityChanged() { }

    protected void ClearFailure() => Failure = null;

    /// <summary>Discards an outstanding query when its selected record changes.</summary>
    /// <remarks>2026-11-30: Fence direct Sync details from their prior selection for FR-DISPATCH-001#ac-update.</remarks>
    protected void DiscardQuery(string slot) => latestQueries.Remove(slot);

    /// <summary>Projects a scoped query and optionally preserves the feedback from the initiating action.</summary>
    /// <remarks>2026-11-25: Refresh batch state without dismissing an uncertain commit for FR-LIBRARY-002#ac-batch-commit.</remarks>
    /// <remarks>2026-11-26: Confirm whether the result was applied for FR-FILESYNC-001#ac-arrival.</remarks>
    protected Task<bool> ReadAsync<TResult>(IQuery<TResult> request, string slot, Action<TResult> apply,
        CancellationToken token, Predicate<TResult>? accepts = null, bool preserveFailure = false, bool logNavigationFailure = false,
        Action<Outcome<TResult>>? observe = null) =>
        ReadAttemptAsync(request, slot, apply, token, accepts, preserveFailure, logNavigationFailure, observe);

    /// <summary>Dispatches a scoped write, optionally reusing the identity of an earlier uncertain attempt.</summary>
    /// <remarks>2026-11-24: Preserve transfer retry identity for FR-FILESYNC-001#ac-safety.</remarks>
    protected Task WriteAsync<TResult>(ICommand<TResult> request, Action<TResult> apply, CancellationToken token,
        Predicate<TResult>? accepts = null, bool retryInvalid = false, bool blocksInteraction = false, Guid? writeOwner = null,
        Guid? operationId = null, Func<Task>? afterResult = null) => WriteAttemptAsync(request, operationId ?? Guid.NewGuid(), apply, token, accepts,
            retryInvalid, blocksInteraction, writeOwner ?? WriteOwner, afterResult, CatalogForRequest(request));

    protected Task PostAsync(PresentationScope scope, Action apply) =>
        Services.Scheduler.PostAsync(() =>
        {
            if (active && !disposed && Scope == scope)
                apply();
        }, CancellationToken.None);

    /// <summary>Dispatches an application event and confirms that its owner applied the result.</summary>
    /// <remarks>2026-11-26: Keep typed failures or expired projections pending for FR-FILESYNC-001#ac-arrival.</remarks>
    protected async Task<bool> DispatchEventAsync<TResult>(ICommand<TResult> request, Action<TResult> apply,
        Predicate<TResult> accepts, CancellationToken token)
    {
        if (!active || token.IsCancellationRequested)
            return false;
        var context = NewRequest(CatalogForRequest(request));
        var stamp = new RequestStamp(Scope, context.CorrelationId, ++sequence);
        var operationId = Guid.NewGuid();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        var result = await ObserveDispatchAsync(ct => Services.Dispatcher.SendAsync(request,
            new(context, operationId), ct), linked.Token, context.CorrelationId, retryable: false).ConfigureAwait(false);
        var applied = false;
        await PostAsync(stamp.Scope, () =>
        {
            if (result is Outcome<TResult>.Success success && accepts(success.Value))
            {
                apply(success.Value);
                applied = true;
            }
        }).ConfigureAwait(false);
        return applied;
    }

    /// <summary>Applies a query only while its slot and owner remain current and reports whether it was accepted.</summary>
    /// <remarks>2026-11-26: Confirm destination projection for FR-FILESYNC-001#ac-arrival without changing scoped failure feedback.</remarks>
    private async Task<bool> ReadAttemptAsync<TResult>(IQuery<TResult> request, string slot, Action<TResult> apply,
        CancellationToken token, Predicate<TResult>? accepts, bool preserveFailure, bool logNavigationFailure, Action<Outcome<TResult>>? observe)
    {
        if (!active || token.IsCancellationRequested)
            return false;

        var context = NewRequest(CatalogForRequest(request));
        var stamp = new RequestStamp(Scope, context.CorrelationId, ++sequence);
        latestQueries[slot] = stamp.Sequence;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        Exception? navigationError = null;
        var result = await ObserveDispatchAsync(
            ct => Services.Dispatcher.QueryAsync(request, context, ct), linked.Token, context.CorrelationId, retryable: true,
            logNavigationFailure ? error => navigationError = error : null).ConfigureAwait(false);

        var applied = false;
        await PostAsync(stamp.Scope, () =>
        {
            if (latestQueries.GetValueOrDefault(slot) != stamp.Sequence ||
                (logNavigationFailure || observe is not null) && linked.IsCancellationRequested)
                return;
            observe?.Invoke(result);
            if (logNavigationFailure && result is Outcome<TResult>.DependencyFailure failure)
                LogNavigationFailure(request, context.CorrelationId, failure.Code, navigationError);
            if (preserveFailure)
            {
                if (result is Outcome<TResult>.Success { Value: var value } && accepts?.Invoke(value) != false)
                    ApplyCurrent(value);
                return;
            }
            ApplyOutcome(result, stamp, request.GetType(), ApplyCurrent, accepts, retryInvalid: false, ct =>
                IsCurrent(stamp, slot)
                    ? ReadAttemptAsync(request, slot, apply, ct, accepts, preserveFailure: false, logNavigationFailure, observe)
                    : Task.CompletedTask);
        }).ConfigureAwait(false);
        return applied;

        void ApplyCurrent(TResult value)
        {
            apply(value);
            applied = true;
        }
    }

    private async Task WriteAttemptAsync<TResult>(ICommand<TResult> request, Guid operationId, Action<TResult> apply,
        CancellationToken token, Predicate<TResult>? accepts, bool retryInvalid, bool blocksInteraction, Guid writeOwner, Func<Task>? afterResult,
        DirectPeerCatalogTarget? requestCatalog)
    {
        if (!active || token.IsCancellationRequested || !Services.TryEnterWrite(writeOwner))
            return;

        var context = NewRequest(requestCatalog);
        var stamp = new RequestStamp(Scope, context.CorrelationId, ++sequence);
        Outcome<TResult>? result = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
            if (blocksInteraction)
                IsInteractionBlocked = true;
            result = await ObserveDispatchAsync(
                ct => Services.Dispatcher.SendAsync(request, new(context, operationId), ct), linked.Token, context.CorrelationId, retryable: false).ConfigureAwait(false);
        }
        finally
        {
            Task followUp = Task.CompletedTask;
            await Services.Scheduler.PostAsync(() =>
            {
                try
                {
                    if (result is not null && active && Scope == stamp.Scope)
                        ApplyOutcome(result, stamp, request.GetType(), apply, accepts, retryInvalid, ct =>
                            active && Scope == stamp.Scope && Failure?.Stamp == stamp
                                ? WriteAttemptAsync(request, operationId, apply, ct, accepts, retryInvalid, blocksInteraction, writeOwner, afterResult, requestCatalog)
                                : Task.CompletedTask);
                }
                finally
                {
                    try
                    {
                        if (blocksInteraction && Scope == stamp.Scope)
                            IsInteractionBlocked = false;
                    }
                    finally { Services.LeaveWrite(writeOwner); }
                }
                if (afterResult is not null && result is not null && active && Scope == stamp.Scope)
                    followUp = afterResult();
            }, CancellationToken.None).ConfigureAwait(false);
            await followUp.ConfigureAwait(false);
        }
    }

    /// <summary>Logs unexpected dispatch failures and converts them into scoped feedback.</summary>
    /// <remarks>2026-11-26: Let reads retry and preserve uncertain write state for FR-DISPATCH-001#ac-responsive.</remarks>
    private async Task<Outcome<TResult>> ObserveDispatchAsync<TResult>(
        Func<CancellationToken, Task<Outcome<TResult>>> dispatch, CancellationToken token, Guid correlationId, bool retryable,
        Action<Exception>? deferFailure = null)
    {
        try
        {
            return await dispatch(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<TResult>.Cancelled();
        }
        catch (Exception error) when (DesktopFaults.IsRecoverable(error))
        {
            if (deferFailure is null)
                DesktopFaults.Report(Services.Logger, DesktopFaults.Request, error, correlationId);
            else
                deferFailure(error);
            return new Outcome<TResult>.DependencyFailure("unexpected-ui-request-failed", retryable);
        }
    }

    /// <summary>Records the failure accepted by the current Workspace navigation.</summary>
    /// <remarks>2026-12-04: Share the dispatcher acceptance fence between scoped feedback and ILogger for FR-DESKTOPNAV-001.</remarks>
    /// <remarks>2026-12-15: FR-DESKTOPNAV-001#ac-latest-navigation logs the grouped Artists or Albums destination rather than its shared CQRS category.</remarks>
    private void LogNavigationFailure<TResult>(IQuery<TResult> request, Guid correlationId, string code, Exception? error)
    {
        if (error is not null)
        {
            DesktopFaults.Report(Services.Logger, DesktopFaults.Request, error, correlationId);
            return;
        }
        var destination = request is OpenMusicGrid grid
            ? MusicGridBrowseInput.DestinationName(grid.Category, grid.Sort.Grouping) : request.GetType().Name;
        Services.Logger.LogWarning("Workspace navigation to {Destination} failed with {FailureCode}, correlation {CorrelationId}",
            destination, code, correlationId);
    }

    private void ApplyOutcome<TResult>(Outcome<TResult> result, RequestStamp stamp, Type requestType, Action<TResult> apply,
        Predicate<TResult>? accepts, bool retryInvalid, Func<CancellationToken, Task> retry)
    {
        if (result is Outcome<TResult>.Success success)
        {
            if (accepts?.Invoke(success.Value) != false)
            {
                apply(success.Value);
                if (Failure is { } existing && existing.Stamp.Sequence <= stamp.Sequence)
                    Failure = null;
            }
            return;
        }

        if (Failure is { } current && current.Stamp.Sequence > stamp.Sequence)
            return;

        PresentationFailure? next = result switch
        {
            Outcome<TResult>.Invalid invalid => new(PresentationFailureKind.Invalid, stamp, null, [.. invalid.Issues])
                { Retry = retryInvalid ? retry : null },
            Outcome<TResult>.Conflict conflict => new(PresentationFailureKind.Conflict, stamp, conflict.Code, [], conflict.ActualRevision),
            Outcome<TResult>.DependencyFailure dependency => new(PresentationFailureKind.Dependency, stamp, dependency.Code, [])
                { Retry = dependency.Retryable ? retry : null },
            Outcome<TResult>.Cancelled => null,
            _ => throw new InvalidOperationException("Unhandled CQRS outcome.")
        };
        Failure = next is null ? null : next with { RequestType = requestType };
    }

    private bool IsCurrent(RequestStamp stamp, string slot) => active && Scope == stamp.Scope &&
        Failure?.Stamp == stamp && latestQueries.GetValueOrDefault(slot) == stamp.Sequence;

    private void Invalidate()
    {
        if (!active)
            return;
        active = false;
        latestQueries.Clear();
        lifetime.Cancel();
        Failure = null;
        IsInteractionBlocked = false;
        OnPropertyChanged(nameof(IsActive));
        OnWriteAvailabilityChanged();
    }

    private void HandleWriteChanged(Guid owner)
    {
        if (owner != WriteOwner)
            return;
        OnPropertyChanged(nameof(IsWriting));
        OnWriteAvailabilityChanged();
    }
}
