using BeetsMan.Desktop.Adapters.Configuration;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Records exceptions at desktop boundaries while allowing recovery from ordinary application failures.</summary>
/// <remarks>2026-11-26: Preserve FR-DISPATCH-001#ac-responsive and redacted diagnostics under FR-CONFIG-001#ac-logs.</remarks>
internal static class DesktopFaults
{
    internal static readonly EventId Request = new(5600, "DesktopRequest");
    internal static readonly EventId Dispatcher = new(5601, "DesktopDispatcher");
    internal static readonly EventId Process = new(5602, "DesktopProcess");
    internal static readonly EventId DetachedTask = new(5603, "DesktopTask");
    internal static readonly EventId Startup = new(5604, "DesktopStartup");
    internal static readonly EventId Shutdown = new(5605, "DesktopShutdown");
    internal static readonly EventId Background = new(5606, "DesktopBackground");

    /// <summary>Allows recovery only when the exception leaves the process capable of continuing managed work.</summary>
    internal static bool IsRecoverable(Exception error) => error switch
    {
        OutOfMemoryException or AccessViolationException or StackOverflowException => false,
        AggregateException aggregate => aggregate.InnerExceptions.All(IsRecoverable),
        _ => error.InnerException is null || IsRecoverable(error.InnerException)
    };

    /// <summary>Sends the original exception through ILogger with an optional request correlation.</summary>
    internal static void Report(ILogger logger, EventId boundary, Exception error, Guid? correlationId = null, bool fatal = false)
    {
        try
        {
            using var scope = correlationId is { } id ? logger.BeginScope(new DiagnosticScope(id)) : null;
            logger.Log(fatal ? LogLevel.Critical : LogLevel.Error, boundary, error, "Beets Man failure at {Boundary}", boundary.Name);
        }
        catch (Exception loggingError) when (IsRecoverable(loggingError))
        {
            try { Console.Error.WriteLine($"Beets Man failure {boundary.Id} ({error.GetType().Name})"); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Observes a workspace loop immediately if it faults and isolates recoverable failures from other features.</summary>
    /// <remarks>2026-11-26: Log background exits for FR-CONFIG-001#ac-logs while preserving cancellation and the workspace lifetime.</remarks>
    internal static async Task ObserveBackgroundAsync(Func<Task> run, ILogger logger, CancellationToken token)
    {
        try { await run().ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            var recoverable = IsRecoverable(error);
            Report(logger, Background, error, fatal: !recoverable);
            if (!recoverable)
                throw;
        }
    }
}
