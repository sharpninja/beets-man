using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Observes the metadata provider card in the inherited responsive Settings workspace.</summary>
/// <remarks>2026-12-12: TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout, ac-fluent-settings-components and TEST-SETTINGS-002#ac-ui-whitespace-desktop, ac-fluent-settings-desktop.</remarks>
internal static class ProviderSettingsAdaptiveAssertions
{
    internal enum CardState { Default, Review, Saved }
    internal enum Focus { Heading, Apply }
    internal sealed record Viewport(int Width, int Height);
    internal sealed record Preference(string Provider, long Revision, string Density, bool Dark);
    internal sealed record Capability(string Provider, bool Disc, bool Album, bool Track, bool UsesNetwork);
    internal sealed record Action(string Caption, string Owner, bool Enabled, double Width, double Height, double VisibleWidth,
        double VisibleHeight, double FullyScrolledHeight, double ScrollOffset);
    internal sealed record Page(Viewport Viewport, FluentSettingsLayoutAssertions.Observation Shell, CardState State, string Heading,
        Preference Saved, string? Proposed, string[] VisibleValues, Capability[] Providers, Action[] Actions, Focus Focused,
        double CardPadding, double RowGap, int Writes);
    internal sealed record Journey(ApplyState Default, Page Proposed, Page ProposedAfterResize, Page Cancelled, ApplyState Applied, Page Resized, ApplyState Reopened);
    internal sealed record ScopedPreference(string Owner, string Key, PreferenceSource Scope, Preference Value);
    internal sealed record OwnerState(ScopedPreference Local, ScopedPreference Shared, ScopedPreference UnrelatedLocal, ScopedPreference UnrelatedShared);
    internal sealed record PreferenceRead(string RequestedKey, ScopedPreference Value);
    internal sealed record PreferenceWrite(string Owner, string Key, PreferenceSource Scope, string Provider, long ExpectedRevision);
    internal sealed record ApplyState(Page Page, OwnerState Storage, PreferenceRead Readback, bool Busy, bool CanApply,
        bool CanCancel, string? Issue, FluentSettingsLayoutAssertions.VerticalAccess? Feedback, PreferenceWrite[] Attempts);
    internal sealed record Recovery(ApplyState Before, ApplyState Pending, ApplyState Failed, ApplyState Resized,
        ApplyState Finished, ApplyState Reopened);

    internal const string MusicBrainz = "MusicBrainz";
    internal const string Configured = "Configured provider";
    internal const string Embedded = "Embedded tags only";
    internal const string Card = "Metadata sources";
    internal const string ProviderKey = "metadata.source";
    internal const string UnrelatedKey = AppearancePreferences.Theme;
    internal const string DesktopOwner = "desktop-local";
    internal const string SharedOwner = "host-shared";
    internal const string WrongWriteKey = "provider-write-key";
    internal const string WrongReadKey = "provider-read-key";

    internal static readonly Viewport[] ApprovedViewports = [new(700, 480), new(1007, 680), new(1008, 680), new(1280, 800)];

    internal static void Verify(Journey observed, Viewport requested, Viewport resized, Preference initial, bool connected)
    {
        var accepted = initial with { Provider = Configured, Revision = initial.Revision + 1 };
        VerifyAttempts(observed.Default.Attempts, []);
        var expected = new[] { LocalWrite(initial.Revision) };
        VerifyAttempts(observed.Applied.Attempts, expected);
        VerifyAttempts(observed.Reopened.Attempts, expected);
        var baseline = ExpectedStorage(initial, initial);
        VerifyPersisted(observed.Default, baseline);
        VerifyPersisted(observed.Applied, ExpectedStorage(initial, accepted));
        VerifyPersisted(observed.Reopened, ExpectedStorage(initial, accepted));
        VerifyPage(observed.Default.Page, CardState.Default, initial, null, Focus.Heading, connected, 0);
        VerifyPage(observed.Proposed, CardState.Review, initial, Configured, Focus.Apply, connected, 0);
        VerifyPage(observed.ProposedAfterResize, CardState.Review, initial, Configured, Focus.Apply, connected, 0);
        VerifyPage(observed.Cancelled, CardState.Default, initial, null, Focus.Heading, connected, 0);
        VerifyPage(observed.Applied.Page, CardState.Saved, accepted, null, Focus.Heading, connected, 1);
        VerifyPage(observed.Resized, CardState.Saved, accepted, null, Focus.Heading, connected, 1);
        VerifyPage(observed.Reopened.Page, CardState.Saved, accepted, null, Focus.Heading, connected, 1);
        Assert.Equal(new[] { requested, requested, resized, requested, requested, resized, requested },
            new[] { observed.Default.Page.Viewport, observed.Proposed.Viewport, observed.ProposedAfterResize.Viewport, observed.Cancelled.Viewport,
                observed.Applied.Page.Viewport, observed.Resized.Viewport, observed.Reopened.Page.Viewport });
        Assert.NotEqual(observed.Proposed.Shell.ToggleVisible, observed.ProposedAfterResize.Shell.ToggleVisible);
        Assert.NotEqual(observed.Applied.Page.Shell.ToggleVisible, observed.Resized.Shell.ToggleVisible);
        Assert.Equal(observed.Applied.Page.Viewport, observed.Reopened.Page.Viewport);
        Assert.Equal(observed.Proposed.VisibleValues, observed.ProposedAfterResize.VisibleValues);
        Assert.Equal(observed.Applied.Page.VisibleValues, observed.Resized.VisibleValues);
        Assert.Equal(observed.Applied.Page.VisibleValues, observed.Reopened.Page.VisibleValues);
    }

    internal static void VerifyRecovery(Recovery actual, Viewport requested, Viewport resized, Preference baseline,
        bool connected, bool stale, bool retry)
    {
        var refreshed = stale ? baseline with { Revision = baseline.Revision + 1 } : baseline;
        var final = retry ? refreshed with { Provider = Configured, Revision = refreshed.Revision + 1 } : refreshed;
        VerifyPage(actual.Before.Page, CardState.Review, baseline, Configured, Focus.Apply, connected, 0);
        VerifyPage(actual.Pending.Page, CardState.Review, baseline, Configured, Focus.Heading, connected, 0, actionsEnabled: false);
        VerifyPage(actual.Failed.Page, CardState.Review, refreshed, Configured, Focus.Apply, connected, 0);
        VerifyPage(actual.Resized.Page, CardState.Review, refreshed, Configured, Focus.Apply, connected, 0);
        var finalPage = retry ? CardState.Saved : CardState.Default;
        VerifyPage(actual.Finished.Page, finalPage, final, null, Focus.Heading, connected, retry ? 1 : 0);
        VerifyPage(actual.Reopened.Page, finalPage, final, null, Focus.Heading, connected, retry ? 1 : 0);
        Assert.Equal(new[] { requested, requested, requested, resized, resized, resized },
            new[] { actual.Before.Page.Viewport, actual.Pending.Page.Viewport, actual.Failed.Page.Viewport,
                actual.Resized.Page.Viewport, actual.Finished.Page.Viewport, actual.Reopened.Page.Viewport });
        VerifyPersisted(actual.Before, ExpectedStorage(baseline, baseline));
        VerifyPersisted(actual.Pending, ExpectedStorage(baseline, baseline));
        VerifyPersisted(actual.Failed, ExpectedStorage(baseline, refreshed));
        VerifyPersisted(actual.Resized, ExpectedStorage(baseline, refreshed));
        VerifyPersisted(actual.Finished, ExpectedStorage(baseline, final));
        VerifyPersisted(actual.Reopened, ExpectedStorage(baseline, final));
        VerifyAttempts(actual.Before.Attempts, []);
        var first = LocalWrite(baseline.Revision);
        VerifyAttempts(actual.Pending.Attempts, [first]);
        VerifyAttempts(actual.Failed.Attempts, [first]);
        VerifyAttempts(actual.Resized.Attempts, [first]);
        var expected = retry ? new[] { first, LocalWrite(refreshed.Revision) } : [first];
        VerifyAttempts(actual.Finished.Attempts, expected);
        VerifyAttempts(actual.Reopened.Attempts, expected);
        Assert.Equal((false, true, true, null), (actual.Before.Busy, actual.Before.CanApply, actual.Before.CanCancel, actual.Before.Issue));
        Assert.Equal((true, false, false, null), (actual.Pending.Busy, actual.Pending.CanApply, actual.Pending.CanCancel, actual.Pending.Issue));
        foreach (var state in new[] { actual.Failed, actual.Resized })
        {
            Assert.Equal((false, true, true, stale ? "stale-local-preferences" : "provider-write-unavailable"),
                (state.Busy, state.CanApply, state.CanCancel, state.Issue));
            FluentSettingsLayoutAssertions.VerifyVerticalAccess(Assert.IsType<FluentSettingsLayoutAssertions.VerticalAccess>(state.Feedback));
        }
        Assert.All(new[] { actual.Finished, actual.Reopened }, state =>
            Assert.Equal((false, false, false, null), (state.Busy, state.CanApply, state.CanCancel, state.Issue)));
    }

    private static PreferenceWrite LocalWrite(long revision) =>
        new(DesktopOwner, ProviderKey, PreferenceSource.LocalOverride, Configured, revision);

    private static OwnerState ExpectedStorage(Preference baseline, Preference current) =>
        new(new(DesktopOwner, ProviderKey, PreferenceSource.LocalOverride, current),
            new(SharedOwner, ProviderKey, PreferenceSource.HostDefault, baseline with { Provider = Embedded, Revision = 27 }),
            new(DesktopOwner, UnrelatedKey, PreferenceSource.LocalOverride,
                baseline with { Provider = baseline.Dark ? SharedLibraryDefaults.Dark : SharedLibraryDefaults.FollowSystem }),
            new(SharedOwner, UnrelatedKey, PreferenceSource.HostDefault, baseline with { Provider = SharedLibraryDefaults.FollowSystem, Revision = 27 }));

    private static void VerifyAttempts(PreferenceWrite[] actual, PreferenceWrite[] expected)
    {
        Check(WrongWriteKey, () => Assert.Equal(expected.Select(write => write.Key), actual.Select(write => write.Key)));
        Assert.Equal(expected, actual);
    }

    private static void VerifyPersisted(ApplyState actual, OwnerState expected)
    {
        Assert.Equal(expected, actual.Storage);
        Check(WrongReadKey, () =>
        {
            Assert.Equal(ProviderKey, actual.Readback.RequestedKey);
            Assert.Equal(ProviderKey, actual.Readback.Value.Key);
        });
        Assert.Equal(expected.Local, actual.Readback.Value);
    }

    private static void Check(string guard, System.Action verify)
    {
        try { verify(); }
        catch (XunitException error) { throw new XunitException($"[{guard}] {error.Message}", error); }
    }

    private static void VerifyPage(Page page, CardState state, Preference accepted, string? draft, Focus focus, bool connected, int saves,
        bool actionsEnabled = true)
    {
        Assert.Contains(page.Viewport, ApprovedViewports);
        var route = Assert.Single(FluentSettingsLayoutAssertions.Routes, item => item.Category == "Library");
        FluentSettingsLayoutAssertions.Verify(page.Viewport.Width, route, accepted.Dark, connected, page.Shell);
        Assert.Equal(Card, page.Heading);
        Assert.Equal((state, accepted, draft, focus, saves), (page.State, page.Saved, page.Proposed, page.Focused, page.Writes));
        Assert.Equal(state switch
        {
            CardState.Default => [MusicBrainz, "Disc ID, album and track lookup", Configured, "Album and track lookup", Embedded, "No network lookups"],
            CardState.Review => [MusicBrainz, Configured, "Album and track", "Disc identification", "Unavailable"],
            _ => [Configured, "Album and track", "Disc identification", "Unavailable", Embedded, "No network lookups"]
        }, page.VisibleValues);
        Assert.Equal([new(MusicBrainz, true, true, true, true), new(Configured, false, true, true, true),
            new(Embedded, false, false, false, false)], page.Providers);
        var factor = accepted.Density switch { "minimal" => 0.75, "spacious" => 1.25, _ => 1.0 };
        Assert.Equal(16 * factor, page.CardPadding, 2);
        Assert.Equal(8 * factor, page.RowGap, 2);
        Assert.Equal(state switch
        {
            CardState.Default => ["Choose configured provider", "Use embedded tags only", "Back"],
            CardState.Review => ["Apply preference", "Cancel"],
            _ => ["Look up CD", "Open guided import", "Look up track"]
        }, page.Actions.Select(action => action.Caption));
        Assert.All(page.Actions, action =>
        {
            Assert.Equal(Card, action.Owner);
            Assert.Equal(actionsEnabled, action.Enabled);
            Assert.True(action.Width >= 32 && action.Height >= 24);
            Assert.InRange(action.VisibleWidth, action.Width - 0.5, action.Width + 0.5);
            FluentSettingsLayoutAssertions.VerifyVerticalAccess(new(action.Height, action.VisibleHeight,
                action.FullyScrolledHeight, 0, action.ScrollOffset));
        });
    }
}
