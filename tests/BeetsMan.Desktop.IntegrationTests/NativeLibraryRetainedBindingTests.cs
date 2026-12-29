using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the approved Library browse and offline cases to native beets, scoped records, and the real desktop player commands.</summary>
/// <remarks>2026-12-05: FR-LIBRARY-001#ac-browse, ac-offline and TEST-LIBRARY-001 reuse the exact pre-code assertions and fixture identities.</remarks>
[Trait("Category", "NativeDesktop")]
public sealed partial class NativeLibraryRetainedBindingTests
{
    private static readonly CatalogIdentity Primary = new(Guid.Parse("20dcaeae-02ee-48bd-a491-026bacf079f9"),
        Guid.Parse("acacbce6-9b27-4f7c-881d-cc09174c8167"));
    private static readonly CatalogIdentity Foreign = new(Guid.Parse("5f5cdc24-e7b3-4f50-a86b-a26d194f7ec7"),
        Guid.Parse("f11f3438-c15d-4dfc-abe6-39c3258255c4"));
    private static readonly CatalogSort TrackOrder = new(CatalogSortKey.TrackNumber);
    private static readonly CatalogSort TitleOrder = new(CatalogSortKey.Title);

    [Fact]
    public async Task NativeLibraryBrowseMatchesRetainedContract()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedAsync(albumPlayable: true, token);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var attached = await fixture.AttachPrimaryAsync(store, offline: false, token);
        var context = attached.Context;
        var routes = attached.Routes;
        var tracks = await Browse(routes, context, CatalogCategory.Tracks, TrackOrder, token);
        var artists = await Browse(routes, context, CatalogCategory.Artists, TitleOrder, token);
        var albums = await Browse(routes, context, CatalogCategory.Albums, TitleOrder, token);
        var playlists = await Browse(routes, context, CatalogCategory.Playlists, TitleOrder, token);
        var ordered = await Browse(routes, context, CatalogCategory.Tracks, new(CatalogSortKey.PlaylistOrder), token,
            new(PlaylistId: Assert.Single(playlists.Rows).Id));
        var found = await Browse(routes, context, CatalogCategory.Search, TitleOrder, token, new(Text: "Evening Arrival"));
        var attempts = await PlayAsync(attached, [31, 32, 91], token);
        var observed = new BrowseObservation([.. artists.Rows.Select(row => row.Title)], [.. albums.Rows.Select(row => Number(row.Id))],
            [.. tracks.Rows.Select(row => Number(row.Id))], [.. playlists.Rows.Select(row => row.Title)],
            [.. ordered.Rows.Select(row => new PlaylistOccurrence(Number(row.PlaylistEntryId!.Value), Number(row.Id)))],
            [.. found.Rows.Select(row => Number(row.Id))], attempts, attached.Catalog, [.. attached.Player.Dispatches]);
        PreservesBrowse(observed, Primary, [31, 32], [new(201, 32), new(204, 31), new(209, 32)], [32],
            [new(31, "album/first.flac", true), new(32, "single.flac", true), new(91, null, false)],
            [new(Primary, 31, fixture.PrimaryFile("album/first.flac")), new(Primary, 32, fixture.PrimaryFile("single.flac"))]);
        fixture.VerifyReadOnly();
    }

    [Fact]
    public async Task NativeLibraryOfflineMatchesRetainedContractForLocalProfile()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedAsync(albumPlayable: false, token);
        using (var initial = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false))
        {
            var online = await fixture.AttachPrimaryAsync(initial, offline: false, token);
            _ = await Browse(online.Routes, online.Context, CatalogCategory.Tracks, TrackOrder, token);
        }
        using var reopened = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var offline = await fixture.AttachPrimaryAsync(reopened, offline: true, token);
        await VerifyOfflineAsync(offline, fixture, token);
    }

    [Fact]
    public async Task NativeLibraryOfflineMatchesRetainedContractForRegisteredReplica()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedRegisteredAsync(token);
        using var reopened = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var offline = await fixture.AttachRegisteredAsync(reopened, token);
        await VerifyOfflineAsync(offline, fixture, token);
    }

    [Fact]
    public async Task NativeLibraryOfflineMatchesRetainedContractForDirectReplica()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedDirectAsync(token);
        using var reopened = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var offline = await fixture.AttachDirectAsync(reopened, token);
        await VerifyOfflineAsync(offline, fixture, token);
    }

    /// <summary>Runs the scripted Direct recording assertions against the admitted native media and actual player routes.</summary>
    /// <remarks>2026-12-27: Bind TEST-TRACKVERSION-001#ac-mock-then-bind and FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    [Fact]
    public async Task DirectVersionRetainsOccurrenceAndAgreementWithVerifiedMedia()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedDirectAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var setupFirst = new QueueEntry(Key(201), Key(31));
        var setupSecond = new QueueEntry(Key(209), Key(31), Key(21));
        var direct = await fixture.AttachDirectAsync(store, token, [setupFirst, setupSecond]);
        var setup = new DirectRecordingPlaybackTests.Scenario
        {
            Owner = Assert.IsType<DirectPeerCatalogTarget>(direct.Context.DirectCatalog),
            First = setupFirst,
            Second = setupSecond,
            Alternate = Key(32),
            AlternateFile = Path.Combine(direct.Root, "single.flac")
        };
        var details = Accepted(await direct.Routes.QueryAsync(new GetNativeTrackDetails(setup.First.TrackId, direct.Catalog.LocalCatalog),
            direct.Context, token));
        _ = Accepted(await SendAsync(new ConfirmTrackDetailsVersion(details.File.Identity, setup.Alternate,
            RecordingClassification.LivePerformance, details.Versions.Revision), direct.Context));
        var play = new PlayRecordingVersion(direct.Session, setup.Second.EntryId, setup.Alternate);
        var started = Accepted(await SendAsync(play, direct.Context));
        var prepared = Assert.Single(direct.Player.Dispatches);
        var pause = new Transport(direct.Session, TransportAction.Pause);
        var rejected = await SendAsync(pause, direct.Context with { DirectCatalog = setup.Foreign });
        var paused = Accepted(await SendAsync(pause, direct.Context));
        var bytes = await File.ReadAllBytesAsync(setup.AlternateFile, token);
        try
        {
            // Retain the file length to distinguish full verification from a presence or length check.
            await File.WriteAllBytesAsync(setup.AlternateFile, [8, 5, 2], token);
            var unavailable = Accepted(await SendAsync(play, direct.Context));
            DirectRecordingPlaybackTests.Verify(setup, new(Assert.IsType<DirectPeerCatalogTarget>(started.Queue.DirectCatalog),
                Assert.IsType<Guid>(started.Recording?.SelectedTrackId), prepared.AbsolutePath,
                Assert.IsType<Guid>(started.ActiveQueueEntryId), Assert.IsType<Guid>(started.ActiveTrackId), started.Queue.Entries,
                paused.Status == TransportStatus.Paused, rejected is Outcome<PlaybackState>.Success, direct.Player.Dispatches.Count,
                unavailable.Recording?.Reason == "explicit-version-unavailable"));
            Assert.Equal(TransportStatus.Paused, unavailable.Status);
        }
        finally
        {
            await File.WriteAllBytesAsync(setup.AlternateFile, bytes, CancellationToken.None);
        }
        fixture.VerifyReadOnly();

        Task<Outcome<T>> SendAsync<T>(ICommand<T> command, RequestContext context) =>
            direct.Routes.SendAsync(command, new(context with { CorrelationId = Guid.NewGuid() }, Guid.NewGuid()), token);
    }

    /// <summary>Checks prepared policy from an admitted alternate file and verifies its saved gain revision.</summary>
    /// <remarks>2026-12-27: Bind the proven policy assertions to TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task DirectPlaybackPolicyPreservesRecordingAndAlbumWithVerifiedMedia()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedDirectAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var album = Key(21);
        var occurrence = new QueueEntry(Key(209), Key(31), album);
        var direct = await fixture.AttachDirectAsync(store, token, [occurrence]);
        var library = direct.Catalog.Library;
        var alternate = Key(32);
        var trackEq = BuiltInPlaybackProfiles.All[2].ProfileId;
        var albumEq = BuiltInPlaybackProfiles.All[4].ProfileId;
        var crossfade = TimeSpan.FromSeconds(2);
        var expected = new DirectPlaybackPolicyContractTests.Expected(Path.Combine(direct.Root, "single.flac"), trackEq, albumEq, 6, crossfade);
        var details = Accepted(await direct.Routes.QueryAsync(new GetNativeTrackDetails(occurrence.TrackId, direct.Catalog.LocalCatalog),
            direct.Context, token));
        _ = Accepted(await SendAsync(new ConfirmTrackDetailsVersion(details.File.Identity, alternate,
            RecordingClassification.LivePerformance, details.Versions.Revision)));

        INativePlaybackPolicyStore options = store;
        var baseline = Accepted(await options.ReadPolicyAsync(token));
        var prior = Accepted(await options.SavePolicyAsync(baseline, baseline with { LoudnessEnabled = true, TargetLufs = -22 }, token));
        _ = Accepted(await options.SaveTrackAsync(new(library, occurrence.TrackId, 0, IntegratedLufs: -11,
            EqProfileId: BuiltInPlaybackProfiles.All[6].ProfileId), token));
        _ = Accepted(await options.SaveTrackAsync(new(library, alternate, 0, -24, 2, prior.TargetRevision, crossfade.Ticks, trackEq), token));
        _ = Accepted(await options.SaveAlbumAsync(new(library, album, 0, albumEq), token));
        var current = Accepted(await options.SavePolicyAsync(prior, prior with { TargetLufs = -18 }, token));

        var play = new PlayRecordingVersion(direct.Session, occurrence.EntryId, alternate);
        var first = Accepted(await SendAsync(play));
        var (initialPath, initialPolicy) = Assert.Single(direct.Player.PreparedPolicies);
        var rebuilt = Accepted(await options.ReadTrackAsync(library, alternate, token));
        Assert.Equal(current.TargetRevision, rebuilt.GainTargetRevision);
        Assert.Equal(expected.Gain, rebuilt.GainOffsetDb);
        _ = Accepted(await options.SaveTrackAsync(rebuilt with { EqProfileId = null }, token));

        var second = Accepted(await SendAsync(play));
        Assert.Equal(2, direct.Player.PreparedPolicies.Count);
        var (finalPath, finalPolicy) = direct.Player.PreparedPolicies[1];
        DirectPlaybackPolicyContractTests.Verify(expected, new(initialPath, initialPolicy.EqualizerSource, initialPolicy.Equalizer?.ProfileId,
            initialPolicy.RequestedGainDb, initialPolicy.OutgoingCrossfadeOffset,
            finalPath, finalPolicy.EqualizerSource, finalPolicy.Equalizer?.ProfileId, finalPolicy.RequestedGainDb, finalPolicy.OutgoingCrossfadeOffset));
        Assert.Equal(occurrence.EntryId, first.ActiveQueueEntryId);
        Assert.Equal(occurrence.EntryId, second.ActiveQueueEntryId);
        Assert.Equal(alternate, second.Recording?.SelectedTrackId);
        Assert.Null(Accepted(await options.ReadTrackAsync(library, occurrence.TrackId, token)).GainOffsetDb);
        fixture.VerifyReadOnly();

        Task<Outcome<T>> SendAsync<T>(ICommand<T> command) =>
            direct.Routes.SendAsync(command, new(direct.Context with { CorrelationId = Guid.NewGuid() }, Guid.NewGuid()), token);
    }

    /// <summary>Reads the admitted Direct catalog and persists only its selected recording's local playback option.</summary>
    /// <remarks>2026-12-27: Bind the exact Direct owner and wrong-catalog rejection for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    /// <remarks>2026-12-27: Bind extended fields from the exact native catalog record even without a local file.</remarks>
    [Fact]
    public async Task DirectTrackDetailsUsesTheAdmittedNativeOwner()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new RetainedCatalogFixture();
        await fixture.SeedDirectAsync(token, trackDetailsTags: true);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        var direct = await fixture.AttachDirectAsync(store, token);
        var request = new GetNativeTrackDetails(Key(31), direct.Catalog.LocalCatalog);
        var before = Accepted(await direct.Routes.QueryAsync(request, direct.Context, token));
        Assert.Equal(direct.Catalog.Library, before.File.Identity.LibraryId);
        Assert.Equal(direct.Catalog.LocalCatalog, before.File.Identity.LocalCatalogId);
        Assert.Equal(Key(31), before.File.Identity.StableEntityId);
        Assert.NotEmpty(before.CatalogTags.Tags);
        Assert.Equal("Catalog composer", before.File.ExtendedCatalogTags?.GetValueOrDefault("composer"));
        Assert.Equal("Catalog comment", before.File.ExtendedCatalogTags?.GetValueOrDefault("comments"));
        Assert.Null(before.Embedded);

        var wrong = await direct.Routes.QueryAsync(request with { LocalCatalogId = Guid.NewGuid() }, direct.Context, token);
        Assert.Equal("track-details-owner-changed", Assert.IsType<Outcome<NativeTrackDetailsSnapshot>.Conflict>(wrong).Code);
        var profile = before.Profiles.First().ProfileId;
        var edit = new SaveNativeTrackDetails(before.File.Identity, before.CatalogTags.CatalogRevision, null, before.Options with { EqProfileId = profile });
        var saved = Accepted(await direct.Routes.SendAsync(edit, new(direct.Context, Guid.NewGuid()), token));
        Assert.Equal(TrackDetailsSaveDisposition.Unchanged, saved.NativeTags.Disposition);
        Assert.Equal(TrackDetailsSaveDisposition.Saved, saved.PlaybackOptions.Disposition);
        var after = Accepted(await direct.Routes.QueryAsync(request, direct.Context, token));
        Assert.Equal(profile, after.Options.EqProfileId);
        Assert.Equal(before.CatalogTags.CatalogRevision, after.CatalogTags.CatalogRevision);
        Assert.Equal(before.CatalogTags.Tags.OrderBy(pair => pair.Key), after.CatalogTags.Tags.OrderBy(pair => pair.Key));
        var alternate = Accepted(await direct.Routes.QueryAsync(new GetNativeTrackDetails(Key(32), direct.Catalog.LocalCatalog),
            direct.Context, token));
        Assert.Null(alternate.Options.EqProfileId);
        Assert.Equal("Other composer", alternate.File.ExtendedCatalogTags?.GetValueOrDefault("composer"));
        Assert.Null(alternate.File.ExtendedCatalogTags?.GetValueOrDefault("comments"));
        fixture.VerifyReadOnly();
    }

    /// <summary>Proves that opening Track Details makes no provider lookup.</summary>
    private sealed class PassiveTrackDetailsMetadata : IMetadataLookup
    {
        /// <inheritdoc />
        public Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token) =>
            throw new InvalidOperationException("Track Details opened a provider before the listener requested one.");
    }

    private static async Task VerifyOfflineAsync(AttachedCatalog local, RetainedCatalogFixture fixture, CancellationToken token)
    {
        var cached = await Browse(local.Routes, local.Context, CatalogCategory.Tracks, TrackOrder, token);
        var checks = Accepted(await local.Routes.QueryAsync(new GetTrackAvailability([Key(32), Key(31), Key(91)]), local.Context, token));
        Assert.Equal(TrackAvailability.Unknown, checks.Tracks[Key(91)]);
        var attempts = await PlayAsync(local, [32, 31, 91], token);
        PreservesOfflineBehavior(new(local.Catalog, [.. cached.Rows.Select(row => Number(row.Id))],
            [.. attempts.Where(result => result.Started).Select(result => result.Item)],
            [.. checks.Tracks.Where(result => result.Value == TrackAvailability.Pending).Select(result => Number(result.Key))],
            local.HostRequests(), local.PeerReads(), fixture.NativeWriteRequests, attempts, [.. local.Player.Dispatches]),
            Primary, 32, 31, fixture.PrimaryFile("single.flac"));
        fixture.VerifyReadOnly();
    }

    private static async Task<CatalogPage> Browse(IRequestDispatcher routes, RequestContext context, CatalogCategory category, CatalogSort sort,
        CancellationToken token, CatalogFilter? filter = null) =>
        Accepted(await routes.QueryAsync(new BrowseCatalog(category, filter ?? new(), sort), context, token));

    private static async Task<PlaybackRequest[]> PlayAsync(AttachedCatalog attached, int[] ids, CancellationToken token)
    {
        var attempts = new List<PlaybackRequest>();
        foreach (var id in ids)
        {
            var outcome = await attached.Routes.SendAsync(new PlayQueueEntry(attached.Session, Key(1000 + id)),
                new(attached.Context, Guid.NewGuid()), token);
            var started = outcome is Outcome<PlaybackState>.Success { Value.ActiveTrackId: { } active, Value.Status: TransportStatus.Playing } &&
                active == Key(id);
            var path = attached.Player.LocalPaths.GetValueOrDefault(Key(id));
            attempts.Add(new(id, path is null ? null : Path.GetRelativePath(attached.Root, path).Replace('\\', '/'), started));
        }
        return [.. attempts];
    }

    private static T Accepted<T>(Outcome<T> outcome)
    {
        Assert.True(outcome is Outcome<T>.Success, $"Expected the owning route to succeed, received {outcome}.");
        return ((Outcome<T>.Success)outcome).Value;
    }

    private static Guid Key(int value) => new(value, 0, 0, new byte[8]);
    private static int Number(Guid id) => BinaryPrimitives.ReadInt32LittleEndian(id.ToByteArray());

    private sealed record AttachedCatalog(IRequestDispatcher Routes, RequestContext Context, Guid Session, CatalogIdentity Catalog,
        string Root, PlayerWitness Player, Func<int> HostRequests, Func<int> PeerReads);

    /// <summary>Captures actual player dispatch at the terminal playback seam using the real scoped media resolver.</summary>
    private sealed class PlayerWitness(CatalogIdentity catalog, Func<Guid, CancellationToken, Task<string?>> resolve)
        : IPlaybackTransportTarget, IPlaybackPolicyFileTarget
    {
        private DeckState? current;
        internal List<PlayerDispatch> Dispatches { get; } = [];
        /// <summary>Counts calls that could change the actual deck, including rejected transport attempts.</summary>
        /// <remarks>2026-12-29: Witness transport isolation for TEST-PLAYBACKPROFILE-001#ac-mounted-direct-write-denial and ac-mounted-playback-reload-save.</remarks>
        internal int TransportCalls { get; private set; }
        internal List<(string Path, ResolvedNativePlaybackPolicy Policy)> PreparedPolicies { get; } = [];
        internal Dictionary<Guid, string> LocalPaths { get; } = [];

        public async Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid track, TimeSpan? position, TransportStatus status, CancellationToken token)
        {
            TransportCalls++;
            if (position is { } playFrom)
            {
                if (await resolve(track, token) is not { } path)
                    return new Outcome<DeckState>.Invalid([new("track-not-available")]);
                return await PrepareFileAsync(deck, track, path, playFrom, status, token);
            }
            else if (current is { } loaded && loaded.DeckId == deck && loaded.TrackId == track)
                current = loaded with { Status = status };
            return current is { } state ? new Outcome<DeckState>.Success(state) : new Outcome<DeckState>.Invalid([new("deck-not-loaded")]);
        }

        public Task<Outcome<DeckState>> PrepareFileAsync(DeckId deck, Guid track, string path, TimeSpan position,
            TransportStatus status, CancellationToken token)
        {
            TransportCalls++;
            token.ThrowIfCancellationRequested();
            LocalPaths[track] = path;
            Dispatches.Add(new(catalog, Number(track), path));
            current = new(deck, track, position, TimeSpan.FromSeconds(90), status, true, 1);
            return Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Success(current));
        }

        /// <inheritdoc />
        /// <remarks>2026-12-27: Observe the prepared native file and policy for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
        public Task<Outcome<DeckState>> PrepareFileWithPolicyAsync(DeckId deck, Guid track, string path, TimeSpan position,
            TransportStatus status, ResolvedNativePlaybackPolicy policy, CancellationToken token)
        {
            PreparedPolicies.Add((path, policy));
            return PrepareFileAsync(deck, track, path, position, status, token);
        }

        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid track, TimeSpan position, CancellationToken token)
        {
            TransportCalls++;
            return Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Invalid([new("seek-outside-fixture")]));
        }

        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid track, CancellationToken token) =>
            Task.FromResult<Outcome<DeckState>>(current is { } state ? new Outcome<DeckState>.Success(state) :
                new Outcome<DeckState>.Invalid([new("deck-not-loaded")]));
    }

    private sealed partial class RetainedCatalogFixture : IDisposable, INativeLibraryWorker
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-retained-native-library-");
        private readonly Dictionary<CatalogIdentity, NativeLibraryBinding> bindings = [];
        private RegisteredNativeReplicaBaselineJob? registered;
        private DirectNativeBaselineJob? direct;
        private NativeDesktopConfiguration? registeredConfiguration;
        private Dictionary<string, string> initialFiles = new(StringComparer.Ordinal);
        internal List<NativeWorkerOperation> NativeWriteOperations { get; } = [];
        internal string AppStore => Path.Combine(directory.FullName, "desktop.db");
        internal int NativeWriteRequests => NativeWriteOperations.Count;
        internal string PrimaryFile(string path) => Path.Combine(bindings[Primary].MusicRoot, path.Replace('/', Path.DirectorySeparatorChar));

        internal async Task SeedAsync(bool albumPlayable, CancellationToken token, bool seedPlaylists = true, (int Entry, int Track)[]? occurrences = null)
        {
            using (var store = LiteDbDesktopPlaylistStore.Open(AppStore, true))
            {
                await SeedOwnerAsync(store, Primary, "active",
                    PrimaryRecords(), token);
                await SeedOwnerAsync(store, Foreign, "foreign",
                    [Album(81, "At the other station", "Juniper"),
                    Track(91, 81, "other/single.flac", "Juniper", "Evening Arrival live", "Jazz", 1)], token);
            }
            if (seedPlaylists)
            {
                using var independent = new LiteDatabase(AppStore);
                var playlists = independent.GetCollection<BsonDocument>("catalog_playlists");
                playlists.Insert(Playlist(301, Primary.Library, "Driving", occurrences ?? DefaultOccurrences));
                playlists.Insert(Playlist(302, Foreign.Library, "Private", [(900, 91)]));
            }
            await MediaAsync(bindings[Primary].MusicRoot, "single.flac", [1, 4, 7], token);
            await MediaAsync(bindings[Foreign].MusicRoot, "other/single.flac", [2, 4, 8], token);
            if (albumPlayable)
                await MediaAsync(bindings[Primary].MusicRoot, "album/first.flac", [3, 6, 9], token);
            initialFiles = Fingerprints();
        }

        internal async Task SeedRegisteredAsync(CancellationToken token, (int Entry, int Track)[]? occurrences = null)
        {
            var privateStage = directory.CreateSubdirectory("registered-stage");
            var localMusic = directory.CreateSubdirectory("registered-music").FullName;
            var terms = new NativeReplicaEnrollmentTerms(1, Primary.Library, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Primary.Library, 1, true, true);
            var reviewed = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 3,
                NativeReplicaEnrollmentState.Active, DateTimeOffset.UtcNow.AddHours(1), true, true);
            var snapshot = Guid.NewGuid();
            var key = new NativeReplicaOperationKey(Primary.Library, terms.AgreementId, terms.OperatorInstanceId, snapshot);
            var locations = new NativeLibraryLocations(Path.Combine(privateStage.FullName, "beets.yaml"),
                NativeReplicaProvisioning.CatalogPath(privateStage.FullName, key, Primary.LocalCatalog), localMusic);
            await File.WriteAllTextAsync(locations.ConfigurationPath, JsonSerializer.Serialize(new
            {
                directory = localMusic, library = locations.CatalogPath, plugins = Array.Empty<string>()
            }), token);
            using var store = LiteDbDesktopPlaylistStore.Open(AppStore, true);
            await SeedOwnerAsync(store, Foreign, "foreign",
                [Album(81, "At the other station", "Juniper"),
                Track(91, 81, "other/single.flac", "Juniper", "Evening Arrival live", "Jazz", 1)], token);
            await MediaAsync(bindings[Foreign].MusicRoot, "other/single.flac", [2, 4, 8], token);
            var root = Accepted(await store.ApproveReceivingRootAsync(localMusic, token));
            var job = Accepted(await store.AdmitRegisteredNativeBaselineAsync(new(reviewed, Primary.LocalCatalog, root.Id), snapshot, token));
            registered = job;
            var records = PrimaryRecords();
            var listeners = new CatalogSnapshotRecord(7, new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, Key(301),
                new ReplicaPlaylist("Driving", 1, [.. (occurrences ?? DefaultOccurrences).Select(Occurrence)])));
            var manifest = new NativeReplicaBaselineManifest(1, key, terms.DesktopInstanceId, reviewed.AgreementRevision,
                reviewed.ScopeDigest, 42, records, [listeners]);
            var intent = new NativeReplicaProvisioningIntent(1, key, Primary.LocalCatalog, NativeReplicaBaselineProtocol.Digest(manifest),
                manifest.StartingCheckpoint, privateStage.FullName, locations, records);
            var approval = new NativeApprovedReplicaBaseline(intent, NativeReplicaProvisioning.ComputeDigest(intent));
            var wrote = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations, Baseline: approval), token);
            Assert.True(wrote.Status == NativeWorkerStatus.Success, wrote.Code);
            var independent = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ReadReplicaBaseline, locations, Baseline: approval), token);
            var readback = Assert.IsType<NativeReplicaBaselineReadback>(independent.Baseline);
            Assert.Equal(readback.CatalogSha256, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(locations.CatalogPath, token))));
            var inspected = Assert.IsType<NativeCatalogInspection>((await ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token)).Inspection);
            var published = Accepted(await store.PublishRegisteredNativeBaselineAsync(job, approval, manifest, readback,
                inspected.Capabilities.CapabilityDigest, token));
            Assert.Equal(snapshot, published.SnapshotId);
            var scope = (INativeLibraryBindingStore)store;
            bindings.Add(Primary, Assert.IsType<NativeLibraryBinding>(Accepted(await scope.ReadNativeLibraryBindingAsync(Primary.LocalCatalog, token))));

            await MediaAsync(localMusic, "single.flac", [1, 4, 7], token);
            await AdmitRegisteredMediaAsync(store, reviewed, snapshot, token);
            initialFiles = Fingerprints();
        }

        private static async Task AdmitRegisteredMediaAsync(LiteDbDesktopPlaylistStore store, NativeReplicaEnrollmentSnapshot reviewed,
            Guid snapshot, CancellationToken token)
        {
            var grant = Accepted(await store.ReadRegisteredNativeAudioGrantAsync(new(reviewed, snapshot, Primary.LocalCatalog), token));
            var scope = grant.Request.Scope;
            const string pendingPath = "album/first.flac";
            const string residentPath = "single.flac";
            var files = new[] { Describe(pendingPath, 31, [3, 6, 9]), Describe(residentPath, 32, [1, 4, 7]) };
            var manifest = new NativeReplicaMediaManifest(1, scope, files);
            var approved = new NativeApprovedReplicaMedia(manifest, NativeReplicaMedia.ComputeDigest(manifest));
            Accepted(await store.AdmitRegisteredNativeAudioAsync(grant, approved, token));
            var resident = files[1];
            var key = new NativeReplicaMediaFileKey(scope, approved.ApprovedManifestDigest, resident.FileId);
            var offset = Accepted(await store.ReadRegisteredNativeAudioCheckpointAsync(grant, key, resident, 1, token));
            var accepted = Accepted(await store.CommitRegisteredNativeAudioAsync(grant, resident, 1, offset,
                root => NativeReplicaMediaOwner.Preview(root, key, resident), token));
            Assert.Equal(NativeReplicaMediaStatus.Reused, accepted.Status);

            NativeReplicaMediaFile Describe(string path, int id, byte[] bytes) =>
                new(NativeReplicaMedia.FileId(scope, path), path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), [Key(id)]);
        }

        /// <summary>Seeds an admitted Direct baseline with optional exact-recording extended tag fixtures.</summary>
        /// <remarks>2026-12-27: Supply distinct catalog values for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
        /// <remarks>2026-12-29: Supply writable native audio for TEST-PLAYBACKPROFILE-001#ac-mounted-playback-reload-save.</remarks>
        internal async Task SeedDirectAsync(CancellationToken token, (int Entry, int Track)[]? occurrences = null, bool trackDetailsTags = false,
            bool revokeTagWrites = false, bool useWritableAudio = false)
        {
            using var targetSigning = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var sourceSigning = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var local = new DirectPeerPublicIdentity(Guid.NewGuid(), [.. targetSigning.ExportSubjectPublicKeyInfo()]);
            var source = new DirectPeerPublicIdentity(Guid.NewGuid(), [.. sourceSigning.ExportSubjectPublicKeyInfo()]);
            var both = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(Primary.Library, source.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
                DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory | DirectPeerRecordKinds.CompleteNativeReplicaV1, both, both);
            var offer = new DirectPeerProposalTranscript(Guid.NewGuid(), source, local, [.. Enumerable.Repeat((byte)11, 32)],
                [.. Enumerable.Repeat((byte)12, 32)], terms, DateTimeOffset.UtcNow.AddHours(1));
            var digest = DirectPeerAgreementProof.GetTermsDigest(offer);
            using var store = LiteDbDesktopPlaylistStore.Open(AppStore, true);
            await SeedOwnerAsync(store, Foreign, "foreign",
                [Album(81, "At the other station", "Juniper"),
                Track(91, 81, "other/single.flac", "Juniper", "Evening Arrival live", "Jazz", 1)], token);
            await MediaAsync(bindings[Foreign].MusicRoot, "other/single.flac", [2, 4, 8], token);
            var journal = new DirectPeerAgreementJournal(store, TimeProvider.System);
            Accepted(await journal.OpenAsync(offer, local, source, token));
            Accepted(await journal.RecordAsync(offer.ProposalId, source, Approve(source, sourceSigning), 1, token));
            var consent = Accepted(await journal.RecordAsync(offer.ProposalId, local, Approve(local, targetSigning), 2, token));
            Assert.True(consent.IsActive);
            Accepted(await ((IWriteUnitOfWork<IDirectPeerIdentityRepository>)store).ExecuteAsync(repository =>
            {
                repository.Add(new(local, "retained-offline-native-fixture", 1));
                return new Outcome<bool>.Success(true);
            }, token));

            var stage = directory.CreateSubdirectory("direct-stage");
            var music = directory.CreateSubdirectory("direct-music").FullName;
            var root = Accepted(await store.ApproveReceivingRootAsync(music, token));
            var publisher = new DirectNativeBaselinePublisher(store, this);
            var receiver = new DirectNativeBaselineWorkspace(store, publisher, stage.FullName);
            var snapshot = Guid.NewGuid();
            Accepted(await receiver.AdmitAsync(local, new(offer.ProposalId, consent.Revision, Primary.LocalCatalog,
                DirectPeerCatalogChoice.CreateSeparateCatalog, root.Id), snapshot, token));
            var job = Assert.Single(Accepted(await receiver.ReadPendingAsync(local, token)));
            direct = job;
            var key = new NativeReplicaOperationKey(Primary.Library, offer.ProposalId, source.InstanceId, snapshot);
            var locations = new NativeLibraryLocations(Path.Combine(stage.FullName, "beets.yaml"),
                NativeReplicaProvisioning.CatalogPath(stage.FullName, key, Primary.LocalCatalog), music);
            await File.WriteAllTextAsync(locations.ConfigurationPath, JsonSerializer.Serialize(new
            {
                directory = music, library = locations.CatalogPath, plugins = Array.Empty<string>()
            }), token);
            var records = PrimaryRecords();
            var realAudio = revokeTagWrites || useWritableAudio;
            var residentPath = realAudio ? "single.wav" : "single.flac";
            if (realAudio)
                records[2] = records[2] with { Record = records[2].Record with { RelativeAudioPath = residentPath, DurationSeconds = 2 } };
            var playlist = new CatalogSnapshotRecord(7, new(CatalogEntityKind.Playlist, CatalogEntityOperation.Upsert, Key(301),
                new ReplicaPlaylist("Driving", 1, [.. (occurrences ?? DefaultOccurrences).Select(Occurrence)])));
            if (trackDetailsTags)
            {
                records[1] = records[1] with { Record = records[1].Record with
                {
                    Fields = [new("composer", NativeFieldKind.Text, "Catalog composer"), new("comments", NativeFieldKind.Text, "Catalog comment")]
                } };
                records[2] = records[2] with { Record = records[2].Record with
                {
                    Fields = [new("composer", NativeFieldKind.Text, "Other composer")]
                } };
            }
            var manifest = new NativeReplicaBaselineManifest(1, key, local.InstanceId, consent.Revision, digest, 42, records, [playlist]);
            var intent = new NativeReplicaProvisioningIntent(1, key, Primary.LocalCatalog, NativeReplicaBaselineProtocol.Digest(manifest),
                manifest.StartingCheckpoint, stage.FullName, locations, records);
            var approval = new NativeApprovedReplicaBaseline(intent, NativeReplicaProvisioning.ComputeDigest(intent));
            var authority = new DirectNativeBaselineAuthority(local, source, consent.Revision, digest, Primary.LocalCatalog,
                stage.FullName, locations.ConfigurationPath, music);
            var published = Accepted(await publisher.PublishAsync(authority, approval, manifest, token));
            Assert.True(Accepted(await store.ConfirmDirectNativeBaselineReceivedAsync(job, published, token)));
            bindings.Add(Primary, Assert.IsType<NativeLibraryBinding>(Accepted(await ((INativeLibraryBindingStore)store)
                .ReadNativeLibraryBindingAsync(Primary.LocalCatalog, token))));
            byte[] residentBytes;
            if (realAudio)
            {
                var path = Path.Combine(music, residentPath);
                SoundFlowSeekIntegrationTests.WriteWave(path, frequency: 720);
                using (var tags = TagLib.File.Create(path))
                {
                    tags.Tag.Genres = ["Fixture embedded genre"];
                    tags.Save();
                }
                residentBytes = await File.ReadAllBytesAsync(path, token);
            }
            else
            {
                residentBytes = [1, 4, 7];
                await MediaAsync(music, residentPath, residentBytes, token);
            }

            var mediaScope = new NativeReplicaMediaScope(key, Primary.LocalCatalog, intent.SourceManifestDigest, approval.ApprovedIntentDigest);
            var request = new DirectNativeMediaRequest(digest, mediaScope);
            var absent = Describe("album/first.flac", 31, [3, 6, 9]);
            var resident = Describe(residentPath, 32, residentBytes);
            var media = new NativeReplicaMediaManifest(1, mediaScope, [absent, resident]);
            var offered = new NativeApprovedReplicaMedia(media, NativeReplicaMedia.ComputeDigest(media));
            Accepted(await store.AdmitDirectNativeMediaManifestAsync(request, offered, local, source, token));
            var fileRequest = new DirectNativeMediaFileRequest(request, offered.ApprovedManifestDigest, resident.FileId);
            var fileAdmission = Accepted(await store.ReadDirectNativeMediaFileAsync(fileRequest, local, source, token));
            var accepted = Accepted(await store.CommitDirectNativeMediaFileAsync(fileRequest, fileAdmission.Checkpoint, local, source,
                destination => NativeReplicaMediaOwner.Preview(destination, fileRequest.Key, resident), token));
            Assert.Equal(NativeReplicaMediaStatus.Reused, accepted.Status);
            if (revokeTagWrites)
            {
                var revoked = Accepted(await journal.RecordAsync(offer.ProposalId, local,
                    Approve(local, targetSigning, DirectPeerProofKind.Revoke), consent.Revision, token));
                Assert.False(revoked.IsActive);
            }
            NativeWriteOperations.Clear();
            initialFiles = Fingerprints();

            DirectPeerSignedProof Approve(DirectPeerPublicIdentity peer, ECDsa signer, DirectPeerProofKind decision = DirectPeerProofKind.Approve) =>
                new(peer.InstanceId, decision, digest, [.. signer.SignData(
                    DirectPeerAgreementProof.EncodeProof(digest, peer.InstanceId, decision),
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)]);

            NativeReplicaMediaFile Describe(string path, int id, byte[] bytes) =>
                new(NativeReplicaMedia.FileId(mediaScope, path), path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), [Key(id)]);
        }

        private async Task SeedOwnerAsync(INativeLibraryBindingStore store, CatalogIdentity scope, string name,
            NativeReplicaBaselineEntry[] records, CancellationToken token)
        {
            var owner = directory.CreateSubdirectory(name);
            var root = owner.CreateSubdirectory("music").FullName;
            var key = new NativeReplicaOperationKey(scope.Library, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var locations = new NativeLibraryLocations(Path.Combine(owner.FullName, "beets.yaml"),
                NativeReplicaProvisioning.CatalogPath(owner.FullName, key, scope.LocalCatalog), root);
            await File.WriteAllTextAsync(locations.ConfigurationPath, JsonSerializer.Serialize(new
            {
                directory = root, library = locations.CatalogPath, plugins = Array.Empty<string>()
            }), token);
            var intent = new NativeReplicaProvisioningIntent(1, key, scope.LocalCatalog, new string('A', 64), 0, owner.FullName, locations, records);
            var provisioned = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations,
                Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token);
            Assert.True(provisioned.Status == NativeWorkerStatus.Success, provisioned.Code);
            var baseline = Assert.IsType<NativeReplicaBaselineReadback>(provisioned.Baseline);
            var read = await ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token);
            var inspected = Assert.IsType<NativeCatalogInspection>(read.Inspection);
            var binding = Accepted(await store.SaveNativeLibraryBindingAsync(new(scope.LocalCatalog, scope.Library, scope.LocalCatalog,
                locations.ConfigurationPath, locations.CatalogPath, locations.MusicRoot, inspected.Capabilities.CapabilityDigest, null, 0), 0, token));
            var updates = baseline.Records.Select(item => new NativeEntityKeyUpdate(new(scope.Library, item.Kind, item.StableEntityId,
                scope.LocalCatalog, item.NativeKey, 1, item.IdentityDigest), null)).ToImmutableArray();
            Assert.Equal(records.Select(item => item.StableEntityId).Order(), updates.Select(item => item.Mapping.StableEntityId).Order());
            _ = Accepted(await store.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision, updates, token));
            bindings.Add(scope, binding);
        }

        internal async Task<AttachedCatalog> AttachPrimaryAsync(LiteDbDesktopPlaylistStore store, bool offline, CancellationToken token)
        {
            var bindingsStore = (INativeLibraryBindingStore)store;
            var owner = Assert.IsType<NativeLibraryBinding>(Accepted(await bindingsStore.ReadNativeLibraryBindingAsync(Primary.LocalCatalog, token)));
            var opened = Accepted(await new NativeWorkspaceCatalog(bindingsStore, this).ReadAsync(owner, token, allowNewMappings: false));
            var reader = new LiteDbCatalogReader(store, owner.LibraryId, owner.MusicRoot, () => offline);
            reader.ActivateNativeCatalog(opened);
            return Attach(reader, owner, () => 0, () => 0);
        }

        internal async Task<AttachedCatalog> AttachRegisteredAsync(LiteDbDesktopPlaylistStore store, CancellationToken token)
        {
            var job = Assert.IsType<RegisteredNativeReplicaBaselineJob>(registered);
            var reader = new LiteDbCatalogReader(store, Primary.Library, job.MusicRoot, () => true);
            var config = new NativeDesktopConfiguration(new(store.StoreId, Primary.Library, store.StoreId, job.MusicRoot),
                store, this, reader, job.Enrollment.Terms.DesktopInstanceId);
            registeredConfiguration = config;
            var opened = Accepted(await config.OpenAsync(token));
            Assert.True(opened.Active);
            return Attach(reader, Assert.IsType<NativeLibraryBinding>(opened.Binding), () => 0, () => 0);
        }

        internal async Task<AttachedCatalog> AttachDirectAsync(LiteDbDesktopPlaylistStore store, CancellationToken token,
            ImmutableArray<QueueEntry>? entriesOverride = null)
        {
            var job = Assert.IsType<DirectNativeBaselineJob>(direct);
            var target = new DirectPeerCatalogTarget(job.AgreementId, job.LocalCatalogId);
            var catalog = Assert.IsType<SelectedDirectNativeCatalog>(Accepted(await store.ReadDirectNativeCatalogAsync(target, false, token)));
            Assert.False(catalog.IsSource);
            var views = new DirectNativeCatalogViews(store, this, registerTrackDetails: (builder, reader, commands) =>
            {
                builder.RegisterQuery<GetPreference, EffectivePreference>(new PlaybackPreferenceHandlers(catalog.Binding.LibraryId, store));
                new NativeTrackDetailsHandlers(reader, new NativeTrackDetailsMediaReader(NullLogger.Instance),
                    store, store, new PassiveTrackDetailsMetadata(), commands).Register(builder);
                new TrackDetailsVersionHandlers(reader, store).Register(builder);
            });
            var view = Accepted(await views.OpenAsync(target, catalog, false, token));
            var shared = new DirectCatalogPlayback(store, view.Reader, job.MusicRoot, views);
            var player = new PlayerWitness(Primary, (_, _) => throw new InvalidOperationException("Replica playback used a private lookup."));
            var session = Guid.NewGuid();
            var entries = entriesOverride ?? new[] { 31, 32, 91 }.Select(id => new QueueEntry(Key(1000 + id), Key(id))).ToImmutableArray();
            var checkpoint = new PlaybackCheckpoint(session, 1, 1, entries, null, TimeSpan.Zero, false, RepeatMode.Off,
                new(new(Key(301), 1), "Driving") { DirectCatalog = target });
            Accepted(await store.SaveCheckpointAsync(checkpoint, 0, token));
            var playerRoutes = new PlaybackSessionHandlers(new(session, 0, new(0, [], false), PlaybackCapabilities.Transport, TransportStatus.Stopped),
                DeckId.A, player, store, sharedPlayback: shared).Register(new RequestDispatcher.Builder()).Build();
            var routes = new DirectPeerCatalogDispatcher(playerRoutes, store, job.Local.InstanceId, job.MusicRoot, views);
            return new(routes, new RequestContext(Guid.NewGuid(), job.Local.InstanceId) { DirectCatalog = target }, session,
                new(catalog.Binding.LibraryId, catalog.Binding.LocalCatalogId), job.MusicRoot, player, () => 0, () => 0);
        }

        private static AttachedCatalog Attach(LiteDbCatalogReader reader, NativeLibraryBinding owner, Func<int> host, Func<int> peer)
        {
            var scope = new CatalogIdentity(owner.LibraryId, owner.LocalCatalogId);
            var player = new PlayerWitness(scope, async (track, token) =>
            {
                var result = Accepted(await reader.ResolveTrackAsync(track, token));
                return result.Availability == TrackAvailability.Downloaded ? result.FullPath : null;
            });
            var session = Guid.NewGuid();
            var entries = new[] { 31, 32, 91 }.Select(id => new QueueEntry(Key(1000 + id), Key(id))).ToImmutableArray();
            var dispatcher = new PlaybackSessionHandlers(new(session, 0, new(0, entries, false), PlaybackCapabilities.Transport, TransportStatus.Stopped),
                    DeckId.A, player).Register(new RequestDispatcher.Builder())
                .RegisterQuery<BrowseCatalog, CatalogPage>(reader)
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(reader)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(reader)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(reader)
                .RegisterQuery<GetTrackAvailability, TrackAvailabilitySnapshot>(reader).Build();
            return new(dispatcher, new(Guid.NewGuid(), Guid.NewGuid()), session, scope, owner.MusicRoot, player, host, peer);
        }

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            if (request.Operation != NativeWorkerOperation.Inspect)
                NativeWriteOperations.Add(request.Operation);
            return NativeCatalogRemovalIntegrationTests.RunAsync(request, token);
        }

        internal void VerifyReadOnly()
        {
            Assert.Equal(0, NativeWriteRequests);
            Assert.Equal(initialFiles.OrderBy(item => item.Key, StringComparer.Ordinal),
                Fingerprints().OrderBy(item => item.Key, StringComparer.Ordinal));
        }

        private Dictionary<string, string> Fingerprints() => bindings.Values.SelectMany(owner =>
                new[] { owner.ConfigPath, owner.CatalogPath }.Concat(Directory.EnumerateFiles(owner.MusicRoot, "*", SearchOption.AllDirectories)))
            .ToDictionary(path => path, path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), StringComparer.Ordinal);

        private static async Task MediaAsync(string root, string path, byte[] bytes, CancellationToken token)
        {
            var filename = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
            await File.WriteAllBytesAsync(filename, bytes, token);
        }

        private static BsonDocument Playlist(int id, Guid library, string name, (int Entry, int Track)[] occurrences) => new()
        {
            ["_id"] = Key(id), ["LibraryId"] = library, ["SourceRevision"] = 1L, ["PlaylistRevision"] = 1L, ["Name"] = name,
            ["Entries"] = new BsonArray(occurrences.Select(row => new BsonDocument { ["EntryId"] = Key(row.Entry), ["TrackId"] = Key(row.Track) }))
        };

        private static NativeReplicaBaselineEntry Album(int id, string name, string artist) => new(Key(id), null,
            new(NativeEntityKind.Album, id, name, artist, name, artist, null, null, "", 0, 0, 0, 0, new string('A', 64), []));

        private static NativeReplicaBaselineEntry Track(int id, int? album, string path, string artist, string title, string genre, int number) =>
            new(Key(id), album is { } albumId ? Key(albumId) : null, new(NativeEntityKind.Item, id, title, artist,
                album is null ? "" : id == 91 ? "At the other station" : "At the station", album is null ? "" : artist,
                album, path, genre, 0, number, 1, 90, new string('B', 64), []));

        private static readonly (int Entry, int Track)[] DefaultOccurrences = [(201, 32), (204, 31), (209, 32)];

        private static PlaylistEntryData Occurrence((int Entry, int Track) item) => new(Key(item.Entry), Key(item.Track));

        private static NativeReplicaBaselineEntry[] PrimaryRecords() =>
            [Album(21, "At the station", "Cedar"), Track(31, 21, "album/first.flac", "Cedar", "First Arrival", "Rock", 1),
            Track(32, null, "single.flac", "Juniper", "Evening Arrival", "Jazz", 2)];

        public void Dispose()
        {
            registeredConfiguration?.Dispose();
            directory.Delete(recursive: true);
        }
    }
}
