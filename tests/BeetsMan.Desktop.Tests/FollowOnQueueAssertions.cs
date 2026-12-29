using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Reusable queue and playback observation contracts for Task 6.</summary>
/// <remarks>2026-12-12: FR-PLAYQUEUE-001, TR-PLAYQUEUE-ARCH-001 and TEST-PLAYQUEUE-001.
/// The mock and later desktop binding use the same ordered observations and assertions.</remarks>
internal static class FollowOnQueueAssertions
{
    internal enum Mode { Album, Playlist, Queue }
    internal enum Surface { NowPlaying, Visualizer }
    internal enum Motion { Stopped, Playing, Paused }
    internal enum TransportControl { Play, Pause }

    internal sealed record Scope(string Library, string Catalog);
    internal sealed record Entry(string Id, string Track, string? AlbumContext = null, string? AlbumMember = null);
    internal sealed record CheckedEntry(Entry Entry, bool IsChecked);
    internal sealed record Transport(Motion Motion, string? ActiveEntry, int PositionSeconds);
    internal sealed record State(Mode Mode, string Source, Scope? Scope, CheckedEntry[] Entries, Transport Transport);
    internal sealed record AlbumRow(Entry Entry, int Disc, int Track);
    internal sealed record DiscTrack(int Ordinal, int Sector);
    internal sealed record DiscLayout(string Drive, DiscTrack[] Tracks, int LeadOut);
    internal sealed record StoredEntry(Entry Entry, bool? Check);
    internal sealed record Checkpoint(string Source, Scope? Scope, StoredEntry[] Entries, Transport Transport);
    internal sealed record StoredPlaylist(Scope Scope, string Id, Entry[] Entries);
    internal sealed record CheckpointReadback(Scope RequestedScope, Checkpoint? Saved);
    internal sealed record TransportReadback(string Phase, string[] Commands, Transport Audio, string[] EligibleOccurrences, Transport QueueTransport);
    internal sealed record ControlButton(TransportControl Kind, bool IsEnabled);
    internal sealed record Frame(string Session, Surface Surface, bool IsFullScreen, bool IsVisible, State Queue, ControlButton? Control,
        object? QueueInstance = null);
    internal sealed record Observations(State[] States, string[] Effects, Frame[] Frames, bool PendingCheckpoint,
        StoredPlaylist[]? SavedPlaylists = null, int PlaylistWrites = 0, CheckpointReadback[]? CheckpointReads = null,
        TransportReadback[]? TransportReads = null, object? LiveQueueInstance = null);

    internal static void Verify(Observations expected, Observations actual)
    {
        VerifySavedSources(expected, actual);
        VerifyCheckpointReads(expected.CheckpointReads ?? [], actual.CheckpointReads ?? []);
        Assert.True(expected.States.Length == actual.States.Length, "Every scripted queue readback must be present.");
        for (var index = 0; index < expected.States.Length; index++)
            VerifyState(expected.States[index], actual.States[index], $"queue readback {index}");

        Assert.True(expected.PendingCheckpoint == actual.PendingCheckpoint, "An unresolved checkpoint must be retained.");
        VerifyTransportReadbacks(expected.TransportReads ?? [], actual.TransportReads ?? []);
        Assert.True(expected.Effects.SequenceEqual(actual.Effects), "Ordered external effects must preserve scope and transport.");
        Assert.True(expected.Frames.Length == actual.Frames.Length, "Both full-screen lifecycle traces must be observed.");
        for (var index = 0; index < expected.Frames.Length; index++)
        {
            var wanted = expected.Frames[index];
            var observed = actual.Frames[index];
            Assert.True(wanted.Session == observed.Session && actual.LiveQueueInstance is not null
                && ReferenceEquals(actual.LiveQueueInstance, observed.QueueInstance),
                "Both surfaces must observe the same live queue session and instance binding.");
            Assert.True(wanted.Surface == observed.Surface && wanted.IsFullScreen == observed.IsFullScreen,
                "Showing or hiding the queue must keep the selected surface full-screen.");
            Assert.True(wanted.IsVisible == observed.IsVisible, "The full-screen surfaces must retain independent queue visibility.");
            Assert.True(wanted.Control == observed.Control, "Each full-screen surface must expose its applicable Play or Pause control and enable it.");
            VerifyState(wanted.Queue, observed.Queue, $"full-screen readback {index}");
        }
    }

    private static void VerifySavedSources(Observations expected, Observations actual)
    {
        var wanted = expected.SavedPlaylists ?? [];
        var observed = actual.SavedPlaylists ?? [];
        Assert.True(wanted.Length == observed.Length && wanted.Zip(observed).All(pair =>
            pair.First.Scope == pair.Second.Scope && pair.First.Id == pair.Second.Id && pair.First.Entries.SequenceEqual(pair.Second.Entries)),
            "Reopening the independently stored playlist must preserve its exact saved identities and order.");
        Assert.True(expected.PlaylistWrites == actual.PlaylistWrites, "Switching queue modes must produce zero saved-playlist writes.");
    }

    private static void VerifyCheckpointReads(CheckpointReadback[] expected, CheckpointReadback[] actual)
    {
        Assert.True(expected.Length == actual.Length, "Each wrong scope needs an independent retained checkpoint readback.");
        foreach (var (wanted, observed) in expected.Zip(actual))
        {
            Assert.True(wanted.RequestedScope == observed.RequestedScope && wanted.Saved is { } original && observed.Saved is { } retained &&
                original.Source == retained.Source && original.Scope == retained.Scope && original.Transport == retained.Transport &&
                original.Entries.SequenceEqual(retained.Entries), "A rejected native binding must leave the exact original checkpoint retained.");
        }
    }

    private static void VerifyTransportReadbacks(TransportReadback[] expected, TransportReadback[] actual)
    {
        Assert.True(expected.Length == actual.Length, "Each queue toggle must have an independent audio and eligibility observation.");
        foreach (var (wanted, observed) in expected.Zip(actual))
        {
            Assert.True(wanted.Phase == observed.Phase && wanted.EligibleOccurrences.SequenceEqual(observed.EligibleOccurrences),
                "Each toggle must retain the exact remaining checked occurrences in order.");
            var guard = wanted.Phase switch
            {
                "initial-uncheck-before-start" => "Unchecking before Start must leave the audio stopped with no Play call.",
                "playing-recheck-before-start" => "Rechecking during playback must retain the active occurrence before explicit Start.",
                "explicit-initial-start" or "explicit-recheck-start" => "Each explicit Start must issue Play for the first eligible occurrence at that checkpoint.",
                "rechecked-still-stopped" or "explicit-play-checked" => "Rechecking after stop must emit zero transport commands before explicit Play checked.",
                _ => "Playback must continue until the final checked occurrence is removed and stop exactly then."
            };
            Assert.True(wanted.QueueTransport == observed.QueueTransport && wanted.Audio == observed.Audio
                && wanted.Commands.SequenceEqual(observed.Commands), $"{wanted.Phase}: {guard}");
        }
    }

    private static void VerifyState(State expected, State actual, string label)
    {
        Assert.True(expected.Mode == actual.Mode && expected.Source == actual.Source, $"{label}: playback mode and source must match.");
        Assert.True(expected.Scope == actual.Scope, $"{label}: native catalog binding must match.");
        Assert.True(expected.Entries.Select(row => row.Entry.Id).SequenceEqual(actual.Entries.Select(row => row.Entry.Id)),
            $"{label}: occurrence order must match, including repeated tracks.");
        Assert.True(expected.Entries.Select(row => row.Entry.Track).SequenceEqual(actual.Entries.Select(row => row.Entry.Track)),
            $"{label}: the selected recording or optical track must match.");
        Assert.True(expected.Entries.Select(row => row.Entry.AlbumContext).SequenceEqual(actual.Entries.Select(row => row.Entry.AlbumContext)),
            $"{label}: explicit and absent album contexts must round-trip.");
        Assert.True(expected.Entries.Select(row => row.IsChecked).SequenceEqual(actual.Entries.Select(row => row.IsChecked)),
            $"{label}: occurrence check states must match.");
        Assert.True(expected.Transport == actual.Transport, $"{label}: the exact playback occurrence, elapsed position and transport must match.");
    }
}
