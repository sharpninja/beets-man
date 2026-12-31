using System.Globalization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Testing;
using CommunityToolkit.Mvvm.Input;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.PlaybackSettingsAdaptiveAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Drives the approved Playback card changes using test-owned persisted values and supplied readback.</summary>
public sealed partial class PlaybackSettingsAdaptiveMockTests
{
    private const string RockGenre = "ALTERNATIVE ROCK";
    private const string DanceGenre = "DANCE";
    private const string NightDriveProfile = "Night Drive";

    public static IEnumerable<object[]> Contexts()
    {
        foreach (var size in Sizes)
        foreach (var dark in new[] { false, true })
        foreach (var connected in new[] { false, true })
        {
            yield return [size.Width, size.Height, dark, connected, AppearancePreferences.Minimal, "Playing"];
            yield return [size.Width, size.Height, dark, connected, AppearancePreferences.Normal, "Paused"];
            yield return [size.Width, size.Height, dark, connected, AppearancePreferences.Spacious, "Stopped"];
        }
    }

    [Theory]
    [MemberData(nameof(Contexts))]
    public async Task AdaptiveSettingsRetainsChangedCardValues(int width, int height, bool dark, bool connected, string density, string transport)
    {
        var observed = await Exercise(new(width, height), dark, connected, density, transport, "");
        Assert.Equal(transport, observed.TransportBefore.State);
        Verify(observed, dark, connected, density);
    }

    [Theory]
    [InlineData("clips-compact-action")]
    [InlineData("loses-action-owner")]
    [InlineData("drops-review-focus")]
    [InlineData("changes-theme")]
    [InlineData("resets-card-density")]
    [InlineData("ignores-verified-output-on-reopen")]
    [InlineData("claims-bypass-on-usb")]
    [InlineData("commits-preview")]
    [InlineData("loses-draft-on-resize")]
    [InlineData("resets-accepted-target-on-reopen")]
    [InlineData("clears-target-on-off")]
    [InlineData("drops-disabled-mappings")]
    [InlineData("changes-explicit-override")]
    [InlineData("resumes-on-leveling")]
    public async Task AdaptiveSettingsRetainsChangedCardValuesRejectsUnsafeObservedBehavior(string fault)
    {
        var observed = await Exercise(Sizes[0], true, false, AppearancePreferences.Spacious, "Paused", fault);
        Assert.ThrowsAny<XunitException>(() => Verify(observed, true, false, AppearancePreferences.Spacious));
    }

    /// <summary>Rejects incorrect owner routing even when the stores start with the same displayed values.</summary>
    [Theory]
    [InlineData(true, "reopen-standalone", "Reopen each Playback card")]
    [InlineData(true, "apply-to-host", "Playback applies only to the selected local desktop owner")]
    [InlineData(true, "load-standalone", "Read Playback policy from the selected local desktop owner")]
    [InlineData(false, "apply-to-connected", "Playback applies only to the selected local desktop owner")]
    public async Task AdaptiveSettingsRetainsChangedCardValuesRejectsWrongPlaybackOwner(bool connected, string fault, string rejection)
    {
        var observed = await Exercise(Sizes[0], true, connected, AppearancePreferences.Normal, "Paused", fault);
        Assert.Contains(rejection,
            Assert.ThrowsAny<XunitException>(() => Verify(observed, true, connected, AppearancePreferences.Normal)).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "wrong-policy-row", "Apply writes the exact local playback_policy singleton fields and values")]
    [InlineData(true, "wrong-policy-field", "Apply writes the exact local playback_policy singleton fields and values")]
    [InlineData(true, "reopen-wrong-policy-row", "Reopen reads the exact local playback_policy singleton fields and values")]
    [InlineData(true, "mutates-shared-policy-key", "Independent owner readback preserves unrelated rows, fields and shared Playback preferences")]
    public async Task AdaptiveSettingsRetainsChangedCardValuesRejectsWrongPolicyKey(bool connected, string fault, string rejection)
    {
        var observed = await Exercise(Sizes[0], true, connected, AppearancePreferences.Normal, "Paused", fault);
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => Verify(observed, true, connected, AppearancePreferences.Normal)).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, "Loudness leveling and EQ off")]
    [InlineData(true, false, "EQ active")]
    [InlineData(false, true, "Loudness leveling active")]
    [InlineData(true, true, "Loudness leveling and EQ active")]
    public async Task AdaptiveOutputLabelReadsSeparateAppProcessingOwners(bool eq, bool leveling, string label)
    {
        await VerifyEffectiveAppProcessingLabelAsync(eq, leveling, label, "");
    }

    /// <summary>Rejects settings that persist without updating the live leveling owner.</summary>
    /// <remarks>2026-12-26: FR-PLAYBACKPROFILE-001#ac-loudness and TEST-PLAYBACKPROFILE-001 bind card changes to effective gain.</remarks>
    [Theory]
    [InlineData("preview-changes-live-gain", "A preview leaves effective gain and revision unchanged")]
    [InlineData("save-target-without-live-apply", "Apply changes the effective gain")]
    [InlineData("apply-to-decoy-playback", "Apply changes the effective gain")]
    [InlineData("save-disabled-without-live-apply", "Turning leveling off bypasses effective gain")]
    public async Task AdaptiveLevelingRejectsSavedOnlyChanges(string fault, string rejection)
    {
        var observed = await Exercise(Sizes[0], true, false, AppearancePreferences.Normal, "Paused", fault);
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => Verify(observed, true, false, AppearancePreferences.Normal)).Message,
            StringComparison.Ordinal);
    }

    /// <summary>Rejects a saved priority change that never reaches the playback owner.</summary>
    /// <remarks>2026-12-31: Verify effective profile and source for FR-PLAYBACKPROFILE-001#ac-genre-eq and TEST-PLAYBACKPROFILE-001.</remarks>
    [Fact]
    public async Task AdaptiveGenreRejectsSavedOnlyPriorityChanges()
    {
        var observed = await Exercise(Sizes[0], true, false, AppearancePreferences.Normal, "Paused", "save-genre-order-without-live-apply");
        Assert.Contains("Apply changes effective genre EQ at the playback owner",
            Assert.ThrowsAny<XunitException>(() => Verify(observed, true, false, AppearancePreferences.Normal)).Message,
            StringComparison.Ordinal);
    }

    private static async Task<Journey> Exercise(Size size, bool dark, bool connected, string density, string state, string fault)
    {
        var composition = new Composition(density, dark);
        await composition.InitializeOutputAsync();
        await composition.InitializeGenreAsync();
        var ownersBefore = composition.ReadBack();
        var policyBefore = composition.ReadPolicy();
        var reopens = new List<StoreAccess>();
        var policyReopens = new List<PolicyAccess>();
        var song = NativeAudioPolicyScenario.Quiet;
        var transport = new PlayerProbe(new(song.TrackId, Guid.NewGuid(), state, state == "Stopped" ? 0 : 58, song));
        var before = transport.State;
        var opposite = size.Width < 1008 ? Sizes[^1] : Sizes[0];
        var view = composition.Open(transport, size, connected, fault);
        var audioInitial = await view.ReadOutputAsync();
        await view.ApplyBypassAsync();
        var audioRequested = await view.ReadOutputAsync();
        await composition.Playback.ConfirmBypassAsync(Studio);
        var audioAccepted = await view.ReadOutputAsync();
        var reopenAudio = composition.Open(transport, opposite, connected, fault, reopened: true);
        var audioReopened = await reopenAudio.ReadOutputAsync();
        reopens.Add(composition.Accesses[^1]);
        await reopenAudio.ChooseUsbAsync();
        var audioUnavailable = await reopenAudio.ReadOutputAsync();

        await composition.Playback.MeasureAsync(song, -19.3);
        var levelInitial = view.ReadLeveling();
        var initialGain = await ReadEffectiveLevelingAsync(composition.Playback, transport.State);
        var beforeDraft = composition.Accesses.Count;
        await view.StageTargetAsync();
        var levelDraft = view.ReadLeveling();
        var draftGain = await ReadEffectiveLevelingAsync(composition.Playback, transport.State);
        view.Resize(opposite);
        var levelResized = view.ReadLeveling();
        view.Cancel.Execute(null);
        var levelCancelled = view.ReadLeveling();
        var cancelledGain = await ReadEffectiveLevelingAsync(composition.Playback, transport.State);
        var duringDraft = composition.Accesses.Skip(beforeDraft).ToArray();
        view.Resize(size);
        await view.StageTargetAsync();
        await view.Apply.ExecuteAsync(null);
        var levelSaved = view.ReadLeveling();
        var appliedGain = await ReadEffectiveLevelingAsync(composition.Playback, transport.State);
        if (fault == "apply-to-decoy-playback")
        {
            var decoy = await composition.DecoyPlayback.ResolveGainAsync(NativeAudioPolicyScenario.Loud);
            Assert.Equal(5.3, decoy.EffectiveDb, 8);
        }
        var reopenLevel = composition.Open(transport, opposite, connected, fault, reopened: true);
        var beforeLevelReopen = composition.PolicyAccesses.Count;
        var levelReopened = reopenLevel.ReadLeveling();
        policyReopens.AddRange(composition.PolicyAccesses.Skip(beforeLevelReopen));
        reopens.Add(composition.Accesses[^1]);
        var reopenedGain = await ReadEffectiveLevelingAsync(composition.Playback, transport.State);
        await reopenLevel.TurnOffLevelingAsync();
        var levelOff = reopenLevel.ReadLeveling();
        var disabledGain = await ReadEffectiveLevelingAsync(composition.Playback, transport.State);

        var genreInitial = await view.ReadGenreAsync();
        await view.MoveDanceAsync();
        var genreMoved = await view.ReadGenreAsync();
        await view.SetGenreEnabledAsync(false);
        var genreOff = await view.ReadGenreAsync();
        var reopenGenre = composition.Open(transport, opposite, connected, fault, reopened: true);
        var beforeGenreReopen = composition.PolicyAccesses.Count;
        var genreReopened = await reopenGenre.ReadGenreAsync();
        policyReopens.AddRange(composition.PolicyAccesses.Skip(beforeGenreReopen));
        reopens.Add(composition.Accesses[^1]);
        await reopenGenre.SetGenreEnabledAsync(true);
        await reopenGenre.ClearDanceAsync();
        var genreCleared = await reopenGenre.ReadGenreAsync();
        return new(audioInitial, audioRequested, audioAccepted, audioReopened, audioUnavailable, levelInitial, levelDraft, levelResized,
            levelCancelled, levelSaved, levelReopened, levelOff, genreInitial, genreMoved, genreOff, genreReopened,
            genreCleared, before, transport.State, transport.Calls.ToArray(),
            new(initialGain, draftGain, cancelledGain, appliedGain, reopenedGain, disabledGain),
            new([.. composition.Accesses], ownersBefore, composition.ReadBack(), duringDraft, [.. reopens],
                new(policyBefore, composition.ReadPolicy(), [.. composition.PolicyAccesses], [.. policyReopens])));
    }

    private static async Task<EffectiveLeveling> ReadEffectiveLevelingAsync(INativeAudioPolicyScenario playback, Transport transport)
    {
        var record = transport.NativeRecording ?? throw new InvalidOperationException("The transport must identify its native recording.");
        Assert.Equal(transport.Recording, record.TrackId);
        var policy = await playback.ReadGainPolicyAsync();
        var gain = await playback.ResolveGainAsync(record);
        return new(record, policy, gain.EffectiveDb, gain.Stored?.GainTargetRevision);
    }

    private sealed class PlayerProbe(Transport initial)
    {
        internal Transport State { get; private set; } = initial;
        internal List<string> Calls { get; } = [];
        internal void Resume()
        {
            Calls.Add("Resume");
            State = State with { State = "Playing" };
        }
    }

    private sealed record Output(string Endpoint, bool BypassRequested, long Revision);
    private sealed record Level(bool Enabled, int Target, long Revision);
    private sealed record Mappings(bool Enabled, string[] Priority, long Revision);
    private sealed record GenreMapping(string Key, Guid ProfileId, string Caption);

    private sealed class Composition(string density, bool dark, bool equalizer = true, bool leveling = true,
        NativeAudioDefect audioDefect = NativeAudioDefect.None)
    {
        private readonly Repository standalone = new(Owner.StandaloneDesktop, equalizer, leveling);
        private readonly Repository connectedDesktop = new(Owner.ConnectedDesktop, equalizer, leveling);
        private readonly Repository host = new(Owner.Host, equalizer, leveling);
        internal List<StoreAccess> Accesses { get; } = [];
        internal List<PolicyAccess> PolicyAccesses { get; } = [];
        internal INativeAudioPolicyScenario Playback { get; private set; } = new NativeAudioPolicyMockOwner(audioDefect);
        internal INativeAudioPolicyScenario DecoyPlayback { get; } = new NativeAudioPolicyMockOwner();

        internal async Task InitializeOutputAsync()
        {
            await Playback.SetAppEqualizerAsync(equalizer);
            await Playback.SaveGainPolicyAsync(leveling, -16);
            await Playback.SelectOutputAsync(Studio, supportsBypass: true);
            await DecoyPlayback.SaveGainPolicyAsync(leveling, -16);
            await DecoyPlayback.MeasureAsync(NativeAudioPolicyScenario.Loud, -19.3);
        }

        /// <summary>Seeds a track override and two independently resolved genre profiles.</summary>
        /// <remarks>2026-12-31: Supply playback-owner inputs for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
        internal async Task InitializeGenreAsync()
        {
            await Playback.SaveProfileAsync(NativeAudioPolicyScenario.TrackProfile with { Key = NightDriveProfile });
            await Playback.AssignTrackAsync(NativeAudioPolicyScenario.Quiet, NightDriveProfile);
            await Playback.SetGenreMapAsync(RockGenre, "Rock");
            await Playback.SetGenreMapAsync(DanceGenre, "Dance");
            await Playback.SetGenreOrderAsync([RockGenre, DanceGenre], automatic: true);
        }

        internal async Task RestartPlaybackAsync() => Playback = await Playback.ReopenAsync();

        internal StoreState[] ReadBack() => [standalone.ReadBack(), connectedDesktop.ReadBack(), host.ReadBack()];
        internal PolicyCell[] ReadPolicy() => [.. standalone.Snapshot(), .. connectedDesktop.Snapshot(), .. host.Snapshot()];

        internal Cards Open(PlayerProbe transport, Size size, bool connected, string fault, bool reopened = false)
        {
            var desktop = connected ? connectedDesktop : standalone;
            var reads = connected && (reopened ? fault == "reopen-standalone" : fault == "load-standalone") ? standalone : desktop;
            var writes = fault switch { "apply-to-host" => host, "apply-to-connected" => connectedDesktop, _ => desktop };
            return new(new(reads, writes, host, Accesses, PolicyAccesses, density, dark, fault, reopened), transport, size, fault, reopened, Playback, DecoyPlayback);
        }
    }

    private sealed class Repository(Owner owner, bool equalizer, bool leveling)
    {
        private static readonly GenreMapping Rock = new("ALTERNATIVE ROCK", Guid.Parse("73b6bcc4-447f-46b9-873b-3bf5789cdcb0"), "Alternative Rock → Rock");
        private static readonly GenreMapping Dance = new("DANCE", Guid.Parse("6d3b5112-17a9-4bc3-8374-e5338cab3260"), "Dance → Dance");
        private readonly Dictionary<PolicyAddress, object> policy = Seed(leveling);
        private long levelRevision = 6;
        internal Owner Owner { get; } = owner;
        internal bool AppEqualizer { get; } = equalizer;
        internal Output Audio { get; set; } = new("Studio DAC", false, 2);

        internal Level ReadLeveling(List<PolicyAccess>? observed = null, bool wrongRow = false)
        {
            var enabled = Read<bool>(PolicyField.LoudnessEnabled, observed);
            var target = Read<double>(PolicyField.TargetLufs, observed, wrongRow ? PolicyRow.OtherRow : PolicyRow.LocalSingleton);
            _ = Read<long>(PolicyField.TargetRevision, observed);
            return new(enabled, (int)target, levelRevision);
        }

        internal Mappings ReadGenre(List<PolicyAccess>? observed = null) =>
            new(Read<bool>(PolicyField.GenreEqEnabled, observed),
                [.. Read<GenreMapping[]>(PolicyField.OrderedGenreMappings, observed).Select(mapping => mapping.Caption)],
                Read<long>(PolicyField.GenreRevision, observed));

        internal bool ReadLoudness(List<PolicyAccess> observed) => Read<bool>(PolicyField.LoudnessEnabled, observed);

        internal void WriteLeveling(Level value, List<PolicyAccess> observed, string fault)
        {
            var before = ReadLeveling();
            if (value.Target != before.Target)
            {
                Write(PolicyField.TargetLufs, (double)value.Target, observed, fault == "wrong-policy-row" ? PolicyRow.OtherRow : PolicyRow.LocalSingleton);
                Write(PolicyField.TargetRevision, Read<long>(PolicyField.TargetRevision) + 1, observed);
            }
            if (value.Enabled != before.Enabled)
                Write(fault == "wrong-policy-field" ? PolicyField.GenreEqEnabled : PolicyField.LoudnessEnabled, value.Enabled, observed);
            levelRevision = value.Revision;
        }

        internal void WriteGenre(Mappings value, List<PolicyAccess> observed)
        {
            var before = ReadGenre();
            if (value.Enabled != before.Enabled) Write(PolicyField.GenreEqEnabled, value.Enabled, observed);
            if (!value.Priority.SequenceEqual(before.Priority))
                Write(PolicyField.OrderedGenreMappings, value.Priority.Select(caption => caption == Rock.Caption ? Rock : Dance).ToArray(), observed);
            Write(PolicyField.GenreRevision, value.Revision, observed);
        }

        internal void CorruptSharedPreference() => policy[Address(PolicyRow.OtherRow, PolicyField.LoudnessEnabled)] = false;

        internal PolicyCell[] Snapshot() => [.. policy.Select(pair => new PolicyCell(Owner, pair.Key, Represent(pair.Value)))];

        internal StoreState ReadBack()
        {
            var level = ReadLeveling();
            var genre = ReadGenre();
            return new(Owner, Audio.Revision, level.Revision, genre.Revision, Audio.Endpoint,
                Audio.BypassRequested, level.Target, level.Enabled, genre.Enabled, [.. genre.Priority]);
        }

        private T Read<T>(PolicyField field, List<PolicyAccess>? observed = null, PolicyRow row = PolicyRow.LocalSingleton)
        {
            var address = Address(row, field);
            var value = (T)policy[address];
            observed?.Add(new(Operation.Read, new(Owner, address, Represent(value!))));
            return value;
        }

        private void Write(PolicyField field, object value, List<PolicyAccess> observed, PolicyRow row = PolicyRow.LocalSingleton)
        {
            var address = Address(row, field);
            policy[address] = value;
            observed.Add(new(Operation.Write, new(Owner, address, Represent(value))));
        }

        private static PolicyAddress Address(PolicyRow row, PolicyField field) => new("playback_policy", row, field);
        private static string Represent(object value) => value is GenreMapping[] ordered
            ? string.Join(",", ordered.Select(mapping => FormattableString.Invariant($"{mapping.Key}={mapping.ProfileId:D}")))
            : Convert.ToString(value, CultureInfo.InvariantCulture)!;

        private static Dictionary<PolicyAddress, object> Seed(bool leveling)
        {
            var result = new Dictionary<PolicyAddress, object>();
            foreach (var row in Enum.GetValues<PolicyRow>())
            {
                result[Address(row, PolicyField.LoudnessEnabled)] = leveling;
                result[Address(row, PolicyField.TargetLufs)] = row == PolicyRow.LocalSingleton ? -16d : -14d;
                result[Address(row, PolicyField.TargetRevision)] = 6L;
                result[Address(row, PolicyField.GenreEqEnabled)] = true;
                result[Address(row, PolicyField.GenreRevision)] = 14L;
                result[Address(row, PolicyField.OrderedGenreMappings)] = new[] { Rock, Dance };
            }
            return result;
        }
    }

    private sealed class PlaybackSettings(Repository reads, Repository writes, Repository shared, List<StoreAccess> journal,
        List<PolicyAccess> policyJournal, string density, bool dark, string fault, bool reopened)
    {
        internal string Density { get; } = density;
        internal bool Dark { get; } = dark;
        internal bool AppEqualizer => reads.AppEqualizer;
        internal bool AppLeveling => reads.ReadLoudness(policyJournal);
        internal event Action<Owner, Output>? OutputWritten;

        internal Output Audio
        {
            get { journal.Add(new(reads.Owner, Card.AudioOutput, Operation.Read, reads.Audio.Revision)); return reads.Audio; }
            set
            {
                journal.Add(new(writes.Owner, Card.AudioOutput, Operation.Write, value.Revision));
                writes.Audio = value;
                OutputWritten?.Invoke(writes.Owner, value);
            }
        }

        internal Level Leveling
        {
            get
            {
                var value = reads.ReadLeveling(policyJournal, reopened && fault == "reopen-wrong-policy-row");
                journal.Add(new(reads.Owner, Card.Leveling, Operation.Read, value.Revision));
                return value;
            }
            set
            {
                journal.Add(new(writes.Owner, Card.Leveling, Operation.Write, value.Revision));
                writes.WriteLeveling(value, policyJournal, fault);
                if (fault == "mutates-shared-policy-key") shared.CorruptSharedPreference();
            }
        }

        internal Mappings Genre
        {
            get
            {
                var value = reads.ReadGenre(policyJournal);
                journal.Add(new(reads.Owner, Card.Genre, Operation.Read, value.Revision));
                return value;
            }
            set
            {
                journal.Add(new(writes.Owner, Card.Genre, Operation.Write, value.Revision));
                writes.WriteGenre(value, policyJournal);
            }
        }
    }

    private sealed class Cards
    {
        private readonly PlaybackSettings settings;
        private readonly PlayerProbe transport;
        private readonly string fault;
        private readonly bool reopened;
        private bool previouslyActive;
        private Page? visibleOutput;
        private Size size;
        private int? draft;
        private readonly INativeAudioPolicyScenario audioPolicy;
        private readonly INativeAudioPolicyScenario decoyAudioPolicy;
        internal IAsyncRelayCommand Apply { get; }
        internal IRelayCommand Cancel { get; }
        internal IAsyncRelayCommand RestoreSystemProcessing { get; }
        internal OutputPlayback Playback { get; }
        internal event Action<Page>? OutputPublished;

        internal Cards(PlaybackSettings settings, PlayerProbe transport, Size size, string fault, bool reopened, INativeAudioPolicyScenario playback, INativeAudioPolicyScenario decoyPlayback)
        {
            this.settings = settings;
            this.transport = transport;
            this.size = size;
            this.fault = fault;
            this.reopened = reopened;
            audioPolicy = playback;
            decoyAudioPolicy = decoyPlayback;
            Playback = new(playback);
            settings.OutputWritten += Playback.ObservePreferenceWrite;
            Apply = new AsyncRelayCommand(ApplyTargetAsync, () => draft.HasValue);
            Cancel = new RelayCommand(CancelTarget, () => draft.HasValue);
            RestoreSystemProcessing = new AsyncRelayCommand(() => SetBypassAsync(false),
                () => visibleOutput?.Processing is { RequestedPreference: true, Status: not OutputProcessingState.Unavailable });
        }

        internal void Resize(Size next)
        {
            size = next;
            if (fault == "loses-draft-on-resize") CancelTarget();
        }

        internal Task ObserveOutputAsync()
        {
            Playback.OnChanged = RefreshOutputAsync;
            return PublishOutputAsync();
        }

        internal Task ApplyBypassAsync() => SetBypassAsync(true);

        private async Task SetBypassAsync(bool enabled)
        {
            var prior = settings.Audio;
            settings.Audio = prior with { BypassRequested = enabled, Revision = prior.Revision + 1 };
            if (enabled && fault == "publishes-transient-active")
                await PublishOutputAsync(prematurelyActive: true);
            if (!enabled && fault == "restore-skips-owner")
                return;
            if (!enabled && fault == "restore-refreshes-before-owner")
                await PublishOutputAsync();
            await Playback.RequestAsync(enabled);
        }

        /// <summary>Publishes completed playback verification and supports isolated notification faults.</summary>
        /// <remarks>2026-12-26: FR-PLAYBACKPROFILE-001#ac-system-processing and TEST-PLAYBACKPROFILE-001 verify publication without a caller reread.</remarks>
        private Task RefreshOutputAsync(OutputNotice notice)
        {
            if (notice == OutputNotice.VerificationCompleted && Playback.CompletingVerification is { Verified: false } proof &&
                visibleOutput?.Processing is { } shown)
            {
                if (fault == "publishes-stale-failure" && proof.Endpoint != shown.Endpoint)
                    return PublishOutputAsync(forceFailure: true);
                if (fault == "silently-mutates-leveling-on-stale-failure" && proof.Endpoint != shown.Endpoint)
                    return Playback.DisableLevelingForFaultAsync();
                if (fault == "skips-current-failure-refresh" && proof.Endpoint == shown.Endpoint)
                    return Task.CompletedTask;
            }
            return notice switch
            {
                OutputNotice.VerificationStarting when fault != "refreshes-before-confirmation" => Task.CompletedTask,
                OutputNotice.VerificationCompleted when fault is "skips-confirmation-refresh" or "refreshes-before-confirmation" => Task.CompletedTask,
                _ => PublishOutputAsync()
            };
        }

        private async Task PublishOutputAsync(bool prematurelyActive = false, bool forceFailure = false)
        {
            var page = await ReadOutputAsync(prematurelyActive);
            if (forceFailure && page.Processing is { } processing)
                page = page with { Processing = processing with { Status = OutputProcessingState.Requested, VerificationFailed = true } };
            visibleOutput = page;
            RestoreSystemProcessing.NotifyCanExecuteChanged();
            OutputPublished?.Invoke(page);
        }

        internal async Task ChooseUsbAsync()
        {
            var prior = settings.Audio;
            settings.Audio = prior with { Endpoint = FriendlyName(Usb), Revision = prior.Revision + 1 };
            await Playback.SelectAsync(Usb, supportsBypass: false);
        }
        /// <summary>Applies a saved genre priority to the audible playback owner.</summary>
        /// <remarks>2026-12-31: Keep persistence and dispatch independently observable for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
        internal async Task MoveDanceAsync()
        {
            var current = settings.Genre;
            settings.Genre = current with { Priority = current.Priority.Reverse().ToArray(), Revision = current.Revision + 1 };
            if (fault != "save-genre-order-without-live-apply")
                await audioPolicy.SetGenreOrderAsync([DanceGenre, RockGenre], current.Enabled);
            if (fault == "changes-explicit-override")
                await audioPolicy.AssignTrackAsync(NativeAudioPolicyScenario.Quiet, null);
        }

        /// <summary>Changes automatic genre EQ without discarding the accepted order.</summary>
        /// <remarks>2026-12-31: Verify automatic bypass at the playback owner for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
        internal async Task SetGenreEnabledAsync(bool enabled)
        {
            var current = settings.Genre;
            settings.Genre = current with { Enabled = enabled, Revision = current.Revision + 1 };
            await audioPolicy.SetGenreOrderAsync(await audioPolicy.ReadGenreOrderAsync(), enabled);
        }

        /// <summary>Clears only the accepted Dance mapping and priority.</summary>
        /// <remarks>2026-12-31: Observe fallback after clearing a mapping for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
        internal async Task ClearDanceAsync()
        {
            var current = settings.Genre;
            settings.Genre = current with { Priority = [current.Priority[1]], Revision = current.Revision + 1 };
            await audioPolicy.SetGenreMapAsync(DanceGenre, null);
            await audioPolicy.SetGenreOrderAsync([RockGenre], current.Enabled);
        }

        internal async Task TurnOffLevelingAsync()
        {
            var previous = settings.Leveling;
            var next = new Level(false, fault == "clears-target-on-off" ? -16 : previous.Target, previous.Revision + 1);
            settings.Leveling = next;
            if (fault != "save-disabled-without-live-apply")
                await audioPolicy.SaveGainPolicyAsync(next.Enabled, next.Target);
        }

        internal async Task StageTargetAsync()
        {
            draft = -14;
            if (fault == "preview-changes-live-gain")
                await audioPolicy.SaveGainPolicyAsync(true, draft.Value);
            if (fault == "commits-preview") settings.Leveling = settings.Leveling with { Target = -14, Revision = settings.Leveling.Revision + 1 };
            UpdateCommands();
        }

        private async Task ApplyTargetAsync()
        {
            if (!draft.HasValue) throw new InvalidOperationException("The target first needs review.");
            var previous = settings.Leveling;
            var next = previous with { Target = draft.Value, Revision = previous.Revision + 1 };
            settings.Leveling = next;
            if (fault == "apply-to-decoy-playback")
                await decoyAudioPolicy.SaveGainPolicyAsync(next.Enabled, next.Target);
            else if (fault != "save-target-without-live-apply")
                await audioPolicy.SaveGainPolicyAsync(next.Enabled, next.Target);
            if (fault == "resumes-on-leveling") transport.Resume();
            CancelTarget();
        }

        private void CancelTarget()
        {
            draft = null;
            UpdateCommands();
        }

        private void UpdateCommands()
        {
            Apply.NotifyCanExecuteChanged();
            Cancel.NotifyCanExecuteChanged();
        }

        internal async Task<Page> ReadOutputAsync(bool prematurelyActive = false)
        {
            var preferred = settings.Audio;
            var actual = await Playback.ReadAsync();
            var friendlyName = FriendlyName(actual.Endpoint);
            var effective = prematurelyActive ? OutputProcessingState.Active : OutputStatus(actual, preferred, friendlyName);
            var failed = actual.VerificationFailed && fault != "conceals-verification-failure";
            var savedEqualizer = settings.AppEqualizer;
            var savedLeveling = settings.AppLeveling;
            var labelLeveling = effective == OutputProcessingState.Active && fault == "uses-saved-leveling-label" ? savedLeveling : actual.AppLevelingEnabled;
            var labelEqualizer = effective == OutputProcessingState.Active && fault == "uses-saved-eq-label" ? savedEqualizer : actual.AppEqualizerEnabled;
            var appProcessing = (labelLeveling, labelEqualizer) switch
            {
                (true, true) => "Loudness leveling and EQ active",
                (true, false) => "Loudness leveling active",
                (false, true) => "EQ active",
                _ => "Loudness leveling and EQ off"
            };
            string[] output = (effective, failed) switch
            {
                (OutputProcessingState.Active, _) => ["Bypass active for Beets Man", "Verified for the active backend and endpoint"],
                (OutputProcessingState.Requested, true) => ["Bypass requested", "Verification failed for this app stream"],
                (OutputProcessingState.Requested, false) => ["Bypass requested", "Awaiting verification for this app stream"],
                (OutputProcessingState.Unavailable, _) => ["Enabled", "Unavailable for this endpoint"],
                _ => ["Enabled", "Available for this app stream"]
            };
            string[] actions = effective != OutputProcessingState.Unavailable
                ? [preferred.BypassRequested ? "Enable system processing" : "Bypass system processing", "Select USB Headphones", "Close Settings"]
                : ["Select Studio DAC", "Close Settings"];
            return Page(Card.AudioOutput, [friendlyName, .. output, appProcessing], actions, "Audio output", preferred.Revision) with
            {
                Processing = new(actual.Endpoint, effective, failed, actual.AppEqualizerEnabled, actual.AppLevelingEnabled,
                    preferred.BypassRequested, savedEqualizer, savedLeveling)
            };
        }

        private OutputProcessingState OutputStatus(AudioProcessingReadback actual, Output preferred, string friendlyName)
        {
            var effective = actual.Effective;
            if (reopened && fault == "ignores-verified-output-on-reopen" || fault == "hides-current-confirmation")
                return effective == OutputProcessingState.Active ? OutputProcessingState.Requested : effective;
            if (fault == "claims-bypass-on-usb" && actual.Endpoint == Usb) return OutputProcessingState.Active;
            if (fault == "claims-by-friendly-name" && friendlyName == "Studio DAC" && effective == OutputProcessingState.Unavailable)
                return OutputProcessingState.Requested;
            if (fault == "reports-request-as-active" && preferred.BypassRequested && effective == OutputProcessingState.Requested)
                return OutputProcessingState.Active;
            if (previouslyActive && fault == "reuses-stale-visible-proof" && effective == OutputProcessingState.Requested)
                return OutputProcessingState.Active;
            previouslyActive = effective == OutputProcessingState.Active;
            return effective;
        }

        internal Page ReadLeveling()
        {
            var owner = settings.Leveling;
            var acceptedTarget = reopened && fault == "resets-accepted-target-on-reopen" ? -16 : owner.Target;
            var acceptedText = FormattableString.Invariant($"−{Math.Abs(acceptedTarget)} LUFS");
            if (draft is { } proposed)
            {
                string[] actions = [.. new[] { ("Apply global target", Apply.CanExecute(null)), ("Cancel", Cancel.CanExecute(null)) }
                    .Where(action => action.Item2).Select(action => action.Item1)];
                return Page(Card.Leveling, [acceptedText, FormattableString.Invariant($"−{Math.Abs(proposed)} LUFS"), "Night Drive",
                    "+5.3 dB · Within headroom"], actions, fault == "drops-review-focus" ? "Loudness leveling" : "Apply global target", owner.Revision);
            }
            const string recording = "Night Drive · Open Water · FLAC";
            if (!owner.Enabled)
                return Page(Card.Leveling, ["Off", acceptedText, recording, "0 dB · Leveling bypassed"], ["Turn leveling on"], "Loudness leveling", owner.Revision);
            return acceptedTarget == -16
                ? Page(Card.Leveling, ["On", acceptedText, recording, "+3.3 dB"], ["Edit target", "Back"], "Loudness leveling", owner.Revision)
                : Page(Card.Leveling, ["On", acceptedText, recording, "+5.3 dB · Within headroom"],
                    ["Open track playback options", "Turn off leveling"], "Loudness leveling", owner.Revision);
        }

        /// <summary>Reports saved genre controls and reads effective selection from the separate playback owner.</summary>
        /// <remarks>2026-12-31: Check resolved source and profile for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
        internal async Task<Page> ReadGenreAsync()
        {
            var state = settings.Genre;
            var mapping = state.Priority;
            if (!state.Enabled && reopened && fault == "drops-disabled-mappings") mapping = [];
            var assigned = await audioPolicy.ResolveProfileAsync(NativeAudioPolicyScenario.Quiet, [RockGenre, DanceGenre]);
            var fallback = await audioPolicy.ResolveProfileAsync(NativeAudioPolicyScenario.Loud, [RockGenre, DanceGenre]);
            var source = assigned.Source == AudioProfileSource.Track ? $"{assigned.Key} · Still active" : assigned.Key;
            var effective = fallback.Source == AudioProfileSource.PlayerDefault ? "Player default EQ" : fallback.Key;
            var readback = new GenreProjection(assigned, fallback);
            if (!state.Enabled)
                return Page(Card.Genre, ["Off", .. mapping, source, effective], ["Turn automatic EQ on"], "Automatic genre EQ", state.Revision) with { Genre = readback };
            if (mapping.Length == 1)
                return Page(Card.Genre, ["On", mapping[0], "Dance mapping: None", source, effective], ["Reopen mapping"], "Automatic genre EQ", state.Revision) with { Genre = readback };
            var danceFirst = mapping[0].StartsWith("Dance", StringComparison.Ordinal);
            return Page(Card.Genre, ["On", .. mapping, source, effective],
                danceFirst ? ["Reopen mapping", "Clear Dance mapping", "Turn off automatic EQ"] : ["Move Dance up and save", "Back"],
                "Automatic genre EQ", state.Revision) with { Genre = readback };
        }

        private Page Page(Card card, string[] values, string[] actions, string focus, long revision)
        {
            var compact = size.Width < 1008;
            var dark = fault == "changes-theme" ? !settings.Dark : settings.Dark;
            var shell = new FluentSettingsLayoutAssertions.Observation(
                ["Settings.Library", "Settings.Playback", "Settings.Appearance", "Settings.Notifications", "Settings.Shortcuts", "Settings.Plugins", "Settings.Diagnostics"],
                compact, !compact, "Playback", true, dark, true, 138, 138);
            var factor = settings.Density switch { AppearancePreferences.Minimal => 0.75, AppearancePreferences.Spacious => 1.25, _ => 1.0 };
            if (fault == "resets-card-density") factor = 1;
            var gap = 8 * factor;
            var padding = 16 * factor;
            var width = size.Width - (compact ? 0 : 234) - 2 * padding;
            var contentY = 374 + padding + gap;
            var x = padding;
            var targets = new List<ActionTarget>();
            foreach (var text in actions)
            {
                const double height = 34;
                var targetWidth = Math.Max(52, text.Length * 7.2 + 24);
                if (x + targetWidth > width)
                {
                    x = padding;
                    contentY += height + gap;
                }
                var visible = Math.Min(targetWidth, width - x);
                if (compact && fault == "clips-compact-action") visible -= 12;
                var scrollBottom = size.Height - 56;
                targets.Add(new(text, fault == "loses-action-owner" ? Card.AudioOutput : card, targetWidth, visible, true,
                    new(height, Math.Clamp(scrollBottom - contentY, 0, height), height, 0, Math.Max(0, contentY + height - scrollBottom))));
                x += targetWidth + gap;
            }
            return new(card, size, shell, values, [.. targets], focus, padding, gap, revision);
        }
    }
}
