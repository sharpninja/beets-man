using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.PlaybackSettingsAdaptiveAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Records Playback Settings publications driven by exact playback owner effects.</summary>
/// <remarks>2026-12-13: FR-PLAYBACKPROFILE-001#ac-system-processing and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind cover verification, restore, and effective EQ and leveling labels.</remarks>
public sealed partial class PlaybackSettingsAdaptiveMockTests
{
    private static readonly AudioEndpoint Studio = new("backend-a", "studio-output", Guid.Parse("73aa55eb-e8cc-43dd-9036-2e2e03c9c274"));
    private static readonly AudioEndpoint OtherStudio = Studio with { Device = "second-studio-output" };
    private static readonly AudioEndpoint Usb = Studio with { Device = "usb-output" };
    private const string PendingProof = "Keep the card requested until the live backend confirms this stream and endpoint.";
    private const string FailedProof = "Show the live verification failure and its advisory on the card.";
    private const string CurrentProof = "Show active bypass after verification for the exact current backend, stream and endpoint.";
    private const string ChangedSelection = "Changing the selected backend, stream or endpoint invalidates previously displayed active bypass.";
    private const string StaleProof = "Keep the current card advisory after verification for a stale backend, stream or endpoint.";
    private const string StaleFailure = "A late failure for the previous selection must leave current verified bypass active.";
    private const string ReportedCapability = "Show the current playback capability independently of the endpoint display name.";
    private const string NoEarlyActive = "Apply publishes only the requested advisory before backend verification.";
    private const string HeldConfirmation = "An observed held verification must not publish or read back before the backend completes.";
    private const string CompletedRefresh = "Current verification completion must cause the card to refresh and publish active without a caller reread.";
    private const string RestoreEffects = "Restore system processing writes the selected preference, clears the playback request, then refreshes and publishes the card in order.";

    private static string FriendlyName(AudioEndpoint endpoint) => endpoint.Device switch
    {
        "studio-output" or "second-studio-output" => "Studio DAC",
        "usb-output" => "USB Headphones",
        _ => throw new ArgumentOutOfRangeException(nameof(endpoint))
    };

    /// <summary>Observes separately saved preferences and current playback proof through the same adaptive card.</summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    public Task AdaptiveOutputTracksVerifiedBypass(bool connected, bool equalizer, bool leveling) =>
        VerifyCurrentProofAsync(connected, equalizer, leveling, "", NativeAudioDefect.None);

    [Theory]
    [InlineData("reports-request-as-active", "None", PendingProof)]
    [InlineData("", "ClaimsUnverifiedBypass", PendingProof)]
    [InlineData("hides-current-confirmation", "None", CurrentProof)]
    [InlineData("conceals-verification-failure", "None", FailedProof)]
    [InlineData("", "AcceptsFailedVerification", FailedProof)]
    public async Task AdaptiveOutputRejectsWrongVisibleBypass(string fault, string ownerDefect, string rejection)
    {
        var failure = await Assert.ThrowsAnyAsync<XunitException>(() => VerifyCurrentProofAsync(true, true, false, fault,
            Enum.Parse<NativeAudioDefect>(ownerDefect)));
        Assert.Contains(rejection, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("backend", true)]
    [InlineData("stream", false)]
    [InlineData("endpoint", true)]
    public Task AdaptiveOutputInvalidatesPriorBackendStreamAndEndpointProof(string dimension, bool connected) =>
        VerifyChangedProofAsync(dimension, connected, "", NativeAudioDefect.None);

    [Theory]
    [InlineData("backend", "", "AcceptsForeignBypass", StaleProof)]
    [InlineData("stream", "", "AcceptsForeignBypass", StaleProof)]
    [InlineData("endpoint", "", "AcceptsForeignBypass", StaleProof)]
    [InlineData("backend", "", "AcceptsForeignFailedVerification", StaleFailure)]
    [InlineData("stream", "", "AcceptsForeignFailedVerification", StaleFailure)]
    [InlineData("endpoint", "", "AcceptsForeignFailedVerification", StaleFailure)]
    [InlineData("stream", "reuses-stale-visible-proof", "None", ChangedSelection)]
    [InlineData("stream", "publishes-stale-failure", "None", StaleFailure)]
    [InlineData("backend", "silently-mutates-leveling-on-stale-failure", "None", StaleFailure)]
    [InlineData("endpoint", "skips-current-failure-refresh", "None", FailedProof)]
    public async Task AdaptiveOutputRejectsWrongBackendOrStreamOrEndpointProof(string dimension, string fault, string ownerDefect, string rejection)
    {
        var failure = await Assert.ThrowsAnyAsync<XunitException>(() =>
            VerifyChangedProofAsync(dimension, true, fault, Enum.Parse<NativeAudioDefect>(ownerDefect)));
        Assert.Contains(rejection, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public Task AdaptiveOutputUsesReportedCapabilityAcrossSameNamedEndpoints() => VerifyOutputCapabilityAsync("");

    [Fact]
    public async Task AdaptiveOutputRejectsCapabilityInferredFromDisplayName()
    {
        var failure = await Assert.ThrowsAnyAsync<XunitException>(() => VerifyOutputCapabilityAsync("claims-by-friendly-name"));
        Assert.Contains(ReportedCapability, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("backend", true)]
    [InlineData("stream", false)]
    [InlineData("endpoint", true)]
    public Task AdaptiveOutputPublishesOwnerVerifiedChangesWithoutReread(string dimension, bool connected) =>
        VerifyPublishedProofAsync(dimension, connected, "");

    [Theory]
    [InlineData("publishes-transient-active", NoEarlyActive)]
    [InlineData("refreshes-before-confirmation", HeldConfirmation)]
    [InlineData("skips-confirmation-refresh", CompletedRefresh)]
    [InlineData("restore-skips-owner", RestoreEffects)]
    [InlineData("restore-refreshes-before-owner", RestoreEffects)]
    public async Task AdaptiveOutputRejectsPublicationOrderingFault(string fault, string rejection)
    {
        var failure = await Assert.ThrowsAnyAsync<XunitException>(() => VerifyPublishedProofAsync("stream", true, fault));
        Assert.Contains(rejection, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("uses-saved-eq-label", true, false, "EQ active")]
    [InlineData("uses-saved-leveling-label", false, true, "Loudness leveling active")]
    public async Task AdaptiveOutputRejectsSavedAppProcessingLabel(string fault, bool equalizer, bool leveling, string label)
    {
        var failure = await Assert.ThrowsAnyAsync<XunitException>(() => VerifyEffectiveAppProcessingLabelAsync(equalizer, leveling, label, fault));
        Assert.Contains(EffectiveAppProcessingProof, failure.Message, StringComparison.Ordinal);
    }

    private static async Task VerifyPublishedProofAsync(string dimension, bool connected, string fault)
    {
        var scenario = await OpenOutputScenarioAsync(connected, equalizer: true, leveling: false, fault, NativeAudioDefect.None);
        var view = scenario.View;
        var playback = view.Playback;
        view.OutputPublished += playback.ObservePublication;
        await view.ObserveOutputAsync();
        var initial = EndOfReadback(playback.Since(0), ReportedCapability, OutputStep.Readback, OutputStep.Published);
        await VerifyPublicationAsync(scenario, initial, Studio, OutputProcessingState.Disabled, ReportedCapability, requested: false);
        Assert.False(view.RestoreSystemProcessing.CanExecute(null));

        var start = playback.Count;
        await view.ApplyBypassAsync();
        var applying = playback.Since(start);
        Assert.True(applying.Where(step => step.Page is not null).All(step => step.Page!.Processing?.Status != OutputProcessingState.Active), NoEarlyActive);
        var requested = EndOfReadback(applying, NoEarlyActive, OutputStep.PreferenceWritten, OutputStep.BypassRequested,
            OutputStep.Readback, OutputStep.Published);
        VerifyRequest(applying, connected, enabled: true, revision: 3, NoEarlyActive);
        await VerifyPublicationAsync(scenario, requested, Studio, OutputProcessingState.Requested, PendingProof);

        start = playback.Count;
        var hold = new VerificationHold();
        var confirming = playback.ConfirmAsync(Studio, hold: hold);
        try
        {
            await hold.Entered.Task;
            var held = playback.Since(start);
            Assert.True(held.Length == 1 && held[0] is { Step: OutputStep.VerificationStarted, Verified: true } &&
                held[0].Endpoint == Studio, HeldConfirmation);
            var ownerWhileHeld = await scenario.Composition.Playback.ReadProcessingAsync();
            VerifyOutputProcessing(requested, ownerWhileHeld, Studio, FriendlyName(Studio), OutputProcessingState.Requested,
                failed: false, requested: true, equalizer: true, leveling: false, HeldConfirmation);
        }
        finally
        {
            hold.Release.TrySetResult();
            await confirming;
        }

        var afterHeld = playback.Since(start);
        var active = EndOfReadback(afterHeld, CompletedRefresh, OutputStep.VerificationStarted, OutputStep.VerificationCompleted,
            OutputStep.Readback, OutputStep.Published);
        Assert.True(afterHeld[1].Endpoint == Studio && afterHeld[1].Verified == true, CompletedRefresh);
        await VerifyPublicationAsync(scenario, active, Studio, OutputProcessingState.Active, CurrentProof);

        var next = ChangeEndpoint(dimension);
        start = playback.Count;
        await playback.SelectAsync(next, supportsBypass: true);
        var selected = playback.Since(start);
        var changed = EndOfReadback(selected, ChangedSelection, OutputStep.Selected, OutputStep.Readback, OutputStep.Published);
        Assert.True(selected[0].Endpoint == next, ChangedSelection);
        await VerifyPublicationAsync(scenario, changed, next, OutputProcessingState.Requested, ChangedSelection);

        var stale = await ConfirmAndObserveAsync(playback, Studio, verified: true, StaleProof);
        await VerifyPublicationAsync(scenario, stale, next, OutputProcessingState.Requested, StaleProof);
        var failed = await ConfirmAndObserveAsync(playback, next, verified: false, FailedProof);
        await VerifyPublicationAsync(scenario, failed, next, OutputProcessingState.Requested, FailedProof, failed: true);
        var recovered = await ConfirmAndObserveAsync(playback, next, verified: true, CompletedRefresh);
        await VerifyPublicationAsync(scenario, recovered, next, OutputProcessingState.Active, CurrentProof);

        Assert.True(view.RestoreSystemProcessing.CanExecute(null) && recovered.Actions.Any(action =>
            action is { Caption: "Enable system processing", Owner: Card.AudioOutput, Enabled: true }), RestoreEffects);
        start = playback.Count;
        var beforeRestore = scenario.Composition.ReadBack();
        await view.RestoreSystemProcessing.ExecuteAsync(null);
        var restoring = playback.Since(start);
        var restored = EndOfReadback(restoring, RestoreEffects, OutputStep.PreferenceWritten, OutputStep.BypassRequested,
            OutputStep.Readback, OutputStep.Published);
        VerifyRequest(restoring, connected, enabled: false, revision: 4, RestoreEffects);
        await VerifyPublicationAsync(scenario, restored, next, OutputProcessingState.Disabled, RestoreEffects, requested: false);
        var selectedOwner = connected ? Owner.ConnectedDesktop : Owner.StandaloneDesktop;
        var afterRestore = scenario.Composition.ReadBack();
        Assert.True(afterRestore.Select(state => (state.Owner, state.AudioRevision, state.BypassRequested)).SequenceEqual(
            beforeRestore.Select(state => state.Owner == selectedOwner ? (state.Owner, 4L, false) :
                (state.Owner, state.AudioRevision, state.BypassRequested))) &&
            restored.Actions.Any(action => action is { Caption: "Bypass system processing", Owner: Card.AudioOutput, Enabled: true }) &&
            !view.RestoreSystemProcessing.CanExecute(null), RestoreEffects);
    }

    private static async Task<Page> ConfirmAndObserveAsync(OutputPlayback playback, AudioEndpoint endpoint, bool verified, string reason)
    {
        var start = playback.Count;
        await playback.ConfirmAsync(endpoint, verified);
        var events = playback.Since(start);
        var card = EndOfReadback(events, reason, OutputStep.VerificationStarted, OutputStep.VerificationCompleted,
            OutputStep.Readback, OutputStep.Published);
        Assert.True(events.Take(2).All(step => step.Endpoint == endpoint && step.Verified == verified), reason);
        return card;
    }

    private static Page EndOfReadback(OutputEvent[] events, string reason, params OutputStep[] steps)
    {
        Assert.True(events.Select(entry => entry.Step).SequenceEqual(steps), reason);
        var page = events[^1].Page!;
        var read = events[^2].Readback!;
        Assert.True(page.Processing is { } processing && processing.Endpoint == read.Endpoint && processing.Status == read.Effective &&
            processing.VerificationFailed == read.VerificationFailed, reason);
        return page;
    }

    private static void VerifyRequest(OutputEvent[] events, bool connected, bool enabled, long revision, string reason) =>
        Assert.True(events[0].Owner == (connected ? Owner.ConnectedDesktop : Owner.StandaloneDesktop) &&
            events[0].Preference == new Output("Studio DAC", enabled, revision) && events[1].Requested == enabled, reason);

    private static async Task VerifyPublicationAsync(OutputScenario scenario, Page card, AudioEndpoint endpoint,
        OutputProcessingState state, string reason, bool requested = true, bool failed = false) =>
        VerifyOutputProcessing(card, await scenario.Composition.Playback.ReadProcessingAsync(), endpoint, FriendlyName(endpoint), state,
            failed, requested, equalizer: true, leveling: false, reason);

    private static async Task VerifyEffectiveAppProcessingLabelAsync(bool equalizer, bool leveling, string label, string fault)
    {
        var savedEqualizer = fault == "uses-saved-leveling-label" ? equalizer : !equalizer;
        var savedLeveling = fault == "uses-saved-eq-label" ? leveling : !leveling;
        var scenario = await OpenOutputScenarioAsync(true, savedEqualizer, savedLeveling, fault, NativeAudioDefect.None);
        await scenario.Composition.Playback.SetAppEqualizerAsync(equalizer);
        await scenario.Composition.Playback.SaveGainPolicyAsync(leveling, -16);

        var pages = new List<Page>();
        scenario.View.OutputPublished += pages.Add;
        await scenario.View.ObserveOutputAsync();
        await CheckLabelAsync(pages.Single(), OutputProcessingState.Disabled, requested: false);
        await scenario.View.ApplyBypassAsync();
        await CheckLabelAsync(pages[^1], OutputProcessingState.Requested, requested: true);
        await scenario.View.Playback.ConfirmAsync(Studio);
        await CheckLabelAsync(pages[^1], OutputProcessingState.Active, requested: true);
        scenario.ReopenCard();
        scenario.View.OutputPublished += pages.Add;
        await scenario.View.ObserveOutputAsync();
        await CheckLabelAsync(pages[^1], OutputProcessingState.Active, requested: true);

        async Task CheckLabelAsync(Page page, OutputProcessingState state, bool requested)
        {
            VerifyOutputProcessing(page, await scenario.Composition.Playback.ReadProcessingAsync(), Studio, FriendlyName(Studio), state,
                failed: false, requested, equalizer, leveling, "Preserve the exact independent owner and saved preferences.",
                savedEqualizer, savedLeveling);
            Assert.Equal(label, page.Values[^1]);
        }
    }

    private static async Task VerifyCurrentProofAsync(bool connected, bool equalizer, bool leveling, string fault, NativeAudioDefect ownerDefect)
    {
        var scenario = await OpenOutputScenarioAsync(connected, equalizer, leveling, fault, ownerDefect);
        await scenario.VerifyAsync(Studio, OutputProcessingState.Disabled, ReportedCapability, requested: false);
        await scenario.View.ApplyBypassAsync();
        await scenario.VerifyAsync(Studio, OutputProcessingState.Requested, PendingProof);
        await scenario.Composition.Playback.ConfirmBypassAsync(Studio, verified: false);
        await scenario.VerifyAsync(Studio, OutputProcessingState.Requested, FailedProof, failed: true);
        await scenario.Composition.Playback.ConfirmBypassAsync(Studio);
        await scenario.VerifyAsync(Studio, OutputProcessingState.Active, CurrentProof);
        scenario.ReopenCard();
        await scenario.VerifyAsync(Studio, OutputProcessingState.Active, CurrentProof);
        await scenario.Composition.RestartPlaybackAsync();
        scenario.ReopenCard();
        await scenario.VerifyAsync(Studio, OutputProcessingState.Requested, PendingProof);
        await scenario.Composition.Playback.ConfirmBypassAsync(Studio);
        await scenario.VerifyAsync(Studio, OutputProcessingState.Active, CurrentProof);
    }

    /// <summary>Checks both success and failure notifications against the current output selection.</summary>
    /// <remarks>2026-12-24: FR-PLAYBACKPROFILE-001#ac-system-processing and TEST-PLAYBACKPROFILE-001 verify that only the current selection can report a verification failure.</remarks>
    private static async Task VerifyChangedProofAsync(string dimension, bool connected, string fault, NativeAudioDefect ownerDefect)
    {
        var scenario = await OpenOutputScenarioAsync(connected, equalizer: false, leveling: true, fault, ownerDefect);
        await scenario.View.ApplyBypassAsync();
        await scenario.Composition.Playback.ConfirmBypassAsync(Studio);
        await scenario.VerifyAsync(Studio, OutputProcessingState.Active, CurrentProof);
        var next = ChangeEndpoint(dimension);
        await scenario.Composition.Playback.SelectOutputAsync(next, supportsBypass: true);
        await scenario.VerifyAsync(next, OutputProcessingState.Requested, ChangedSelection);
        await scenario.Composition.Playback.ConfirmBypassAsync(Studio);
        await scenario.VerifyAsync(next, OutputProcessingState.Requested, StaleProof);
        await scenario.Composition.Playback.ConfirmBypassAsync(next);
        await scenario.VerifyAsync(next, OutputProcessingState.Active, CurrentProof);
        await scenario.View.ObserveOutputAsync();
        var publications = new List<Page>();
        scenario.View.OutputPublished += publications.Add;
        await scenario.View.Playback.ConfirmAsync(Studio, verified: false);
        var active = await scenario.Composition.Playback.ReadProcessingAsync();
        var expectedOwner = new AudioProcessingReadback(next, Requested: true, Effective: OutputProcessingState.Active,
            AppEqualizerEnabled: false, VerificationFailed: false, AppLevelingEnabled: true);
        Assert.True(active == expectedOwner, StaleFailure);
        Assert.All(publications, page => VerifyOutputProcessing(page, active, next, FriendlyName(next),
            OutputProcessingState.Active, false, true, false, true, StaleFailure));

        publications.Clear();
        await scenario.View.Playback.ConfirmAsync(next, verified: false);
        var failed = await scenario.Composition.Playback.ReadProcessingAsync();
        Assert.True(publications.Count == 1, FailedProof);
        VerifyOutputProcessing(publications[0], failed, next, FriendlyName(next), OutputProcessingState.Requested,
            true, true, false, true, FailedProof);
    }

    private static async Task VerifyOutputCapabilityAsync(string fault)
    {
        var scenario = await OpenOutputScenarioAsync(true, true, false, fault, NativeAudioDefect.None);
        await scenario.View.ApplyBypassAsync();
        await scenario.Composition.Playback.ConfirmBypassAsync(Studio);
        await scenario.VerifyAsync(Studio, OutputProcessingState.Active, CurrentProof);
        await scenario.Composition.Playback.SelectOutputAsync(OtherStudio, supportsBypass: false);
        await scenario.Composition.Playback.ConfirmBypassAsync(Studio);
        await scenario.VerifyAsync(OtherStudio, OutputProcessingState.Unavailable, ReportedCapability);
        await scenario.Composition.Playback.SelectOutputAsync(Usb, supportsBypass: true);
        await scenario.VerifyAsync(Usb, OutputProcessingState.Requested, ReportedCapability);
        await scenario.Composition.Playback.ConfirmBypassAsync(Usb);
        await scenario.VerifyAsync(Usb, OutputProcessingState.Active, CurrentProof);
    }

    private static async Task<OutputScenario> OpenOutputScenarioAsync(bool connected, bool equalizer, bool leveling, string fault, NativeAudioDefect ownerDefect)
    {
        var composition = new Composition(AppearancePreferences.Normal, true, equalizer, leveling, ownerDefect);
        await composition.InitializeOutputAsync();
        return new(composition, new(new(Guid.NewGuid(), Guid.NewGuid(), "Paused", 58)), connected, equalizer, leveling, fault);
    }

    private static AudioEndpoint ChangeEndpoint(string dimension) => dimension switch
    {
        "backend" => Studio with { Backend = "backend-b" },
        "stream" => Studio with { Stream = Guid.Parse("76b70c2d-a2a2-4525-b5c5-ebb175502905") },
        "endpoint" => OtherStudio,
        _ => throw new ArgumentOutOfRangeException(nameof(dimension))
    };

    private enum OutputNotice { Requested, VerificationStarting, VerificationCompleted, Selected }
    private enum OutputStep { PreferenceWritten, BypassRequested, VerificationStarted, VerificationCompleted, Selected, Readback, Published }
    private sealed record OutputEvent(OutputStep Step, Owner? Owner = null, Output? Preference = null, bool? Requested = null,
        AudioEndpoint? Endpoint = null, bool? Verified = null, AudioProcessingReadback? Readback = null, Page? Page = null);

    private sealed class VerificationHold
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class OutputPlayback(INativeAudioPolicyScenario owner)
    {
        private readonly List<OutputEvent> events = [];
        internal Func<OutputNotice, Task>? OnChanged { get; set; }
        internal (AudioEndpoint Endpoint, bool Verified)? CompletingVerification { get; private set; }
        internal int Count => events.Count;

        internal OutputEvent[] Since(int count) => [.. events.Skip(count)];
        internal void ObservePreferenceWrite(Owner destination, Output preference) =>
            events.Add(new(OutputStep.PreferenceWritten, Owner: destination, Preference: preference));
        internal void ObservePublication(Page page) => events.Add(new(OutputStep.Published, Page: page));

        internal async Task RequestAsync(bool requested)
        {
            events.Add(new(OutputStep.BypassRequested, Requested: requested));
            await owner.RequestBypassAsync(requested);
            await NotifyAsync(OutputNotice.Requested);
        }

        internal async Task SelectAsync(AudioEndpoint endpoint, bool supportsBypass)
        {
            events.Add(new(OutputStep.Selected, Endpoint: endpoint));
            await owner.SelectOutputAsync(endpoint, supportsBypass);
            await NotifyAsync(OutputNotice.Selected);
        }

        internal async Task ConfirmAsync(AudioEndpoint endpoint, bool verified = true, VerificationHold? hold = null)
        {
            events.Add(new(OutputStep.VerificationStarted, Endpoint: endpoint, Verified: verified));
            await NotifyAsync(OutputNotice.VerificationStarting);
            if (hold is not null)
            {
                hold.Entered.SetResult();
                await hold.Release.Task;
            }

            await owner.ConfirmBypassAsync(endpoint, verified);
            events.Add(new(OutputStep.VerificationCompleted, Endpoint: endpoint, Verified: verified));
            CompletingVerification = (endpoint, verified);
            try
            {
                await NotifyAsync(OutputNotice.VerificationCompleted);
            }
            finally
            {
                CompletingVerification = null;
            }
        }

        internal Task DisableLevelingForFaultAsync() => owner.SaveGainPolicyAsync(false, -16);

        internal async Task<AudioProcessingReadback> ReadAsync()
        {
            var actual = await owner.ReadProcessingAsync();
            events.Add(new(OutputStep.Readback, Readback: actual));
            return actual;
        }

        private Task NotifyAsync(OutputNotice notice) => OnChanged?.Invoke(notice) ?? Task.CompletedTask;
    }

    private sealed class OutputScenario(Composition composition, PlayerProbe player, bool connected, bool equalizer, bool leveling, string fault)
    {
        internal Composition Composition { get; } = composition;
        internal Cards View { get; private set; } = composition.Open(player, Sizes[0], connected, fault);

        internal void ReopenCard() => View = Composition.Open(player, Sizes[^1], connected, fault, reopened: true);

        internal async Task VerifyAsync(AudioEndpoint endpoint, OutputProcessingState status, string reason, bool requested = true, bool failed = false)
        {
            var independent = await Composition.Playback.ReadProcessingAsync();
            var actual = await View.ReadOutputAsync();
            VerifyOutputProcessing(actual, independent, endpoint, FriendlyName(endpoint), status, failed, requested, equalizer, leveling, reason);
        }
    }
}
