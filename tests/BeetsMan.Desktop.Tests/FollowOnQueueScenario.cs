using Xunit;
using static BeetsMan.Desktop.Tests.FollowOnQueueAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Commands, store setup, and readback needed by the independently injectable Task 6 scenarios.</summary>
/// <remarks>2026-12-12: TEST-PLAYQUEUE-001#ac-mock-then-bind. Adapters implement this boundary for mock or real evidence.</remarks>
internal interface IFollowOnQueueScenarioOwner
{
    void AddCatalog(Scope owner, params string[] trackIds);
    void AddAlbum(Scope owner, string album, params AlbumRow[] rows);
    void RefreshAlbum(Scope owner, string album, params AlbumRow[] rows);
    void SeedSavedPlaylist(Scope owner, string id, params Entry[] entries);
    void OpenSavedPlaylist(Scope owner, string id);
    void ObserveSavedPlaylist(Scope owner, string id);
    void OpenAlbum(Scope owner, string id);
    void OpenPlaylist(Scope owner, string id, params Entry[] occurrences);
    void OpenManual(Scope? owner, params Entry[] occurrences);
    void ReturnToManual();
    void Toggle(string entryId, bool isChecked);
    void Start();
    void Next();
    void AdvanceClock(int seconds);
    void Pause();
    void ObserveGroupedManualQueue();
    void SaveManual();
    void RestartWithCheckpoint(Checkpoint stored, Scope current);
    IFollowOnQueueScenarioOwner Reopen(Scope current);
    void ObserveCheckpoint(Scope requested);
    void RestoreManual(Scope active, params Scope[] profileBindings);
    void SaveOptical();
    void PlayDisc(DiscLayout? disc);
    void EnterFullScreen(Surface surface);
    void ChangeQueueVisibility(Surface surface, bool visible);
    void ObserveSurfaces();
    void ObserveTransport(string phase);
    void Observe();
    Observations Result();
}

/// <summary>Drives immutable Task 6 queue scenarios against a supplied application owner.</summary>
/// <remarks>2026-12-12: FR-PLAYQUEUE-001, TR-PLAYQUEUE-ARCH-001 and TEST-PLAYQUEUE-001.
/// The fake and later production bindings use the same inputs, interactions, and expected observations.</remarks>
internal static class FollowOnQueueScenario
{
    private const string DiscDigest = "a364be70c827b1a499c319d741b9ef6461c868bc4fab7c83e2af157c41969695";
    private const string ChangedDiscDigest = "1c10b3cdea33882ab4de30f485bd4c945a3e21830e25d64c86d72d9bf0117f31";
    private static readonly Scope OwningCatalog = new("home-library", "home-catalog");
    private static readonly Scope OtherCatalog = new("studio-library", "studio-catalog");
    private static readonly Scope ShadowCatalog = new("home-library", "home-catalog-secondary");
    private static readonly Scope WrongLibrary = new("studio-library", "home-catalog");
    private static readonly Entry First = new("first-night", "night-drive", "concert-album");
    private static readonly Entry Repeat = new("second-night", "night-drive");
    private static readonly Entry AlbumEncore = new("second-night", "night-drive-encore");
    private static readonly Entry Last = new("grey", "grey-streets", "concert-album");
    private static readonly Transport Stopped = new(Motion.Stopped, null, 0);
    private static readonly CheckedEntry[] DiscRows =
        [new(new("cd-1", "disc-track-1"), true), new(new("cd-2", "disc-track-2"), true), new(new("cd-3", "disc-track-3"), true)];

    internal static (Observations Expected, Observations Observed) Run(string name, Func<IFollowOnQueueScenarioOwner> createOwner) => name switch
    {
        "mode-order" => ModeOrder(createOwner),
        "manual-return-eligible" => ReturnToManualPlayUsesOnlyCheckedManualOccurrences(createOwner, true),
        "manual-return-exhausted" => ReturnToManualPlayUsesOnlyCheckedManualOccurrences(createOwner, false),
        "eligibility" => Eligibility(createOwner),
        "manual-restart" => ManualRestart(createOwner),
        "legacy-unique" => LegacyRestart(createOwner, false),
        "legacy-ambiguous" => LegacyRestart(createOwner, true),
        "album-isolation" => AlbumIsolation(createOwner),
        "album-repeat-independence" => AlbumRepeatIndependence(createOwner),
        "playlist-reload" => PlaylistReload(createOwner),
        "disc-from-playlist" => DiscChoice(createOwner, fromPlaylist: true, present: true),
        "disc-from-manual" => DiscChoice(createOwner, fromPlaylist: false, present: true),
        "disc-unavailable" => DiscChoice(createOwner, fromPlaylist: true, present: false),
        "disc-restart" => DiscRestart(createOwner),
        "disc-all-unchecked-reopen" => AllUncheckedDiscReopensStoppedAndAllowsRecheck(createOwner),
        "screen-album" or "screen-playlist" or "screen-manual" or "screen-disc" => Screens(createOwner, name),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private static IFollowOnQueueScenarioOwner CatalogFixture(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        var fake = createOwner();
        foreach (var catalog in new[] { OwningCatalog, OtherCatalog, ShadowCatalog, WrongLibrary })
            fake.AddCatalog(catalog, "night-drive", "grey-streets", "night-drive-encore");
        fake.AddAlbum(OwningCatalog, "concert-album", new(Last, 2, 1), new(AlbumEncore, 1, 8), new(First, 1, 2));
        fake.AddAlbum(OtherCatalog, "concert-album", new(AlbumEncore, 1, 2), new(First, 1, 1));
        fake.AddAlbum(ShadowCatalog, "concert-album", new(AlbumEncore, 1, 2), new(First, 1, 1));
        fake.AddAlbum(WrongLibrary, "concert-album", new(AlbumEncore, 1, 2), new(First, 1, 1));
        fake.AddAlbum(OwningCatalog, "studio-album", new(AlbumEncore, 1, 3), new(First with { AlbumContext = "studio-album" }, 1, 1));
        return fake;
    }

    private static (Observations, Observations) ModeOrder(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        var fake = CatalogFixture(createOwner);
        fake.SeedSavedPlaylist(OwningCatalog, "evening-mix", Last, Repeat, First);
        fake.ObserveSavedPlaylist(OwningCatalog, "evening-mix");
        fake.OpenManual(OwningCatalog, Repeat, First, Last);
        fake.Toggle(First.Id, false);
        fake.ObserveGroupedManualQueue();
        fake.OpenAlbum(OwningCatalog, "concert-album");
        fake.Observe();
        fake.OpenSavedPlaylist(OwningCatalog, "evening-mix");
        fake.Observe();
        fake.ReturnToManual();
        fake.Observe();
        fake.OpenSavedPlaylist(OwningCatalog, "evening-mix");
        fake.Observe();
        fake.ObserveSavedPlaylist(OwningCatalog, "evening-mix");

        var manual = Queue(OwningCatalog, Stopped, Checked(Repeat), CheckedOff(First), Checked(Last));
        var playlist = Playlist(Stopped, Checked(Last), Checked(Repeat), Checked(First));
        var saved = new StoredPlaylist(OwningCatalog, "evening-mix", [Last, Repeat, First]);
        var expected = Readbacks([manual,
            Album(OwningCatalog, Checked(First), Checked(AlbumEncore), Checked(Last)),
            playlist, manual, playlist],
            ["group:unknown:second-night", "group:concert-album:first-night,grey"]) with { SavedPlaylists = [saved, saved] };
        return (expected, fake.Result());
    }

    /// <summary>Switches back to Manual from a paused Album and attempts explicit playback with each eligibility state.</summary>
    /// <remarks>2026-12-29: Trace the outgoing transport boundary for FR-PLAYQUEUE-001#ac-mode-order and ac-checked-occurrence.</remarks>
    private static (Observations, Observations) ReturnToManualPlayUsesOnlyCheckedManualOccurrences(
        Func<IFollowOnQueueScenarioOwner> createOwner, bool eligible)
    {
        var owner = CatalogFixture(createOwner);
        owner.OpenManual(OwningCatalog, Last);
        if (!eligible)
            owner.Toggle(Last.Id, false);
        owner.OpenAlbum(OwningCatalog, "concert-album");
        owner.Start();
        owner.Pause();
        owner.ReturnToManual();
        owner.Observe();
        owner.Start();
        owner.Observe();

        var rows = new CheckedEntry(Last, eligible);
        var afterPlay = eligible ? Playing(Last.Id) : Stopped;
        string[] stopped = ["play:first-night", "pause", "stop"];
        return (Readbacks([Queue(OwningCatalog, Stopped, rows), Queue(OwningCatalog, afterPlay, rows)],
            eligible ? [.. stopped, "play:grey"] : stopped), owner.Result());
    }

    private static (Observations, Observations) Eligibility(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        var fake = CatalogFixture(createOwner);
        fake.OpenManual(OwningCatalog, First, Repeat, Last);
        fake.Toggle(Repeat.Id, false);
        fake.ObserveTransport("initial-uncheck-before-start");
        fake.Start();
        fake.ObserveTransport("explicit-initial-start");
        fake.Next();
        fake.Observe();
        fake.Toggle(Repeat.Id, true);
        fake.ObserveTransport("playing-recheck-before-start");
        fake.Start();
        fake.ObserveTransport("explicit-recheck-start");
        fake.Next();
        fake.Observe();
        fake.ObserveTransport("before-unchecking-playing-occurrence");
        fake.Toggle(Repeat.Id, false);
        fake.ObserveTransport("after-unchecking-playing-occurrence");
        fake.Toggle(First.Id, false);
        fake.ObserveTransport("only-grey-remains-checked");
        fake.Toggle(Last.Id, false);
        fake.Observe();
        fake.ObserveTransport("all-unchecked-stop");
        fake.Toggle(Repeat.Id, true);
        fake.Observe();
        fake.ObserveTransport("rechecked-still-stopped");
        fake.Start();
        fake.Observe();
        fake.ObserveTransport("explicit-play-checked");

        string[] playing = ["play:first-night", "play:grey", "play:first-night", "play:second-night"];
        string[] stopped = [.. playing, "stop"];
        return (Readbacks([
            Queue(OwningCatalog, Playing(Last.Id), Checked(First), CheckedOff(Repeat), Checked(Last)),
            Queue(OwningCatalog, Playing(Repeat.Id), Checked(First), Checked(Repeat), Checked(Last)),
            Queue(OwningCatalog, Stopped, CheckedOff(First), CheckedOff(Repeat), CheckedOff(Last)),
            Queue(OwningCatalog, Stopped, CheckedOff(First), Checked(Repeat), CheckedOff(Last)),
            Queue(OwningCatalog, Playing(Repeat.Id), CheckedOff(First), Checked(Repeat), CheckedOff(Last))
        ], [.. stopped, "play:second-night"]) with
        {
            TransportReads =
            [
                ObserveAt("initial-uncheck-before-start", [], Stopped, [First.Id, Last.Id]),
                ObserveAt("explicit-initial-start", ["play:first-night"], Playing(First.Id), [First.Id, Last.Id]),
                ObserveAt("playing-recheck-before-start", ["play:first-night", "play:grey"], Playing(Last.Id), [First.Id, Repeat.Id, Last.Id]),
                ObserveAt("explicit-recheck-start", ["play:first-night", "play:grey", "play:first-night"], Playing(First.Id), [First.Id, Repeat.Id, Last.Id]),
                ObserveAt("before-unchecking-playing-occurrence", playing, Playing(Repeat.Id), [First.Id, Repeat.Id, Last.Id]),
                ObserveAt("after-unchecking-playing-occurrence", playing, Playing(Repeat.Id), [First.Id, Last.Id]),
                ObserveAt("only-grey-remains-checked", playing, Playing(Repeat.Id), [Last.Id]),
                ObserveAt("all-unchecked-stop", stopped, Stopped, []),
                ObserveAt("rechecked-still-stopped", stopped, Stopped, [Repeat.Id]),
                ObserveAt("explicit-play-checked", [.. stopped, "play:second-night"], Playing(Repeat.Id), [Repeat.Id])
            ]
        }, fake.Result());
    }

    private static TransportReadback ObserveAt(string phase, string[] commands, Transport transport, string[] eligible) =>
        new(phase, commands, transport, eligible, transport);

    private static (Observations, Observations) ManualRestart(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        var fake = CatalogFixture(createOwner);
        fake.OpenManual(OwningCatalog, First, Repeat, Last);
        fake.Toggle(Repeat.Id, false);
        fake.Start();
        fake.AdvanceClock(37);
        fake.Pause();
        fake.SaveManual();
        fake = fake.Reopen(ShadowCatalog);
        fake.RestoreManual(ShadowCatalog);
        fake.ObserveCheckpoint(ShadowCatalog);
        fake.Observe();
        fake = fake.Reopen(WrongLibrary);
        fake.RestoreManual(WrongLibrary);
        fake.ObserveCheckpoint(WrongLibrary);
        fake.Observe();
        fake = fake.Reopen(OwningCatalog);
        fake.RestoreManual(OwningCatalog);
        fake.ObserveGroupedManualQueue();

        var transport = new Transport(Motion.Paused, "first-night", 37);
        var saved = new Checkpoint("manual", OwningCatalog, [new(First, true), new(Repeat, false), new(Last, true)], transport);
        return (Readbacks([Queue(ShadowCatalog, Stopped), Queue(WrongLibrary, Stopped),
            Queue(OwningCatalog, transport, Checked(First), CheckedOff(Repeat), Checked(Last))],
            ["play:first-night", "pause", "checkpoint:waiting-for-own-catalog", "checkpoint:waiting-for-own-catalog", "bind:home-library/home-catalog",
                "item:home-catalog/night-drive", "album:home-catalog/concert-album", "item:home-catalog/night-drive",
                "item:home-catalog/grey-streets", "album:home-catalog/concert-album",
                "group:concert-album:first-night,grey", "group:unknown:second-night"]) with
            { CheckpointReads = [new(ShadowCatalog, saved), new(WrongLibrary, saved)] }, fake.Result());
    }

    private static (Observations, Observations) LegacyRestart(Func<IFollowOnQueueScenarioOwner> createOwner, bool ambiguous)
    {
        var fake = CatalogFixture(createOwner);
        fake.RestartWithCheckpoint(new("manual", null, [new(Repeat, null), new(First, false)], Stopped), OwningCatalog);
        fake.RestoreManual(OwningCatalog, ambiguous ? [OwningCatalog, OtherCatalog] : [OwningCatalog]);
        fake.Observe();

        var expected = ambiguous
            ? Readbacks([Queue(OwningCatalog, Stopped)], ["checkpoint:waiting-for-own-catalog"], pending: true)
            : Readbacks([Queue(OwningCatalog, Stopped, Checked(Repeat), CheckedOff(First))],
                ["bind:home-library/home-catalog", "item:home-catalog/night-drive", "item:home-catalog/night-drive",
                    "album:home-catalog/concert-album"]);
        return (expected, fake.Result());
    }

    private static (Observations, Observations) AlbumIsolation(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        var fake = CatalogFixture(createOwner);
        fake.OpenAlbum(OwningCatalog, "concert-album");
        fake.Toggle(AlbumEncore.Id, false);
        fake.OpenAlbum(OwningCatalog, "studio-album");
        fake.Observe();
        fake.Toggle(First.Id, false);
        fake.OpenAlbum(OtherCatalog, "concert-album");
        fake.Observe();
        var restarted = fake.Reopen(OtherCatalog);
        Assert.NotSame(fake, restarted);
        restarted.OpenAlbum(OwningCatalog, "studio-album");
        restarted.Observe();
        var studioFirst = First with { AlbumContext = "studio-album" };
        fake = restarted;
        fake.OpenAlbum(OwningCatalog, "concert-album");
        fake.Observe();
        fake = fake.Reopen(ShadowCatalog);
        fake.OpenAlbum(ShadowCatalog, "concert-album");
        fake.Observe();
        fake = fake.Reopen(WrongLibrary);
        fake.OpenAlbum(WrongLibrary, "concert-album");
        fake.Observe();
        var recreated = AlbumEncore with { Id = "recreated-encore" };
        fake = fake.Reopen(OwningCatalog);
        fake.RefreshAlbum(OwningCatalog, "concert-album", new(recreated, 1, 2), new(First, 1, 1));
        fake.OpenAlbum(OwningCatalog, "concert-album");
        fake.Observe();
        return (Readbacks([new(Mode.Album, "studio-album", OwningCatalog, [Checked(studioFirst), Checked(AlbumEncore)], Stopped),
            Album(OtherCatalog, Checked(First), Checked(AlbumEncore)),
            new(Mode.Album, "studio-album", OwningCatalog, [CheckedOff(studioFirst), Checked(AlbumEncore)], Stopped),
            Album(OwningCatalog, Checked(First), CheckedOff(AlbumEncore), Checked(Last)),
            Album(ShadowCatalog, Checked(First), CheckedOff(AlbumEncore)),
            Album(WrongLibrary, Checked(First), Checked(AlbumEncore)),
            Album(OwningCatalog, Checked(First), CheckedOff(recreated))], []), fake.Result());
    }

    /// <summary>Preserves separate checks for two members of one album that reference the same track.</summary>
    /// <remarks>2026-12-26: FR-PLAYQUEUE-001#ac-checked-occurrence and ac-check-persistence cover recreated UI occurrence IDs.</remarks>
    private static (Observations, Observations) AlbumRepeatIndependence(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        const string album = "repeated-track-album";
        var first = First with { Id = "repeat-a", AlbumContext = album, AlbumMember = "source-member-a" };
        var second = first with { Id = "repeat-b", AlbumMember = "source-member-b" };
        var owner = CatalogFixture(createOwner);
        owner.AddAlbum(OwningCatalog, album, new(first, 1, 1), new(second, 1, 2));
        owner.OpenAlbum(OwningCatalog, album);
        owner.Toggle(first.Id, false);
        owner.Observe();

        var reopened = owner.Reopen(OwningCatalog);
        var recreatedFirst = first with { Id = "new-repeat-a" };
        var recreatedSecond = second with { Id = "new-repeat-b" };
        reopened.RefreshAlbum(OwningCatalog, album, new(recreatedFirst, 1, 1), new(recreatedSecond, 1, 2));
        reopened.OpenAlbum(OwningCatalog, album);
        reopened.Observe();
        return (Readbacks([
            new(Mode.Album, album, OwningCatalog, [CheckedOff(first), Checked(second)], Stopped),
            new(Mode.Album, album, OwningCatalog, [CheckedOff(recreatedFirst), Checked(recreatedSecond)], Stopped)
        ], []), reopened.Result());
    }

    private static (Observations, Observations) PlaylistReload(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        var fake = CatalogFixture(createOwner);
        fake.OpenPlaylist(OwningCatalog, "evening-mix", First, Repeat, Last);
        fake.Toggle(Repeat.Id, false);
        fake.Observe();
        fake.OpenPlaylist(OwningCatalog, "evening-mix", First, Repeat, Last);
        fake.Observe();
        return (Readbacks([Playlist(Stopped, Checked(First), CheckedOff(Repeat), Checked(Last)),
            Playlist(Stopped, Checked(First), Checked(Repeat), Checked(Last))], []), fake.Result());
    }

    /// <summary>Loads a disc from a live source and verifies that saved list order and transient checks remain independent.</summary>
    /// <remarks>2026-12-29: Bind the loaded Playlist branch of FR-PLAYQUEUE-001#ac-cd-album-mode and ac-check-persistence.</remarks>
    private static (Observations, Observations) DiscChoice(Func<IFollowOnQueueScenarioOwner> createOwner, bool fromPlaylist, bool present)
    {
        var fake = CatalogFixture(createOwner);
        if (fromPlaylist)
        {
            fake.SeedSavedPlaylist(OwningCatalog, "evening-mix", First, Repeat);
            fake.OpenSavedPlaylist(OwningCatalog, "evening-mix");
            if (present)
            {
                fake.ObserveSavedPlaylist(OwningCatalog, "evening-mix");
                fake.Toggle(Repeat.Id, false);
            }
        }
        else
            fake.OpenManual(OwningCatalog, Repeat, First);
        fake.Observe();
        fake.PlayDisc(present ? Disc("drive-1") : null);
        fake.Observe();

        var previous = fromPlaylist ? Playlist(Stopped, Checked(First), new(Repeat, !present)) :
            Queue(OwningCatalog, Stopped, Checked(Repeat), Checked(First));
        var expected = present
            ? Readbacks([previous, Optical(DiscDigest, Playing("cd-1"), DiscRows)], [$"optical:drive-1/{DiscDigest}", "play:cd-1"])
            : Readbacks([previous, previous], ["disc-unavailable"]);
        if (fromPlaylist && present)
        {
            fake.ObserveSavedPlaylist(OwningCatalog, "evening-mix");
            fake = fake.Reopen(OwningCatalog);
            fake.OpenSavedPlaylist(OwningCatalog, "evening-mix");
            fake.Observe();
            var saved = new StoredPlaylist(OwningCatalog, "evening-mix", [First, Repeat]);
            expected = expected with
            {
                States = [.. expected.States, Playlist(Stopped, Checked(First), Checked(Repeat))],
                SavedPlaylists = [saved, saved]
            };
        }
        return (expected, fake.Result());
    }

    private static (Observations, Observations) DiscRestart(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        var fake = CatalogFixture(createOwner);
        fake.PlayDisc(Disc("drive-1"));
        fake.Toggle("cd-2", false);
        fake.SaveOptical();
        fake = fake.Reopen(OtherCatalog);
        fake.RestoreManual(OtherCatalog, OtherCatalog);
        fake.ObserveCheckpoint(OtherCatalog);
        fake.Observe();
        fake.PlayDisc(Disc("drive-2"));
        fake.Observe();
        fake.Next();
        fake.Observe();
        fake.PlayDisc(Disc("drive-2", changedLayout: true));
        fake.Observe();
        fake.Toggle("cd-3", false);
        fake = fake.Reopen(OtherCatalog);
        fake.PlayDisc(Disc("drive-3"));
        fake.Observe();
        fake.PlayDisc(Disc("drive-3", changedLayout: true));
        fake.Observe();

        var restored = new[] { DiscRows[0], DiscRows[1] with { IsChecked = false }, DiscRows[2] };
        var changed = new[] { DiscRows[0], DiscRows[1], DiscRows[2] with { IsChecked = false } };
        var opticalCheckpoint = new Checkpoint(DiscDigest, null, [.. restored.Select(row => new StoredEntry(row.Entry, row.IsChecked))],
            Playing("cd-1"));
        var expected = Readbacks([
            Queue(OtherCatalog, Stopped), Optical(DiscDigest, Playing("cd-1"), restored), Optical(DiscDigest, Playing("cd-3"), restored),
            Optical(ChangedDiscDigest, Playing("cd-1"), DiscRows), Optical(DiscDigest, Playing("cd-1"), restored),
            Optical(ChangedDiscDigest, Playing("cd-1"), changed)
        ], [$"optical:drive-1/{DiscDigest}", "play:cd-1", $"optical:drive-2/{DiscDigest}", $"restore-disc:{DiscDigest}",
            "play:cd-1", "play:cd-3", $"optical:drive-2/{ChangedDiscDigest}", "play:cd-1", $"optical:drive-3/{DiscDigest}",
            "play:cd-1", $"optical:drive-3/{ChangedDiscDigest}", "play:cd-1"]) with
        {
            CheckpointReads = [new(OtherCatalog, opticalCheckpoint)]
        };
        return (expected, fake.Result());
    }

    /// <summary>Reopens the same unselected disc in another drive and starts only after an explicit transport request.</summary>
    /// <remarks>2026-12-29: Cover FR-PLAYQUEUE-001#ac-checked-occurrence, ac-check-persistence, and ac-cd-album-mode.</remarks>
    private static (Observations, Observations) AllUncheckedDiscReopensStoppedAndAllowsRecheck(Func<IFollowOnQueueScenarioOwner> createOwner)
    {
        var owner = CatalogFixture(createOwner);
        owner.PlayDisc(Disc("drive-1"));
        owner.Toggle("cd-1", false);
        owner.Toggle("cd-2", false);
        owner.Toggle("cd-3", false);
        owner.Observe();

        owner = owner.Reopen(OtherCatalog);
        owner.PlayDisc(Disc("drive-2"));
        owner.Observe();
        owner.Toggle("cd-2", true);
        owner.Observe();
        owner.Start();
        owner.Observe();

        var uncheckedRows = DiscRows.Select(row => row with { IsChecked = false }).ToArray();
        var rechecked = new[] { uncheckedRows[0], DiscRows[1], uncheckedRows[2] };
        return (Readbacks([
            Optical(DiscDigest, Stopped, uncheckedRows), Optical(DiscDigest, Stopped, uncheckedRows),
            Optical(DiscDigest, Stopped, rechecked), Optical(DiscDigest, Playing("cd-2"), rechecked)
        ], [$"optical:drive-1/{DiscDigest}", "play:cd-1", "stop", $"optical:drive-2/{DiscDigest}", "play:cd-2"]), owner.Result());
    }

    private static DiscLayout Disc(string drive, bool changedLayout = false) =>
        new(drive, [new(2, 18750), new(1, 150), new(3, 40100)], changedLayout ? 62400 : 62300);

    /// <summary>Checks both full-screen projections through the reviewed visibility and reopen sequence.</summary>
    /// <remarks>2026-12-24: FR-PLAYQUEUE-001#ac-fullscreen-queue and TEST-PLAYQUEUE-001 cover reopening the visualizer queue after checking an occurrence.</remarks>
    private static (Observations, Observations) Screens(Func<IFollowOnQueueScenarioOwner> createOwner, string name)
    {
        var fake = CatalogFixture(createOwner);
        var (initial, changedId, effects) = StartScreenSource(fake, name);
        fake.EnterFullScreen(Surface.NowPlaying);
        fake.EnterFullScreen(Surface.Visualizer);
        fake.ChangeQueueVisibility(Surface.NowPlaying, true);
        fake.ObserveSurfaces();
        fake.ChangeQueueVisibility(Surface.NowPlaying, false);
        fake.Toggle(changedId, false);
        fake.ChangeQueueVisibility(Surface.Visualizer, true);
        fake.ObserveSurfaces();
        fake.ChangeQueueVisibility(Surface.Visualizer, false);
        fake.ChangeQueueVisibility(Surface.Visualizer, true);
        fake.ObserveSurfaces();
        fake.ChangeQueueVisibility(Surface.Visualizer, false);
        fake.ChangeQueueVisibility(Surface.NowPlaying, true);
        fake.ObserveSurfaces();
        var after = initial with
        {
            Entries = initial.Entries.Select(row => row.Entry.Id == changedId ? row with { IsChecked = false } : row).ToArray()
        };
        var control = name == "screen-manual" ? TransportControl.Play : TransportControl.Pause;
        Frame View(Surface surface, bool visible, State state) => new("desktop-session-17", surface, true, visible, state, new(control, true));
        Frame[] frames =
        [
            View(Surface.NowPlaying, false, initial), View(Surface.Visualizer, false, initial), View(Surface.NowPlaying, true, initial),
            View(Surface.NowPlaying, true, initial), View(Surface.Visualizer, false, initial), View(Surface.NowPlaying, false, initial),
            View(Surface.Visualizer, true, after), View(Surface.NowPlaying, false, after), View(Surface.Visualizer, true, after),
            View(Surface.Visualizer, false, after), View(Surface.Visualizer, true, after),
            View(Surface.NowPlaying, false, after), View(Surface.Visualizer, true, after),
            View(Surface.Visualizer, false, after), View(Surface.NowPlaying, true, after),
            View(Surface.NowPlaying, true, after), View(Surface.Visualizer, false, after)
        ];
        if (name == "screen-playlist")
        {
            fake.Observe();
            fake.OpenPlaylist(OwningCatalog, "evening-mix", First, Repeat, Last);
            fake.Observe();
            return (new([after, Playlist(Stopped, Checked(First), Checked(Repeat), Checked(Last))], effects, frames, false), fake.Result());
        }
        return (new([], effects, frames, false), fake.Result());
    }

    private static (State Initial, string ChangedId, string[] Effects) StartScreenSource(IFollowOnQueueScenarioOwner fake, string name)
    {
        if (name == "screen-disc")
        {
            fake.PlayDisc(Disc("drive-1"));
            fake.AdvanceClock(21);
            return (Optical(DiscDigest, Playing("cd-1", 21), DiscRows), "cd-2", [$"optical:drive-1/{DiscDigest}", "play:cd-1"]);
        }

        switch (name)
        {
            case "screen-album": fake.OpenAlbum(OwningCatalog, "concert-album"); break;
            case "screen-playlist": fake.OpenPlaylist(OwningCatalog, "evening-mix", First, Repeat, Last); break;
            default: fake.OpenManual(OwningCatalog, First, Repeat, Last); break;
        }
        fake.Start();
        fake.AdvanceClock(21);
        if (name == "screen-manual")
        {
            fake.Pause();
            return (Queue(OwningCatalog, new(Motion.Paused, "first-night", 21), Checked(First), Checked(Repeat), Checked(Last)),
                Repeat.Id, ["play:first-night", "pause"]);
        }

        var source = name == "screen-album"
            ? Album(OwningCatalog, Checked(First), Checked(AlbumEncore), Checked(Last)) with { Transport = Playing("first-night", 21) }
            : Playlist(Playing("first-night", 21), Checked(First), Checked(Repeat), Checked(Last));
        return (source, Repeat.Id, ["play:first-night"]);
    }

    private static CheckedEntry Checked(Entry entry) => new(entry, true);
    private static CheckedEntry CheckedOff(Entry entry) => new(entry, false);
    private static Transport Playing(string entry, int position = 0) => new(Motion.Playing, entry, position);
    private static State Queue(Scope owner, Transport transport, params CheckedEntry[] entries) =>
        new(Mode.Queue, "manual", owner, entries, transport);
    private static State Album(Scope owner, params CheckedEntry[] entries) =>
        new(Mode.Album, "concert-album", owner, entries, Stopped);
    private static State Playlist(Transport transport, params CheckedEntry[] entries) =>
        new(Mode.Playlist, "evening-mix", OwningCatalog, entries, transport);
    private static State Optical(string source, Transport transport, params CheckedEntry[] entries) =>
        new(Mode.Album, source, null, entries, transport);
    private static Observations Readbacks(State[] states, string[] effects, bool pending = false) =>
        new(states, effects, [], pending);
}
