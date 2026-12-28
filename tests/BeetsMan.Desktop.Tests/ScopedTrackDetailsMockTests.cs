using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.ScopedTrackDetailsAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Runs the same exact-recording review from each entry and preserves separate owner evidence.</summary>
/// <remarks>2026-12-28: Exercise early owner rejection and draft retention under FR-PLAYBACKPROFILE-001#ac-track-details and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed partial class ScopedTrackDetailsMockTests
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (var entry in Enum.GetNames<Entry>())
        foreach (var transport in Enum.GetNames<Transport>())
        foreach (var disposition in Enum.GetNames<SaveCase>())
            yield return [entry, transport, disposition];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TrackDetailsPreservesScopeAndDraft(string entry, string transport, string disposition)
    {
        var route = Enum.Parse<Entry>(entry);
        var player = Enum.Parse<Transport>(transport);
        var mode = Enum.Parse<SaveCase>(disposition);
        Verify(route, player, mode, Exercise(route, player, mode, ""));
    }

    [Theory]
    [InlineData("Library", "Paused", "Both", "first-same-title")]
    [InlineData("NowPlaying", "Playing", "Both", "opens-library-highlight")]
    [InlineData("Library", "Stopped", "Both", "catalog-as-embedded")]
    [InlineData("NowPlaying", "Paused", "Both", "writable-format")]
    [InlineData("Library", "Playing", "Both", "writes-on-draft")]
    [InlineData("Library", "Paused", "NativeFailure", "drops-failed-native-draft")]
    [InlineData("NowPlaying", "Stopped", "AppFailure", "drops-failed-app-draft")]
    [InlineData("NowPlaying", "Paused", "NativeFailure", "claims-full-save")]
    [InlineData("NowPlaying", "Stopped", "Both", "app-uses-native-revision")]
    [InlineData("Library", "Playing", "Stale", "refresh-resubmits-stale")]
    [InlineData("NowPlaying", "Paused", "Both", "resumes-on-version-open")]
    [InlineData("Library", "Playing", "Both", "switches-occurrence-on-close")]
    [InlineData("Library", "Stopped", "Both", "wrong-version-link")]
    [InlineData("NowPlaying", "Paused", "Both", "changes-provider")]
    public void TrackDetailsPreservesScopeAndDraftRejectsUnsafeObservedBehavior(string entry, string transport, string disposition, string fault)
    {
        var route = Enum.Parse<Entry>(entry);
        var player = Enum.Parse<Transport>(transport);
        var mode = Enum.Parse<SaveCase>(disposition);
        var observed = Exercise(route, player, mode, fault);
        Assert.ThrowsAny<XunitException>(() => Verify(route, player, mode, observed));
    }

    /// <summary>Rejects wrong app revision handling and actual editability while preserving passive transport.</summary>
    [Theory]
    [InlineData("Library", "Playing", "AppStale", "overwrite-stale-app", "Reject the stale app revision")]
    [InlineData("NowPlaying", "Paused", "AppStale", "drop-stale-app-draft", "Retain only the refused owner's draft")]
    [InlineData("NowPlaying", "Playing", "Both", "writable-format", "Refuse an attempted edit")]
    [InlineData("Library", "Playing", "Both", "opens-active-occurrence", "Open the exact selected recording")]
    [InlineData("NowPlaying", "Paused", "Both", "opens-library-highlight", "Open the exact selected recording")]
    [InlineData("Library", "Playing", "Both", "omit-library", "Open the exact selected recording")]
    [InlineData("NowPlaying", "Paused", "Both", "omit-catalog", "Open the exact selected recording")]
    [InlineData("Library", "Playing", "NativeDenied", "ignore-native-permission", "native permission denial preserves the exact native and embedded tags")]
    [InlineData("NowPlaying", "Paused", "NativeDenied", "uncommitted-app-on-denial", "native permission denial preserves the independently committed app options")]
    [InlineData("Library", "Paused", "Both", "wrong-in-scope-version", "Show the exact linked recording")]
    [InlineData("NowPlaying", "Playing", "AppStale", "refresh-stale-app-options", "Refresh shows current app options")]
    [InlineData("NowPlaying", "Paused", "OwnerStale", "drops-owner-stale-drafts", "Retain both submitted drafts")]
    [InlineData("Library", "Paused", "OwnerStale", "writes-after-owner-stale", "Reject a stale owner before either stage writes")]
    public void TrackDetailsPreservesScopeAndDraftRejectsWrongOwnerEffects(
        string entry, string transport, string disposition, string fault, string rejection)
    {
        var route = Enum.Parse<Entry>(entry);
        var player = Enum.Parse<Transport>(transport);
        var mode = Enum.Parse<SaveCase>(disposition);
        var observed = Exercise(route, player, mode, fault);
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => Verify(route, player, mode, observed)).Message, StringComparison.Ordinal);
    }

    private static Journey Exercise(Entry entry, Transport player, SaveCase save, string fault)
    {
        var owners = new Owners(entry, permitNative: save != SaveCase.NativeDenied);
        var active = owners.ResolveOccurrence(owners.ActiveOccurrence);
        var transport = new TransportOwner(new(active.Scope, owners.ActiveOccurrence, player, player == Transport.Stopped ? 0 : 58));
        var before = transport.Current;
        var otherTags = owners.ReadMetadata(owners.Decoy.Scope);
        var otherOptions = owners.ReadOptions(owners.Decoy.Scope);
        var scopedBefore = owners.ReadScopedDecoys();
        var presenter = new Presenter(owners, transport, fault);
        var opened = presenter.Open(entry);
        var formatEdited = presenter.TryEditAudioFormat("MP3 8 kHz mono");
        var afterFormatEdit = presenter.Read().Recording;
        var options = presenter.Show(Tab.PlaybackOptions);
        var versions = presenter.Show(Tab.Versions);
        var draft = presenter.Stage(save == SaveCase.AppOnly ? null : Genre, save == SaveCase.NativeOnly ? null : DraftOptions);
        var beforeSave = owners.Submissions.ToArray();
        if (save == SaveCase.Stale) owners.IndependentTagChange();
        if (save == SaveCase.AppStale) owners.IndependentOptionsChange();
        var result = presenter.Save(save);
        var saved = presenter.Read();
        var refreshed = presenter.Refresh();
        presenter.CloseKeepingDraft();
        var reopened = new Presenter(owners, transport, fault).Open(entry);
        return new(entry, owners.Target, owners.Decoy, before, transport.Current, opened, options, versions, draft, result, saved,
            refreshed, reopened, owners.ReadMetadata(owners.Target.Scope), owners.ReadOptions(owners.Target.Scope),
            otherTags, owners.ReadMetadata(owners.Decoy.Scope), otherOptions, owners.ReadOptions(owners.Decoy.Scope),
            beforeSave, owners.Submissions.ToArray(), transport.Calls.ToArray(), formatEdited, afterFormatEdit,
            scopedBefore, owners.ReadScopedDecoys(), [.. owners.Permissions], owners.Linked.Scope);
    }

    private sealed class TransportOwner(Player current)
    {
        internal Player Current { get; private set; } = current;
        internal List<string> Calls { get; } = [];

        internal void Resume()
        {
            Calls.Add("resume");
            Current = Current with { State = Transport.Playing };
        }

        internal void Switch() => Current = Current with { Occurrence = Guid.NewGuid() };
    }

    private sealed class Owners
    {
        private readonly Dictionary<Scope, NativeTags> native;
        private readonly Dictionary<Scope, PlaybackOptions> app;
        internal Recording Target { get; }
        internal Recording Decoy { get; }
        internal Recording LibraryHighlight { get; }
        internal Recording SameCatalog { get; }
        internal Recording SameLibrary { get; }
        private Recording Active { get; }
        private readonly bool permitNative;
        internal Recording Linked { get; }
        internal Guid ActiveOccurrence { get; } = Guid.NewGuid();
        internal List<Submission> Submissions { get; } = [];
        internal List<NativePermission> Permissions { get; } = [];
        internal Dictionary<Scope, (string? Genre, PlaybackOptions? Options)> SavedDrafts { get; } = [];

        internal Owners(Entry entry, bool permitNative = true)
        {
            this.permitNative = permitNative;
            var library = entry == Entry.Library ? Guid.Parse("4b9b6474-3eca-4be1-bd80-495f46dd8b36") : Guid.Parse("bad22959-d049-4a67-a262-d2eb58c9e90b");
            var catalog = entry == Entry.Library ? Guid.Parse("60903eeb-b1da-490e-ac44-d078bd43d20c") : Guid.Parse("1c414429-d15e-4b7c-8858-bc9b05cacf06");
            Target = new(new(library, catalog, Guid.NewGuid(), 39), "Night Drive", "Open Water", "Aster and the Coast",
                "Aster/Open Water/Night Drive.flac", "FLAC 44.1 kHz stereo");
            Decoy = new(new(Guid.NewGuid(), Guid.NewGuid(), Target.Scope.Recording, 39), "Night Drive", "Another Album", "Another Artist",
                "Other/Night Drive.flac", "FLAC 48 kHz stereo");
            SameCatalog = Target with { Scope = Target.Scope with { Library = Decoy.Scope.Library }, File = "Other library/Night Drive.flac" };
            SameLibrary = Target with { Scope = Target.Scope with { Catalog = Decoy.Scope.Catalog }, File = "Other catalog/Night Drive.flac" };
            LibraryHighlight = entry == Entry.Library ? Target : Decoy;
            Active = entry == Entry.Library ? Decoy : Target;
            Linked = new(new(library, catalog, Guid.NewGuid(), 105), "Night Drive (Live)", "Open Water Live", "Aster and the Coast",
                "Aster/Live/Night Drive.flac", "FLAC 44.1 kHz stereo");
            native = new() { [Target.Scope] = InitialTags, [Decoy.Scope] = new("Jazz", "Jazz", 30),
                [SameCatalog.Scope] = InitialTags with { EmbeddedGenre = "Other library" },
                [SameLibrary.Scope] = InitialTags with { EmbeddedGenre = "Other catalog" } };
            app = new() { [Target.Scope] = InitialOptions, [Decoy.Scope] = new(-2, 1, "Decoy", 10),
                [SameCatalog.Scope] = InitialOptions with { Gain = 1 }, [SameLibrary.Scope] = InitialOptions with { Gain = -1 } };
        }

        internal NativeTags ReadMetadata(Scope scope) => native[scope];
        internal PlaybackOptions ReadOptions(Scope scope) => app[scope];
        internal OwnerState[] ReadScopedDecoys() =>
            [.. new[] { SameCatalog.Scope, SameLibrary.Scope }.Select(scope => new OwnerState(scope, ReadMetadata(scope), ReadOptions(scope)))];
        internal Recording ResolveOccurrence(Guid occurrence) => occurrence == ActiveOccurrence ? Active : Decoy;
        internal void IndependentTagChange() => native[Target.Scope] = new("Rock", "Rock", InitialTags.Revision + 1);
        internal void IndependentOptionsChange() => app[Target.Scope] = ConcurrentOptions;

        internal Outcome SaveNative(Scope scope, string genre, long expected, bool fail, bool ignorePermission = false)
        {
            Submissions.Add(new(scope, "native", expected, genre, null));
            if (native[scope].Revision != expected) return Outcome.Stale;
            Permissions.Add(new(scope, expected, permitNative));
            if (!permitNative && !ignorePermission) return Outcome.Denied;
            if (fail) return Outcome.Failed;
            native[scope] = new(genre, genre, expected + 1);
            return Outcome.Saved;
        }

        internal Outcome SaveOptions(Scope scope, PlaybackOptions proposed, long expected, bool fail, bool ignoreRevision, bool skipCommit)
        {
            Submissions.Add(new(scope, "app", expected, null, proposed));
            if (!ignoreRevision && app[scope].Revision != expected) return Outcome.Stale;
            if (fail) return Outcome.Failed;
            if (!skipCommit) app[scope] = proposed with { Revision = app[scope].Revision + 1 };
            return Outcome.Saved;
        }
    }

    private sealed class Presenter(Owners owners, TransportOwner transport, string fault)
    {
        private Panel? panel;
        internal Panel Read() => panel ?? throw new InvalidOperationException("Track Details is closed.");

        internal Panel Open(Entry entry)
        {
            var selected = entry == Entry.Library && fault != "opens-active-occurrence" || fault == "opens-library-highlight" ? owners.LibraryHighlight
                : owners.ResolveOccurrence(transport.Current.Occurrence);
            selected = fault switch
            {
                "first-same-title" => owners.Decoy,
                "omit-library" => owners.SameCatalog,
                "omit-catalog" => owners.SameLibrary,
                _ => selected
            };
            var tags = owners.ReadMetadata(selected.Scope);
            if (fault == "catalog-as-embedded") tags = tags with { EmbeddedGenre = tags.CatalogGenre };
            var draft = owners.SavedDrafts.GetValueOrDefault(selected.Scope);
            return panel = new(selected, Tab.Tags, tags, owners.ReadOptions(selected.Scope), draft.Genre, draft.Options,
                fault == "changes-provider" ? "Embedded tags only" : "MusicBrainz", null);
        }

        internal bool TryEditAudioFormat(string proposal)
        {
            if (fault != "writable-format") return false;
            var current = Read();
            panel = current with { Recording = current.Recording with { ReadOnlyAudio = proposal } };
            return true;
        }

        internal Panel Show(Tab tab)
        {
            if (tab == Tab.Versions && fault == "resumes-on-version-open") transport.Resume();
            var link = tab == Tab.Versions ? fault switch
            {
                "wrong-version-link" => owners.Decoy.Scope,
                "wrong-in-scope-version" => owners.Linked.Scope with { Recording = Guid.NewGuid(), NativeKey = 106 },
                _ => owners.Linked.Scope
            } : null;
            return panel = Read() with { Tab = tab, LinkedRecording = link };
        }

        internal Panel Stage(string? genre, PlaybackOptions? options)
        {
            var current = Read();
            if (fault == "writes-on-draft" && genre is not null) owners.SaveNative(current.Recording.Scope, genre, current.Tags.Revision, false);
            return panel = current with { Tab = Tab.Tags, TagDraft = genre, OptionsDraft = options };
        }

        /// <summary>Applies the scripted outcome at the owner check or the respective save stage.</summary>
        /// <remarks>2026-12-28: Model a pre-stage conflict and reject dropped drafts or writes under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
        internal Result Save(SaveCase test)
        {
            var current = Read();
            var scope = current.Recording.Scope;
            if (test == SaveCase.OwnerStale && fault != "writes-after-owner-stale")
            {
                if (fault == "drops-owner-stale-drafts")
                    panel = current with { TagDraft = null, OptionsDraft = null };
                return new(Outcome.Stale, Outcome.Stale);
            }
            var native = current.TagDraft is not { } tagDraft ? Outcome.Unchanged :
                owners.SaveNative(scope, tagDraft, current.Tags.Revision, test == SaveCase.NativeFailure, fault == "ignore-native-permission");
            var app = current.OptionsDraft is not { } optionsDraft ? Outcome.Unchanged :
                owners.SaveOptions(scope, optionsDraft, fault == "app-uses-native-revision" ? current.Tags.Revision : current.Options.Revision,
                    test == SaveCase.AppFailure, fault == "overwrite-stale-app", fault == "uncommitted-app-on-denial");
            panel = current with
            {
                Tags = native == Outcome.Saved ? owners.ReadMetadata(scope) : current.Tags,
                Options = app == Outcome.Saved ? owners.ReadOptions(scope) : current.Options,
                TagDraft = native == Outcome.Saved || fault == "drops-failed-native-draft" ? null : current.TagDraft,
                OptionsDraft = app == Outcome.Saved || fault == "drops-failed-app-draft" ? null : current.OptionsDraft
            };
            if (fault == "drop-stale-app-draft" && app == Outcome.Stale)
                panel = panel with { OptionsDraft = null };
            return fault == "claims-full-save" ? new(Outcome.Saved, Outcome.Saved) : new(native, app);
        }

        internal Panel Refresh()
        {
            var current = Read();
            var scope = current.Recording.Scope;
            var observed = owners.ReadMetadata(scope);
            if (fault == "refresh-resubmits-stale") owners.SaveNative(scope, current.TagDraft!, observed.Revision, false);
            return panel = current with
            {
                Tags = owners.ReadMetadata(scope),
                Options = fault == "refresh-stale-app-options" ? current.Options : owners.ReadOptions(scope)
            };
        }

        internal void CloseKeepingDraft()
        {
            var current = Read();
            owners.SavedDrafts[current.Recording.Scope] = (current.TagDraft, current.OptionsDraft);
            if (fault == "switches-occurrence-on-close") transport.Switch();
            panel = null;
        }
    }
}
