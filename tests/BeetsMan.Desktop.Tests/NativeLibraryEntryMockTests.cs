using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies the proposed native profile and browse contracts before desktop or host composition changes.</summary>
/// <remarks>2026-12-05: Pin FR-NATIVELIBRARY-001#ac-native-readonly-open, ac-effective-config, ac-legacy-selection, ac-startup-experience and FR-LIBRARY-001#ac-browse, ac-offline independently of the adapter.</remarks>
public sealed class NativeLibraryEntryMockTests
{
    private static readonly CatalogIdentity Primary = new(Guid.Parse("20dcaeae-02ee-48bd-a491-026bacf079f9"),
        Guid.Parse("acacbce6-9b27-4f7c-881d-cc09174c8167"));
    private static readonly CatalogIdentity Foreign = new(Guid.Parse("5f5cdc24-e7b3-4f50-a86b-a26d194f7ec7"),
        Guid.Parse("f11f3438-c15d-4dfc-abe6-39c3258255c4"));
    private static readonly NativeItem[] Items =
    [
        new(31, 21, "album/first.flac", "Cedar", "First Arrival", "Rock"),
        new(32, null, "single.flac", "Juniper", "Evening Arrival", "Jazz")
    ];
    private static readonly EffectiveOptions Baseline = new(["main.yaml", "artist-rules.yaml"],
        "music", "album/{track}", "copy", "embedded");
    private static readonly EffectiveOptions HostBaseline = new(["host.yaml", "host-library.yaml"],
        "host-music", "releases/{track}", "in place", "embedded");

    [Theory]
    [InlineData("", null)]
    [InlineData("omit singleton", "including singleton")]
    [InlineData("write catalog", "preserve the native catalog")]
    [InlineData("duplicate rows", "must not store a duplicate")]
    public void NativeLibraryOpensWithoutWrites(string defect, string? rejection)
    {
        using var fixture = new NativeCatalogWorkflowFixture(Primary, Foreign);
        fixture.MakeAlbumTrackPlayable(Primary);
        var native = fixture.Attach("local-profile", defect);
        var before = native.Fingerprint(Primary);
        var opened = native.Open(Primary);
        var after = native.Fingerprint(Primary);
        Check(rejection, () => OpensWithoutWrites(new(Primary, opened.Albums.Select(album => album.Id).ToArray(), opened.Items,
            before, after, native.NativeWrites.ToArray(), native.AppCatalogRows.ToArray()), Primary, [21], Items));
    }

    /// <summary>Checks the review and the persisted native effects of configured writes on each provider route.</summary>
    /// <remarks>2026-12-05: Carry the ordinary and reviewed owning effects for TR-NATIVELIBRARY-ARCH-001#ac-contract and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData("local", "", null)]
    [InlineData("registered-host", "", null)]
    [InlineData("local", "ignore include", "includes in effective precedence")]
    [InlineData("registered-host", "ignore override", "effective path")]
    [InlineData("registered-host", "write before review", "visible and approved")]
    [InlineData("local", "blank preview", "displayed review must name")]
    [InlineData("registered-host", "misleading preview", "displayed review must name")]
    [InlineData("local", "ignore configured owner path", "ordinary native effect must use configured options")]
    [InlineData("registered-host", "ignore configured owner path", "ordinary native effect must use configured options")]
    public void EffectiveBeetsConfigurationControlsWrites(string route, string defect, string? rejection)
    {
        var catalog = route == "local" ? Primary : Foreign;
        var expected = route == "local" ? Baseline : HostBaseline;
        var targetItem = route == "local" ? 31 : 91;
        var requested = new StartupLocations($"{route}/config.yaml", $"{route}/catalog.db", $"{route}/Music");
        var validator = new StartupValidationFixture(new Dictionary<StartupLocations, StartupValidationFixture.Validation>
        {
            [new("local/config.yaml", "local/catalog.db", "local/Music")] = new(Primary, null),
            [new("registered-host/config.yaml", "registered-host/catalog.db", "registered-host/Music")] = new(Foreign, null)
        });
        INativeStartupWorkflow startup = new NativeStartupWorkflowFixture("", validator);
        startup.Begin(requested, "Light");
        startup.FinishValidation();
        var selected = startup.Read();
        Assert.Equal("workspace", selected.Route);
        Assert.NotNull(selected.ActiveCatalog);
        using var nativeFixture = new NativeCatalogWorkflowFixture(Primary, Foreign);
        var native = nativeFixture.Attach(route, "");
        var selectedItem = Assert.Single(native.Open(selected.ActiveCatalog).Items, item => item.Id == targetItem);
        var appBefore = ReadAppReferences(native, selected.ActiveCatalog);
        var provider = NativeConfigurationWorkflowFixture.ForRoute(route, selected.ActiveCatalog, defect, native.ApplyReviewedWrite);
        var read = provider.Read();
        var canceled = provider.Preview("cancel/{title}");
        provider.Cancel(canceled.Token);
        var canceledWrite = provider.Write(canceled.Token, selectedItem.Id);
        var approved = provider.Preview("approved/{track}");
        var prematureWrite = provider.Write(approved.Token, selectedItem.Id);
        Assert.False(provider.Approve(Guid.Empty));
        Assert.True(provider.Approve(approved.Token));
        Assert.True(provider.Write(approved.Token, selectedItem.Id));
        var reopened = nativeFixture.Attach(route, defect == "ignore configured owner path" ? defect : "");
        var applied = Assert.Single(reopened.Open(selected.ActiveCatalog).Items, item => item.Id == selectedItem.Id);
        var defaults = NativeConfigurationWorkflowFixture.ForRoute(route, selected.ActiveCatalog, defect, reopened.ApplyReviewedWrite);
        defaults.WriteUsingEffectiveDefaults(selectedItem.Id);
        var afterDefaults = nativeFixture.Attach(route, "");
        var defaultApplied = Assert.Single(afterDefaults.Open(selected.ActiveCatalog).Items, item => item.Id == selectedItem.Id);
        var observed = new ConfigurationObservation(read, catalog, provider.Activity.ToArray(), provider.Writes.ToArray(), canceledWrite,
            prematureWrite, approved, Assert.Single(defaults.Writes), selectedItem, applied, defaultApplied, appBefore,
            ReadAppReferences(afterDefaults, selected.ActiveCatalog), afterDefaults.AppCatalogRows.Count);
        var expectedNativePath = route == "local" ? "album/31.flac" : "releases/91.flac";
        var expectedReviewedPath = route == "local" ? "approved/31.flac" : "approved/91.flac";
        Check(rejection, () => UsesEffectiveOptions(observed, expected, expected with { PathRule = "approved/{track}" }, catalog, route, targetItem,
            expectedNativePath, expectedReviewedPath));

        static string[] ReadAppReferences(INativeCatalogWorkflow source, CatalogIdentity identity) =>
            source.ReadPlaylists(identity).SelectMany(playlist => playlist.Entries.Select(entry =>
                $"{playlist.Name}/{entry.OccurrenceId}/{entry.NativeTrack}")).ToArray();
    }

    /// <summary>Checks reviewed migration and immediately reads both owners after a rejected catalog switch.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TEST-NATIVELIBRARY-001#ac-mock-then-bind protect preexisting destination records.</remarks>
    [Theory]
    [InlineData("", null)]
    [InlineData("skip selection", "prompt for native selection")]
    [InlineData("implicit approval", "Unreviewed app references")]
    [InlineData("drop ambiguity", "keep their legacy identities")]
    [InlineData("blank migration review", "display every proposed")]
    [InlineData("reuse review after selection", "reject a changed catalog")]
    [InlineData("write rejected review", "preserve both catalog owners")]
    public void LegacyProfileRequiresNativeSelection(string defect, string? rejection)
    {
        LegacyReference[] legacy =
        [
            new("playlist occurrence", 7, null, null, "held"),
            new("queue occurrence", 8, null, null, "held"),
            new("rating", 9, null, 4, "held"),
            new("history", 10, null, null, "held"),
            new("history", 11, null, null, "ambiguous")
        ];
        LegacyReference[] expected =
        [
            new("playlist occurrence", 7, 31, null, "mapped"),
            new("queue occurrence", 8, 31, null, "mapped"),
            new("rating", 9, 32, 4, "mapped"),
            new("history", 10, 32, null, "mapped")
        ];
        using var fixture = new LegacyMigrationFixture(legacy, defect);
        fixture.SeedDestination(Primary, [], [legacy[0]]);
        fixture.SeedDestination(Foreign,
            [new("rating", 410, 98, 2, "mapped")], [new("history", 411, null, null, "ambiguous")]);
        ILegacyMigrationWorkflow migration = fixture;
        var requiresSelection = migration.RequiresSelection();
        migration.SelectNative(Primary);
        var first = migration.Preview();
        var unapproved = migration.ReadAccepted();
        migration.Cancel(first.Token);
        Assert.False(migration.Approve(first.Token));
        var oldScope = migration.Preview();
        var sourceBeforeSwitch = fixture.ReadDestination(Primary);
        var targetBeforeSwitch = fixture.ReadDestination(Foreign);
        migration.SelectNative(Foreign);
        var switchedRejected = !migration.Approve(oldScope.Token);
        var ownersPreserved = SameDestination(sourceBeforeSwitch, fixture.ReadDestination(Primary)) &&
            SameDestination(targetBeforeSwitch, fixture.ReadDestination(Foreign));
        migration.SelectNative(Primary);
        var next = migration.Preview();
        Assert.Equal(Primary, next.Catalog);
        Assert.True(migration.Approve(next.Token));
        var observation = new LegacyMigrationObservation(requiresSelection, unapproved, migration.ReadAccepted(),
            migration.ReadUnresolved(), migration.ReadOriginal(), migration.PublicationCount, next, switchedRejected,
            ownersPreserved && SameDestination(targetBeforeSwitch, fixture.ReadDestination(Foreign)));
        Check(rejection, () => MigratesOnlyReviewedReferences(observation, legacy, expected, [legacy[4]]));

        static bool SameDestination((LegacyReference[] Accepted, LegacyReference[] Unresolved) expected,
            (LegacyReference[] Accepted, LegacyReference[] Unresolved) actual) =>
            expected.Accepted.SequenceEqual(actual.Accepted) && expected.Unresolved.SequenceEqual(actual.Unresolved);
    }

    [Theory]
    [InlineData("Light", "setup", null, "", null)]
    [InlineData("Dark", "setup", null, "", null)]
    [InlineData("Light", "workspace", null, "", null)]
    [InlineData("Dark", "workspace", null, "", null)]
    [InlineData("Light", "repair", "invalid-configuration", "", null)]
    [InlineData("Dark", "repair", "invalid-configuration", "", null)]
    [InlineData("Light", "repair", "catalog-unavailable", "", null)]
    [InlineData("Dark", "repair", "catalog-unavailable", "", null)]
    [InlineData("Light", "setup", null, "lost icon", "initial splash")]
    [InlineData("Light", "setup", null, "blank splash", "initial splash")]
    [InlineData("Dark", "repair", "catalog-unavailable", "low hover contrast", "normal, hover and pressed")]
    [InlineData("Light", "setup", null, "low pressed contrast", "normal, hover and pressed")]
    [InlineData("Dark", "setup", null, "pointer remains", "only while interaction is blocked")]
    [InlineData("Dark", "repair", "invalid-configuration", "write during setup", "keep setup read-only")]
    [InlineData("Dark", "repair", "invalid-configuration", "missing repair wait", "Repair validation must show")]
    [InlineData("Light", "repair", "invalid-configuration", "ordinary library on initial failure", "must route")]
    [InlineData("Dark", "repair", "catalog-unavailable", "ordinary library on initial failure", "must route")]
    [InlineData("Dark", "repair", "catalog-unavailable", "ignore chosen retry", "Every selected startup location")]
    [InlineData("Light", "repair", "catalog-unavailable", "false successful retry", "failed Browse must stay in repair")]
    [InlineData("Light", "setup", null, "unclickable repository", "repository action must dispatch the exact URL")]
    public void NativeSetupPreservesStartupExperience(string theme, string route, string? recovery, string defect, string? rejection)
    {
        var good = new StartupLocations("local/config.yaml", "local/catalog.db", "local/Music");
        var invalidConfig = good with { Configuration = "invalid.yaml" };
        var unavailable = good with { Database = "missing.db" };
        StartupLocations? profile = (route, recovery) switch
        {
            ("setup", _) => null,
            ("workspace", _) => good,
            ("repair", "invalid-configuration") => invalidConfig,
            ("repair", "catalog-unavailable") => unavailable,
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };
        var validation = new StartupValidationFixture(new Dictionary<StartupLocations, StartupValidationFixture.Validation>
        {
            [good] = new(Primary, null),
            [invalidConfig] = new(null, "invalid-configuration")
        });
        INativeStartupWorkflow workflow = new NativeStartupWorkflowFixture(defect, validation);
        workflow.Begin(profile, theme);
        workflow.ClickRepositoryLink();
        var splash = workflow.Read();
        workflow.FinishValidation();
        var routed = workflow.Read();
        SetupObservation? retry = null;
        SetupObservation? retryPending = null;
        var requested = new List<StartupLocations>();
        if (profile is not null) requested.Add(profile);
        if (routed.Route != "workspace")
        {
            var retryPath = unavailable with { Database = "second-missing.db" };
            requested.Add(retryPath);
            workflow.SelectLocations(retryPath);
            retryPending = workflow.Read();
            workflow.FinishValidation();
            retry = workflow.Read();
            requested.Add(good);
            workflow.SelectLocations(good);
            workflow.FinishValidation();
        }
        var completed = workflow.Read();
        Check(rejection, () => PreservesStartup(splash, routed, completed, theme, route, recovery, Primary,
            requested.ToArray(), validation.ReadCalls.ToArray(), retry, retryPending));
    }

    /// <summary>Retries a different configuration while retaining the known catalog and music root.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience follows the approved native-repair configuration-only picker.</remarks>
    [Theory]
    [InlineData("Light", false)]
    [InlineData("Dark", false)]
    [InlineData("Dark", true)]
    public void NativeStartupConfigurationRetryPreservesItsCatalog(string theme, bool wrongRecovery)
    {
        var known = new StartupLocations("local/config.yaml", "local/catalog.db", "local/Music");
        var invalid = known with { Configuration = "invalid.yaml" };
        var chosen = known with { Configuration = "another-invalid.yaml" };
        var expected = new[] { invalid, chosen, known };
        var validator = new StartupValidationFixture(new Dictionary<StartupLocations, StartupValidationFixture.Validation>
        {
            [known] = new(Primary, null),
            [invalid] = new(null, "invalid-configuration"),
            [chosen] = new(null, wrongRecovery ? "catalog-unavailable" : "invalid-configuration")
        });
        INativeStartupWorkflow workflow = new NativeStartupWorkflowFixture("", validator);
        workflow.Begin(invalid, theme);
        workflow.ClickRepositoryLink();
        var splash = workflow.Read();
        workflow.FinishValidation();
        var routed = workflow.Read();
        workflow.SelectLocations(chosen);
        var pending = workflow.Read();
        workflow.FinishValidation();
        var retry = workflow.Read();
        workflow.SelectLocations(known);
        workflow.FinishValidation();
        Check(wrongRecovery ? "failed Browse must stay in repair" : null, () => PreservesStartup(splash, routed, workflow.Read(),
            theme, "repair", "invalid-configuration", Primary, expected, validator.ReadCalls.ToArray(), retry, pending, "invalid-configuration"));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("omit singleton", "including singletons")]
    [InlineData("include foreign", "including singletons")]
    [InlineData("drop repeat", "preserve repeated entries")]
    [InlineData("play foreign", "Only playable tracks")]
    [InlineData("no playback dispatch", "Playback dispatch must reach")]
    public void NativeLibraryBrowseMatchesRetainedContract(string fault, string? rejection)
    {
        using var fixture = new NativeCatalogWorkflowFixture(Primary, Foreign);
        fixture.MakeAlbumTrackPlayable(Primary);
        var player = new List<PlayerDispatch>();
        var browse = fixture.Attach("local-profile", fault, player);
        var opened = browse.Open(Primary);
        var playlists = browse.ReadPlaylists(Primary);
        var artists = browse.ReadArtists(Primary);
        var albums = browse.ReadAlbums(Primary);
        var search = browse.Search(Primary, "Evening Arrival").Items.Select(item => item.Id).ToArray();
        _ = browse.Play(Primary, 31);
        _ = browse.Play(Primary, 32);
        _ = browse.Play(Primary, 91);
        var observed = new BrowseObservation(artists, albums, opened.Items.Select(item => item.Id).ToArray(),
            playlists.Select(playlist => playlist.Name).ToArray(), playlists.Single().Entries, search,
            browse.PlaybackRequests.ToArray(), Primary, player.ToArray());
        Check(rejection, () => PreservesBrowse(observed, Primary, [31, 32], [new(201, 32), new(204, 31), new(209, 32)],
            [32], [new(31, "album/first.flac", true), new(32, "single.flac", true), new(91, null, false)],
            [new(Primary, 31, fixture.ResolvedFile(Primary, "album/first.flac")), new(Primary, 32, fixture.ResolvedFile(Primary, "single.flac"))]));
    }

    [Theory]
    [InlineData("local-profile", "", null)]
    [InlineData("direct-replica", "", null)]
    [InlineData("registered-replica", "", null)]
    [InlineData("registered-replica", "hide pending", "visible but unavailable")]
    [InlineData("registered-replica", "play pending", "verified in-scope audio")]
    [InlineData("direct-replica", "play foreign", "verified in-scope audio")]
    [InlineData("registered-replica", "request offline", "Offline catalog must stay local")]
    [InlineData("direct-replica", "request offline", "Offline catalog must stay local")]
    [InlineData("registered-replica", "wrong playback root", "exact verified local root")]
    public void NativeLibraryOfflineMatchesRetainedContract(string profile, string fault, string? rejection)
    {
        using var fixture = new NativeCatalogWorkflowFixture(Primary, Foreign);
        _ = fixture.Attach(profile, "").Open(Primary);
        var player = new List<PlayerDispatch>();
        var reopened = fixture.Attach(profile, fault, player);
        reopened.Disconnect();
        var catalog = reopened.Open(Primary);
        var playable = new[] {32, 31, 91}.Select(id => reopened.Play(Primary, id)).Where(result => result.Started).Select(result => result.Item).ToList();
        var pending = reopened.ReadAvailability(Primary).Where(item => item.State == "pending").Select(item => item.Item);
        var observation = new OfflineObservation(Primary, catalog.Items.Select(item => item.Id).ToArray(), playable.ToArray(),
            pending.ToArray(), reopened.HostRequests, reopened.PeerReads, reopened.NativeWrites.Count,
            reopened.PlaybackRequests.ToArray(), player.ToArray());
        Check(rejection, () => PreservesOfflineBehavior(observation, Primary, 32, 31, fixture.ResolvedFile(Primary, "single.flac")));
    }

    private static void Check(string? rejection, Action verify)
    {
        if (rejection is null)
        {
            verify();
            return;
        }
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(verify).Message, StringComparison.Ordinal);
    }

    /// <summary>Defines the selectable catalog, reviewed migration and independent readback for both providers.</summary>
    /// <remarks>2026-12-05: Preserve FR-NATIVELIBRARY-001#ac-legacy-selection across mock and real binding.</remarks>
    private interface ILegacyMigrationWorkflow
    {
        int PublicationCount { get; }
        bool RequiresSelection();
        void SelectNative(CatalogIdentity identity);
        LegacyReview Preview();
        void Cancel(Guid review);
        bool Approve(Guid review);
        LegacyReference[] ReadAccepted();
        LegacyReference[] ReadUnresolved();
        LegacyReference[] ReadOriginal();
    }

    /// <summary>Persists test-owned legacy, accepted and unresolved references separately.</summary>
    /// <remarks>2026-12-05: Review exact data ownership for FR-NATIVELIBRARY-001#ac-legacy-selection.</remarks>
    private sealed class LegacyMigrationFixture : ILegacyMigrationWorkflow, IDisposable
    {
        private static readonly Dictionary<int, string> LegacyRecordings = new()
        {
            [7] = "recording-a", [8] = "recording-a", [9] = "recording-b", [10] = "recording-b", [11] = "ambiguous"
        };
        private static readonly (CatalogIdentity Identity, int Item, string Recording)[] Candidates =
        [
            (Primary, 31, "recording-a"), (Primary, 32, "recording-b"),
            (Primary, 33, "ambiguous"), (Primary, 34, "ambiguous"), (Foreign, 91, "recording-b")
        ];
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-legacy-reference-");
        private readonly string fault;
        private readonly Dictionary<Guid, LegacyReview> previews = [];
        private CatalogIdentity? selected;
        private string Original => Path.Combine(directory.FullName, "legacy.json");
        /// <summary>Locates the accepted or unresolved store for the exact selected owner.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection isolates destinations across a selection change.</remarks>
        /// <param name="catalog">The library and local catalog that own the results.</param>
        /// <param name="owner">The accepted or unresolved store name.</param>
        /// <returns>The independently persisted destination filename.</returns>
        private string Destination(CatalogIdentity catalog, string owner) =>
            Path.Combine(directory.FullName, $"{catalog.Library:N}-{catalog.LocalCatalog:N}-{owner}.json");
        public int PublicationCount => Directory.GetFiles(directory.FullName, "*.publication").Length;

        internal LegacyMigrationFixture(LegacyReference[] source, string fault)
        {
            this.fault = fault;
            Persist(Original, source);
        }

        public bool RequiresSelection() => selected is null && fault != "skip selection";

        public void SelectNative(CatalogIdentity identity) => selected = identity;

        /// <summary>Provides independent accepted and unresolved rows for a specific owning catalog.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection protects each catalog's existing records.</remarks>
        internal void SeedDestination(CatalogIdentity catalog, LegacyReference[] accepted, LegacyReference[] unresolved)
        {
            Persist(Destination(catalog, "accepted"), accepted);
            Persist(Destination(catalog, "unresolved"), unresolved);
        }

        /// <summary>Reads both classes of migration results for the given catalog from its owner files.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection compares both catalogs before and after a stale review.</remarks>
        internal (LegacyReference[] Accepted, LegacyReference[] Unresolved) ReadDestination(CatalogIdentity catalog) =>
            (Read(Destination(catalog, "accepted")), Read(Destination(catalog, "unresolved")));

        /// <summary>Returns displayed exact mappings for uniquely matched references and unresolved rows.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection keeps migration effects behind the visible review.</remarks>
        public LegacyReview Preview()
        {
            if (selected is null) throw new InvalidOperationException("Select the owning native catalog before mapping references.");
            var mapped = new List<LegacyReference>();
            var unresolved = new List<LegacyReference>();
            foreach (var reference in ReadOriginal())
            {
                var matches = Candidates.Where(candidate => candidate.Identity == selected &&
                    candidate.Recording == LegacyRecordings[reference.LegacyId]).ToArray();
                if (matches.Length == 1)
                {
                    mapped.Add(reference with { ChosenNativeId = matches[0].Item, State = "mapped" });
                }
                else if (fault != "drop ambiguity")
                {
                    unresolved.Add(reference);
                }
            }
            var approval = Guid.NewGuid();
            var preview = new LegacyReview(approval, selected, mapped.ToArray(), unresolved.ToArray());
            previews.Add(approval, preview);
            if (fault == "implicit approval") Persist(Destination(selected, "accepted"), mapped.ToArray());
            return fault == "blank migration review" ? preview with { Proposed = [], Unresolved = [] } : preview;
        }

        public void Cancel(Guid review) => previews.Remove(review);

        /// <summary>Persists one reviewed mapping or rejects an absent, canceled or stale-catalog token.</summary>
        /// <remarks>2026-12-05: Preserve the original references and both catalog owners for FR-NATIVELIBRARY-001#ac-legacy-selection.</remarks>
        /// <param name="review">The approval token for the exact reviewed catalog and references.</param>
        /// <returns>True if the active owner received the approved mapping.</returns>
        public bool Approve(Guid review)
        {
            if (selected is null || !previews.Remove(review, out var result)) return false;
            if (result.Catalog != selected && fault != "reuse review after selection")
            {
                if (fault == "write rejected review") SeedDestination(selected, result.Proposed, result.Unresolved);
                return false;
            }
            SeedDestination(selected, result.Proposed, result.Unresolved);
            return true;
        }

        public LegacyReference[] ReadAccepted() => selected is { } catalog ? ReadDestination(catalog).Accepted : [];
        public LegacyReference[] ReadUnresolved() => selected is { } catalog ? ReadDestination(catalog).Unresolved : [];
        public LegacyReference[] ReadOriginal() => Read(Original);

        public void Dispose() => directory.Delete(recursive: true);

        private static LegacyReference[] Read(string path) => File.Exists(path)
            ? JsonSerializer.Deserialize<LegacyReference[]>(File.ReadAllText(path))! : [];

        private static void Persist(string path, LegacyReference[] values) => File.WriteAllText(path, JsonSerializer.Serialize(values));
    }
}
