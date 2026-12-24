using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises independently scoped draft, rating and Settings records before production binding.</summary>
/// <remarks>2026-12-05: Cover FR-NATIVELIBRARY-001#ac-legacy-selection, TR-RECORDS-ARCH-001#ac-litedb-c4-entities, and TEST-SETTINGS-002#ac-ui-whitespace-desktop and ac-fluent-settings-desktop.</remarks>
[Collection(NativeSpacingTestApp.CollectionName)]
public sealed class NativeReplicaMappingMockTests
{
    private static readonly Guid Item = Guid.Parse("e6c620e8-22e1-4c9f-8a46-468f4b7304d0");
    private static readonly Guid Album = Guid.Parse("c451d0db-6baf-4cbf-894d-f8fcb6511609");
    private static readonly Occurrence[] Occurrences =
    [
        new(Guid.Parse("6e9d56c7-e924-4c1d-bc8b-b1416c7104d8"), Item, Album),
        new(Guid.Parse("1e85c17c-31eb-4fd6-b9c6-c7eb29646ef9"), Item, null)
    ];
    private const string Library = "original-library";
    private const string Catalog = "original-catalog";
    private static readonly Guid NativeRatingLibrary = Guid.Parse("7e56302a-3591-482e-8bbf-db92eb642a02");
    private static readonly Guid NativeRatingDesktop = Guid.Parse("79c4c638-ca0f-4212-a3ac-8c81b80c5e76");
    private static readonly Guid NativeRatingHost = Guid.Parse("551aced2-e1a1-40ac-b91c-259b13f0c31e");

    [Theory]
    [InlineData("current", "", null)]
    [InlineData("legacy unique", "", null)]
    [InlineData("legacy ambiguous", "", null)]
    [InlineData("legacy unavailable", "", null)]
    [InlineData("current", "current catalog", "recorded native catalog binding")]
    [InlineData("current", "wrong kind", "scoped Item and separate Album")]
    [InlineData("current", "wrong library", "scoped Item and separate Album")]
    [InlineData("current", "infer album", "preserve the original occurrence")]
    [InlineData("current", "drop context", "preserve the original occurrence")]
    [InlineData("legacy ambiguous", "force legacy resolution", "recorded native catalog binding")]
    public void NativeDraftUsesRecordedCatalogAndExactAlbumContext(string profile, string fault, string? rejection)
    {
        var resolves = profile is "current" or "legacy unique";
        Lookup[] expected = resolves
            ? [new(Library, Catalog, "Item", Item, 19), new(Library, Catalog, "Album", Album, 41), new(Library, Catalog, "Item", Item, 19)]
            : [];
        Verify(rejection, () => RetainsDraftScope(ReloadDraft(profile, fault), resolves ? Library : null,
            resolves ? Catalog : null, Occurrences, expected));
    }

    [Theory]
    [InlineData("desktop", "", null)]
    [InlineData("registered-host", "", null)]
    [InlineData("desktop", "wrong track", "exact mapped item")]
    [InlineData("registered-host", "clear lost", "accepted value or clear")]
    [InlineData("registered-host", "duplicate retry", "one effect per operation")]
    [InlineData("desktop", "stale review writes", "revision changes after approval")]
    [InlineData("registered-host", "stale destination writes", "preserve a destination changed after")]
    public void ReviewedRatingMigrationPreservesExactItemsAndAcceptedValues(string role, string fault, string? rejection)
    {
        var set = new RatingIntent(Item, Guid.Parse("435611b8-6962-43a2-874e-58541fba5a9f"), 4, 34, "accepted");
        var clear = new RatingIntent(Item, Guid.Parse("09694a3e-21d8-418c-9d37-cf15cc435a37"), null, 35, "accepted");
        using var fixture = new NativeRatingMigrationFixture();
        var original = fixture.Attach(role, fault, Album);
        var scope = new RatingScope(NativeRatingLibrary, role == "desktop" ? NativeRatingDesktop : NativeRatingHost, Item);
        original.ObserveNativeRevision(scope, 34);
        var sourceBytes = original.ReadOriginalAssets();
        var firstReview = original.Review(scope, set, [Item], 34, canceled: false);
        Assert.Equal("reviewable", firstReview.Outcome);
        var cutover = fixture.Attach(role, fault, Album);
        Assert.Equal("written", cutover.Apply(firstReview.Approval!.Value));
        var resumed = fixture.Attach(role, fault, Album);
        var identical = resumed.Review(scope, set, [Item], 34, canceled: false).Outcome;
        var replay = resumed.Apply(firstReview.Approval.Value);
        var reviews = new[]
        {
            (Intent: set with { Rating = 5, Operation = Guid.NewGuid() }, Candidates: new[] {Item}, Revision: 34, Canceled: false),
            (Intent: set with { Operation = Guid.NewGuid() }, Candidates: new[] {Item, Album}, Revision: 34, Canceled: false),
            (Intent: set with { Operation = Guid.NewGuid() }, Candidates: new[] {Item}, Revision: 33, Canceled: false),
            (Intent: set with { Operation = Guid.NewGuid() }, Candidates: new[] {Item}, Revision: 34, Canceled: true)
        };
        var beforeDenials = resumed.ReadAcceptedOperations();
        var denied = new List<string>();
        var refused = true;
        foreach (var (intent, candidates, revision, canceled) in reviews)
        {
            var review = resumed.Review(scope, intent, candidates, revision, canceled);
            denied.Add(review.Outcome);
            refused &= resumed.Apply(intent.Operation) == "unapproved";
        }
        var deniedWrites = refused && beforeDenials.SequenceEqual(resumed.ReadAcceptedOperations());
        var staleOwner = fixture.Attach(role + "-stale", fault, Album);
        staleOwner.ObserveNativeRevision(scope, 34);
        var prior = staleOwner.Review(scope, clear with { NativeRevision = 34, Operation = Guid.NewGuid() }, [Item], 34,
            canceled: false, edit: true);
        staleOwner.ObserveNativeRevision(scope, 35);
        var afterAdvance = fixture.Attach(role + "-stale", fault, Album);
        var staleRejected = afterAdvance.Apply(prior.Approval!.Value) == "stale-review" &&
            afterAdvance.ReadAcceptedOperations().Length == 0;
        resumed.ObserveNativeRevision(scope, 35);
        var clearReview = resumed.Review(scope, clear, [Item], 35, canceled: false, edit: true);
        Assert.Equal("written", resumed.Apply(clearReview.Approval!.Value));
        var persisted = fixture.Attach(role, fault, Album);
        var applied = persisted.ReadAcceptedOperations();
        var racing = fixture.Attach(role + "-concurrent", fault, Album);
        racing.ObserveNativeRevision(scope, 34);
        var winner = racing.Review(scope, set, [Item], 34, canceled: false);
        var loser = racing.Review(scope, set with { Operation = Guid.NewGuid(), Rating = 2 }, [Item], 34, canceled: false);
        Assert.Equal("written", racing.Apply(winner.Approval!.Value));
        var raceReopen = fixture.Attach(role + "-concurrent", fault, Album);
        var raceOutcome = raceReopen.Apply(loser.Approval!.Value);
        var winnerReopened = fixture.Attach(role + "-concurrent", fault, Album).ReadCurrent(scope);
        var conflictRejected = raceOutcome == "stale-destination" && winnerReopened is { Value: 4 } && winnerReopened.Receipt == set.Operation;
        var observation = new RatingMigrationObservation(applied.DistinctBy(value => value.Operation).ToArray(),
            [identical, replay, applied.Length > 0 ? "readback-complete" : "unavailable"], applied.Length,
            denied.ToArray(), persisted.ReadLegacyValues(), persisted.ReadOriginalAssets(), persisted.CountPublished(),
            persisted.ReadCurrent(scope), deniedWrites, staleRejected, conflictRejected);
        Verify(rejection, () => RetainsRatingAuthority(observation, [set, clear], [4, 2, 5], sourceBytes, scope));
    }

    /// <summary>Reopens two app-owned rating keys and the complete transaction after an interruption.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TR-RECORDS-ARCH-001#ac-litedb-repositories cover unrelated keys and applicable host feed state.</remarks>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories checks the entire ordered approved host feed and the independent authorized recipient set.</remarks>
    /// <param name="role">The owner being exercised.</param>
    /// <param name="fault">The deliberate negative-control mutation, when applicable.</param>
    /// <param name="rejection">The assertion that must reject the mutation.</param>
    [Theory]
    [InlineData("desktop", "", null)]
    [InlineData("registered-host", "", null)]
    [InlineData("desktop", "discard other rating", "preserve an unrelated accepted key")]
    [InlineData("registered-host", "missing rating feed", "retain scoped value, mapped revision, receipt and host feed position")]
    [InlineData("registered-host", "deliver rating to inactive peer", "exact authorized recipients")]
    [InlineData("registered-host", "append unapproved rating change", "exact approved changes in order")]
    public void RatingCutoverRetainsIndependentKeysAndOwnerTransaction(string role, string fault, string? rejection)
    {
        using var fixture = new NativeRatingMigrationFixture();
        var store = fixture.Attach(role, fault, Album);
        var first = new RatingScope(NativeRatingLibrary, role == "desktop" ? NativeRatingDesktop : NativeRatingHost, Item);
        var other = first with { Track = Guid.Parse("4aaddb50-1aa0-499b-86b7-99047d841569") };
        var old = new AcceptedRating(other, Guid.Parse("7d7adf11-9b50-4806-af7b-7aaca7290aa3"), 2, 16);
        var operation = new RatingIntent(Item, Guid.Parse("ab4e8db5-63e5-4e25-a322-7a0d93a499f0"), 4, 34, "accepted");
        var recipient = Guid.Parse("93683b4d-28e4-42a5-a0be-802c791d913a");
        var secondRecipient = Guid.Parse("dba9a328-941b-4ff4-bfa3-67dd5eea2de8");
        var origin = Guid.Parse("26904a75-d645-4cfb-9cf3-d52448e07ea4");
        var unrelatedLibrary = Guid.Parse("9fe081ee-2ee5-40b7-a7f8-deccbf08910b");
        if (role == "registered-host")
        {
            store.SeedHostFeed(first.Library, 40, recipient);
            store.SeedHostFeed(first.Library, 40, secondRecipient);
            store.SeedHostFeed(first.Library, 40, Guid.Parse("acfc144b-055b-43c9-934f-57ccebee4303"), active: false);
            store.SeedHostFeed(first.Library, 40, origin);
            store.SeedHostFeed(unrelatedLibrary, 90, Guid.Parse("b78d8049-90d6-459d-a84c-bb2b5dcf462f"));
        }
        store.ObserveNativeRevision(first, 34);
        var originalAssets = store.ReadOriginalAssets();
        store.SeedDestination(old);
        var review = store.Review(first, operation, [Item], 34, canceled: false);
        Assert.Equal("reviewable", review.Outcome);
        Assert.Equal("interrupted", store.Apply(operation.Operation, interrupt: true));
        var resumed = fixture.Attach(role, fault, Album);
        var interruption = resumed.ObserveOwner(first, operation.Operation);
        var interruptedFeed = resumed.ReadHostFeed(first.Library, 41);
        Assert.Equal(old, resumed.ReadCurrent(other));
        Assert.Equal("written", resumed.Apply(operation.Operation));
        var verified = fixture.Attach(role, fault, Album);
        Assert.Equal(originalAssets, verified.ReadOriginalAssets());
        Assert.Equal([4, 2, 5], verified.ReadLegacyValues());
        var readback = verified.ObserveOwner(first, operation.Operation);
        var expected = new RatingOwnerObservation(new AcceptedRating(first, operation.Operation, 4, 34),
            34, operation, role == "desktop" ? null : 41);
        Verify(rejection, () =>
        {
            RetainsScopedRatingTransaction(interruption, readback, verified.ReadCurrent(other), old, expected);
            if (role == "desktop") return;
            Assert.Equal(40L, interruptedFeed.Head);
            Assert.Null(interruptedFeed.Feed);
            Assert.Empty(interruptedFeed.Recipients);
            var acceptedFeed = verified.ReadHostFeed(first.Library, 41);
            Assert.Equal(41L, acceptedFeed.Head);
            Assert.True(acceptedFeed.Recipients.SequenceEqual([recipient, secondRecipient]),
                "The feed must deliver to the exact authorized recipients.");
            var feed = Assert.IsType<HostRatingFeedEnvelope>(acceptedFeed.Feed);
            Assert.Equal((first.Library, 41L, operation.Operation, origin), (feed.Library, feed.Revision, feed.Operation, feed.Origin));
            var published = new HostRatingFeedChange(1, "TrackRating", "Upsert", Item, 4);
            Assert.Equal(published, feed.Changes.FirstOrDefault());
            Assert.True(feed.Changes.SequenceEqual([published]), "The feed must contain the exact approved changes in order.");
            var foreignFeed = verified.ReadHostFeed(unrelatedLibrary, 91);
            Assert.Equal(90L, foreignFeed.Head);
            Assert.Null(foreignFeed.Feed);
            Assert.Empty(foreignFeed.Recipients);
        });
    }

    /// <summary>Reopens approved rating operations after independent revisions of each mapped native item.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TEST-NATIVELIBRARY-001#ac-mock-then-bind require the exact native precondition.</remarks>
    [Theory]
    [InlineData("desktop", "", null)]
    [InlineData("registered-host", "", null)]
    [InlineData("desktop", "read different native track", "reviewed native track revision")]
    public void RatingMigrationChecksOnlyTheReviewedNativeItem(string role, string fault, string? rejection)
    {
        using var fixture = new NativeRatingMigrationFixture();
        var reviewed = new RatingScope(NativeRatingLibrary, role == "desktop" ? NativeRatingDesktop : NativeRatingHost, Item);
        var other = reviewed with { Track = Album };
        var intent = new RatingIntent(Item, Guid.Parse("130636e1-2208-4177-9c17-d476260cbf03"), 3, 31, "accepted");
        var current = new AcceptedRating(other, Guid.Parse("028257bf-9af6-463a-bdda-bea3f0787e10"), 2, 30);
        var owner = fixture.Attach(role, fault, Album);
        owner.ObserveNativeRevision(reviewed, 31);
        owner.ObserveNativeRevision(other, 30);
        owner.SeedDestination(current);
        var original = owner.ReadOriginalAssets();
        var approved = owner.Review(reviewed, intent, [Item], 31, canceled: false);
        Assert.Equal("reviewable", approved.Outcome);
        owner.ObserveNativeRevision(other, 31);
        owner.ObserveNativeRevision(reviewed, 32);
        var reopened = fixture.Attach(role, fault, Album);
        var stale = reopened.Apply(intent.Operation);
        var staleOwner = reopened.ObserveOwner(reviewed, intent.Operation);
        var unchanged = reopened.ReadCurrent(other);
        var fresh = intent with { Operation = Guid.Parse("e9aee7a0-a375-473a-92f6-df9b429135c1"), NativeRevision = 32 };
        var freshReview = reopened.Review(reviewed, fresh, [Item], 32, canceled: false);
        reopened.ObserveNativeRevision(other, 61);
        var result = freshReview.Outcome == "reviewable" ? reopened.Apply(fresh.Operation) : freshReview.Outcome;
        var final = fixture.Attach(role, fault, Album);
        Verify(rejection, () =>
        {
            Assert.True(stale == "stale-review" && staleOwner == new RatingOwnerObservation(null, null, null, null) && unchanged == current,
                "Only the reviewed native track revision may validate the approved operation.");
            Assert.Equal("written", result);
            Assert.Equal(new AcceptedRating(reviewed, fresh.Operation, 3, 32), final.ReadCurrent(reviewed));
            Assert.Equal(current, final.ReadCurrent(other));
            Assert.Equal(original, final.ReadOriginalAssets());
            Assert.Equal([4, 2, 5], final.ReadLegacyValues());
        });
    }

    [Theory]
    [InlineData("Light", 700, false, false, "", null)]
    [InlineData("Dark", 700, true, true, "", null)]
    [InlineData("Dark", 1007, false, true, "", null)]
    [InlineData("Light", 1008, true, false, "", null)]
    [InlineData("Light", 1280, true, true, "", null)]
    [InlineData("Dark", 1280, false, false, "", null)]
    [InlineData("Dark", 700, false, true, "", null)]
    [InlineData("Light", 700, true, false, "", null)]
    [InlineData("Light", 1007, true, true, "", null)]
    [InlineData("Dark", 1008, false, false, "", null)]
    [InlineData("Dark", 700, true, true, "reset spacing", "preserve each changed card")]
    [InlineData("Dark", 700, true, true, "clip actions", "keep both actions visible")]
    [InlineData("Dark", 700, true, false, "clip cancel", "keep both actions visible")]
    [InlineData("Dark", 700, true, false, "clip cancel horizontally", "horizontally inside")]
    [InlineData("Light", 1280, false, true, "clip apply horizontally", "horizontally inside")]
    [InlineData("Light", 1007, false, true, "ignore density publication", "Accepted preferences must publish")]
    [InlineData("Light", 700, false, true, "lose artwork", "proposed mode and artwork")]
    [InlineData("Dark", 1007, true, false, "commit on resize", "never write before Apply")]
    [InlineData("Light", 1008, true, false, "apply on cancel", "Apply or Cancel decision")]
    [InlineData("Dark", 1280, true, true, "wrong catalog", "Apply or Cancel decision")]
    public async Task AdaptiveSettingsRetainsChangedCardValues(string theme, int width, bool connected, bool apply, string fault, string? rejection)
    {
        SettingCard[] expected =
        [
            new("Appearance", "Spacious", true, true),
            new("Native library", "original-catalog", true, true),
            new("Registered host", "shared-catalog", connected, connected)
        ];
        using var fixture = new NativeSettingsWorkflowFixture();
        var settings = fixture.Attach(theme, connected, fault);
        settings.Navigate("Settings.Library");
        FluentSettingsLayoutAssertions.Verify(1280, FluentSettingsLayoutAssertions.Routes[0], theme == "Dark", connected, settings.CurrentLayout());
        var initialPadding = settings.CardPadding();
        var staleRevision = settings.DensityRevision();
        Assert.True(await settings.ChangeDensityAsync("normal", staleRevision));
        var acceptedPadding = settings.CardPadding();
        var refused = !await settings.ChangeDensityAsync("minimal", staleRevision);
        var retainedPadding = settings.CardPadding();
        Assert.True(await settings.ChangeDensityAsync("spacious", settings.DensityRevision()));
        var restoredPadding = settings.CardPadding();
        var inherited = settings.Current();
        var hostBefore = settings.Host();
        var before = settings.Cards();
        Assert.True(settings.Review.CanExecute(null));
        settings.Review.Execute(null);
        string[] actions = ["Settings.Library.ApplyOverride", "Settings.Library.CancelOverride"];
        var beforeActions = actions.Select(settings.HorizontalBounds).ToArray();
        settings.ChooseImport("In place");
        settings.BeginBlocking();
        var blocked = settings.IsBlocked() && !settings.Apply.CanExecute(null) && !settings.Cancel.CanExecute(null);
        settings.FinishBlocking();
        var busyReleased = !settings.IsBlocked() && settings.Apply.CanExecute(null) && settings.Cancel.CanExecute(null);
        settings.Resize(width, width switch {700 => 480, 1280 => 800, _ => 680});
        var resizedActions = actions.Select(settings.HorizontalBounds).ToArray();
        settings.Tab();
        var focus = settings.Focused();
        var access = settings.BringIntoView(focus);
        settings.Tab();
        var cancelFocus = settings.Focused();
        var cancelAccess = settings.BringIntoView(cancelFocus);
        var liveLayout = settings.CurrentLayout();
        var expanded = settings.Expanded();
        var effectiveDensity = settings.MountedDensity();
        var effectivePadding = settings.CardPadding();
        var after = settings.Cards();
        var draft = settings.Reviewed()!;
        var writesBeforeDecision = settings.Writes.Count;
        var command = apply ? settings.Apply : settings.Cancel;
        Assert.True(command.CanExecute(null));
        command.Execute(null);
        settings.BeginReset();
        var cancelFocused = settings.Resetting() && settings.Focused() == "Settings.Reset.Cancel";
        settings.CancelReset();
        var reopened = fixture.Attach(theme, connected, "");
        reopened.Resize(width, width switch {700 => 480, 1280 => 800, _ => 680});
        reopened.Navigate("Settings.Library");
        FluentSettingsLayoutAssertions.Verify(width, FluentSettingsLayoutAssertions.Routes[0], theme == "Dark", connected, reopened.CurrentLayout());
        var witnessed = new SettingsObservation(before, after, settings.Density(), blocked, theme, width, inherited,
            draft, reopened.Current(), writesBeforeDecision, settings.Writes.ToArray(),
            access.VisibleAfter >= access.Height && cancelAccess.VisibleAfter >= cancelAccess.Height,
            busyReleased, focus, reopened.Host() == hostBefore, effectivePadding, cancelFocused && !settings.Resetting(),
            expanded, cancelFocus, effectiveDensity, reopened.MountedDensity(), settings.CardPadding(), beforeActions,
            resizedActions, [initialPadding, acceptedPadding, retainedPadding, restoredPadding], refused);
        Verify(rejection, () =>
        {
            RetainsAdaptiveSettings(witnessed, expected, theme, width, apply);
            FluentSettingsLayoutAssertions.Verify(width, FluentSettingsLayoutAssertions.Routes[0], theme == "Dark", connected,
                liveLayout, requireHeadingFocus: false);
            FluentSettingsLayoutAssertions.VerifyVerticalAccess(access);
            FluentSettingsLayoutAssertions.VerifyVerticalAccess(cancelAccess);
        });
    }

    private static ResolveDraftObservation ReloadDraft(string profile, string fault)
    {
        Lookup[] nativeIndex =
        [
            new(Library, Catalog, "Item", Item, 19), new(Library, Catalog, "Album", Album, 41),
            new(Library, Catalog, "Item", Album, 99),
            new(Library, "current-catalog", "Item", Item, 24), new(Library, "current-catalog", "Album", Album, 47),
            new("current-library", "other-library-catalog", "Item", Item, 22), new("current-library", "other-library-catalog", "Album", Album, 45)
        ];
        using var fixture = new PrivateDraftFixture(nativeIndex, fault);
        fixture.Save(profile == "current" ? new(Library, Catalog) : null, Occurrences);
        DraftScope[] candidates = profile switch
        {
            "current" or "legacy unique" => [new(Library, Catalog)],
            "legacy ambiguous" => [new(Library, Catalog), new(Library, "current-catalog")],
            "legacy unavailable" => [],
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
        return fixture.Reopen(candidates);
    }

    /// <summary>Observes accepted Minimal, rejected stale writes, and successful Reset on a mounted Library preset.</summary>
    /// <remarks>2026-12-05: TEST-SETTINGS-002#ac-ui-whitespace-desktop and TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout share the actual resource consumer.</remarks>
    [Theory]
    [InlineData("Light", false, "", null)]
    [InlineData("Dark", true, "", null)]
    [InlineData("Light", false, "delay first publication", "first Library layout")]
    [InlineData("Dark", true, "ignore reopened spacing", "fresh Library surface")]
    public async Task SharedLibrarySpacingPublishesMinimalAndReset(string theme, bool connected, string fault, string? rejection)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(NativeSpacingTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            using var state = new NativeSettingsWorkflowFixture();
            Border? currentCard = null;
            string? deferred = null;
            DesktopSpacing.Apply("normal");
            var (window, card, settings, firstSpacing) = Mount("initial");
            try
            {
                var host = settings.Host();
                var defaultLibrary = settings.Current();
                var revision = settings.DensityRevision();
                settings.Review.Execute(null);
                settings.ChooseImport("In place");
                Assert.True(await settings.ChangeDensityAsync("minimal", revision));
                Assert.Equal(12d, card.Padding.Left);
                settings.Resize(1007, 680);
                Assert.Equal(12d, card.Padding.Left);
                Assert.False(await settings.ChangeDensityAsync("spacious", revision));
                Assert.Equal(12d, card.Padding.Left);
                var (minimalWindow, _, persisted, minimalSpacing) = Mount("minimal");
                minimalWindow.Close();
                currentCard = card;
                Assert.Equal("Minimal", persisted.MountedDensity());
                settings.Cancel.Execute(null);
                Assert.True(await settings.ConfirmDensityResetAsync());
                Assert.Equal(16d, card.Padding.Left);
                var (resetWindow, _, reopened, resetSpacing) = Mount("reset");
                resetWindow.Close();
                Assert.Equal("Normal", reopened.MountedDensity());
                Assert.Equal(host, reopened.Host());
                Assert.Equal(defaultLibrary, reopened.Current());
                Verify(rejection, () =>
                {
                    Assert.True(firstSpacing == 20d, "The first Library layout must consume Spacious on initial mount.");
                    Assert.True(minimalSpacing == 12d, "A fresh Library surface must consume the persisted Minimal preference.");
                    Assert.True(resetSpacing == 16d, "A fresh surface after Reset must consume the inherited Normal preference.");
                });
            }
            finally
            {
                window.Close();
            }

            (Window Window, Border Card, NativeSettingsWorkflowFixture.Provider Settings, double FirstSpacing) Mount(string entry)
            {
                DesktopSpacing.Apply(entry == "reset" ? "spacious" : "normal");
                Dispatcher.UIThread.RunJobs();
                currentCard = null;
                var opening = true;
                var provider = state.Attach(theme, connected, "", density =>
                {
                    if (!opening) return Publish(density);
                    if (fault == "delay first publication" && entry == "initial") deferred = density;
                    else if (fault != "ignore reopened spacing" || entry != "minimal") _ = Publish(density);
                    return 0d;
                });
                provider.Navigate("Settings.Library");
                var fresh = new Border { Child = new TextBlock { Text = "Library" } }.WithSpacing(padding: new Thickness(16));
                var surface = new Window { Width = 700, Height = 480, Content = fresh };
                currentCard = fresh;
                surface.Show();
                Dispatcher.UIThread.RunJobs();
                var first = fresh.Padding.Left;
                if (deferred is not null)
                {
                    _ = Publish(deferred);
                    deferred = null;
                }
                opening = false;
                return (surface, fresh, provider, first);
            }

            double Publish(string density)
            {
                DesktopSpacing.Apply(density.ToLowerInvariant());
                Dispatcher.UIThread.RunJobs();
                return currentCard?.Padding.Left ?? 0d;
            }
        }, Xunit.TestContext.Current.CancellationToken);
    }

    private sealed record DraftScope(string Library, string LocalCatalog);
    private sealed record PrivateDraft(DraftScope? Binding, Occurrence[] Rows);

    private sealed class PrivateDraftFixture(Lookup[] nativeIndex, string fault) : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-mock-draft-");
        private string DraftPath => Path.Combine(directory.FullName, "playlist-draft.json");

        internal void Save(DraftScope? binding, Occurrence[] entries) =>
            File.WriteAllText(DraftPath, JsonSerializer.Serialize(new PrivateDraft(binding, entries)));

        public void Dispose() => directory.Delete(recursive: true);

        internal ResolveDraftObservation Reopen(DraftScope[] legacyCandidates)
        {
            var draft = JsonSerializer.Deserialize<PrivateDraft>(File.ReadAllText(DraftPath))!;
            var binding = draft.Binding;
            if (binding is null && (legacyCandidates.Length == 1 || fault == "force legacy resolution")) binding = legacyCandidates[0];
            if (fault == "current catalog") binding = new(Library, "current-catalog");
            var rows = draft.Rows;
            if (fault == "infer album") rows[1] = rows[1] with { AlbumContext = Album };
            if (fault == "drop context") rows[0] = rows[0] with { AlbumContext = null };
            var lookups = new List<Lookup>();
            if (binding is not null)
            {
                foreach (var row in rows)
                {
                    lookups.Add(Find(row.Track, "Item", binding));
                    if (row.AlbumContext is { } context)
                    {
                        var target = Find(context, fault == "wrong kind" ? "Item" : "Album", binding);
                        if (fault == "wrong library") target = Find(context, "Album", new("current-library", "other-library-catalog"));
                        lookups.Add(target);
                    }
                }
            }
            return new(binding?.Library, binding?.LocalCatalog, null, rows, lookups.ToArray(), binding is null);
        }

        private Lookup Find(Guid stable, string kind, DraftScope binding) => nativeIndex.Single(key =>
            key.Library == binding.Library && key.LocalCatalog == binding.LocalCatalog && key.Kind == kind && key.Stable == stable);
    }

    private static void Verify(string? rejection, Action test)
    {
        if (rejection is null)
        {
            test();
            return;
        }
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(test).Message, StringComparison.Ordinal);
    }
}
