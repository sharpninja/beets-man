using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BeetsMan.Testing.MetadataProviderSelectionAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class MetadataProviderSelectionMockTests
{
    private const string TestDiscId = "123456789012345678901234567-";
    private const string DifferentDiscId = "000000000000000000000000000-";

    /// <summary>Binds the accepted source cases to the shared CQRS routes, opened LiteDB profiles, and real provider adapters.</summary>
    /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001 bind the persisted configured DiscId provider and its preview attribution.</remarks>
    [Theory]
    [InlineData("disc", "default")]
    [InlineData("album", "default")]
    [InlineData("track", "default")]
    [InlineData("disc", "configured")]
    [InlineData("album", "configured")]
    [InlineData("track", "configured")]
    [InlineData("disc", "embedded")]
    [InlineData("album", "embedded")]
    [InlineData("track", "embedded")]
    [InlineData("disc", "unsupported")]
    [InlineData("album", "unsupported")]
    [InlineData("track", "unsupported")]
    [InlineData("disc", "recover-once")]
    [InlineData("album", "recover-once")]
    [InlineData("track", "recover-once")]
    public async Task MetadataProviderIsExplicitBindsRealSelection(string workflow, string route)
    {
        var subject = GetSubject(workflow);
        var token = TestContext.Current.CancellationToken;
        var storage = Directory.CreateTempSubdirectory("beets-metadata-selection-");
        try
        {
            var media = Path.Combine(storage.FullName, "selected.wav");
            var unrelated = Path.Combine(storage.FullName, "unrelated.wav");
            WriteAudio(media, "Local Open Water");
            WriteAudio(unrelated, "Unrelated recording");
            File.SetLastWriteTimeUtc(media, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(unrelated, new DateTime(2000, 1, 2, 0, 0, 0, DateTimeKind.Utc));
            var original = ObserveFiles(media, unrelated);

            using var wire = new RecordingMusicBrainzWire(subject.Consumer);
            using var client = new HttpClient(wire);
            var observedRequests = new List<MetadataProviderRequest>();
            var embedded = new RecordingEmbeddedReader(media);
            var catalog = new MetadataProviderCatalog([
                new RecordingNetworkProvider(new MusicBrainzMetadataProvider(client, new("https://metadata.test"),
                    TimeProvider.System, NullLogger.Instance), observedRequests),
                new RecordingNetworkProvider(new ConfiguredTestProvider(new(AlbumAndTrack, "Configured album and track provider",
                    MetadataCapability.Album | MetadataCapability.Track)), observedRequests),
                new RecordingNetworkProvider(new ConfiguredTestProvider(new(DiscOnly, "Configured disc-only provider",
                    MetadataCapability.DiscId)), observedRequests)
            ]);

            var (first, providers, reopened, after, other, results) =
                await RunRealSelectionAsync(storage.FullName, media, subject, route, catalog, embedded, token);
            var actual = new Observation(first, providers, reopened, after, other, [.. results.Select(ProjectResult)],
                [.. observedRequests.Select(ProjectRequest)], [.. embedded.Reads.Select(ProjectSubject)],
                original.Zip(ObserveFiles(media, unrelated)).Count(pair => pair.First != pair.Second));
            Verify(Expected(subject, route), actual);
            if (subject.Consumer == Consumer.DiscIdentification && string.Equals(route, "configured", StringComparison.Ordinal))
                Assert.Equal(TestDiscId, Assert.Single(observedRequests).DiscId);
            Assert.Equal(observedRequests.Count(call => string.Equals(call.ProviderId, MusicBrainz, StringComparison.Ordinal)), wire.Count);
            if (subject.Consumer == Consumer.DiscIdentification && string.Equals(results[^1].Provider.Id, MusicBrainz, StringComparison.Ordinal))
            {
                var disc = Assert.Single(results[^1].Candidates);
                Assert.Equal(1, disc.MediumPosition);
                Assert.Equal("Compilation Album Artist", disc.AlbumArtist);
                Assert.Collection(disc.Tracks,
                    track => Assert.Equal(new MetadataTrackCandidate(1, "North Shore", "First Singer"), track),
                    track => Assert.Equal(new MetadataTrackCandidate(2, "South Shore", "Second Singer"), track));
            }
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private static async Task<(Preference First, Provider[] Providers, Preference Reopened, Preference After, Preference Other,
        List<MetadataLookupResult> Results)> RunRealSelectionAsync(string folder, string media, Subject subject, string route,
        MetadataProviderCatalog catalog, IMetadataEmbeddedReader embedded, CancellationToken token)
    {
        var firstDatabase = Path.Combine(folder, "profile-a.db");
        var secondDatabase = Path.Combine(folder, "profile-b.db");
        using (var owner = LiteDbDesktopPlaylistStore.Open(secondDatabase, allowCreate: true))
            await SetChoiceAsync(BindProvider(owner, OtherListenerId, catalog, embedded), OtherListenerId, AlbumAndTrack, token).ConfigureAwait(false);

        Preference first;
        using (var owner = LiteDbDesktopPlaylistStore.Open(firstDatabase, allowCreate: true))
        {
            var requests = BindProvider(owner, ListenerId, catalog, embedded);
            first = ProjectPreference(ListenerId, await ReadChoiceAsync(requests, ListenerId, token).ConfigureAwait(false));
            if (!string.Equals(route, "default", StringComparison.Ordinal))
                await SetChoiceAsync(requests, ListenerId, PreferenceFor(subject, route), token).ConfigureAwait(false);
        }

        var results = new List<MetadataLookupResult>();
        ImmutableArray<MetadataProviderDescriptor> providers;
        Preference reopened;
        using (var owner = LiteDbDesktopPlaylistStore.Open(firstDatabase, allowCreate: false))
        {
            var requests = BindProvider(owner, ListenerId, catalog, embedded);
            var context = new RequestContext(Guid.NewGuid(), ListenerId);
            reopened = ProjectPreference(ListenerId, await ReadChoiceAsync(requests, ListenerId, token).ConfigureAwait(false));
            providers = Success(await requests.QueryAsync(new GetMetadataProviders(), context, token).ConfigureAwait(false));
            var native = new MetadataLookupSubject(subject.Listener, (MetadataConsumer)subject.Consumer, subject.NativeIdentity);
            var facts = new MetadataLookupFacts(DiscId: TestDiscId, Album: "Open Water", Artist: "Original Artist",
                TrackTitle: "Open Water", EmbeddedFile: media);
            var query = new LookupMetadata(native, facts);
            results.Add(Success(await requests.QueryAsync(query, context, token).ConfigureAwait(false)));
            if (string.Equals(route, "recover-once", StringComparison.Ordinal))
                results.Add(Success(await requests.QueryAsync(query with { OneTimeProviderId = MusicBrainz }, context, token).ConfigureAwait(false)));
        }

        using var persisted = LiteDbDesktopPlaylistStore.Open(firstDatabase, allowCreate: false);
        using var isolated = LiteDbDesktopPlaylistStore.Open(secondDatabase, allowCreate: false);
        var after = ProjectPreference(ListenerId,
            await ReadChoiceAsync(BindProvider(persisted, ListenerId, catalog, embedded), ListenerId, token).ConfigureAwait(false));
        var other = ProjectPreference(OtherListenerId,
            await ReadChoiceAsync(BindProvider(isolated, OtherListenerId, catalog, embedded), OtherListenerId, token).ConfigureAwait(false));
        return (first, [.. providers.Select(provider => new Provider(provider.Id, provider.Label, (Capability)provider.Capabilities))],
            reopened, after, other, results);
    }

    private static RequestDispatcher BindProvider(LiteDbDesktopPlaylistStore store, Guid listener, MetadataProviderCatalog catalog,
        IMetadataEmbeddedReader embedded, Guid? library = null) =>
        BindProvider(new PlaybackPreferenceHandlers(library ?? Guid.NewGuid(), store, canSelectMetadataProvider: catalog.CanSelect),
            listener, catalog, embedded);

    private static RequestDispatcher BindProvider(PlaybackPreferenceHandlers preferences, Guid listener, MetadataProviderCatalog catalog,
        IMetadataEmbeddedReader embedded)
    {
        var builder = preferences.Register(new RequestDispatcher.Builder());
        new MetadataProviderHandlers(listener, preferences, catalog, embedded).Register(builder);
        return builder.Build(typeof(GetMetadataProviders), typeof(LookupMetadata), typeof(GetPreference), typeof(SetLocalOverride));
    }

    private static async Task<EffectivePreference> ReadChoiceAsync(RequestDispatcher requests, Guid listener, CancellationToken token) =>
        Success(await requests.QueryAsync(new GetPreference(MetadataProviderPreferences.Source), new(Guid.NewGuid(), listener), token).ConfigureAwait(false));

    private static async Task SetChoiceAsync(RequestDispatcher requests, Guid listener, string provider, CancellationToken token)
    {
        var current = await ReadChoiceAsync(requests, listener, token).ConfigureAwait(false);
        var written = Success(await requests.SendAsync(new SetLocalOverride(MetadataProviderPreferences.Source, new PreferenceValue.Text(provider),
            current.Revision), OperationFor(listener), token).ConfigureAwait(false));
        Assert.Equal(provider, Assert.IsType<PreferenceValue.Text>(written.Value).Value);
        Assert.Equal(PreferenceSource.LocalOverride, written.Source);
    }

    private static CommandContext OperationFor(Guid listener) => new(new(Guid.NewGuid(), listener), Guid.NewGuid());

    private static T Success<T>(Outcome<T> value) => Assert.IsType<Outcome<T>.Success>(value).Value;

    private static Preference ProjectPreference(Guid listener, EffectivePreference accepted) =>
        new(listener, Assert.IsType<PreferenceValue.Text>(accepted.Value).Value);

    private static Subject ProjectSubject(MetadataLookupSubject subject) =>
        new(subject.ListenerId, (Consumer)subject.Consumer, subject.NativeIdentity);

    private static Lookup ProjectRequest(MetadataProviderRequest request) =>
        new(ProjectSubject(request.Subject), request.ProviderId, (Capability)request.Required);

    private static Result ProjectResult(MetadataLookupResult result) => new(
        new(ProjectSubject(result.Subject), result.Provider.Id, (Capability)result.Required),
        result.Provider.Label, (Status)result.Status, result.Candidates.FirstOrDefault()?.Title,
        [.. result.Alternatives.Select(alternative => (Alternative)alternative)]);

    private static (string Hash, DateTime Modified)[] ObserveFiles(params string[] paths) =>
        [.. paths.Select(path => (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), File.GetLastWriteTimeUtc(path)))];

    private static void WriteAudio(string path, string title)
    {
        using (var output = new BinaryWriter(File.Open(path, FileMode.CreateNew)))
        {
            const int dataSize = 3200;
            output.Write("RIFF"u8);
            output.Write(36 + dataSize);
            output.Write("WAVEfmt "u8);
            output.Write(16);
            output.Write((short)1);
            output.Write((short)1);
            output.Write(16_000);
            output.Write(32_000);
            output.Write((short)2);
            output.Write((short)16);
            output.Write("data"u8);
            output.Write(dataSize);
            output.Write(new byte[dataSize]);
        }
        using var file = TagLib.File.Create(path);
        var tag = file.GetTag(TagLib.TagTypes.Id3v2, create: true);
        tag.Title = title;
        tag.Album = title;
        tag.Track = 1;
        tag.Performers = ["Local Artist"];
        file.Save();
    }

    private sealed class RecordingEmbeddedReader(string expectedMedia) : IMetadataEmbeddedReader
    {
        private readonly EmbeddedMetadataReader reader = new(NullLogger.Instance);

        internal List<MetadataLookupSubject> Reads { get; } = [];

        public Task<Outcome<ImmutableArray<MetadataCandidate>>> ReadAsync(MetadataLookupSubject subject, string path, CancellationToken token)
        {
            Assert.Equal(expectedMedia, path);
            Reads.Add(subject);
            return reader.ReadAsync(subject, path, token);
        }
    }

    private sealed class RecordingNetworkProvider(IMetadataNetworkProvider adapter, List<MetadataProviderRequest> requests) : IMetadataNetworkProvider
    {
        public MetadataProviderDescriptor Descriptor => adapter.Descriptor;

        public Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token)
        {
            requests.Add(request);
            return adapter.FindAsync(request, token);
        }
    }

    private sealed class ConfiguredTestProvider(MetadataProviderDescriptor descriptor) : IMetadataNetworkProvider
    {
        public MetadataProviderDescriptor Descriptor => descriptor;

        public Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token) =>
            Task.FromResult<Outcome<ImmutableArray<MetadataCandidate>>>(new Outcome<ImmutableArray<MetadataCandidate>>.Success(
                [new("configured-fixture-item", "Open Water")]));
    }

    private sealed class RecordingMusicBrainzWire(Consumer workflow) : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("metadata.test", uri.Host);
            Assert.NotEmpty(request.Headers.UserAgent);
            var query = Uri.UnescapeDataString(uri.Query);
            var payload = workflow switch
            {
                Consumer.DiscIdentification => Disc(uri),
                Consumer.GuidedImport => Search(uri, query, "release", "releases"),
                Consumer.TrackDetails => Search(uri, query, "recording", "recordings"),
                _ => throw new InvalidOperationException("Unexpected metadata lookup in the recorded wire.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            });
        }

        private static string Search(Uri uri, string query, string entity, string collection)
        {
            Assert.Equal($"/ws/2/{entity}", uri.AbsolutePath);
            Assert.Contains($"query={entity}:\"Open Water\" AND artist:\"Original Artist\"", query, StringComparison.Ordinal);
            return $$"""{"{{collection}}":[{"id":"c973b14b-6d70-4b6f-abe3-933271873e7a","title":"Open Water"}]}""";
        }

        /// <summary>Returns the exact matching medium after validating the production disc lookup request.</summary>
        /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001 reuse the independently tested request assertions.</remarks>
        private static string Disc(Uri uri)
        {
            MusicBrainzDiscRequestAssertions.Verify(uri, TestDiscId);
            return $$$"""
                {"id":"{{{TestDiscId}}}","releases":[{"id":"c973b14b-6d70-4b6f-abe3-933271873e7a","title":"Open Water",
                  "artist-credit":[{"name":"Compilation Album Artist"}],
                  "media":[
                   {"position":2,"discs":[{"id":"{{{DifferentDiscId}}}"}],"tracks":[{"position":1,"title":"Wrong Medium"}]},
                   {"position":1,"discs":[{"id":"{{{TestDiscId}}}"}],"tracks":[
                    {"position":1,"title":"North Shore","artist-credit":[{"name":"First Singer"}]},
                    {"position":2,"recording":{"title":"South Shore","artist-credit":[{"name":"Second Singer"}]}}
                   ]}
                  ]}]}
                """;
        }
    }
}
