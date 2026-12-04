using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the latest-route and recovery assertions against a test-owned navigation fixture.</summary>
/// <remarks>2026-12-04: Define the mock-first cases for TEST-DESKTOPNAV-001 and FR-DESKTOPNAV-001#ac-latest-navigation.</remarks>
public sealed class DesktopNavigationContractMockTests
{
    private static readonly RouteFailure Unavailable = new("catalog-unavailable");
    private static readonly RouteFailure LateFailure = new("obsolete-read-failed");

    /// <summary>Exercises a current failure with a late success or failure from the abandoned view.</summary>
    /// <remarks>2026-12-04: Preserve Albums, its accepted rows and scoped retry for FR-DESKTOPNAV-001#ac-latest-navigation.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RapidNavigationKeepsLatestResult(bool oldRequestFails)
    {
        using var fixture = new NavigationFixture();
        await VerifyLatestResult(fixture, oldRequestFails);
    }

    /// <summary>Requires the same assertions to reject intentionally wrong navigation outcomes.</summary>
    /// <remarks>2026-12-04: Exercise discriminating negative controls for TEST-DESKTOPNAV-001.</remarks>
    [Theory]
    [InlineData("LeaveOlderRunning", false, "cancel the superseded Tracks request")]
    [InlineData("DiscardAcceptedRows", false, "preserve its last accepted rows")]
    [InlineData("HideCurrentFailure", false, "show its own recoverable error")]
    [InlineData("DropCurrentLog", false, "log the current scoped failure once")]
    [InlineData("ApplyStaleSuccess", false, "ignore the late Tracks completion")]
    [InlineData("ApplyStaleFailure", true, "ignore the late Tracks completion")]
    [InlineData("RetryWrongRoute", false, "retry the same Albums route")]
    [InlineData("ApplyOffDispatcher", false, "wait for the dispatcher")]
    [InlineData("CheckOnlyBeforeQueue", false, "drop a completion superseded while queued")]
    public async Task RapidNavigationRejectsWrongFixture(string defect, bool oldRequestFails, string expectedFailure)
    {
        using var fixture = new NavigationFixture(defect);
        var rejection = await Assert.ThrowsAnyAsync<XunitException>(() => VerifyLatestResult(fixture, oldRequestFails));
        Assert.Contains(expectedFailure, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Runs ordered requests and observes the accepted rows, feedback, cancellation and logging.</summary>
    internal static async Task VerifyLatestResult(INavigationObservation navigation, bool oldRequestFails)
    {
        var baseline = await navigation.NavigateAsync(Destination.Albums).ConfigureAwait(false);
        await navigation.DeliverAsync(baseline, new RouteRows(["Existing album"])).ConfigureAwait(false);
        Assert.True(navigation.Observe().Rows.Length == 0, "Navigation must wait for the dispatcher to apply a completion.");
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var older = await navigation.NavigateAsync(Destination.Tracks).ConfigureAwait(false);
        var current = await navigation.NavigateAsync(Destination.Albums).ConfigureAwait(false);
        Assert.NotEqual(older.Id, current.Id);
        Assert.True(older.Cancellation.IsCancellationRequested && !current.Cancellation.IsCancellationRequested,
            "The new navigation must cancel the superseded Tracks request.");

        await navigation.DeliverAsync(current, Unavailable).ConfigureAwait(false);
        Assert.Null(navigation.Observe().Feedback);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var failed = navigation.Observe();
        Assert.True(failed.Selected == Destination.Albums && failed.Rows.SequenceEqual(["Existing album"], StringComparer.Ordinal),
            "A recoverable Albums failure must preserve its last accepted rows.");
        Assert.True(failed.Feedback == Unavailable, "Albums must show its own recoverable error.");
        var failure = new Diagnostic(Destination.Albums, Unavailable.Code);
        Assert.True(navigation.ObservedDiagnostics.SequenceEqual([failure]), "Navigation must log the current scoped failure once.");

        RouteRead stale = oldRequestFails ? LateFailure : new RouteRows(["Obsolete track"]);
        await navigation.DeliverAsync(older, stale).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var afterOlder = navigation.Observe();
        Assert.True(afterOlder.Selected == failed.Selected && afterOlder.Rows.SequenceEqual(failed.Rows, StringComparer.Ordinal) &&
            afterOlder.Feedback == failed.Feedback && navigation.ObservedDiagnostics.SequenceEqual([failure]),
            "The active Albums view must ignore the late Tracks completion.");

        var retry = await navigation.RetryAsync().ConfigureAwait(false);
        Assert.True(retry.Destination == Destination.Albums && retry.Id != current.Id,
            "Recovery must retry the same Albums route using a new request.");
        await navigation.DeliverAsync(retry, new RouteRows(["New album"])).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var recovered = navigation.Observe();
        Assert.Equal(Destination.Albums, recovered.Selected);
        Assert.Equal(new[] { "New album" }, recovered.Rows);
        Assert.Null(recovered.Feedback);
        Assert.Equal(failure, Assert.Single(navigation.ObservedDiagnostics));

        var queued = await navigation.NavigateAsync(Destination.Albums).ConfigureAwait(false);
        await navigation.DeliverAsync(queued, LateFailure).ConfigureAwait(false);
        var successor = await navigation.NavigateAsync(Destination.Tracks).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var afterQueue = navigation.Observe();
        Assert.True(queued.Cancellation.IsCancellationRequested && afterQueue.Selected == Destination.Tracks &&
            afterQueue.Rows.Length == 0 && afterQueue.Feedback is null && navigation.ObservedDiagnostics.SequenceEqual([failure]),
            "The dispatcher must drop a completion superseded while queued without applying or logging it.");
        await navigation.DeliverAsync(successor, new RouteRows(["Current track"])).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        Assert.Equal(new[] { "Current track" }, navigation.Observe().Rows);
    }

    /// <summary>Supplies the navigation observations used by the mock and subsequent production binding.</summary>
    internal interface INavigationObservation
    {
        Task<Request> NavigateAsync(Destination destination);
        Task<Request> RetryAsync();
        Task DeliverAsync(Request request, RouteRead read);
        Task DrainDispatcherAsync();
        Projection Observe();
        IReadOnlyList<Diagnostic> ObservedDiagnostics { get; }
    }

    internal enum Destination { Albums, Tracks }

    internal sealed record Request(Guid Id, Destination Destination, CancellationToken Cancellation);
    internal abstract record RouteRead;
    internal sealed record RouteRows(string[] Values) : RouteRead;
    internal sealed record RouteFailure(string Code) : RouteRead;
    internal sealed record Diagnostic(Destination Destination, string Code);
    internal sealed record Projection(Destination Selected, string[] Rows, RouteFailure? Feedback);

    private sealed class NavigationFixture(string? defect = null) : INavigationObservation, IDisposable
    {
        private readonly Dictionary<Destination, string[]> accepted = [];
        private readonly Queue<Action> dispatcher = [];
        private readonly DiagnosticSink logger = new();
        private CancellationTokenSource? pending;
        private Request? active;
        private Destination selected;
        private RouteFailure? feedback;

        public IReadOnlyList<Diagnostic> ObservedDiagnostics => logger.Entries;

        public Task<Request> NavigateAsync(Destination destination)
        {
            if (pending is not null)
            {
                if (defect is not "LeaveOlderRunning")
                    pending.Cancel();
                pending.Dispose();
            }

            var cancellation = new CancellationTokenSource();
            pending = cancellation;
            selected = destination;
            feedback = null;
            var request = new Request(Guid.NewGuid(), destination, cancellation.Token);
            active = request;
            return Task.FromResult(request);
        }

        public Task<Request> RetryAsync() => NavigateAsync(defect is "RetryWrongRoute" ? Destination.Tracks : selected);

        public Task DeliverAsync(Request request, RouteRead read)
        {
            var staleAllowed = defect is "ApplyStaleSuccess" && read is RouteRows ||
                defect is "ApplyStaleFailure" && read is RouteFailure;
            if (request != active && !staleAllowed)
                return Task.CompletedTask;

            if (defect is "ApplyOffDispatcher")
                Apply();
            else
                dispatcher.Enqueue(Apply);
            return Task.CompletedTask;

            void Apply()
            {
                if (request != active && !staleAllowed && defect is not "CheckOnlyBeforeQueue")
                    return;
                if (defect is "ApplyStaleSuccess" && read is RouteRows)
                    selected = request.Destination;

                if (read is RouteRows rows)
                {
                    accepted[request.Destination] = rows.Values;
                    feedback = null;
                }
                else if (read is RouteFailure failure)
                {
                    if (defect is "DiscardAcceptedRows")
                        accepted.Remove(request.Destination);
                    if (defect is not "HideCurrentFailure")
                        feedback = failure;
                    if (defect is not "DropCurrentLog")
                        logger.Log(new(request.Destination, failure.Code));
                }
            }
        }

        public Task DrainDispatcherAsync()
        {
            while (dispatcher.TryDequeue(out var apply))
                apply();
            return Task.CompletedTask;
        }

        public Projection Observe() => new(selected, accepted.GetValueOrDefault(selected) ?? [], feedback);

        public void Dispose() => pending?.Dispose();
    }

    private sealed class DiagnosticSink
    {
        private readonly List<Diagnostic> entries = [];
        public IReadOnlyList<Diagnostic> Entries => entries;
        public void Log(Diagnostic entry) => entries.Add(entry);
    }
}
