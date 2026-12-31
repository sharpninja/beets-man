using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the changed Playback settings cards against the inherited responsive workspace.</summary>
/// <remarks>2026-12-12: TR-SETTINGS-ARCH-001 and TEST-SETTINGS-002 inherited adaptive and whitespace criteria.</remarks>
internal static class PlaybackSettingsAdaptiveAssertions
{
    internal enum Card { AudioOutput, Leveling, Genre }
    internal enum Owner { StandaloneDesktop, ConnectedDesktop, Host }
    internal enum Operation { Read, Write }
    internal enum PolicyRow { LocalSingleton, OtherRow }
    internal enum PolicyField { LoudnessEnabled, TargetLufs, TargetRevision, GenreEqEnabled, GenreRevision, OrderedGenreMappings }
    internal sealed record PolicyAddress(string Collection, PolicyRow Row, PolicyField Field);
    internal sealed record PolicyCell(Owner Owner, PolicyAddress Address, string Value);
    internal sealed record PolicyAccess(Operation Operation, PolicyCell Cell);
    internal sealed record PolicyJourney(PolicyCell[] Before, PolicyCell[] After, PolicyAccess[] Accesses, PolicyAccess[] Reopened);
    internal sealed record StoreAccess(Owner Owner, Card Card, Operation Operation, long Revision);
    internal sealed record StoreState(Owner Owner, long AudioRevision, long LevelRevision, long GenreRevision,
        string Endpoint, bool BypassRequested, int Target, bool LevelingEnabled, bool GenreEnabled, string[] GenrePriority);
    internal sealed record OwnerJourney(StoreAccess[] Accesses, StoreState[] Before, StoreState[] After,
        StoreAccess[] DuringDraft, StoreAccess[] DuringReopen, PolicyJourney Policy);
    internal sealed record Size(int Width, int Height);
    internal sealed record ActionTarget(string Caption, Card Owner, double Width, double VisibleWidth, bool Enabled,
        FluentSettingsLayoutAssertions.VerticalAccess Vertical);
    internal sealed record Page(Card Card, Size Size, FluentSettingsLayoutAssertions.Observation Shell, string[] Values,
        ActionTarget[] Actions, string Focus, double Padding, double Gap, long Revision, OutputProjection? Processing = null,
        GenreProjection? Genre = null);
    internal sealed record OutputProjection(AudioEndpoint Endpoint, OutputProcessingState Status, bool VerificationFailed,
        bool AppEqualizer, bool AppLeveling, bool RequestedPreference, bool EqualizerPreference, bool LevelingPreference);
    /// <summary>Captures the effective track assignment and the separate genre fallback.</summary>
    /// <remarks>2026-12-31: Verify playback-owner selection for FR-PLAYBACKPROFILE-001#ac-genre-eq and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    internal sealed record GenreProjection(AudioProfileReadback Assigned, AudioProfileReadback Fallback);
    internal const string EffectiveAppProcessingProof = "Render the app processing label from the effective live EQ and leveling values.";
    internal sealed record Transport(Guid Recording, Guid Occurrence, string State, int Seconds, AudioTrack? NativeRecording = null);
    /// <summary>Captures effective audio-owner gain independently from the persisted Leveling card.</summary>
    /// <remarks>2026-12-26: FR-PLAYBACKPROFILE-001#ac-loudness and TEST-PLAYBACKPROFILE-001 verify review, apply and disable.</remarks>
    internal sealed record EffectiveLeveling(AudioTrack Recording, AudioGainPolicy Policy, double GainDb, long? StoredRevision);
    internal sealed record LiveLeveling(EffectiveLeveling Initial, EffectiveLeveling Draft, EffectiveLeveling Cancelled,
        EffectiveLeveling Applied, EffectiveLeveling Reopened, EffectiveLeveling Disabled);
    internal sealed record Journey(Page AudioInitial, Page AudioRequested, Page AudioVerified, Page AudioReopened, Page AudioUnavailable,
        Page LevelInitial, Page LevelDraft, Page LevelResized, Page LevelCancelled, Page LevelSaved, Page LevelReopened, Page LevelOff,
        Page GenreInitial, Page GenreMoved, Page GenreOff, Page GenreReopened, Page GenreCleared,
        Transport TransportBefore, Transport TransportAfter, string[] TransportCalls, LiveLeveling LiveGain, OwnerJourney Ownership);

    internal static readonly Size[] Sizes = [new(700, 480), new(1007, 680), new(1008, 680), new(1280, 800)];

    internal static void Verify(Journey observed, bool dark, bool connected, string density)
    {
        VerifyOwnership(observed.Ownership, connected);
        Assert.Equal(observed.TransportBefore, observed.TransportAfter);
        Assert.Empty(observed.TransportCalls);
        VerifyAudio(observed, dark, connected, density);
        VerifyLeveling(observed, dark, connected, density);
        VerifyGenre(observed, dark, connected, density);
    }

    internal static void VerifyOwnership(OwnerJourney observed, bool connected)
    {
        var selected = connected ? Owner.ConnectedDesktop : Owner.StandaloneDesktop;
        Assert.True(observed.DuringReopen.Length == 3 && observed.DuringReopen.All(access =>
            access.Owner == selected && access.Operation == Operation.Read),
            "Reopen each Playback card from the selected desktop owner.");
        Assert.Equal(new[] { Card.AudioOutput, Card.Leveling, Card.Genre }, observed.DuringReopen.Select(access => access.Card));
        Assert.True(observed.Accesses.Where(access => access.Operation == Operation.Write).All(access => access.Owner == selected),
            "Playback applies only to the selected local desktop owner.");
        Assert.True(observed.Accesses.All(access => access.Owner == selected), "Read Playback policy from the selected local desktop owner.");
        VerifyPolicyKeys(observed.Policy, selected);
        Assert.NotEmpty(observed.DuringDraft);
        Assert.All(observed.DuringDraft, access => Assert.Equal(Operation.Read, access.Operation));
        Assert.Equal(new[]
        {
            new StoreAccess(selected, Card.AudioOutput, Operation.Write, 3),
            new StoreAccess(selected, Card.AudioOutput, Operation.Write, 4),
            new StoreAccess(selected, Card.Leveling, Operation.Write, 7),
            new StoreAccess(selected, Card.Leveling, Operation.Write, 8),
            new StoreAccess(selected, Card.Genre, Operation.Write, 15),
            new StoreAccess(selected, Card.Genre, Operation.Write, 16),
            new StoreAccess(selected, Card.Genre, Operation.Write, 17),
            new StoreAccess(selected, Card.Genre, Operation.Write, 18)
        }, observed.Accesses.Where(access => access.Operation == Operation.Write));
        foreach (var owner in Enum.GetValues<Owner>())
        {
            var initial = Assert.Single(observed.Before, state => state.Owner == owner);
            var final = Assert.Single(observed.After, state => state.Owner == owner);
            if (owner == selected)
            {
                Assert.Equal((4L, 8L, 18L, "USB Headphones", true, -14, false, true),
                    (final.AudioRevision, final.LevelRevision, final.GenreRevision, final.Endpoint, final.BypassRequested,
                        final.Target, final.LevelingEnabled, final.GenreEnabled));
                Assert.Equal(["Alternative Rock → Rock"], final.GenrePriority);
            }
            else
            {
                Assert.Equal(initial with { GenrePriority = final.GenrePriority }, final);
                Assert.Equal(initial.GenrePriority, final.GenrePriority);
            }
        }
    }

    private static void VerifyPolicyKeys(PolicyJourney observed, Owner owner)
    {
        const string Rock = "ALTERNATIVE ROCK=73b6bcc4-447f-46b9-873b-3bf5789cdcb0";
        const string Dance = "DANCE=6d3b5112-17a9-4bc3-8374-e5338cab3260";
        PolicyCell Cell(PolicyField field, string value) => new(owner, new("playback_policy", PolicyRow.LocalSingleton, field), value);
        PolicyCell[] writes =
        [
            Cell(PolicyField.TargetLufs, "-14"), Cell(PolicyField.TargetRevision, "7"), Cell(PolicyField.LoudnessEnabled, "False"),
            Cell(PolicyField.OrderedGenreMappings, $"{Dance},{Rock}"), Cell(PolicyField.GenreRevision, "15"),
            Cell(PolicyField.GenreEqEnabled, "False"), Cell(PolicyField.GenreRevision, "16"),
            Cell(PolicyField.GenreEqEnabled, "True"), Cell(PolicyField.GenreRevision, "17"),
            Cell(PolicyField.OrderedGenreMappings, Rock), Cell(PolicyField.GenreRevision, "18")
        ];
        Assert.True(writes.SequenceEqual(observed.Accesses.Where(access => access.Operation == Operation.Write).Select(access => access.Cell)),
            "Apply writes the exact local playback_policy singleton fields and values.");
        PolicyCell[] reopened =
        [
            Cell(PolicyField.LoudnessEnabled, "True"), Cell(PolicyField.TargetLufs, "-14"), Cell(PolicyField.TargetRevision, "7"),
            Cell(PolicyField.GenreEqEnabled, "False"), Cell(PolicyField.OrderedGenreMappings, $"{Dance},{Rock}"), Cell(PolicyField.GenreRevision, "16")
        ];
        Assert.True(observed.Reopened.All(access => access.Operation == Operation.Read) &&
            reopened.SequenceEqual(observed.Reopened.Select(access => access.Cell)),
            "Reopen reads the exact local playback_policy singleton fields and values.");
        var expected = observed.Before.ToDictionary(cell => (cell.Owner, cell.Address), cell => cell.Value);
        foreach (var cell in writes)
            expected[(cell.Owner, cell.Address)] = cell.Value;
        Assert.True(observed.After.Length == expected.Count && observed.After.All(cell =>
            expected.TryGetValue((cell.Owner, cell.Address), out var value) && value == cell.Value),
            "Independent owner readback preserves unrelated rows, fields and shared Playback preferences.");
    }

    private static void VerifyAudio(Journey o, bool dark, bool connected, string density)
    {
        const string AppProcessing = "Loudness leveling and EQ active";
        Check(o.AudioInitial, Card.AudioOutput, dark, connected, density, 2, "Audio output",
            ["Studio DAC", "Enabled", "Available for this app stream", AppProcessing],
            ["Bypass system processing", "Select USB Headphones", "Close Settings"]);
        Check(o.AudioRequested, Card.AudioOutput, dark, connected, density, 3, "Audio output",
            ["Studio DAC", "Bypass requested", "Awaiting verification for this app stream", AppProcessing],
            ["Enable system processing", "Select USB Headphones", "Close Settings"]);
        foreach (var state in new[] { o.AudioVerified, o.AudioReopened })
            Check(state, Card.AudioOutput, dark, connected, density, 3, "Audio output",
                ["Studio DAC", "Bypass active for Beets Man", "Verified for the active backend and endpoint", AppProcessing],
                ["Enable system processing", "Select USB Headphones", "Close Settings"]);
        Assert.NotEqual(o.AudioVerified.Shell.ToggleVisible, o.AudioReopened.Shell.ToggleVisible);
        Check(o.AudioUnavailable, Card.AudioOutput, dark, connected, density, 4, "Audio output",
            ["USB Headphones", "Enabled", "Unavailable for this endpoint", AppProcessing],
            ["Select Studio DAC", "Close Settings"]);
    }

    internal static void VerifyOutputProcessing(Page card, AudioProcessingReadback independent, AudioEndpoint endpoint, string friendlyName,
        OutputProcessingState state, bool failed, bool requested, bool equalizer, bool leveling, string reason,
        bool? savedEqualizer = null, bool? savedLeveling = null)
    {
        var projected = new OutputProjection(endpoint, state, failed, equalizer, leveling, requested,
            savedEqualizer ?? equalizer, savedLeveling ?? leveling);
        Assert.True(independent == new AudioProcessingReadback(endpoint, requested, state, equalizer, failed, leveling) &&
            card.Processing == projected, reason);
        var status = (state, failed) switch
        {
            (OutputProcessingState.Active, _) => new[] { "Bypass active for Beets Man", "Verified for the active backend and endpoint" },
            (OutputProcessingState.Requested, true) => ["Bypass requested", "Verification failed for this app stream"],
            (OutputProcessingState.Requested, false) => ["Bypass requested", "Awaiting verification for this app stream"],
            (OutputProcessingState.Unavailable, _) => ["Enabled", "Unavailable for this endpoint"],
            _ => ["Enabled", "Available for this app stream"]
        };
        var appProcessing = (equalizer, leveling) switch
        {
            (true, true) => "Loudness leveling and EQ active",
            (true, false) => "EQ active",
            (false, true) => "Loudness leveling active",
            _ => "Loudness leveling and EQ off"
        };
        Assert.True(card.Values.Length == 4 && card.Values.Take(3).SequenceEqual(new[] { friendlyName, status[0], status[1] },
            StringComparer.Ordinal), reason);
        Assert.True(string.Equals(card.Values[3], appProcessing, StringComparison.Ordinal), EffectiveAppProcessingProof);
    }

    private static void VerifyLeveling(Journey o, bool dark, bool connected, string density)
    {
        foreach (var state in new[] { o.LevelInitial, o.LevelCancelled })
            Check(state, Card.Leveling, dark, connected, density, 6, "Loudness leveling",
                ["On", "−16 LUFS", "Night Drive · Open Water · FLAC", "+3.3 dB"], ["Edit target", "Back"]);
        foreach (var state in new[] { o.LevelDraft, o.LevelResized })
            Check(state, Card.Leveling, dark, connected, density, 6, "Apply global target",
                ["−16 LUFS", "−14 LUFS", "Night Drive", "+5.3 dB · Within headroom"], ["Apply global target", "Cancel"]);
        Assert.NotEqual(o.LevelDraft.Shell.ToggleVisible, o.LevelResized.Shell.ToggleVisible);
        var live = o.LiveGain;
        Assert.All(new[] { live.Initial, live.Draft, live.Cancelled, live.Applied, live.Reopened, live.Disabled }, gain =>
            Assert.Equal(o.TransportBefore.NativeRecording, gain.Recording));
        Assert.True(live.Initial.Policy.Enabled && live.Initial.Policy.TargetLufs == -16, "Start with the active -16 LUFS policy.");
        Assert.Equal(3.3, live.Initial.GainDb, 8);
        Assert.True(live.Draft == live.Initial && live.Cancelled == live.Initial, "A preview leaves effective gain and revision unchanged.");
        Assert.True(live.Applied.Policy == new AudioGainPolicy(true, -14, live.Initial.Policy.TargetRevision + 1)
            && live.Applied.StoredRevision == live.Applied.Policy.TargetRevision && Math.Abs(live.Applied.GainDb - 5.3) < 0.000001,
            "Apply changes the effective gain and revision for the active recording.");
        Assert.Equal(live.Applied, live.Reopened);
        Assert.True(live.Disabled.Policy == (live.Applied.Policy with { Enabled = false })
            && Math.Abs(live.Disabled.GainDb) < 0.000001, "Turning leveling off bypasses effective gain without resetting the target.");
        foreach (var state in new[] { o.LevelSaved, o.LevelReopened })
            Check(state, Card.Leveling, dark, connected, density, 7, "Loudness leveling",
                ["On", "−14 LUFS", "Night Drive · Open Water · FLAC", "+5.3 dB · Within headroom"],
                ["Open track playback options", "Turn off leveling"]);
        Check(o.LevelOff, Card.Leveling, dark, connected, density, 8, "Loudness leveling",
            ["Off", "−14 LUFS", "Night Drive · Open Water · FLAC", "0 dB · Leveling bypassed"], ["Turn leveling on"]);
    }

    /// <summary>Verifies the visible genre controls and actual playback-owner selections.</summary>
    /// <remarks>2026-12-31: Reject persisted-only settings changes for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
    private static void VerifyGenre(Journey o, bool dark, bool connected, string density)
    {
        const string Override = "Night Drive · Still active";
        var explicitProfile = new AudioProfileReadback("Night Drive", AudioProfileSource.Track);
        var rock = new AudioProfileReadback("Rock", AudioProfileSource.Genre);
        var dance = new AudioProfileReadback("Dance", AudioProfileSource.Genre);
        var playerDefault = new AudioProfileReadback("Flat", AudioProfileSource.PlayerDefault);
        Assert.Equal(new GenreProjection(explicitProfile, rock), o.GenreInitial.Genre);
        Assert.True(o.GenreMoved.Genre == new GenreProjection(explicitProfile, dance),
            "Apply changes effective genre EQ at the playback owner and preserves the explicit track assignment.");
        Assert.Equal(new GenreProjection(explicitProfile, playerDefault), o.GenreOff.Genre);
        Assert.Equal(new GenreProjection(explicitProfile, playerDefault), o.GenreReopened.Genre);
        Assert.Equal(new GenreProjection(explicitProfile, rock), o.GenreCleared.Genre);
        Check(o.GenreInitial, Card.Genre, dark, connected, density, 14, "Automatic genre EQ",
            ["On", "Alternative Rock → Rock", "Dance → Dance", Override, "Rock"], ["Move Dance up and save", "Back"]);
        Check(o.GenreMoved, Card.Genre, dark, connected, density, 15, "Automatic genre EQ",
            ["On", "Dance → Dance", "Alternative Rock → Rock", Override, "Dance"],
            ["Reopen mapping", "Clear Dance mapping", "Turn off automatic EQ"]);
        foreach (var state in new[] { o.GenreOff, o.GenreReopened })
            Check(state, Card.Genre, dark, connected, density, 16, "Automatic genre EQ",
                ["Off", "Dance → Dance", "Alternative Rock → Rock", Override, "Player default EQ"], ["Turn automatic EQ on"]);
        Check(o.GenreCleared, Card.Genre, dark, connected, density, 18, "Automatic genre EQ",
            ["On", "Alternative Rock → Rock", "Dance mapping: None", Override, "Rock"], ["Reopen mapping"]);
    }

    private static void Check(Page page, Card card, bool dark, bool connected, string density, long revision,
        string focus, string[] values, string[] actions)
    {
        Assert.Contains(page.Size, Sizes);
        Assert.Equal(card, page.Card);
        var playback = Assert.Single(FluentSettingsLayoutAssertions.Routes, route => route.Category == "Playback");
        FluentSettingsLayoutAssertions.Verify(page.Size.Width, playback, dark, connected, page.Shell);
        Assert.Equal(focus, page.Focus);
        Assert.Equal(revision, page.Revision);
        Assert.Equal(values, page.Values);
        Assert.Equal(actions, page.Actions.Select(action => action.Caption));
        var multiplier = density switch { "minimal" => 0.75, "spacious" => 1.25, _ => 1.0 };
        Assert.Equal(multiplier * 16, page.Padding, 2);
        Assert.Equal(multiplier * 8, page.Gap, 2);
        Assert.All(page.Actions, action =>
        {
            Assert.Equal(card, action.Owner);
            Assert.True(action.Enabled);
            Assert.True(action.Width >= 32 && action.Vertical.Height >= 24);
            Assert.InRange(action.VisibleWidth, action.Width - 0.5, action.Width + 0.5);
            FluentSettingsLayoutAssertions.VerifyVerticalAccess(action.Vertical);
        });
    }
}
