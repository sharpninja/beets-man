using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies that unknown UI request failures are logged, release the write gate, and avoid automatic replay.</summary>
/// <remarks>2026-11-26: Exercise FR-DISPATCH-001#ac-responsive and FR-CONFIG-001#ac-logs for desktop exception recovery.</remarks>
public sealed class DesktopFaultBoundaryTests
{
    private static readonly InvalidOperationException Unexpected = new("controlled request failure");

    /// <summary>Retains the original exception and proves a subsequent explicit work item can proceed.</summary>
    /// <remarks>2026-11-26: Reject swallowing an exception, keeping the gate held, or offering an unsafe write replay.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("no log", "retain the original exception in ILogger")]
    [InlineData("gate held", "release the write gate")]
    [InlineData("unsafe replay", "avoid replaying an uncertain write")]
    [InlineData("production", null)]
    public async Task FaultLeavesCommandsUsableWithAReceipt(string fixture, string? rejected)
    {
        Task<Observation> Run() => fixture == "production" ? BindProduction() : Task.FromResult(new Observation(fixture != "no log" ? Unexpected : null,
            "unexpected-ui-request-failed", RetryRead: true, RetryWrite: fixture == "unsafe replay", GateReleased: fixture != "gate held", NextResult: 7));

        async Task Verify()
        {
            var result = await Run();
            Assert.True(ReferenceEquals(Unexpected, result.Logged), "The boundary must retain the original exception in ILogger.");
            Assert.Equal("unexpected-ui-request-failed", result.Code);
            Assert.True(result.RetryRead);
            Assert.True(!result.RetryWrite, "The boundary must avoid replaying an uncertain write.");
            Assert.True(result.GateReleased, "The boundary must release the write gate.");
            Assert.Equal(7, result.NextResult);
        }

        if (rejected is null)
            await Verify();
        else
            Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Verify)).Message, StringComparison.Ordinal);
    }

    /// <summary>Logs failures when an owned loop exits, without treating shutdown as a fault.</summary>
    /// <remarks>2026-11-26: Verify FR-DISPATCH-001#ac-responsive and FR-CONFIG-001#ac-logs for background work.</remarks>
    [Fact]
    public async Task OwnedLoopFaultIsLoggedAndFatalFaultsPropagate()
    {
        var log = new RecordingLogger();
        var stop = TestContext.Current.CancellationToken;
        await DesktopFaults.ObserveBackgroundAsync(() => Task.FromException(Unexpected), log, stop);
        Assert.Same(Unexpected, Assert.Single(log.Exceptions));
        var fatal = new OutOfMemoryException("scripted fatal classification");
        var rejected = await Assert.ThrowsAsync<OutOfMemoryException>(() => DesktopFaults.ObserveBackgroundAsync(() => Task.FromException(fatal), log, stop));
        Assert.Same(fatal, rejected);
        Assert.Same(fatal, log.Exceptions[^1]);
        var cancelled = new CancellationToken(canceled: true);
        await DesktopFaults.ObserveBackgroundAsync(() => Task.FromCanceled(cancelled), log, cancelled);
        Assert.Equal(2, log.Exceptions.Count);
    }

    private static async Task<Observation> BindProduction()
    {
        var log = new RecordingLogger();
        var handler = new ThrowOnceHandler();
        var bus = new RequestDispatcher.Builder().RegisterQuery<ProbeRead, int>(handler).RegisterCommand<ProbeWrite, int>(handler).Build();
        var services = new PresentationServices(bus, new InlineUi(), logger: log);
        using var vm = new ProbeViewModel(services);
        await vm.Read();
        var read = Assert.IsType<PresentationFailure>(vm.Failure);
        await vm.Write();
        var write = Assert.IsType<PresentationFailure>(vm.Failure);
        var gateReleased = !vm.IsWriting;
        Assert.Equal(2, log.Exceptions.Count);
        Assert.All(log.Exceptions, error => Assert.Same(Unexpected, error));
        await vm.Write();
        Assert.Equal(2, handler.Writes);
        return new(log.Exceptions[0], write.Code, read.CanRetry, write.CanRetry, gateReleased, vm.Result);
    }

    private sealed record Observation(Exception? Logged, string? Code, bool RetryRead, bool RetryWrite, bool GateReleased, int NextResult);

    private sealed record ProbeRead : IQuery<int>;
    private sealed record ProbeWrite : ICommand<int>;

    private sealed class ProbeViewModel(PresentationServices services) : PresentationViewModel(services, Guid.NewGuid())
    {
        internal int Result { get; private set; }
        internal Task Read() => ReadAsync(new ProbeRead(), "probe", result => Result = result, CancellationToken.None);
        internal Task Write() => WriteAsync(new ProbeWrite(), result => Result = result, CancellationToken.None);
    }

    private sealed class ThrowOnceHandler : IQueryHandler<ProbeRead, int>, ICommandHandler<ProbeWrite, int>
    {
        internal int Writes { get; private set; }

        public Task<Outcome<int>> HandleAsync(ProbeRead query, RequestContext context, CancellationToken token) =>
            Task.FromException<Outcome<int>>(Unexpected);

        public Task<Outcome<int>> HandleAsync(ProbeWrite command, CommandContext context, CancellationToken token) =>
            ++Writes == 1 ? Task.FromException<Outcome<int>>(Unexpected) : Task.FromResult<Outcome<int>>(new Outcome<int>.Success(7));
    }

    private sealed class InlineUi : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            apply();
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        internal List<Exception> Exceptions { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
                Exceptions.Add(exception);
        }
    }
}
