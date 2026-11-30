using Avalonia.Headless;
using Avalonia.Threading;
using BeetsMan.Desktop.Bootstrap;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the real Avalonia dispatcher escape path and recovery with an active UI lane.</summary>
/// <remarks>2026-11-26: Verify FR-DISPATCH-001#ac-responsive and FR-CONFIG-001#ac-logs for an unexpected UI callback.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class DesktopLifetimeFaultIntegrationTests
{
    /// <summary>Confirms that an escaped callback reaches ILogger and the dispatcher services the next callback.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task DispatcherLogsEscapeAndKeepsProcessing()
    {
        var token = TestContext.Current.CancellationToken;
        var ui = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await ui.Dispatch(async () =>
        {
            using var faults = new DesktopLifetimeFaults();
            var logger = new Logger();
            var dispatcher = Dispatcher.UIThread;
            faults.Attach(dispatcher, () => logger, static () => true);
            var error = new InvalidOperationException("scripted UI callback failure");
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcher.Post(() => throw error);
            dispatcher.Post(reached.SetResult);
            await reached.Task.WaitAsync(token);
            var entry = Assert.Single(logger.Events);
            Assert.Equal(DesktopFaults.Dispatcher, entry.Id);
            Assert.Equal(LogLevel.Error, entry.Level);
            Assert.Same(error, entry.Exception);
            return true;
        }, token);
    }

    private sealed class Logger : ILogger
    {
        internal List<(EventId Id, LogLevel Level, Exception? Exception)> Events { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Events.Add((eventId, logLevel, exception));
    }
}
