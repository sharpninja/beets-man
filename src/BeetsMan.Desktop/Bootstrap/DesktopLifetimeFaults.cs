using System.Diagnostics;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Connects Avalonia and CLR exception notifications to the application's diagnostics.</summary>
/// <remarks>2026-11-26: Capture last-resort desktop failures and preserve a healthy dispatcher where possible for FR-CONFIG-001#ac-logs and FR-DISPATCH-001#ac-responsive.</remarks>
internal sealed class DesktopLifetimeFaults : IDisposable
{
    private ILogger fallback = new StandardErrorLogger();
    private Func<ILogger?>? activeLogger;
    private Dispatcher? dispatcher;
    private Func<bool>? windowCanRecover;
    private long lastDispatcherRecovery;

    internal DesktopLifetimeFaults()
    {
        AppDomain.CurrentDomain.UnhandledException += OnProcessException;
        TaskScheduler.UnobservedTaskException += OnDetachedTaskException;
    }

    internal void SetFallback(ILogger logger) => Volatile.Write(ref fallback, logger);

    /// <summary>Observes escaped UI callbacks after Avalonia has created the real dispatcher.</summary>
    internal void Attach(Dispatcher ui, Func<ILogger?> active, Func<bool> canRecover)
    {
        dispatcher = ui;
        Volatile.Write(ref activeLogger, active);
        windowCanRecover = canRecover;
        ui.UnhandledException += OnDispatcherException;
    }

    internal void Report(EventId boundary, Exception error, bool fatal = false)
    {
        var logger = Volatile.Read(ref activeLogger)?.Invoke() ?? Volatile.Read(ref fallback);
        DesktopFaults.Report(logger, boundary, error, fatal: fatal);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        AppDomain.CurrentDomain.UnhandledException -= OnProcessException;
        TaskScheduler.UnobservedTaskException -= OnDetachedTaskException;
        if (dispatcher is { } ui)
            ui.UnhandledException -= OnDispatcherException;
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        var now = Stopwatch.GetTimestamp();
        var recover = DesktopFaults.IsRecoverable(args.Exception) && windowCanRecover?.Invoke() == true &&
            (lastDispatcherRecovery == 0 || Stopwatch.GetElapsedTime(lastDispatcherRecovery, now) >= TimeSpan.FromSeconds(5));
        Report(DesktopFaults.Dispatcher, args.Exception, fatal: !recover);
        if (recover)
        {
            // Leave the rest of the window in place. The failed callback is already unwound.
            lastDispatcherRecovery = now;
            args.Handled = true;
        }
    }

    private void OnProcessException(object sender, UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception error)
            Report(DesktopFaults.Process, error, fatal: args.IsTerminating);
    }

    private void OnDetachedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        var recoverable = DesktopFaults.IsRecoverable(args.Exception);
        Report(DesktopFaults.DetachedTask, args.Exception, fatal: !recoverable);
        if (recoverable)
            args.SetObserved();
    }

    private sealed class StandardErrorLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error && logLevel < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Console.Error.WriteLine($"Beets Man {logLevel} {eventId.Id} ({exception?.GetType().Name})");
        }
    }
}
