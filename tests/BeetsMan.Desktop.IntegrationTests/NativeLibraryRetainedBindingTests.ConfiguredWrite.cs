using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native;
using LiteDB;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryRetainedBindingTests
{
    /// <summary>Runs the approved same-assertion configured-write case through CQRS and stock native beets.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config verifies ordinary and approved paths on the exact local and Registered owners.</remarks>
    [Theory]
    [InlineData(false, 31, 21, "main.yaml", "artist-rules.yaml", "music", "album", "copy")]
    [InlineData(true, 91, 81, "beets.yaml", "host-library.yaml", "host-music", "releases", "in place")]
    public async Task EffectiveBeetsConfigurationControlsWrites(bool registered, int item, int album, string main, string include,
        string music, string rule, string importMode)
    {
        const string title = "Reviewed native title";
        const string overrideRule = "approved/$track";
        var token = TestContext.Current.CancellationToken;
        var route = registered ? "registered-host" : "local";
        var expectedScope = registered ? Foreign : Primary;
        var defaultPath = $"{rule}/{item}.flac";
        var reviewedPath = $"approved/{item}.flac";
        var baseline = new EffectiveOptions([main, include], music, $"{rule}/{{track}}", importMode, "embedded");
        using var fixture = new ConfiguredWriteFixture();
        await fixture.SeedAsync(expectedScope, registered, item, album, main, include, music, rule, token);
        var appBefore = fixture.ReadAppRecords();
        Assert.True(appBefore.References.Length > 0);
        var configBefore = fixture.ConfigurationHashes();
        var privateBefore = fixture.PrivateHashes();
        var mediaBefore = fixture.MediaHashes();
        var dbBefore = ConfiguredWriteFixture.FileHash(fixture.Locations.CatalogPath);
        NativeItem initial;
        NativeItem reviewedItem;
        NativeItem ordinaryItem;
        EffectiveOptions observedSettings;
        ConfigurationReview displayed;
        NativeWrite reviewedWrite;
        NativeWrite ordinaryWrite;
        var activity = new List<string>();
        bool canceledWrite;
        bool prematureWrite;

        using (var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false))
        {
            var reader = new LiteDbCatalogReader(store, expectedScope.Library, fixture.Locations.MusicRoot, () => false);
            var profile = registered ? store.StoreId : expectedScope.LocalCatalog;
            using var configuration = new NativeDesktopConfiguration(new(profile, expectedScope.Library, store.StoreId, fixture.Locations.MusicRoot),
                store, fixture, reader, fixture.Origin);
            var active = Accepted(await configuration.OpenAsync(token));
            Assert.True(active.Active);
            Assert.False(active.RequiresMigration);
            Assert.Equal((1, 1), (active.ItemCount, active.AlbumCount));
            var activated = Assert.IsType<NativeLibraryBinding>(active.Binding);
            Assert.Equal((expectedScope.Library, expectedScope.LocalCatalog), (activated.LibraryId, activated.LocalCatalogId));
            var builder = new RequestDispatcher.Builder();
            configuration.Register(builder);
            var routes = builder.Build();
            var context = new RequestContext(Guid.NewGuid(), fixture.Origin);
            var owner = Assert.IsType<NativeLibraryBinding>(Accepted(await routes.QueryAsync(new GetNativeLibraryBinding(), context, token)));
            Assert.Equal((expectedScope.Library, expectedScope.LocalCatalog), (owner.LibraryId, owner.LocalCatalogId));
            Assert.Equal(fixture.Locations.CatalogPath, owner.CatalogPath);
            var native = await fixture.ReadSelectedItemAsync(token);
            initial = AsItem(native);
            Assert.False(File.Exists(Path.Combine(owner.MusicRoot, initial.RelativePath)));
            var read = Accepted(await routes.QueryAsync(new GetNativeLibraryEffectiveSettings(), context, token));
            observedSettings = EvidenceOptions(new([.. read.ConfigurationSources], read.MusicRoot, [.. read.PathRules], read.ImportMode, read.MetadataProvider));
            activity.Add("options-read");

            var canceled = Accepted(await routes.SendAsync(new PreviewNativeConfiguredItemWrite(Key(item), title, "cancel/$title"),
                new(context, Guid.NewGuid()), token));
            AssertPreview(canceled, native, "cancel/{title}");
            activity.Add("override-visible");
            Assert.True(Accepted(await routes.SendAsync(new CancelNativeConfiguredItemWrite(canceled.ReviewId), new(context, Guid.NewGuid()), token)));
            canceledWrite = await routes.SendAsync(new CommitNativeConfiguredItemWrite(Key(item), title, canceled.ReviewId),
                new(context, Guid.NewGuid()), token) is Outcome<NativeConfiguredItemWriteReceipt>.Success;

            var approved = Accepted(await routes.SendAsync(new PreviewNativeConfiguredItemWrite(Key(item), title, overrideRule),
                new(context, Guid.NewGuid()), token));
            AssertPreview(approved, native, "approved/{track}");
            Assert.Equal(reviewedPath, approved.Plan.Proposed.RelativeAudioPath);
            activity.Add("override-visible");
            prematureWrite = await routes.SendAsync(new CommitNativeConfiguredItemWrite(Key(item), title, approved.ReviewId),
                new(context, Guid.NewGuid()), token) is Outcome<NativeConfiguredItemWriteReceipt>.Success;
            var invalidApproval = await routes.SendAsync(new ApproveNativeConfiguredItemWrite(Guid.Empty), new(context, Guid.NewGuid()), token);
            Assert.False(invalidApproval is Outcome<bool>.Success { Value: true });
            Assert.Empty(fixture.Applies);
            Assert.Equal(dbBefore, ConfiguredWriteFixture.FileHash(fixture.Locations.CatalogPath));

            Assert.True(Accepted(await routes.SendAsync(new ApproveNativeConfiguredItemWrite(approved.ReviewId), new(context, Guid.NewGuid()), token)));
            activity.Add("approved");
            var committed = await routes.SendAsync(new CommitNativeConfiguredItemWrite(Key(item), title, approved.ReviewId),
                new(context, Guid.NewGuid()), token);
            if (committed is not Outcome<NativeConfiguredItemWriteReceipt>.Success && fixture.Applies.LastOrDefault()?.Approval is { } attempt)
                await fixture.ExplainReadbackAsync(attempt, token);
            var receipt = Accepted(committed);
            var reviewedEffect = await fixture.ReadDurableEffectAsync(receipt, position: 0, token);
            activity.Add("native-write");
            Assert.Equal(approved.ReviewId, receipt.Review.ReviewId);
            Assert.Equal(approved.Plan.Policy, receipt.Review.Plan.Policy);
            Assert.Equal(reviewedPath, reviewedEffect.Record.RelativeAudioPath);
            reviewedItem = AsItem(reviewedEffect.Record, reviewedEffect.Options);
            reviewedWrite = new(route, expectedScope, item, checked((int)receipt.Review.Binding.Revision), reviewedEffect.Options);
            displayed = new(approved.ReviewId, new(approved.Binding.LibraryId, approved.Binding.LocalCatalogId),
                checked((int)approved.Binding.Revision), EvidenceOptions(approved.Plan.EffectiveOptions));

            var ordinary = Accepted(await routes.SendAsync(new CommitNativeConfiguredItemWrite(Key(item), title),
                new(context, Guid.NewGuid()), token));
            Assert.Null(ordinary.Review.Plan.Policy.DefaultPathOverride);
            Assert.Equal(approved.Plan.Policy.ConfigurationDigest, ordinary.Review.Plan.Policy.ConfigurationDigest);
            var defaultEffect = await fixture.ReadDurableEffectAsync(ordinary, position: 1, token);
            Assert.Equal(defaultPath, defaultEffect.Record.RelativeAudioPath);
            ordinaryItem = AsItem(defaultEffect.Record, defaultEffect.Options);
            ordinaryWrite = new(route, expectedScope, item, checked((int)ordinary.Review.Binding.Revision), defaultEffect.Options);
            Assert.Equal(2, fixture.Applies.Length);
        }

        var appAfter = fixture.ReadAppRecords();
        UsesEffectiveOptions(new(observedSettings, expectedScope, [.. activity], [reviewedWrite], canceledWrite, prematureWrite,
                displayed, ordinaryWrite, initial, reviewedItem, ordinaryItem, appBefore.References, appAfter.References,
                appAfter.NativeRows),
            baseline, baseline with { PathRule = "approved/{track}" }, expectedScope, route, item, defaultPath, reviewedPath);
        Assert.Equal(configBefore, fixture.ConfigurationHashes());
        Assert.Equal(mediaBefore, fixture.MediaHashes());
        Assert.Equal(privateBefore, fixture.PrivateHashes());
        Assert.NotEqual(dbBefore, ConfiguredWriteFixture.FileHash(fixture.Locations.CatalogPath));

        void AssertPreview(NativeConfiguredItemWriteReview review, NativeEntityRecord before, string expectedRule)
        {
            Assert.Equal((expectedScope.Library, expectedScope.LocalCatalog), (review.Binding.LibraryId, review.Binding.LocalCatalogId));
            Assert.Equal(Key(item), review.StableItemId);
            Assert.Equal((before.NativeKey, before.IdentityDigest, before.Title, before.RelativeAudioPath),
                (review.Plan.Before.NativeKey, review.Plan.Before.IdentityDigest, review.Plan.Before.Title, review.Plan.Before.RelativeAudioPath));
            Assert.Equal(title, review.Plan.Proposed.Title);
            Assert.Equal(expectedRule, EvidenceOptions(review.Plan.EffectiveOptions).PathRule);
        }

        NativeItem AsItem(NativeEntityRecord native, EffectiveOptions? effective = null) =>
            new(item, native.AlbumNativeKey is not null ? album : null, Assert.IsType<string>(native.RelativeAudioPath),
                native.Artist, native.Title, native.Genre,
                effective is { } options ? new(options.PathRule, options.ImportMode, options.Provider) : null);
    }

    private static EffectiveOptions EvidenceOptions(NativeEffectiveOptions options)
    {
        var path = Assert.Single(options.PathRules, rule => rule.Name == "default").Expression
            .Replace("$track", "{track}", StringComparison.Ordinal).Replace("$title", "{title}", StringComparison.Ordinal);
        return new([.. options.IncludedConfigurationPaths.Select(path => Path.GetFileName(path))],
            Path.GetFileName(options.MusicRoot), path, options.ImportMode == "inplace" ? "in place" : options.ImportMode, options.MetadataProvider);
    }

    /// <summary>Builds independent stock catalogs and forwards every observed command to the real Desktop worker process.</summary>
    private sealed class ConfiguredWriteFixture : IDisposable, INativeLibraryWorker
    {
        private const string Drafts = "playlist_drafts";
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("beets-configured-write-binding-");
        private readonly List<NativeWorkerRequest> requests = [];
        private readonly NativeLibraryProcessClient worker = new(NativeCatalogRemovalIntegrationTests.CreateStockWorkerStartInfo);
        private NativeLibraryLocations? selected;
        private NativeLibraryLocations? independent;
        private string? included;
        private long physicalItem;
        private long physicalAlbum;
        internal string AppStore => Path.Combine(folder.FullName, "desktop.db");
        internal NativeLibraryLocations Locations => Assert.IsType<NativeLibraryLocations>(selected);
        internal Guid Origin { get; } = Guid.NewGuid();
        internal NativeWorkerRequest[] Applies => [.. requests.Where(request => request.Operation == NativeWorkerOperation.Apply)];

        internal async Task SeedAsync(CatalogIdentity owner, bool registered, int item, int album, string main, string include,
            string music, string rule, CancellationToken token)
        {
            var source = registered ? (Primary, 31, 21) : (Foreign, 91, 81);
            using (var store = LiteDbDesktopPlaylistStore.Open(AppStore, true))
            {
                independent = await SeedOwnerAsync(store, source.Item1, source.Item2, source.Item3, "other", "other.yaml",
                    "private-music", null, "private", registered: false, token);
                selected = await SeedOwnerAsync(store, owner, item, album, "selected", main, music, include, rule, registered, token);
            }

            using var database = new LiteDatabase(AppStore);
            database.GetCollection<BsonDocument>(Drafts).Insert(new BsonDocument
            {
                ["_id"] = Key(300),
                ["LibraryId"] = owner.Library,
                ["LocalCatalogId"] = owner.LocalCatalog,
                ["ProposedName"] = "Driving",
                ["DraftRevision"] = 1L,
                ["Entries"] = new BsonArray(new[] {
                    new BsonDocument { ["EntryId"] = Key(201), ["TrackId"] = Key(item), ["AlbumContextId"] = Key(album) },
                    new BsonDocument { ["EntryId"] = Key(204), ["TrackId"] = Key(item), ["AlbumContextId"] = Key(album) } })
            });
        }

        private async Task<NativeLibraryLocations> SeedOwnerAsync(LiteDbDesktopPlaylistStore store, CatalogIdentity identity, int item,
            int album, string name, string main, string music, string? include, string rule, bool registered, CancellationToken token)
        {
            var stage = folder.CreateSubdirectory(name);
            var root = stage.CreateSubdirectory(music).FullName;
            await File.WriteAllBytesAsync(Path.Combine(root, "private-unrelated.flac"), [3, 1, 4, 1], token);
            var operatorId = Guid.NewGuid();
            var key = new NativeReplicaOperationKey(identity.Library, Guid.NewGuid(), operatorId, Guid.NewGuid());
            var locations = new NativeLibraryLocations(Path.Combine(stage.FullName, main),
                NativeReplicaProvisioning.CatalogPath(stage.FullName, key, identity.LocalCatalog), root);
            var includePath = include is null ? null : Path.Combine(stage.FullName, include);
            if (includePath is not null)
            {
                included = includePath;
                await File.WriteAllTextAsync(includePath, JsonSerializer.Serialize(new
                {
                    paths = new { @default = $"{rule}/$track" }, import = new { copy = !registered, autotag = false }
                }), token);
            }
            await File.WriteAllTextAsync(locations.ConfigurationPath, JsonSerializer.Serialize(new
            {
                directory = root, library = locations.CatalogPath, plugins = Array.Empty<string>(),
                include = includePath is null ? Array.Empty<string>() : new[] { includePath },
                paths = new { @default = "defaults/$title" },
                import = new { copy = true, move = false, link = false, hardlink = false, reflink = false, autotag = true }
            }), token);

            var path = registered ? "other/single.flac" : "album/first.flac";
            NativeReplicaBaselineEntry[] entries =
            [
                new(Key(album), null, new(NativeEntityKind.Album, album, "Arrival", "Cedar", "Arrival", "Cedar",
                    null, null, "Rock", 2026, 0, 0, 0, new string('A', 64), [])),
                new(Key(item), Key(album), new(NativeEntityKind.Item, item, "First Arrival", "Cedar", "Arrival", "Cedar",
                    album, path, "Rock", 2026, item, 1, 90, new string('B', 64), []))
            ];
            RegisteredNativeReplicaBaselineJob? job = null;
            var manifestDigest = new string('A', 64);
            if (registered)
            {
                var terms = new NativeReplicaEnrollmentTerms(1, identity.Library, key.AgreementId, Origin, operatorId,
                    identity.Library, 1, true, true);
                var enrollment = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms),
                    3, NativeReplicaEnrollmentState.Active, DateTimeOffset.UtcNow.AddHours(1), true, true);
                var receiving = Accepted(await store.ApproveReceivingRootAsync(root, token));
                job = Accepted(await store.AdmitRegisteredNativeBaselineAsync(new(enrollment, identity.LocalCatalog, receiving.Id),
                    key.OperationId, token));
                var manifest = BaselineManifest(enrollment, key, entries);
                manifestDigest = NativeReplicaBaselineProtocol.Digest(manifest);
            }

            var intent = new NativeReplicaProvisioningIntent(1, key, identity.LocalCatalog, manifestDigest, 0, stage.FullName, locations, entries);
            var approved = new NativeApprovedReplicaBaseline(intent, NativeReplicaProvisioning.ComputeDigest(intent));
            var result = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations,
                Baseline: approved), token);
            Assert.True(result.Status == NativeWorkerStatus.Success, result.Code);
            var readback = Assert.IsType<NativeReplicaBaselineReadback>(result.Baseline);
            var independentRead = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, locations), token);
            Assert.True(independentRead.Status == NativeWorkerStatus.Success, independentRead.Code);
            var inspection = Assert.IsType<NativeCatalogInspection>(independentRead.Inspection);
            var bindings = (INativeLibraryBindingStore)store;
            if (job is { } native)
            {
                var manifest = BaselineManifest(native.Enrollment, key, entries);
                Assert.Equal(FileHash(locations.CatalogPath), readback.CatalogSha256);
                _ = Accepted(await store.PublishRegisteredNativeBaselineAsync(native, approved, manifest, readback,
                    inspection.Capabilities.CapabilityDigest, token));
            }
            else
            {
                var binding = Accepted(await bindings.SaveNativeLibraryBindingAsync(new(identity.LocalCatalog, identity.Library,
                    identity.LocalCatalog, locations.ConfigurationPath, locations.CatalogPath, root, inspection.Capabilities.CapabilityDigest,
                    null, 0), 0, token));
                var mappings = readback.Records.Select(record => new NativeEntityKeyUpdate(new(identity.Library, record.Kind,
                    record.StableEntityId, identity.LocalCatalog, record.NativeKey, 1, record.IdentityDigest), null));
                _ = Accepted(await bindings.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
                    [.. mappings], token));
            }
            if (includePath is not null)
            {
                physicalItem = Assert.Single(readback.Records, record => record.StableEntityId == Key(item)).NativeKey;
                physicalAlbum = Assert.Single(readback.Records, record => record.StableEntityId == Key(album)).NativeKey;
            }
            return locations;

            static NativeReplicaBaselineManifest BaselineManifest(NativeReplicaEnrollmentSnapshot enrollment, NativeReplicaOperationKey key,
                NativeReplicaBaselineEntry[] entries) => new(1, key, enrollment.Terms.DesktopInstanceId, enrollment.AgreementRevision,
                    enrollment.ScopeDigest, 0, entries, []);
        }

        internal async Task<NativeEntityRecord> ReadSelectedItemAsync(CancellationToken token)
        {
            var result = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, Locations), token);
            Assert.True(result.Status == NativeWorkerStatus.Success, result.Code);
            var catalog = Assert.IsType<NativeCatalogInspection>(result.Inspection);
            _ = Assert.Single(catalog.Albums, record => record.NativeKey == physicalAlbum);
            var owning = Assert.Single(catalog.Items, record => record.NativeKey == physicalItem);
            Assert.Equal(physicalAlbum, owning.AlbumNativeKey);
            return owning;
        }

        internal async Task ExplainReadbackAsync(NativeApprovedOperation approval, CancellationToken token)
        {
            var observed = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ReadOutcome, Locations, approval), token);
            if (observed.Mutation is not { Record: { } actual } || approval.Intent.Accepted is not { } expected)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"Worker readback {observed.Status} {observed.Code}");
                return;
            }
            var fields = expected.Fields.Select(field => field.Name).Union(actual.Fields.Select(field => field.Name), StringComparer.Ordinal);
            foreach (var name in fields)
            {
                var left = expected.Fields.FirstOrDefault(field => field.Name == name);
                var right = actual.Fields.FirstOrDefault(field => field.Name == name);
                if (left != right)
                    TestContext.Current.TestOutputHelper?.WriteLine($"Worker field {name} expected {left?.Kind} {left?.Value} observed {right?.Kind} {right?.Value}");
            }
            TestContext.Current.TestOutputHelper?.WriteLine($"Worker policy {observed.Mutation.Configuration == approval.Intent.Configuration}, " +
                $"identity {actual.IdentityDigest == expected.IdentityDigest}, plain values {actual with { Fields = expected.Fields } == expected}");
        }

        internal async Task<(NativeEntityRecord Record, EffectiveOptions Options)> ReadDurableEffectAsync(NativeConfiguredItemWriteReceipt receipt,
            int position, CancellationToken token)
        {
            var operation = Applies[position];
            var approval = Assert.IsType<NativeApprovedOperation>(operation.Approval);
            Assert.Equal(Locations, operation.Locations);
            Assert.Equal(receipt.Review.Plan.Policy, approval.Intent.Configuration);
            Assert.Equal(receipt.Review.StableItemId, approval.Intent.StableEntityId);
            Assert.Equal(NativeApprovalDigest.Compute(approval.Intent), approval.ApprovedIntentDigest);
            var recovered = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ReadOutcome, Locations, approval), token);
            Assert.True(recovered.Status == NativeWorkerStatus.Success, recovered.Code);
            var owning = Assert.IsType<NativeMutationReadback>(recovered.Mutation);
            var reported = Assert.IsType<NativeMutationReadback>(receipt.Readback);
            Assert.Equal(reported.OwningOperation, owning.OwningOperation);
            Assert.Equal(approval.Intent.Key, owning.OwningOperation);
            Assert.Equal(approval.ApprovedIntentDigest, owning.OwningApprovalDigest);
            Assert.Equal(reported.OwningApprovalDigest, owning.OwningApprovalDigest);
            Assert.Equal(reported.Configuration, owning.Configuration);
            var policy = Assert.IsType<NativeConfiguredItemPolicy>(owning.Configuration);
            Assert.Equal(approval.Intent.Configuration, policy);
            Assert.False(owning.WasRemoved);

            var durable = await ReadSelectedItemAsync(token);
            var attributed = Assert.IsType<NativeEntityRecord>(owning.Record);
            Assert.Equal(durable with { Fields = attributed.Fields }, attributed);
            Assert.Equal(durable.Fields, attributed.Fields);
            var reread = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.PreviewConfiguredItemWrite, Locations,
                ConfiguredItem: new(durable.NativeKey, durable.Title, policy.DefaultPathOverride, policy.ImportModeOverride)), token);
            Assert.True(reread.Status == NativeWorkerStatus.Success, reread.Code);
            var options = Assert.IsType<NativeConfiguredItemPlan>(reread.ConfiguredItem);
            Assert.Equal(policy, options.Policy);
            Assert.Equal(durable.RelativeAudioPath, options.Proposed.RelativeAudioPath);
            return (durable, EvidenceOptions(options.EffectiveOptions));
        }

        internal (string[] References, int NativeRows) ReadAppRecords()
        {
            using var database = new LiteDatabase(AppStore);
            var references = database.GetCollection<BsonDocument>(Drafts).FindAll().OrderBy(document => document["_id"].AsGuid)
                .SelectMany(document => document["Entries"].AsArray.Select(entry =>
                    $"{document["ProposedName"].AsString}/{entry["EntryId"].AsGuid}/{entry["TrackId"].AsGuid}/{entry["AlbumContextId"].AsGuid}"))
                .ToArray();
            var nativeRows = new[] { "catalog_tracks", "catalog_albums", "catalog_artists" }
                .Sum(name => database.GetCollection<BsonDocument>(name).Count());
            return (references, nativeRows);
        }

        internal string[] ConfigurationHashes() => [FileHash(Locations.ConfigurationPath), FileHash(Assert.IsType<string>(included))];
        internal string[] MediaHashes() => MediaHashes(Locations);
        internal string[] PrivateHashes()
        {
            var owner = Assert.IsType<NativeLibraryLocations>(independent);
            return [FileHash(owner.ConfigurationPath), FileHash(owner.CatalogPath), .. MediaHashes(owner)];
        }

        private static string[] MediaHashes(NativeLibraryLocations locations) =>
            [.. Directory.EnumerateFiles(locations.MusicRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                  .Select(path => $"{Path.GetRelativePath(locations.MusicRoot, path)}:{FileHash(path)}")];

        internal static string FileHash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            requests.Add(request);
            return worker.ExecuteAsync(request, token);
        }

        public void Dispose() => folder.Delete(recursive: true);
    }
}
