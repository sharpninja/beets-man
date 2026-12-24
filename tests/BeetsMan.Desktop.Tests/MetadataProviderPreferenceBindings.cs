using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.MetadataProviderSelectionAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class MetadataProviderSelectionMockTests
{
    /// <summary>Verifies the metadata card's exact CQRS owner and effects independently of its responsive presentation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataPreferenceWritesOnlyTheRegisteredLocalKey(bool connected)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-metadata-preference-");
        var path = Path.Combine(folder.FullName, "settings.db");
        var catalog = new MetadataProviderCatalog([new ConfiguredTestProvider(new(AlbumAndTrack, "Configured provider", MetadataCapability.Album))]);
        var embedded = new RecordingEmbeddedReader("");
        var library = Guid.NewGuid();
        var remote = new ObservedSharedPreferenceHost();
        var context = new RequestContext(Guid.NewGuid(), ListenerId);
        const string source = MetadataProviderPreferences.Source;
        try
        {
            EffectivePreference appearance;
            EffectivePreference written;
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                var requests = Bind(store);
                var seedTheme = new SetLocalOverride(AppearancePreferences.Theme, new PreferenceValue.Text(SharedLibraryDefaults.Dark), 0);
                appearance = Success(await requests.SendAsync(seedTheme, OperationFor(ListenerId), token));
                if (connected)
                {
                    Success(await ((IDesktopPreferenceStore)store).CacheSharedPreferenceAsync(library, 27,
                        new(AppearancePreferences.Theme, SharedLibraryDefaults.RegistryVersion, null, null, SharedLibraryDefaults.FollowSystem), token));
                    appearance = Success(await requests.QueryAsync(new GetPreference(AppearancePreferences.Theme), context, token));
                }

                var original = await ReadChoiceAsync(requests, ListenerId, token);
                Assert.Equal(new PreferenceValue.Text(MusicBrainz), original.Value);
                Assert.Equal(PreferenceSource.BuiltIn, original.Source);
                Assert.Equal(0, original.Revision);
                Assert.Null(original.SharedDefault);
                Assert.False(original.CanEditShared);

                await VerifyDeniedPreferenceChangesAsync(requests, store, library, original.Revision, token);
                Assert.Equal(original, await ReadChoiceAsync(requests, ListenerId, token));

                var apply = new SetLocalOverride(source, new PreferenceValue.Text(AlbumAndTrack), original.Revision);
                written = Success(await requests.SendAsync(apply, OperationFor(ListenerId), token));
                Assert.Equal(new EffectivePreference(source, apply.Value, PreferenceSource.LocalOverride, 1, true, false), written);
                var stale = Assert.IsType<Outcome<EffectivePreference>.Conflict>(await requests.SendAsync(
                    apply with { Value = new PreferenceValue.Text(EmbeddedTags) }, OperationFor(ListenerId), token));
                Assert.Equal(new Outcome<EffectivePreference>.Conflict("stale-local-preferences", 1), stale);
                Assert.Equal(written, await ReadChoiceAsync(requests, ListenerId, token));
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
            var reopenedRequests = Bind(reopened);
            Assert.Equal(written, await ReadChoiceAsync(reopenedRequests, ListenerId, token));
            Assert.Equal(appearance, Success(await reopenedRequests.QueryAsync(new GetPreference(AppearancePreferences.Theme), context, token)));
            Assert.Empty(remote.Calls);
            Assert.Empty(embedded.Reads);
        }
        finally
        {
            folder.Delete(recursive: true);
        }

        RequestDispatcher Bind(LiteDbDesktopPlaylistStore store) => BindProvider(
            new PlaybackPreferenceHandlers(library, store, connected ? remote : null, catalog.CanSelect), ListenerId, catalog, embedded);
    }

    private static async Task VerifyDeniedPreferenceChangesAsync(RequestDispatcher requests, IDesktopPreferenceStore store,
        Guid library, long originalRevision, CancellationToken token)
    {
        const string source = MetadataProviderPreferences.Source;
        var unknown = new SetLocalOverride(source, new PreferenceValue.Text("unknown-configured-id"), originalRevision);
        Assert.IsType<Outcome<EffectivePreference>.Invalid>(await requests.SendAsync(unknown, OperationFor(ListenerId), token).ConfigureAwait(false));
        var unknownBatch = new SetLocalPreferences(MetadataProviderPreferences.Category,
            ImmutableDictionary<string, PreferenceValue>.Empty.Add(source, unknown.Value), originalRevision);
        Assert.IsType<Outcome<PreferenceCategorySnapshot>.Invalid>(await requests.SendAsync(unknownBatch, OperationFor(ListenerId), token).ConfigureAwait(false));
        var invalidShared = new SetSharedPreferences(MetadataProviderPreferences.Category,
            ImmutableDictionary<string, PreferenceValue>.Empty.Add(source, new PreferenceValue.Text(AlbumAndTrack)), 0);
        Assert.IsType<Outcome<PreferenceCategorySnapshot>.Invalid>(await requests.SendAsync(invalidShared, OperationFor(ListenerId), token).ConfigureAwait(false));
        Assert.IsType<Outcome<StoredPreferences>.Invalid>(await store.CacheSharedPreferenceAsync(library, 27,
            new(source, SharedLibraryDefaults.RegistryVersion, null, null, EmbeddedTags), token).ConfigureAwait(false));
    }

    /// <summary>Rejects foreign subjects and catalog scope before the provider can access data.</summary>
    [Fact]
    public async Task MetadataLookupRejectsForeignListenerAndCatalogBeforeLookup()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-metadata-lookup-scope-");
        try
        {
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "settings.db"), allowCreate: true);
            var requested = new List<MetadataProviderRequest>();
            var catalog = new MetadataProviderCatalog([
                new RecordingNetworkProvider(new ConfiguredTestProvider(new(MusicBrainz, "MusicBrainz", MetadataCapability.Track)), requested)
            ]);
            var embedded = new RecordingEmbeddedReader("");
            var routes = BindProvider(store, ListenerId, catalog, embedded);
            var lookup = new LookupMetadata(new(ListenerId, MetadataConsumer.TrackDetails, "native-recording-517"), new(TrackTitle: "Open Water"));
            var own = new RequestContext(Guid.NewGuid(), ListenerId);
            Assert.IsType<Outcome<MetadataLookupResult>.Invalid>(await routes.QueryAsync(
                lookup with { Subject = lookup.Subject with { ListenerId = OtherListenerId } }, own, token));
            Assert.IsType<Outcome<MetadataLookupResult>.Invalid>(await routes.QueryAsync(
                lookup, own with { OriginInstanceId = OtherListenerId }, token));
            Assert.IsType<Outcome<MetadataLookupResult>.Invalid>(await routes.QueryAsync(
                lookup, own with { DirectCatalog = new(Guid.NewGuid(), Guid.NewGuid()) }, token));
            Assert.Empty(requested);
            Assert.Empty(embedded.Reads);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private sealed class ObservedSharedPreferenceHost : ILibraryRecordHost
    {
        internal List<LibraryRecordIntent> Calls { get; } = [];

        public Task<Outcome<LibraryRecordReceipt>> PublishAsync(LibraryRecordIntent change, Guid operation, CancellationToken token)
        {
            Calls.Add(change);
            return Task.FromResult<Outcome<LibraryRecordReceipt>>(new Outcome<LibraryRecordReceipt>.DependencyFailure("unexpected-host-write", false));
        }
    }
}
