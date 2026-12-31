using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static BeetsMan.Desktop.Tests.FollowOnQueueAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Independent test-owned queue, catalog, optical, and screen ports for Task 6.</summary>
/// <remarks>2026-12-12: FR-PLAYQUEUE-001. Uses detached in-memory data and observes the queue from both screen hosts.</remarks>
internal sealed class FollowOnQueueFake : IFollowOnQueueScenarioOwner
{
    private readonly TestStore store;
    private readonly Evidence evidence;
    private readonly string? fault;
    private readonly bool reopened;
    private readonly Dictionary<Surface, ScreenProjection> surfaces = [];
    private readonly AudioTransport audio;
    private readonly LiveQueue liveQueue = new("desktop-session-17", new(Mode.Queue, "manual", null, [], new(Motion.Stopped, null, 0)));
    private State? manualState;
    private bool prematureTransport;
    private bool earlyStopped;
    private bool visualizerQueueWasShown;
    private List<string> effects => evidence.Effects;
    private State state => liveQueue.Current;

    internal FollowOnQueueFake(string? fault = null) : this(new(), new(), fault, reopened: false) { }

    private FollowOnQueueFake(TestStore store, Evidence evidence, string? fault, bool reopened)
    {
        this.store = store;
        this.evidence = evidence;
        this.fault = fault;
        this.reopened = reopened;
        audio = new(evidence.Effects);
    }

    public void AddCatalog(Scope owner, params string[] trackIds) => store.Catalogs.Add(owner, trackIds.ToArray());

    public void AddAlbum(Scope owner, string album, params AlbumRow[] rows) => store.Albums.Add((owner, album), rows.ToArray());

    public void RefreshAlbum(Scope owner, string album, params AlbumRow[] rows) => store.Albums[(owner, album)] = rows.ToArray();

    public void SeedSavedPlaylist(Scope owner, string id, params Entry[] entries) => store.SeedPlaylist(owner, id, entries);

    public void OpenSavedPlaylist(Scope owner, string id) => OpenPlaylist(owner, id, store.ReadPlaylist(owner, id).Entries);

    public void ObserveSavedPlaylist(Scope owner, string id) => evidence.SavedPlaylists.Add(store.ReadPlaylist(owner, id));

    public void OpenAlbum(Scope owner, string id)
    {
        var ordered = store.Albums[(owner, id)].OrderBy(row => row.Disc).ThenBy(row => row.Track).Select(row => row.Entry).ToArray();
        var missingMember = ordered.GroupBy(entry => entry.Track, StringComparer.Ordinal)
            .Any(group => group.Count() > 1 && group.Any(entry => string.IsNullOrWhiteSpace(entry.AlbumMember)));
        var repeatedMember = ordered.Where(entry => !string.IsNullOrWhiteSpace(entry.AlbumMember))
            .GroupBy(entry => entry.AlbumMember, StringComparer.Ordinal).Any(group => group.Count() > 1);
        if (missingMember || repeatedMember)
            throw new InvalidOperationException("Repeated album occurrences require distinct durable membership identities.");
        Load(Mode.Album, id, owner, ordered);
    }

    public void OpenPlaylist(Scope owner, string id, params Entry[] occurrences) =>
        Load(Mode.Playlist, id, owner, occurrences);

    public void OpenManual(Scope? owner, params Entry[] occurrences)
    {
        Load(Mode.Queue, "manual", owner, occurrences);
        manualState = state;
    }

    public void ReturnToManual()
    {
        if (state is { Mode: Mode.Playlist, Scope: { } scope } &&
            fault is "reverse-saved-playlist" or "rewrite-saved-playlist")
        {
            var saved = store.ReadPlaylist(scope, state.Source);
            var entries = fault == "reverse-saved-playlist" ? saved.Entries.Reverse().ToArray() : saved.Entries;
            store.WritePlaylist(saved with { Entries = entries });
        }
        var manual = manualState ?? throw new InvalidOperationException("The fixture must load the manual queue before switching.");
        if (state.Transport.Motion != Motion.Stopped)
        {
            if (fault == "retain-stale-album-transport")
            {
                SetState(manual with { Transport = state.Transport });
                return;
            }
            audio.Stop();
        }
        audio.Adopt(manual.Transport);
        SetState(manual);
    }

    private void Load(Mode mode, string source, Scope? owner, IEnumerable<Entry> occurrences)
    {
        var lookupSource = fault == "share-same-library-album-checks" && owner?.Library == "home-library" ? "concert-album" : source;
        var useStore = mode == Mode.Album && !(reopened && fault == "lose-persisted-album-checks");
        var rows = occurrences.Select(entry => new CheckedEntry(entry, !useStore || store.ReadCheck(AlbumIdentity(owner, lookupSource), ChoiceKey(owner, entry))));
        audio.Adopt(new(Motion.Stopped, null, 0));
        SetState(new(mode, source, owner, rows.ToArray(), audio.Observed));
    }

    private AlbumKey AlbumIdentity(Scope? scope, string source) => scope switch
    {
        null => new AudioDiscKey(source),
        _ when fault == "partition-native-album-by-catalog" => new CatalogAlbumKey(scope.Library, scope.Catalog, source),
        _ when fault == "omit-native-album-library" => new NativeAlbumKey("all-libraries", source),
        _ => new NativeAlbumKey(scope.Library, source)
    };

    /// <summary>Uses a durable album membership key when a recording appears in multiple source rows.</summary>
    /// <remarks>2026-12-26: FR-PLAYQUEUE-001#ac-checked-occurrence and ac-check-persistence preserve distinct checks after a reload.</remarks>
    private string ChoiceKey(Scope? scope, Entry entry) =>
        scope is null || fault == "persist-native-choice-by-occurrence" ? entry.Id :
        !string.IsNullOrWhiteSpace(entry.AlbumMember) && fault is not ("merge-album-occurrence-checks" or "alias-persisted-album-members")
            ? $"member:{entry.AlbumMember}" : $"track:{entry.Track}";

    public void Toggle(string entryId, bool isChecked)
    {
        var row = state.Entries.Single(item => item.Entry.Id == entryId);
        var byTrack = fault == "merge-album-occurrence-checks" && state.Mode == Mode.Album && state.Scope is not null;
        var updated = state.Entries.Select(item => (byTrack ? item.Entry.Track == row.Entry.Track : item == row)
            ? item with { IsChecked = isChecked } : item).ToArray();
        SetState(state with { Entries = updated });
        if (state.Mode == Mode.Album)
            store.SaveCheck(AlbumIdentity(state.Scope, state.Source), ChoiceKey(state.Scope, row.Entry), isChecked);
        StopWhenIneligible(entryId, isChecked);
        if (fault == "play-on-initial-uncheck" && !isChecked && state.Transport.Motion == Motion.Stopped && !audio.HasCommands)
            IssueStartAtToggle();
        if (fault == "play-on-active-recheck" && isChecked && state.Transport.Motion == Motion.Playing)
            IssueStartAtToggle();
        if (state.Transport.Motion == Motion.Stopped && isChecked)
        {
            if (fault == "resume-on-recheck")
                Start();
            if (fault == "transport-on-recheck")
            {
                audio.Play(entryId);
                prematureTransport = true;
            }
        }
        if (state.Mode == Mode.Queue)
            manualState = state;
    }

    private void IssueStartAtToggle()
    {
        audio.Play(state.Entries.First(row => row.IsChecked).Entry.Id);
        prematureTransport = true;
    }

    private void StopWhenIneligible(string entryId, bool isChecked)
    {
        if (state.Transport.Motion == Motion.Stopped)
            return;
        if (!state.Entries.Any(entry => entry.IsChecked))
        {
            Stop(reportTransport: !earlyStopped);
            earlyStopped = false;
        }
        else if (fault == "stop-before-final-uncheck" && !isChecked && state.Transport.ActiveEntry == entryId)
        {
            audio.Stop();
            earlyStopped = true;
        }
    }

    public void Start()
    {
        if (fault == "retain-stale-album-transport" && state is { Mode: Mode.Queue, Transport: { Motion: Motion.Paused, ActiveEntry: { } stale } })
        {
            audio.Play(stale);
            SetState(state with { Transport = audio.Observed });
            return;
        }
        Continue(state.Entries, reportTransport: !prematureTransport);
        prematureTransport = false;
    }

    public void Next()
    {
        var activeIndex = Array.FindIndex(state.Entries, item => item.Entry.Id == state.Transport.ActiveEntry);
        Continue(state.Entries.Skip(activeIndex + 1));
    }

    private void Continue(IEnumerable<CheckedEntry> entries, bool reportTransport = true)
    {
        var eligible = entries.FirstOrDefault(item => item.IsChecked);
        if (eligible is null)
        {
            if (state.Transport.Motion != Motion.Stopped)
                Stop();
            return;
        }

        if (reportTransport)
            audio.Play(eligible.Entry.Id);
        SetState(state with { Transport = new(Motion.Playing, eligible.Entry.Id, 0) });
    }

    private void Stop(bool reportTransport = true)
    {
        if (reportTransport)
            audio.Stop();
        SetState(state with { Transport = new(Motion.Stopped, null, 0) });
    }

    public void AdvanceClock(int seconds)
    {
        audio.AdvanceClock(seconds);
        SetState(state with { Transport = state.Transport with { PositionSeconds = state.Transport.PositionSeconds + seconds } });
    }

    public void Pause()
    {
        audio.Pause();
        SetState(state with { Transport = state.Transport with { Motion = Motion.Paused } });
    }

    public void ObserveGroupedManualQueue()
    {
        // Group keys belong to the view. Grouping leaves the transport's source order as loaded.
        var groups = state.Entries.GroupBy(item => item.Entry.AlbumContext, StringComparer.Ordinal);
        foreach (var group in groups)
            effects.Add($"group:{group.Key ?? "unknown"}:{string.Join(',', group.Select(item => item.Entry.Id))}");
        Observe();
    }

    public void SaveManual() => store.WriteCheckpoint(new(state.Source, state.Scope,
        state.Entries.Select(row => new StoredEntry(row.Entry, row.IsChecked)).ToArray(), state.Transport));

    public void RestartWithCheckpoint(Checkpoint stored, Scope current)
    {
        store.WriteCheckpoint(stored);
        OpenManual(current);
    }

    public IFollowOnQueueScenarioOwner Reopen(Scope current)
    {
        if (reopened && fault == "lose-disc-source-choices-on-reopen")
            store.ForgetDiscChoices();
        var restarted = new FollowOnQueueFake(store, evidence, fault, reopened: true);
        restarted.OpenManual(current);
        return restarted;
    }

    public void ObserveCheckpoint(Scope requested) => evidence.CheckpointReads.Add(new(requested, store.ReadCheckpoint()));

    public void RestoreManual(Scope active, params Scope[] profileBindings)
    {
        if (store.ReadCheckpoint() is not { } saved)
        {
            effects.Add("checkpoint:missing");
            return;
        }
        // 2026-12-26: FR-PLAYQUEUE-001 and TEST-PLAYQUEUE-001 reserve optical checkpoints for the matching disc layout.
        if (saved.Scope is null && saved.Source != "manual")
        {
            if (fault == "discard-optical-on-native-restore")
                store.ClearCheckpoint();
            return;
        }
        var target = saved.Scope ?? (profileBindings.Length == 1 ? profileBindings[0] : null);
        if (target is null || target != active || !store.Catalogs.TryGetValue(target, out var available))
        {
            effects.Add("checkpoint:waiting-for-own-catalog");
            if (target is { } savedTarget && savedTarget.Catalog == active.Catalog && savedTarget.Library != active.Library)
            {
                if (fault == "lookup-wrong-library")
                    effects.Add($"item:{active.Catalog}/{saved.Entries[0].Entry.Track}");
                if (fault == "discard-wrong-library-checkpoint")
                    store.ClearCheckpoint();
            }
            return;
        }

        effects.Add($"bind:{target.Library}/{target.Catalog}");
        foreach (var item in saved.Entries)
        {
            effects.Add($"item:{target.Catalog}/{item.Entry.Track}");
            if (!available.Contains(item.Entry.Track, StringComparer.Ordinal))
                throw new InvalidOperationException("The fixture seeded a checkpoint item outside its owning catalog.");
            if (item.Entry.AlbumContext is { } album)
                effects.Add($"album:{target.Catalog}/{album}");
        }

        audio.Adopt(saved.Transport);
        SetState(new(Mode.Queue, saved.Source, target, saved.Entries.Select(row => new CheckedEntry(row.Entry, row.Check ?? true)).ToArray(),
            saved.Transport));
        manualState = state;
        store.ClearCheckpoint();
    }

    public void SaveOptical() => store.WriteCheckpoint(new(state.Source, Scope: null,
        state.Entries.Select(row => new StoredEntry(row.Entry, row.IsChecked)).ToArray(), state.Transport));

    public void PlayDisc(DiscLayout? disc)
    {
        if (disc is null)
        {
            effects.Add("disc-unavailable");
            return;
        }

        var tracks = disc.Tracks.OrderBy(track => track.Ordinal).ToArray();
        var layout = string.Join('|', tracks.Select(track => FormattableString.Invariant($"{track.Ordinal}@{track.Sector}")));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{layout}|{disc.LeadOut}"))));
        if (state is { Mode: Mode.Playlist, Scope: { } owner } && fault == "write-playlist-on-disc-switch")
            store.WritePlaylist(store.ReadPlaylist(owner, state.Source));
        effects.Add($"optical:{disc.Drive}/{digest}");
        if (store.ReadCheckpoint() is { Scope: null } optical && optical.Source == digest)
        {
            effects.Add($"restore-disc:{optical.Source}");
            foreach (var row in optical.Entries)
                store.SaveCheck(new AudioDiscKey(optical.Source), row.Entry.Id, row.Check ?? true);
            store.ClearCheckpoint();
        }

        Load(Mode.Album, digest, null, tracks.Select(track =>
            new Entry(FormattableString.Invariant($"cd-{track.Ordinal}"), FormattableString.Invariant($"disc-track-{track.Ordinal}"))));
        if (fault == "discard-all-unchecked-disc-choices" && state.Entries.All(entry => !entry.IsChecked))
            SetState(state with { Entries = state.Entries.Select(entry => entry with { IsChecked = true }).ToArray() });
        if (state.Entries.Any(entry => entry.IsChecked))
            Start();
    }

    public void EnterFullScreen(Surface surface)
    {
        var projection = new ScreenProjection(surface, fault);
        projection.EnterFullScreen();
        projection.Attach(liveQueue);
        surfaces.Add(surface, projection);
        RecordFrame(surface);
    }

    /// <summary>Changes the selected screen's queue visibility and observes its current projection.</summary>
    /// <remarks>2026-12-24: FR-PLAYQUEUE-001#ac-fullscreen-queue and TEST-PLAYQUEUE-001 isolate a failed visualizer queue reopen.</remarks>
    public void ChangeQueueVisibility(Surface surface, bool visible)
    {
        var target = surfaces[surface];
        if (visible && surface == Surface.Visualizer)
        {
            if (fault == "visualizer-stays-hidden-after-hide" && visualizerQueueWasShown)
                visible = false;
            visualizerQueueWasShown = true;
            if (fault == "separate-session")
                target.Attach(new("visualizer-separate-session", liveQueue.Snapshot()));
            if (fault == "same-value-queue-decoy")
                target.Attach(new(liveQueue.SessionId, liveQueue.Snapshot()));
        }
        target.ShowQueue(visible);
        if (fault == "couple-visibility" && surfaces.Count == 2)
            surfaces[surface == Surface.NowPlaying ? Surface.Visualizer : Surface.NowPlaying].ShowQueue(visible);
        RecordFrame(surface);
    }

    public void ObserveSurfaces()
    {
        RecordFrame(Surface.NowPlaying);
        RecordFrame(Surface.Visualizer);
    }

    private void RecordFrame(Surface surface) => evidence.Frames.Add(surfaces[surface].Observe());

    private void SetState(State updated) => liveQueue.Update(updated);

    public void Observe() => evidence.States.Add(state);

    public void ObserveTransport(string phase) => evidence.TransportReads.Add(new(phase, audio.Commands, audio.Observed,
        state.Entries.Where(row => row.IsChecked).Select(row => row.Entry.Id).ToArray(), state.Transport));

    public Observations Result()
    {
        var observed = new Observations(evidence.States.ToArray(), effects.ToArray(), evidence.Frames.ToArray(), store.ReadCheckpoint() is not null,
            evidence.SavedPlaylists.ToArray(), store.PlaylistWrites, evidence.CheckpointReads.ToArray(), evidence.TransportReads.ToArray(),
            liveQueue);
        return fault is null ? observed : Corrupt(observed, fault);
    }
    private static Observations Corrupt(Observations observed, string defect)
    {
        var states = observed.States.ToArray();
        switch (defect)
        {
            case "order": states[0] = states[0] with { Entries = states[0].Entries.Reverse().ToArray() }; break;
            case "collapse-repeat-checks": states[^1] = Replace(states[^1], 1, row => row with { IsChecked = true }); break;
            case "erase-album": states[^1] = Replace(states[^1], 0, row => row with { Entry = row.Entry with { AlbumContext = null } }); break;
            case "invent-album": states[^1] = Replace(states[^1], 0, row => row with { Entry = row.Entry with { AlbumContext = "concert-album" } }); break;
            case "other-catalog": states[^1] = states[^1] with { Scope = new("home-library", "home-catalog-secondary") }; break;
            case "other-library": states[^1] = states[^1] with { Scope = new("studio-library", "home-catalog") }; break;
            case "lookup-before-bind":
                var effects = observed.Effects.ToArray();
                var binding = Array.FindIndex(effects, effect => effect.StartsWith("bind:", StringComparison.Ordinal));
                (effects[binding], effects[binding + 1]) = (effects[binding + 1], effects[binding]);
                return observed with { Effects = effects };
            case "discard-ambiguous": return observed with { PendingCheckpoint = false };
            case "unchecked-default": states[^1] = Replace(states[^1], 0, row => row with { IsChecked = false }); break;
            case "do-not-stop":
                var uncheckedQueue = Array.FindIndex(states, state => state.Entries.All(row => !row.IsChecked));
                states[uncheckedQueue] = states[uncheckedQueue] with { Transport = new(Motion.Playing, "second-night", 0) };
                break;
            case "retain-previous-load": states[^1] = Replace(states[^1], 1, row => row with { IsChecked = false }); break;
            case "leak-other-album-check": states[1] = Replace(states[1], 1, row => row with { IsChecked = false }); break;
            case "keep-playlist-mode": states[1] = states[1] with { Mode = Mode.Playlist }; break;
            case "catalog-substitute": states[^1] = Replace(states[^1], 0, row => row with { Entry = row.Entry with { Track = "night-drive" } }); break;
            case "drive-scoped": states[1] = Replace(states[1], 1, row => row with { IsChecked = true }); break;
            case "attempt-transport": return observed with { Effects = [.. observed.Effects, "play:unexpected"] };
            case "reverse-saved-playlist" or "rewrite-saved-playlist" or "resume-on-recheck" or "transport-on-recheck" or "write-playlist-on-disc-switch"
                or "lookup-wrong-library" or "discard-wrong-library-checkpoint" or "discard-optical-on-native-restore" or "share-same-library-album-checks"
                or "merge-album-occurrence-checks" or "alias-persisted-album-members"
                or "lose-persisted-album-checks" or "lose-disc-source-choices-on-reopen" or "discard-all-unchecked-disc-choices" or "retain-stale-album-transport"
                or "couple-visibility" or "hide-play-control" or "hide-pause-control"
                or "stop-before-final-uncheck" or "partition-native-album-by-catalog" or "persist-native-choice-by-occurrence"
                or "omit-native-album-library" or "stale-surface" or "stale-now-playing" or "disable-play-control"
                or "disable-pause-control" or "play-on-initial-uncheck" or "play-on-active-recheck" or "separate-session"
                or "exit-fullscreen" or "same-value-queue-decoy" or "visualizer-exits-fullscreen" or "visualizer-stays-hidden-after-hide":
                return observed;
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }
        return observed with { States = states };
    }

    private static State Replace(State state, int index, Func<CheckedEntry, CheckedEntry> replace) =>
        state with { Entries = state.Entries.Select((row, position) => position == index ? replace(row) : row).ToArray() };

    /// <summary>Captures actual test-owned audio calls separately from the queue owner's transport state.</summary>
    private sealed class AudioTransport(List<string> effects)
    {
        private readonly List<string> commands = [];
        internal string[] Commands => commands.ToArray();
        internal bool HasCommands => commands.Count != 0;
        internal Transport Observed { get; private set; } = new(Motion.Stopped, null, 0);

        internal void Adopt(Transport transport) => Observed = transport;
        internal void AdvanceClock(int seconds) => Adopt(Observed with { PositionSeconds = Observed.PositionSeconds + seconds });
        internal void Play(string occurrence) => Perform($"play:{occurrence}", new(Motion.Playing, occurrence, 0));
        internal void Pause() => Perform("pause", Observed with { Motion = Motion.Paused });
        internal void Stop() => Perform("stop", new(Motion.Stopped, null, 0));

        private void Perform(string command, Transport transport)
        {
            commands.Add(command);
            effects.Add(command);
            Adopt(transport);
        }
    }

    /// <summary>Owns the live queue and delivers independent snapshots to the views bound to this instance.</summary>
    private sealed class LiveQueue(string sessionId, State initial)
    {
        internal event Action<State>? Changed;
        internal string SessionId { get; } = sessionId;
        internal State Current { get; private set; } = initial;

        internal State Snapshot() => Current with { Entries = Current.Entries.ToArray() };

        internal void Update(State current)
        {
            Current = current;
            Changed?.Invoke(Snapshot());
        }
    }

    /// <summary>Reads the surface owner's actual window lifecycle, current queue binding, projection and control.</summary>
    private sealed class ScreenProjection(Surface surface, string? fault)
    {
        private readonly SurfaceWindow window = new();
        private LiveQueue? binding;
        private State? queue;
        private ControlButton? transportButton;

        internal void EnterFullScreen() => window.EnterFullScreen();

        internal void Attach(LiveQueue source)
        {
            if (binding is { } previous)
                previous.Changed -= Receive;
            binding = source;
            source.Changed += Receive;
            Receive(source.Snapshot());
        }

        private void Receive(State published)
        {
            if (queue is not null && (fault, surface) is ("stale-surface", Surface.Visualizer) or ("stale-now-playing", Surface.NowPlaying))
                return;
            queue = published with { Entries = published.Entries.ToArray() };
            var control = published.Transport.Motion == Motion.Playing ? TransportControl.Pause : TransportControl.Play;
            transportButton = (fault, surface, control) switch
            {
                ("hide-play-control", Surface.Visualizer, TransportControl.Play) => null,
                ("hide-pause-control", Surface.NowPlaying, TransportControl.Pause) => null,
                ("disable-play-control", Surface.NowPlaying, TransportControl.Play) => new(control, false),
                ("disable-pause-control", Surface.Visualizer, TransportControl.Pause) => new(control, false),
                _ => new(control, true)
            };
        }

        internal void ShowQueue(bool visible)
        {
            window.ShowQueue(visible);
            if (visible && (fault, surface) is ("exit-fullscreen", Surface.NowPlaying) or ("visualizer-exits-fullscreen", Surface.Visualizer))
                window.ExitFullScreen();
        }

        internal Frame Observe()
        {
            var source = binding ?? throw new InvalidOperationException("The surface has no queue binding.");
            return new(source.SessionId, surface, window.IsFullScreen, window.IsQueueVisible,
                queue ?? throw new InvalidOperationException("The surface has not received a queue."), transportButton, source);
        }
    }

    /// <summary>Owns the observed full-screen and queue visibility state for an individual surface.</summary>
    private sealed class SurfaceWindow
    {
        internal bool IsFullScreen { get; private set; }
        internal bool IsQueueVisible { get; private set; }

        internal void EnterFullScreen() => IsFullScreen = true;
        internal void ExitFullScreen() => IsFullScreen = false;
        internal void ShowQueue(bool visible) => IsQueueVisible = visible;
    }

    private sealed class Evidence
    {
        internal List<State> States { get; } = [];
        internal List<Frame> Frames { get; } = [];
        internal List<string> Effects { get; } = [];
        internal List<StoredPlaylist> SavedPlaylists { get; } = [];
        internal List<CheckpointReadback> CheckpointReads { get; } = [];
        internal List<TransportReadback> TransportReads { get; } = [];
    }

    private abstract record AlbumKey;
    private sealed record NativeAlbumKey(string LibraryId, string StableAlbumId) : AlbumKey;
    private sealed record AudioDiscKey(string LayoutDigest) : AlbumKey;
    private sealed record CatalogAlbumKey(string LibraryId, string CatalogId, string StableAlbumId) : AlbumKey;

    /// <summary>Owns persisted fixture records independently of any single queue owner or screen session.</summary>
    /// <remarks>Album checks, checkpoints, and saved playlists round-trip as detached bytes across a recreated owner.</remarks>
    private sealed class TestStore
    {
        private readonly Dictionary<AlbumKey, byte[]> albumChecks = [];
        private readonly Dictionary<(Scope Scope, string Id), byte[]> playlists = [];
        private byte[]? checkpoint;

        internal Dictionary<Scope, string[]> Catalogs { get; } = [];
        internal Dictionary<(Scope Scope, string Album), AlbumRow[]> Albums { get; } = [];
        internal int PlaylistWrites { get; private set; }

        internal void SeedPlaylist(Scope owner, string id, Entry[] entries) =>
            playlists.Add((owner, id), JsonSerializer.SerializeToUtf8Bytes(new StoredPlaylist(owner, id, entries)));

        internal StoredPlaylist ReadPlaylist(Scope owner, string id) =>
            JsonSerializer.Deserialize<StoredPlaylist>(playlists[(owner, id)]) ??
            throw new InvalidOperationException("Saved playlist fixture could not be reopened.");

        internal void WritePlaylist(StoredPlaylist saved)
        {
            playlists[(saved.Scope, saved.Id)] = JsonSerializer.SerializeToUtf8Bytes(saved);
            PlaylistWrites++;
        }

        internal bool ReadCheck(AlbumKey album, string track) =>
            ReadChecks(album).GetValueOrDefault(track, defaultValue: true);

        internal void ForgetDiscChoices()
        {
            foreach (var album in albumChecks.Keys.OfType<AudioDiscKey>().ToArray())
                albumChecks.Remove(album);
        }

        internal void SaveCheck(AlbumKey album, string track, bool isChecked)
        {
            var current = ReadChecks(album);
            current[track] = isChecked;
            albumChecks[album] = JsonSerializer.SerializeToUtf8Bytes(current);
        }

        private Dictionary<string, bool> ReadChecks(AlbumKey album) =>
            albumChecks.TryGetValue(album, out var payload)
                ? JsonSerializer.Deserialize<Dictionary<string, bool>>(payload) ??
                  throw new InvalidOperationException("Album checks fixture could not be reopened.")
                : new(StringComparer.Ordinal);

        internal void WriteCheckpoint(Checkpoint saved) => checkpoint = JsonSerializer.SerializeToUtf8Bytes(saved);

        internal Checkpoint? ReadCheckpoint() => checkpoint is { } data ? JsonSerializer.Deserialize<Checkpoint>(data) : null;

        internal void ClearCheckpoint() => checkpoint = null;
    }
}
