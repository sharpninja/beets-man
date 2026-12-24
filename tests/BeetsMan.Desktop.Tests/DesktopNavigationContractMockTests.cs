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

    /// <summary>Exercises flat and grouped track destinations sharing one CQRS category.</summary>
    /// <remarks>2026-12-15: FR-DESKTOPNAV-001#ac-latest-navigation keeps Albums' own accepted rows during a pending or failed refresh.</remarks>
    [Theory]
    [InlineData(null, null)]
    [InlineData("AllTrackViewsShareCache", "Pending Albums must retain its own last accepted result.")]
    [InlineData("DropRetainedIdentity", "Pending Albums must retain its own last accepted result.")]
    [InlineData("AllowRetainedActions", "Pending and failed Albums must keep retained rows non-actionable.")]
    [InlineData("HideCurrentFailure", "Failed Albums must expose its own scoped failure.")]
    public async Task GroupedNavigationRetainsItsOwnAcceptedResult(string? defect, string? rejection)
    {
        using var fixture = new NavigationFixture(defect);
        if (rejection is null)
            await VerifyGroupedDestinationRetention(fixture);
        else
            Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(() =>
                VerifyGroupedDestinationRetention(fixture))).Message, StringComparison.Ordinal);
    }

    internal static async Task VerifyGroupedDestinationRetention(INavigationObservation navigation)
    {
        var album = await AcceptAsync(Destination.Albums, "Existing album").ConfigureAwait(false);
        var flat = await AcceptAsync(Destination.Tracks, "Flat track").ConfigureAwait(false);
        var artist = await AcceptAsync(Destination.Artists, "Artist track").ConfigureAwait(false);
        Assert.NotEqual(album.ResultId, flat.ResultId);
        Assert.NotEqual(album.ResultId, artist.ResultId);
        Assert.NotEqual(flat.ResultId, artist.ResultId);

        var refresh = await navigation.NavigateAsync(Destination.Albums).ConfigureAwait(false);
        var pending = navigation.Observe();
        Assert.True(pending.Selected == Destination.Albums && pending.Rows.SequenceEqual(album.Rows, StringComparer.Ordinal) &&
            pending.ResultId == album.ResultId, "Pending Albums must retain its own last accepted result.");
        Assert.Null(pending.Feedback);
        Assert.False(pending.IsActionable, "Pending and failed Albums must keep retained rows non-actionable.");

        await navigation.DeliverAsync(refresh, Unavailable).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var failed = navigation.Observe();
        Assert.True(failed.Selected == Destination.Albums && failed.Rows.SequenceEqual(album.Rows, StringComparer.Ordinal) &&
            failed.ResultId == album.ResultId, "Failed Albums must retain its own last accepted result.");
        Assert.False(failed.IsActionable, "Pending and failed Albums must keep retained rows non-actionable.");
        Assert.True(failed.Feedback == Unavailable, "Failed Albums must expose its own scoped failure.");
        Assert.Equal(new Diagnostic(Destination.Albums, Unavailable.Code), Assert.Single(navigation.ObservedDiagnostics));

        var retry = await navigation.RetryAsync().ConfigureAwait(false);
        Assert.Equal(Destination.Albums, retry.Destination);
        Assert.NotEqual(refresh.Id, retry.Id);
        await navigation.DeliverAsync(retry, new RouteRows(["New album"])).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var recovered = navigation.Observe();
        Assert.Equal(Destination.Albums, recovered.Selected);
        Assert.Equal(new[] { "New album" }, recovered.Rows);
        Assert.NotEqual(album.ResultId, recovered.ResultId);
        Assert.True(recovered.IsActionable);
        Assert.Null(recovered.Feedback);

        async Task<Projection> AcceptAsync(Destination destination, string row)
        {
            var request = await navigation.NavigateAsync(destination).ConfigureAwait(false);
            await navigation.DeliverAsync(request, new RouteRows([row])).ConfigureAwait(false);
            await navigation.DrainDispatcherAsync().ConfigureAwait(false);
            var accepted = navigation.Observe();
            Assert.Equal(destination, accepted.Selected);
            Assert.Equal(new[] { row }, accepted.Rows);
            Assert.NotNull(accepted.ResultId);
            Assert.True(accepted.IsActionable);
            return accepted;
        }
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

    /// <summary>Exercises native and ordinary views through one ordered navigation slot.</summary>
    /// <remarks>2026-12-24: TEST-DESKTOPNAV-001 and FR-DESKTOPNAV-001#ac-latest-navigation require cancellation, exact retry and current-only feedback and diagnostics.</remarks>
    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, null)]
    [InlineData(false, "ApplyStaleSuccess", "ignore the obsolete native reply")]
    [InlineData(true, "ApplyStaleFailure", "ignore the obsolete native reply")]
    [InlineData(false, "RetryWrongRoute", "retry the exact native query")]
    [InlineData(false, "AllTrackViewsShareCache", "must not borrow another native dataset")]
    [InlineData(false, "DropCurrentLog", "log the current native failure once")]
    [InlineData(false, "LeaveOlderRunning", "must cancel the superseded native request")]
    [InlineData(false, "DiscardAcceptedRows", "must retain its last accepted rows")]
    public async Task NativeNavigationFencesLateRepliesAndRetriesExactQuery(bool obsoleteFails, string? defect, string? rejection)
    {
        using var fixture = new NavigationFixture(defect);
        if (rejection is null)
            await VerifyNativeNavigation(fixture, obsoleteFails);
        else
            Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(() =>
                VerifyNativeNavigation(fixture, obsoleteFails))).Message, StringComparison.Ordinal);
    }

    /// <summary>Shares the native navigation assertions with the mounted production adapter.</summary>
    /// <remarks>2026-12-24: FR-DESKTOPNAV-001#ac-latest-navigation binds the same result IDs, routed inputs and correlation checks.</remarks>
    internal static async Task VerifyNativeNavigation(INavigationObservation navigation, bool obsoleteFails)
    {
        await AcceptAsync(Destination.NativeCedar, "Cedar baseline").ConfigureAwait(false);
        var obsolete = await navigation.NavigateAsync(Destination.NativeMaple).ConfigureAwait(false);
        Assert.True(navigation.Observe().Rows.Length == 0, "Pending Maple must not borrow another native dataset.");
        var ordinary = await AcceptAsync(Destination.Tracks, "Ordinary track").ConfigureAwait(false);
        Assert.True(obsolete.Cancellation.IsCancellationRequested, "The ordinary route must cancel the superseded native request.");

        RouteRead lateReply = obsoleteFails ? LateFailure : new RouteRows(["Obsolete Maple"]);
        await navigation.DeliverAsync(obsolete, lateReply).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var afterLateReply = navigation.Observe();
        Assert.True(afterLateReply.Selected == Destination.Tracks && afterLateReply.ResultId == ordinary.ResultId &&
            afterLateReply.Rows.SequenceEqual(ordinary.Rows, StringComparer.Ordinal) && afterLateReply.Feedback is null &&
            afterLateReply.IsActionable && navigation.ObservedDiagnostics.Count == 0,
            "The ordinary view must ignore the obsolete native reply.");

        var cedar = await AcceptAsync(Destination.NativeCedar, "Current Cedar").ConfigureAwait(false);
        await VerifyNativeRetryAsync(navigation, cedar).ConfigureAwait(false);

        async Task<Projection> AcceptAsync(Destination destination, string title)
        {
            var request = await navigation.NavigateAsync(destination).ConfigureAwait(false);
            Assert.Equal(NativeRouteFor(destination), request.NativeInput);
            await navigation.DeliverAsync(request, new RouteRows([title])).ConfigureAwait(false);
            await navigation.DrainDispatcherAsync().ConfigureAwait(false);
            var projection = navigation.Observe();
            Assert.Equal(destination, projection.Selected);
            Assert.Equal(new[] { title }, projection.Rows);
            Assert.NotNull(projection.ResultId);
            Assert.True(projection.IsActionable);
            return projection;
        }
    }

    /// <summary>Proves that a current native failure keeps the exact route and supports recovery.</summary>
    /// <remarks>2026-12-24: TEST-DESKTOPNAV-001 requires current-only feedback, diagnostic attribution and retry.</remarks>
    private static async Task VerifyNativeRetryAsync(INavigationObservation navigation, Projection cedar)
    {
        var current = await navigation.NavigateAsync(Destination.NativeCedar).ConfigureAwait(false);
        var pending = navigation.Observe();
        Assert.Equal(cedar.ResultId, pending.ResultId);
        Assert.False(pending.IsActionable);
        Assert.Null(pending.Feedback);

        var fault = new RouteFailure("native-catalog-unavailable");
        await navigation.DeliverAsync(current, fault).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var failed = navigation.Observe();
        Assert.True(failed.Selected == Destination.NativeCedar && failed.ResultId == cedar.ResultId &&
            failed.Rows.SequenceEqual(cedar.Rows, StringComparer.Ordinal), "Failed Cedar must retain its last accepted rows.");
        Assert.Equal(fault, failed.Feedback);
        Assert.False(failed.IsActionable);
        var diagnostic = new Diagnostic(Destination.NativeCedar, fault.Code, current.Id);
        Assert.True(navigation.ObservedDiagnostics.SequenceEqual([diagnostic]), "Navigation must log the current native failure once.");

        var retry = await navigation.RetryAsync().ConfigureAwait(false);
        Assert.True(retry.Destination == current.Destination && retry.NativeInput == NativeRouteFor(Destination.NativeCedar) &&
            retry.NativeInput == current.NativeInput && retry.Id != current.Id, "Recovery must retry the exact native query with a fresh request.");
        await navigation.DeliverAsync(retry, new RouteRows(["Recovered Cedar"])).ConfigureAwait(false);
        await navigation.DrainDispatcherAsync().ConfigureAwait(false);
        var recovered = navigation.Observe();
        Assert.Equal(Destination.NativeCedar, recovered.Selected);
        Assert.Equal(new[] { "Recovered Cedar" }, recovered.Rows);
        Assert.NotNull(recovered.ResultId);
        Assert.NotEqual(cedar.ResultId, recovered.ResultId);
        Assert.True(recovered.IsActionable);
        Assert.Null(recovered.Feedback);
        Assert.Equal(diagnostic, Assert.Single(navigation.ObservedDiagnostics));
    }

    /// <summary>Creates deterministic owner, term and sort inputs shared by the mock and mounted test.</summary>
    /// <remarks>2026-12-24: TEST-DESKTOPNAV-001 keeps independent expectations for native routing and retry.</remarks>
    internal static NativeRoute? NativeRouteFor(Destination destination)
    {
        var term = destination switch
        {
            Destination.NativeCedar => "artist:Cedar",
            Destination.NativeMaple => "artist:Maple",
            _ => null
        };
        return term is null ? null : new(Guid.Parse("10000000-0000-0000-0000-000000000001"),
            Guid.Parse("20000000-0000-0000-0000-000000000002"), 7, term, "Title", false);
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

    internal enum Destination { Albums, Tracks, Artists, NativeCedar, NativeMaple }

    internal sealed record NativeRoute(Guid Library, Guid Catalog, long Revision, string Term, string Sort, bool Descending);

    internal sealed record Request(Guid Id, Destination Destination, CancellationToken Cancellation, NativeRoute? NativeInput = null);
    internal abstract record RouteRead;
    internal sealed record RouteRows(string[] Values) : RouteRead;
    internal sealed record RouteFailure(string Code) : RouteRead;
    internal sealed record Diagnostic(Destination Destination, string Code, Guid? Correlation = null);
    internal sealed record Projection(Destination Selected, string[] Rows, RouteFailure? Feedback, Guid? ResultId = null,
        bool IsActionable = false);

    private sealed class NavigationFixture(string? defect = null) : INavigationObservation, IDisposable
    {
        private readonly Dictionary<Destination, AcceptedResult> accepted = [];
        private readonly Queue<Action> dispatcher = [];
        private readonly DiagnosticSink logger = new();
        private CancellationTokenSource? pending;
        private Request? active;
        private Destination selected;
        private RouteFailure? feedback;
        private bool isActionable;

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
            isActionable = false;
            var request = new Request(Guid.NewGuid(), destination, cancellation.Token, NativeRouteFor(destination));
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
                    accepted[CacheRoute(request.Destination)] = new(request.Id, rows.Values);
                    feedback = null;
                    isActionable = true;
                }
                else if (read is RouteFailure failure)
                {
                    if (defect is "DiscardAcceptedRows")
                        accepted.Remove(request.Destination);
                    if (defect is not "HideCurrentFailure")
                        feedback = failure;
                    if (defect is not "DropCurrentLog")
                        logger.Log(new(request.Destination, failure.Code, request.NativeInput is null ? null : request.Id));
                }
            }
        }

        public Task DrainDispatcherAsync()
        {
            while (dispatcher.TryDequeue(out var apply))
                apply();
            return Task.CompletedTask;
        }

        public Projection Observe()
        {
            var retained = accepted.GetValueOrDefault(CacheRoute(selected));
            return new(selected, retained?.Rows ?? [], feedback, isActionable || defect != "DropRetainedIdentity" ? retained?.Id : null,
                isActionable || defect == "AllowRetainedActions" && retained is not null);
        }

        private Destination CacheRoute(Destination destination) =>
            defect == "AllTrackViewsShareCache" ? Destination.Tracks : destination;

        public void Dispose() => pending?.Dispose();

        private sealed record AcceptedResult(Guid Id, string[] Rows);
    }

    private sealed class DiagnosticSink
    {
        private readonly List<Diagnostic> entries = [];
        public IReadOnlyList<Diagnostic> Entries => entries;
        public void Log(Diagnostic entry) => entries.Add(entry);
    }
}
