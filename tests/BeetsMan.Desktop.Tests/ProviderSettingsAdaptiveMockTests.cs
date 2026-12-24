using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using CommunityToolkit.Mvvm.Input;
using Xunit;
using Xunit.Sdk;
using Contract = BeetsMan.Desktop.Tests.ProviderSettingsAdaptiveAssertions;
using static BeetsMan.Desktop.Tests.ProviderSettingsAdaptiveAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks provider Settings values, command ownership and geometry through resize and restart.</summary>
/// <remarks>2026-12-12: Exercise the changed card in the existing shared Settings contract before production binding.</remarks>
public sealed class ProviderSettingsAdaptiveMockTests
{
    public static IEnumerable<object[]> SettingsContexts()
    {
        foreach (var size in ApprovedViewports)
        foreach (var dark in new[] { false, true })
        foreach (var connected in new[] { false, true })
        foreach (var density in new[] { AppearancePreferences.Minimal, AppearancePreferences.Normal, AppearancePreferences.Spacious })
            yield return [size.Width, size.Height, dark, connected, density];
    }

    [Theory]
    [MemberData(nameof(SettingsContexts))]
    public void AdaptiveSettingsRetainsChangedCardValues(int width, int height, bool dark, bool connected, string density)
    {
        var initial = new Preference(MusicBrainz, 4, density, dark);
        var requested = new Viewport(width, height);
        Verify(Exercise(requested, initial, connected, ""), requested, AcrossBreakpoint(requested), initial, connected);
    }

    [Theory]
    [InlineData("clips-compact-action")]
    [InlineData("clips-after-scroll")]
    [InlineData("foreign-action-owner")]
    [InlineData("loses-draft-on-resize")]
    [InlineData("resets-saved-provider-on-resize")]
    [InlineData("commits-on-select")]
    [InlineData("loses-review-focus")]
    [InlineData("clears-density-on-restart")]
    [InlineData("switches-theme")]
    [InlineData("loses-capability")]
    [InlineData("reorders-actions")]
    [InlineData("uses-incorrect-spacing")]
    public void AdaptiveSettingsRetainsChangedCardValuesRejectsUnsafeObservedBehavior(string fault)
    {
        var initial = new Preference(MusicBrainz, 4, AppearancePreferences.Spacious, true);
        var observation = Exercise(ApprovedViewports[0], initial, true, fault);
        Assert.ThrowsAny<XunitException>(() => Verify(observation, ApprovedViewports[0], AcrossBreakpoint(ApprovedViewports[0]), initial, true));
    }

    [Theory]
    [InlineData(700, 480, 1007, 680)]
    [InlineData(1008, 680, 1280, 800)]
    public void ProviderSettingsRejectsSubstitutedApprovedViewport(int width, int height, int substituteWidth, int substituteHeight)
    {
        var requested = new Viewport(width, height);
        var substitute = new Viewport(substituteWidth, substituteHeight);
        var initial = new Preference(MusicBrainz, 4, AppearancePreferences.Normal, false);
        var actual = Exercise(substitute, initial, false, "");
        Verify(actual, substitute, AcrossBreakpoint(substitute), initial, false);
        Assert.ThrowsAny<XunitException>(() => Verify(actual, requested, AcrossBreakpoint(requested), initial, false));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ProviderApplyRejectsWrongPreferenceKey(bool wrongWrite, bool connected)
    {
        var viewport = ApprovedViewports[0];
        var initial = new Preference(MusicBrainz, 4, AppearancePreferences.Spacious, true);
        var valid = Exercise(viewport, initial, connected, "");
        Verify(valid, viewport, AcrossBreakpoint(viewport), initial, connected);
        var erroneous = Exercise(viewport, initial, connected, wrongWrite ? "writes-unrelated-key" : "reopens-unrelated-key");
        if (wrongWrite)
        {
            var attempted = Assert.Single(erroneous.Applied.Attempts);
            Assert.Equal(UnrelatedKey, attempted.Key);
            Assert.Equal(Assert.Single(valid.Applied.Attempts), attempted with { Key = ProviderKey });
            Assert.Equal(valid.Applied.Storage.Shared, erroneous.Applied.Storage.Shared);
            Assert.Equal(valid.Applied.Storage.UnrelatedShared, erroneous.Applied.Storage.UnrelatedShared);
            Assert.Equal(initial, erroneous.Applied.Storage.Local.Value);
            Assert.Equal(Configured, erroneous.Applied.Storage.UnrelatedLocal.Value.Provider);
        }
        else
        {
            Assert.Equal(valid.Reopened.Attempts, erroneous.Reopened.Attempts);
            Assert.Equal(valid.Reopened.Storage, erroneous.Reopened.Storage);
            Assert.Equal(valid.Reopened.Page.Saved, erroneous.Reopened.Page.Saved);
            Assert.Equal(UnrelatedKey, erroneous.Reopened.Readback.RequestedKey);
            Assert.Equal(UnrelatedKey, erroneous.Reopened.Readback.Value.Key);
            Assert.Equal(valid.Reopened.Readback.Value, erroneous.Reopened.Readback.Value with { Key = ProviderKey });
        }
        var rejected = Assert.ThrowsAny<XunitException>(() => Verify(erroneous, viewport, AcrossBreakpoint(viewport), initial, connected));
        Assert.StartsWith($"[{(wrongWrite ? WrongWriteKey : WrongReadKey)}]", rejected.Message);
    }

    private static Viewport AcrossBreakpoint(Viewport viewport) => viewport.Width < 1008 ? ApprovedViewports[^1] : ApprovedViewports[0];

    [Theory]
    [InlineData(0, false, false, true)]
    [InlineData(1, true, true, true)]
    [InlineData(2, true, false, false)]
    [InlineData(3, false, true, false)]
    public async Task ProviderApplyFailureRetainsDraftAndRetriesLocalOwner(int viewport, bool connected, bool stale, bool retry)
    {
        var requested = ApprovedViewports[viewport];
        var initial = new Preference(MusicBrainz, 4, AppearancePreferences.Spacious, viewport % 2 == 0);
        var observed = await ExerciseRecovery(requested, initial, connected, stale, retry, "");
        VerifyRecovery(observed, requested, AcrossBreakpoint(requested), initial, connected, stale, retry);
    }

    [Theory]
    [InlineData("promotes-pending")]
    [InlineData("no-busy-feedback")]
    [InlineData("uses-shared-owner")]
    [InlineData("mutates-shared-owner")]
    [InlineData("loses-failed-draft")]
    [InlineData("loses-failed-focus")]
    [InlineData("loses-retry")]
    [InlineData("hides-feedback")]
    [InlineData("ignores-stale-revision")]
    public async Task ProviderApplyFailureRetainsDraftAndRetriesLocalOwnerRejectsUnsafeBehavior(string fault)
    {
        var requested = ApprovedViewports[0];
        var initial = new Preference(MusicBrainz, 4, AppearancePreferences.Spacious, true);
        var actual = await ExerciseRecovery(requested, initial, true, stale: true, retry: true, fault);
        Assert.ThrowsAny<XunitException>(() => VerifyRecovery(actual, requested, AcrossBreakpoint(requested), initial, true, true, true));
    }

    private static async Task<Recovery> ExerciseRecovery(Viewport requested, Preference initial,
        bool connected, bool stale, bool retry, string fault)
    {
        var repository = new LocalPreferences(initial);
        var view = new SettingsCard(repository, requested, connected, fault);
        view.Select.Execute(null);
        var before = view.ObserveApply();
        repository.HoldWrite();
        var applying = view.Apply.ExecuteAsync(null);
        var pending = view.ObserveApply();
        repository.FailHeldWrite(stale);
        await applying;
        var failed = view.ObserveApply();
        var resized = AcrossBreakpoint(requested);
        view.Resize(resized);
        var moved = view.ObserveApply();
        if (retry && view.Apply.CanExecute(null))
            await view.Apply.ExecuteAsync(null);
        else if (!retry)
            view.Cancel.Execute(null);
        var finished = view.ObserveApply();
        var reopened = new SettingsCard(repository, resized, connected, fault, reopened: true).ObserveApply();
        return new(before, pending, failed, moved, finished, reopened);
    }

    private static Journey Exercise(Viewport viewport, Preference initial, bool connected, string fault)
    {
        var repository = new LocalPreferences(initial);
        var model = new SettingsCard(repository, viewport, connected, fault);
        var baseline = model.ObserveApply();
        model.Select.Execute(null);
        var proposed = model.Observe();
        var alternate = AcrossBreakpoint(viewport);
        model.Resize(alternate);
        var resizedDraft = model.Observe();
        model.Cancel.Execute(null);
        model.Resize(viewport);
        var cancelled = model.Observe();
        model.Select.Execute(null);
        model.Apply.Execute(null);
        var applied = model.ObserveApply();
        model.Resize(alternate);
        var resized = model.Observe();
        var reopened = new SettingsCard(repository, viewport, connected, fault, reopened: true).ObserveApply();
        return new(baseline, proposed, resizedDraft, cancelled, applied, resized, reopened);
    }

    private sealed class LocalPreferences(Preference initial)
    {
        private readonly Dictionary<string, Preference> desktop = new(StringComparer.Ordinal)
        {
            [ProviderKey] = initial,
            [UnrelatedKey] = initial with { Provider = initial.Dark ? SharedLibraryDefaults.Dark : SharedLibraryDefaults.FollowSystem },
        };
        private readonly Dictionary<string, Preference> shared = new(StringComparer.Ordinal)
        {
            [ProviderKey] = initial with { Provider = Embedded, Revision = 27 },
            [UnrelatedKey] = initial with { Provider = SharedLibraryDefaults.FollowSystem, Revision = 27 },
        };
        internal int Writes { get; private set; }
        internal List<PreferenceWrite> Attempts { get; } = [];
        private TaskCompletionSource<Outcome<Preference>>? pending;

        internal PreferenceRead Read(GetPreference query, bool echoProviderValue = false)
        {
            var found = InspectLocal(query.Key);
            if (echoProviderValue)
                found = found with { Value = desktop[ProviderKey] };
            return new(query.Key, found);
        }

        internal OwnerState Inspect() => new(InspectLocal(ProviderKey), InspectShared(ProviderKey),
            InspectLocal(UnrelatedKey), InspectShared(UnrelatedKey));

        private ScopedPreference InspectLocal(string key) => new(DesktopOwner, key, PreferenceSource.LocalOverride, desktop[key]);

        private ScopedPreference InspectShared(string key) => new(SharedOwner, key, PreferenceSource.HostDefault, shared[key]);

        internal void HoldWrite() => pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void FailHeldWrite(bool stale)
        {
            var request = pending ?? throw new InvalidOperationException("The test owner did not hold a write.");
            pending = null;
            if (stale)
            {
                var baseline = desktop[ProviderKey];
                var changed = baseline with { Revision = baseline.Revision + 1 };
                desktop[ProviderKey] = changed;
                request.SetResult(new Outcome<Preference>.Conflict("stale-local-preferences", changed.Revision));
            }
            else
                request.SetResult(new Outcome<Preference>.DependencyFailure("provider-write-unavailable", true));
        }

        internal Task<Outcome<Preference>> SubmitAsync(SetLocalOverride command, string fault)
        {
            var provider = ((PreferenceValue.Text)command.Value).Value;
            var useShared = fault == "uses-shared-owner";
            Attempts.Add(new(useShared ? SharedOwner : DesktopOwner, command.Key,
                useShared ? PreferenceSource.HostDefault : PreferenceSource.LocalOverride, provider, command.ExpectedRevision));
            if (fault == "mutates-shared-owner")
            {
                var baseline = shared[command.Key];
                shared[command.Key] = baseline with { Provider = provider, Revision = baseline.Revision + 1 };
            }
            if (pending is not null)
            {
                if (fault == "promotes-pending") Promote(command.Key, provider);
                return pending.Task;
            }
            var saved = desktop[command.Key];
            if (saved.Revision != command.ExpectedRevision)
                return Task.FromResult<Outcome<Preference>>(new Outcome<Preference>.Conflict("stale-local-preferences", saved.Revision));
            Promote(command.Key, provider);
            return Task.FromResult<Outcome<Preference>>(new Outcome<Preference>.Success(desktop[command.Key]));
        }

        internal void Promote(string key, string provider)
        {
            var saved = desktop[key];
            desktop[key] = saved with { Provider = provider, Revision = saved.Revision + 1 };
            Writes++;
        }
    }

    private sealed class SettingsCard
    {
        private readonly LocalPreferences preferences;
        private readonly bool connected;
        private readonly string fault;
        private readonly bool reopened;
        private Viewport viewport;
        private string? draft;
        private string? issue;
        private long expectedRevision;
        private bool busy;
        private bool resizedAfterApply;
        private Focus focus = Focus.Heading;
        internal IRelayCommand Select { get; }
        internal IAsyncRelayCommand Apply { get; }
        internal IRelayCommand Cancel { get; }

        internal SettingsCard(LocalPreferences preferences, Viewport viewport, bool connected, string fault, bool reopened = false)
        {
            this.preferences = preferences;
            this.viewport = viewport;
            this.connected = connected;
            this.fault = fault;
            this.reopened = reopened;
            Select = new RelayCommand(Choose);
            Cancel = new RelayCommand(CancelReview, () => draft is not null && !busy);
            Apply = new AsyncRelayCommand(SaveAsync, () => draft is not null && !busy && !(fault == "loses-retry" && issue is not null));
        }

        private void Choose()
        {
            draft = Configured;
            issue = null;
            expectedRevision = ReadProvider().Value.Value.Revision;
            focus = fault == "loses-review-focus" ? Focus.Heading : Focus.Apply;
            if (fault == "commits-on-select") preferences.Promote(ProviderKey, Configured);
            UpdateActions();
        }

        private void CancelReview()
        {
            draft = null;
            issue = null;
            focus = Focus.Heading;
            UpdateActions();
        }

        private async Task SaveAsync()
        {
            var selected = draft ?? throw new InvalidOperationException("Review the provider before applying.");
            busy = true;
            focus = Focus.Heading;
            UpdateActions();
            var key = fault == "writes-unrelated-key" ? UnrelatedKey : ProviderKey;
            var result = await preferences.SubmitAsync(new(key, new PreferenceValue.Text(selected), expectedRevision), fault);
            busy = false;
            if (result is Outcome<Preference>.Success)
            {
                CancelReview();
                return;
            }
            issue = result is Outcome<Preference>.Conflict conflict ? conflict.Code : "provider-write-unavailable";
            if (fault != "ignores-stale-revision") expectedRevision = ReadProvider().Value.Value.Revision;
            if (fault == "loses-failed-draft") draft = null;
            focus = fault == "loses-failed-focus" ? Focus.Heading : Focus.Apply;
            UpdateActions();
        }

        private void UpdateActions()
        {
            Apply.NotifyCanExecuteChanged();
            Cancel.NotifyCanExecuteChanged();
        }

        internal void Resize(Viewport size)
        {
            viewport = size;
            if (fault == "loses-draft-on-resize") CancelReview();
            if (fault == "resets-saved-provider-on-resize" && preferences.Writes > 0) resizedAfterApply = true;
        }

        private PreferenceRead ReadProvider()
        {
            var wrongKey = reopened && fault == "reopens-unrelated-key";
            return preferences.Read(new GetPreference(wrongKey ? UnrelatedKey : ProviderKey), echoProviderValue: wrongKey);
        }

        internal Page Observe() => ObservePage(ReadProvider().Value.Value);

        private Page ObservePage(Preference saved)
        {
            if (resizedAfterApply) saved = saved with { Provider = MusicBrainz };
            if (reopened && fault == "clears-density-on-restart") saved = saved with { Density = AppearancePreferences.Normal };
            if (fault == "switches-theme") saved = saved with { Dark = !saved.Dark };
            var state = draft is not null ? CardState.Review : saved.Provider == MusicBrainz ? CardState.Default : CardState.Saved;
            var compact = viewport.Width < 1008;
            var nav = new FluentSettingsLayoutAssertions.Observation(
                ["Settings.Library", "Settings.Playback", "Settings.Appearance", "Settings.Notifications", "Settings.Shortcuts", "Settings.Plugins", "Settings.Diagnostics"],
                compact, !compact, "Library settings", true, saved.Dark, connected, 138, 138);
            var scaling = saved.Density switch { AppearancePreferences.Minimal => 0.75, AppearancePreferences.Spacious => 1.25, _ => 1.0 };
            if (fault == "uses-incorrect-spacing") scaling = 1;
            var values = Values(state, saved.Provider);
            var capabilities = new[]
            {
                new Capability(MusicBrainz, true, true, true, true),
                new Capability(Configured, fault == "loses-capability", true, true, true),
                new Capability(Embedded, false, false, false, false)
            };
            return new(viewport, nav, state, Card, saved, draft, values, capabilities, LayoutActions(state, compact, scaling), focus,
                16 * scaling, 8 * scaling, preferences.Writes);
        }

        internal ApplyState ObserveApply()
        {
            const double feedbackHeight = 28;
            var visible = Math.Clamp(viewport.Height - 470, 0, feedbackHeight);
            FluentSettingsLayoutAssertions.VerticalAccess? feedback = issue is null || fault == "hides-feedback" ? null :
                new(feedbackHeight, visible, feedbackHeight, 0, feedbackHeight - visible);
            var read = ReadProvider();
            return new(ObservePage(read.Value.Value), preferences.Inspect(), read, busy && fault != "no-busy-feedback", Apply.CanExecute(null),
                Cancel.CanExecute(null), issue, feedback, preferences.Attempts.ToArray());
        }

        private string[] Values(CardState state, string active) => state switch
        {
            CardState.Default => [active, "Disc ID, album and track lookup", Configured, "Album and track lookup", Embedded, "No network lookups"],
            CardState.Review => [active, draft!, "Album and track", "Disc identification", "Unavailable"],
            _ => [active, "Album and track", "Disc identification", "Unavailable", Embedded, "No network lookups"]
        };

        private Contract.Action[] LayoutActions(CardState state, bool compact, double scaling)
        {
            (string Caption, bool Enabled)[] commands = state switch
            {
                CardState.Default => [("Choose configured provider", Select.CanExecute(null)), ("Use embedded tags only", true), ("Back", true)],
                CardState.Review => [("Apply preference", Apply.CanExecute(null)), ("Cancel", Cancel.CanExecute(null))],
                _ => [("Look up CD", true), ("Open guided import", true), ("Look up track", true)]
            };
            if (fault == "reorders-actions") Array.Reverse(commands);
            var padding = 16 * scaling;
            var gap = 8 * scaling;
            var column = viewport.Width - (compact ? 0 : 234) - 2 * padding;
            var y = (state == CardState.Review ? 380 : 390) + gap + padding;
            var x = padding;
            const double height = 34;
            var bottom = viewport.Height - 56;
            var measured = new List<Contract.Action>();
            foreach (var (caption, enabled) in commands)
            {
                var width = Math.Max(58, caption.Length * 7.2 + 24);
                if (x + width > column)
                {
                    x = padding;
                    y += height + gap;
                }
                var intersection = Math.Min(width, column - x);
                if (fault == "clips-compact-action" && compact) intersection -= 12;
                var scroll = Math.Max(0, y + height - bottom);
                measured.Add(new(caption, fault == "foreign-action-owner" ? "Another card" : Card, enabled, width, height,
                    intersection, Math.Clamp(bottom - y, 0, height), fault == "clips-after-scroll" ? height - 8 : height, scroll));
                x += width + gap;
            }
            return [.. measured];
        }
    }
}
