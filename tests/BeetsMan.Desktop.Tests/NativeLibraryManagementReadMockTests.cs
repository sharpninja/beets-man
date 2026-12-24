using BeetsMan.Host.Contracts.V1;
using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeLibraryManagementReadAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the approved native read assertions against independent provider data and negative controls.</summary>
/// <remarks>2026-12-12: Provides pre-production evidence for FR-NATIVELIBRARY-001#ac-native-query and ac-inspection, TR-NATIVELIBRARY-ARCH-001#ac-contract, and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
public sealed partial class NativeLibraryManagementReadMockTests
{
    private static readonly Owner Local = new(Guid.Parse("ebf216c9-4a73-4689-aca6-253b33557a50"),
        Guid.Parse("e6fbe8d4-1596-4fd5-a8cb-e46fc48cb47e"), 17);
    private static readonly Owner Foreign = Local with { Catalog = Guid.Parse("e412054f-58e8-424f-8e25-0e9e855004c6") };

    /// <summary>Exercises native keyword, field, range, exclusion, combination, sort, and selection behavior.</summary>
    [Theory]
    [InlineData("keyword", null)]
    [InlineData("field", null)]
    [InlineData("range", null)]
    [InlineData("exclusion", null)]
    [InlineData("combination", null)]
    [InlineData("album", null)]
    [InlineData("album-keyword", null)]
    [InlineData("album-field", null)]
    [InlineData("album-range", null)]
    [InlineData("album-exclusion", null)]
    [InlineData("album-combination", null)]
    [InlineData("empty", null)]
    [InlineData("album", "drop-album-member")]
    [InlineData("keyword", "drop-filtered-item")]
    [InlineData("combination", "reverse-sort")]
    [InlineData("album", "foreign-selection")]
    [InlineData("field", "stale-selection")]
    [InlineData("range", "replace-terms")]
    [InlineData("album", "wrong-entity-kind")]
    [InlineData("exclusion", "write-on-read")]
    [InlineData("keyword", "write-config-on-read")]
    [InlineData("field", "write-include-on-read")]
    [InlineData("range", "write-media-on-read")]
    [InlineData("album", "remove-media-on-read")]
    [InlineData("empty", "add-media-on-read")]
    [InlineData("album-field", "write-sidecar-on-read")]
    public async Task NativeQueriesMatchBeets(string scenario, string? defect)
    {
        QueryCase expected = scenario switch
        {
            "keyword" => new(new(Local, EntityKind.Item, ["Arrival", "id+"]), [101, 201, 401], [101, 201, 401]),
            "field" => new(new(Local, EntityKind.Item, ["artist:Cedar", "title+"]), [101, 102, 401], [101, 102, 401]),
            "range" => new(new(Local, EntityKind.Item, ["year:2020..2021", "year-", "title+"]), [101, 102, 401], [101, 102, 401]),
            "exclusion" => new(new(Local, EntityKind.Item, ["^genre:Jazz", "year+", "title+"]), [301, 401, 101, 102], [301, 401, 101, 102]),
            "combination" => new(new(Local, EntityKind.Item, ["Arrival", "artist:Cedar", ",", "genre:Jazz", "year-", "title+"]),
                [201, 202, 101, 401], [201, 202, 101, 401]),
            "album" => new(new(Local, EntityKind.Album, ["title:Arrival", "year-", "album+"]), [20, 10], [201, 202, 101, 102]),
            "album-keyword" => new(new(Local, EntityKind.Album, ["Passage", "year-", "album+"]), [20, 10], [201, 202, 101, 102]),
            "album-field" => new(new(Local, EntityKind.Album, ["albumartist:Juniper", "year+"]), [20], [201, 202]),
            "album-range" => new(new(Local, EntityKind.Album, ["year:2019..2021", "year+"]), [30, 10], [301, 101, 102]),
            "album-exclusion" => new(new(Local, EntityKind.Album, ["^genre:Jazz", "year+"]), [30, 10], [301, 101, 102]),
            "album-combination" => new(new(Local, EntityKind.Album, ["album:Passage", "^year:2023", ",", "albumartist:Birch", "year+", "album+"]),
                [30, 10], [301, 101, 102]),
            "empty" => new(new(Local, EntityKind.Item, ["title:=Never Recorded", "id+"]), [], []),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        using var files = new ReadFixture();
        var port = new ScriptedCatalog(files, "ready", defect);
        var rejection = defect switch
        {
            "drop-album-member" or "drop-filtered-item" => "all intended native items",
            "reverse-sort" => "result identities and order",
            "foreign-selection" or "stale-selection" => "exact scoped library",
            "replace-terms" or "wrong-entity-kind" => "every query term",
            "write-on-read" or "write-sidecar-on-read" => CatalogUnchanged,
            "write-config-on-read" or "write-include-on-read" => ConfigurationUnchanged,
            "write-media-on-read" or "remove-media-on-read" or "add-media-on-read" => MediaUnchanged,
            _ => null
        };
        await CheckAsync(rejection, () => VerifyQueryAsync(expected, port, files.Locations));
    }

    /// <summary>Checks capability ownership and distinguishes configuration recovery from command failure.</summary>
    [Theory]
    [InlineData("ready", null)]
    [InlineData("invalid", null)]
    [InlineData("failed", null)]
    [InlineData("ready", "wrong-count")]
    [InlineData("ready", "wrong-field")]
    [InlineData("invalid", "wrong-action")]
    [InlineData("failed", "no-detail")]
    [InlineData("ready", "foreign-owner")]
    [InlineData("failed", "write-on-read")]
    [InlineData("invalid-include", null)]
    [InlineData("invalid", "generic-detail")]
    [InlineData("failed", "generic-detail")]
    [InlineData("invalid", "wrong-recovery-target")]
    [InlineData("invalid-include", "wrong-recovery-target")]
    [InlineData("failed", "wrong-recovery-target")]
    [InlineData("failed", "wrong-recovery-scope")]
    [InlineData("invalid", "wrong-recovery-request")]
    [InlineData("failed", "wrong-recovery-request")]
    [InlineData("invalid", "wrong-resource-proof")]
    [InlineData("failed", "wrong-resource-proof")]
    [InlineData("failed", "wrong-recovered-owner")]
    [InlineData("invalid", "write-during-recovery")]
    [InlineData("failed", "write-during-recovery")]
    [InlineData("invalid", "write-candidate-during-recovery")]
    [InlineData("ready", "write-config-on-read")]
    [InlineData("invalid-include", "write-include-on-read")]
    [InlineData("failed", "write-media-on-read")]
    public async Task NativeLibraryInspection(string scenario, string? defect)
    {
        using var files = new ReadFixture(scenario);
        var ready = new Inspection(Local, new(6, 3, 1, 1_265), [new(EntityKind.Item, "id", false),
            new(EntityKind.Item, "title", true), new(EntityKind.Album, "album", true)], null);
        var expected = ExpectedInspection(scenario, files, ready);
        var worker = new RecoveryOwner(files);
        var port = new ScriptedCatalog(files, scenario, defect, worker);
        var candidate = expected.Diagnostic?.Action == DiagnosticAction.ReviewConfiguration ? files.RepairedConfiguration : null;
        var rejection = defect switch
        {
            "wrong-count" or "wrong-field" => "Statistics and field capabilities",
            "wrong-action" => "distinct recovery actions",
            "no-detail" or "generic-detail" => ExplainAction,
            "foreign-owner" => "selected native catalog",
            "wrong-recovery-target" or "wrong-recovery-scope" => ExactRecoveryTarget,
            "wrong-recovery-request" => ExactRecoveryRequest,
            "wrong-resource-proof" or "wrong-recovered-owner" => PositiveRecoveryProof,
            "write-on-read" => CatalogUnchanged,
            "write-config-on-read" or "write-include-on-read" => ConfigurationUnchanged,
            "write-media-on-read" or "write-during-recovery" => MediaUnchanged,
            "write-candidate-during-recovery" => RecoveryResourceUnchanged,
            _ => null
        };
        await CheckAsync(rejection, () => VerifyInspectionAsync(expected, port, files.Locations, candidate, ready,
            new(files.NativeAdapter, worker.Read)));
    }

    private static Inspection ExpectedInspection(string scenario, ReadFixture files, Inspection ready) => scenario switch
    {
        "ready" => ready,
        "invalid" => Failures.Configuration(files, code: "native-effective-config-unavailable", subject: files.Locations.Configuration),
        "invalid-include" => Failures.Configuration(files, code: "native-config-include-unavailable", subject: files.MissingInclude),
        "failed" => new(Local, null, [], new("native-library-api-unavailable", DiagnosticAction.ReviewNativeOperation,
            "Retry inspection after checking the native beets installation.",
            new(Local, files.Locations.Catalog, files.Locations.Configuration, files.Locations.MusicRoot, files.NativeAdapter, NativeWorkerOperation.Inspect))),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    /// <summary>Uses the same assertion in both the positive and discriminating control paths.</summary>
    private static async Task CheckAsync(string? rejection, Func<Task> verify)
    {
        if (rejection is null)
            await verify();
        else
            Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(verify)).Message, StringComparison.Ordinal);
    }

    private static class Failures
    {
        internal static Inspection Configuration(ReadFixture files, string code, string subject) =>
            new(Local, null, [], new(code, DiagnosticAction.ReviewConfiguration, "Choose a valid configuration for the selected native library.",
                new(Local, files.Locations.Catalog, files.Locations.Configuration, files.Locations.MusicRoot, subject, NativeWorkerOperation.Inspect)));
    }

    /// <summary>Seeds separately observable regular files used by the mock provider and the independent readback.</summary>
    private sealed class ReadFixture : IDisposable
    {
        private readonly DirectoryInfo root;
        private readonly string media;

        internal ReadFixture(string scenario = "ready", bool freshOwner = false)
        {
            root = Directory.CreateTempSubdirectory("beets-native-read-proof-");
            var configDir = root.CreateSubdirectory("configuration").FullName;
            var catalogDir = root.CreateSubdirectory("catalog").FullName;
            var musicRoot = root.CreateSubdirectory("music").FullName;
            var library = Path.Combine(catalogDir, "library.db");
            var config = Path.Combine(configDir, "beets.yaml");
            var include = Path.Combine(configDir, "shared.yaml");
            MissingInclude = Path.Combine(configDir, "missing.yaml");
            media = Path.Combine(Directory.CreateDirectory(Path.Combine(musicRoot, "Cedar Passage")).FullName, "Arrival.flac");
            RepairedConfiguration = Path.Combine(configDir, "candidate.yaml");
            NativeAdapter = Path.Combine(root.CreateSubdirectory("runtime").FullName, "beets");
            OtherAdapter = Path.Combine(Path.GetDirectoryName(NativeAdapter)!, "beets-alternate");
            File.WriteAllBytes(library, JsonSerializer.SerializeToUtf8Bytes(new RecoveryData(freshOwner ? 7 : 6, 3, freshOwner ? 2 : 1,
                freshOwner ? 1455 : 1265, freshOwner ? ["item:id:read", "item:title:write", "album:album:write", "album:year:read"]
                    : ["item:id:read", "item:title:write", "album:album:write"])));
            File.WriteAllLines(config, [$"library: {library}", scenario == "invalid-include" ? "include: missing.yaml" : "include: shared.yaml"]);
            File.WriteAllText(include, $"directory: {musicRoot}");
            File.WriteAllText(media, "independently owned selected recording fixture");
            File.WriteAllText(Path.Combine(musicRoot, "Unrelated.flac"), "independently owned unrelated media fixture");
            File.WriteAllLines(RepairedConfiguration, [$"library: {library}", $"directory: {musicRoot}"]);
            File.WriteAllText(NativeAdapter, "independent beets adapter fixture");
            File.WriteAllText(OtherAdapter, "different beets adapter fixture");
            Locations = new(library, config, [include, MissingInclude], musicRoot);
        }

        internal NativeReadLocations Locations { get; }
        internal string MissingInclude { get; }
        internal string RepairedConfiguration { get; }
        internal string NativeAdapter { get; }
        internal string OtherAdapter { get; }

        internal void ApplyReadDefect(string? defect)
        {
            switch (defect)
            {
                case "write-on-read":
                    File.AppendAllText(Locations.Catalog, "unauthorized stock catalog edit");
                    break;
                case "write-sidecar-on-read":
                    File.WriteAllText(Locations.Catalog + "-wal", "unauthorized native write-ahead log");
                    break;
                case "write-config-on-read":
                    File.AppendAllText(Locations.Configuration, "unauthorized configuration edit");
                    break;
                case "write-include-on-read":
                    File.AppendAllText(Locations.IncludedConfigurations[0], "unauthorized include edit");
                    break;
                case "write-media-on-read":
                    File.AppendAllText(Path.Combine(Locations.MusicRoot, "Unrelated.flac"), "unauthorized change outside selection");
                    break;
                case "remove-media-on-read":
                    File.Delete(media);
                    break;
                case "add-media-on-read":
                    File.WriteAllText(Path.Combine(Locations.MusicRoot, "Unauthorized.flac"), "unauthorized addition during native query");
                    break;
            }
        }

        public void Dispose() => root.Delete(recursive: true);
    }

    /// <summary>Models a small native owner with distinct albums and one singleton, independently of production code.</summary>
    private sealed class ScriptedCatalog(ReadFixture files, string inspection, string? defect, RecoveryOwner? recoveryOwner = null) : INativeLibraryReadPort
    {
        private sealed record Item(int Id, int? Album, string Artist, string Title, string Genre, int Year, int Seconds);
        private sealed record Album(int Id, string Artist, string Title, string Genre, int Year);

        private readonly Album[] catalogAlbums =
        [
            new(10, "Cedar", "Cedar Passage", "Rock", 2021),
            new(20, "Juniper", "Juniper Passage", "Jazz", 2023),
            new(30, "Birch", "Birch Fields", "Folk", 2019)
        ];

        private readonly Item[] tracks =
        [
            new(102, 10, "Cedar", "Atlantic", "Rock", 2021, 200),
            new(202, 20, "Juniper", "Aurora", "Jazz", 2023, 240),
            new(401, null, "Cedar", "Night Arrival", "Folk", 2020, 180),
            new(101, 10, "Cedar", "Arrival", "Rock", 2021, 210),
            new(301, 30, "Birch", "Larch", "Folk", 2019, 215),
            new(201, 20, "Juniper", "Arrival", "Jazz", 2023, 220)
        ];

        public Task<QueryObservation> ReadAsync(Query request)
        {
            Assert.Equal(Local, request.Owner);
            var sent = defect switch
            {
                "replace-terms" => request with { Terms = ["year:2020..2021"] },
                "wrong-entity-kind" => request with { Kind = EntityKind.Item },
                _ => request
            };
            var results = sent.Kind == EntityKind.Item ? MatchItems(sent.Terms) : MatchAlbums(sent.Terms);
            var selected = sent.Kind == EntityKind.Item
                ? results
                : results.SelectMany(album => tracks.Where(item => item.Album == album).OrderBy(item => item.Id)).Select(item => item.Id).ToArray();
            var observed = new QueryObservation(sent, results, Local, selected);
            files.ApplyReadDefect(defect);
            return Task.FromResult(defect switch
            {
                "drop-album-member" or "drop-filtered-item" => observed with { SelectedItems = selected[..^1] },
                "reverse-sort" => observed with { Results = results.Reverse().ToArray() },
                "foreign-selection" => observed with { SelectionOwner = Foreign },
                "stale-selection" => observed with { SelectionOwner = Local with { Revision = 16 } },
                _ => observed
            });
        }

        private int[] MatchItems(string[] terms)
        {
            IEnumerable<Item> matching = terms switch
            {
                ["Arrival", "id+"] => tracks.Where(IsArrival).OrderBy(item => item.Id),
                ["artist:Cedar", "title+"] => tracks.Where(IsCedar).OrderBy(item => item.Title, StringComparer.Ordinal),
                ["year:2020..2021", "year-", "title+"] => tracks.Where(InYearRange).OrderByDescending(item => item.Year).ThenBy(item => item.Title, StringComparer.Ordinal),
                ["year:2020..2021"] => tracks.Where(InYearRange),
                ["^genre:Jazz", "year+", "title+"] => tracks.Where(item => !IsJazz(item)).OrderBy(item => item.Year).ThenBy(item => item.Title, StringComparer.Ordinal),
                ["Arrival", "artist:Cedar", ",", "genre:Jazz", "year-", "title+"] =>
                    tracks.Where(item => (IsArrival(item) && IsCedar(item)) || IsJazz(item)).OrderByDescending(item => item.Year).ThenBy(item => item.Title, StringComparer.Ordinal),
                ["title:Arrival", "year-", "album+"] => tracks.Where(IsArrival).OrderByDescending(item => item.Year),
                ["title:=Never Recorded", "id+"] => tracks.Where(item => string.Equals(item.Title, "Never Recorded", StringComparison.Ordinal)),
                _ => throw new InvalidOperationException("No stock-query interaction was scripted for this request.")
            };
            return matching.Select(item => item.Id).ToArray();
        }

        private int[] MatchAlbums(string[] terms)
        {
            IEnumerable<Album> matching = terms switch
            {
                ["title:Arrival", "year-", "album+"] => catalogAlbums.Where(album => tracks.Any(item => item.Album == album.Id && IsArrival(item)))
                    .OrderByDescending(album => album.Year).ThenBy(album => album.Title, StringComparer.Ordinal),
                ["Passage", "year-", "album+"] => catalogAlbums.Where(HasPassage).OrderByDescending(album => album.Year).ThenBy(album => album.Title, StringComparer.Ordinal),
                ["albumartist:Juniper", "year+"] => catalogAlbums.Where(album => string.Equals(album.Artist, "Juniper", StringComparison.Ordinal)).OrderBy(album => album.Year),
                ["year:2019..2021", "year+"] => catalogAlbums.Where(album => album.Year is >= 2019 and <= 2021).OrderBy(album => album.Year),
                ["^genre:Jazz", "year+"] => catalogAlbums.Where(album => !string.Equals(album.Genre, "Jazz", StringComparison.Ordinal)).OrderBy(album => album.Year),
                ["album:Passage", "^year:2023", ",", "albumartist:Birch", "year+", "album+"] =>
                    catalogAlbums.Where(album => (HasPassage(album) && album.Year != 2023) || string.Equals(album.Artist, "Birch", StringComparison.Ordinal))
                        .OrderBy(album => album.Year).ThenBy(album => album.Title, StringComparer.Ordinal),
                _ => throw new InvalidOperationException("No stock-album interaction was scripted for this request.")
            };
            return matching.Select(album => album.Id).ToArray();
        }

        public Task<Inspection> InspectAsync(Owner owner)
        {
            Assert.Equal(Local, owner);
            Inspection observed = inspection switch
            {
                "invalid" => ConfigurationIssue("native-effective-config-unavailable", files.Locations.Configuration),
                "invalid-include" when !File.Exists(files.MissingInclude) => ConfigurationIssue("native-config-include-unavailable", files.MissingInclude),
                "failed" => new(Local, null, [], new("native-library-api-unavailable", DiagnosticAction.ReviewNativeOperation,
                    "Check the installed beets runtime and retry inspection.", RequestScope(files.NativeAdapter))),
                _ => InspectAvailableOwner()
            };
            files.ApplyReadDefect(defect);
            return Task.FromResult(defect switch
            {
                "wrong-count" => observed with { Statistics = observed.Statistics! with { Singletons = 0 } },
                "wrong-field" => observed with { Fields = [observed.Fields[0] with { Writable = true }, .. observed.Fields[1..]] },
                "wrong-action" => observed with { Diagnostic = observed.Diagnostic! with { Action = DiagnosticAction.ReviewNativeOperation } },
                "no-detail" => observed with { Diagnostic = observed.Diagnostic! with { Detail = "" } },
                "generic-detail" => observed with { Diagnostic = observed.Diagnostic! with { Detail = "An error occurred." } },
                "wrong-recovery-target" => observed with { Diagnostic = observed.Diagnostic! with { Target = RequestScope(files.Locations.Catalog) } },
                "wrong-recovery-scope" => observed with { Diagnostic = observed.Diagnostic! with { Target = observed.Diagnostic!.Target with { Operation = NativeWorkerOperation.Apply } } },
                "foreign-owner" => observed with { Owner = Foreign },
                _ => observed
            });
        }

        public async Task<RecoveryObservation> PreviewRecoveryAsync(RecoveryInput input)
        {
            var reviewed = input.SelectedConfiguration ?? input.Target.Subject;
            var followed = defect == "wrong-recovery-request" ? input.Target with { Subject = files.Locations.Catalog } : input.Target;
            var resource = ObserveFile(defect == "wrong-resource-proof" ? files.Locations.Catalog : reviewed);
            var inspectedOwner = await RetrySelectedOwnerAsync(input);
            if (defect == "write-during-recovery")
                files.ApplyReadDefect("write-media-on-read");
            if (defect == "write-candidate-during-recovery")
                File.AppendAllText(reviewed, "unauthorized replacement configuration edit");
            return new(followed, input.SelectedConfiguration, resource, inspectedOwner);
        }

        private async Task<Inspection?> RetrySelectedOwnerAsync(RecoveryInput input)
        {
            var worker = recoveryOwner ?? throw new InvalidOperationException("The inspection fixture needs an independent recovery owner.");
            if (defect == "echo-without-dispatch") return worker.PlausibleDisplay;
            var settings = input.Target;
            var selected = input.SelectedConfiguration;
            if (defect == "dispatch-original-configuration") selected = settings.Configuration;
            var locations = new NativeLibraryLocations(selected ?? settings.Configuration, settings.Catalog, settings.MusicRoot);
            if (defect == "dispatch-other-catalog") locations = locations with { CatalogPath = settings.Catalog + ".different" };
            if (defect == "dispatch-other-music-root") locations = locations with { MusicRoot = settings.MusicRoot + "-different" };
            var actual = new RecoveryDispatch(defect switch
            {
                "dispatch-foreign-owner" => Foreign,
                "dispatch-stale-revision" => settings.Owner with { Revision = 16 },
                _ => settings.Owner
            },
                new(defect == "dispatch-apply" ? NativeWorkerOperation.Apply : settings.Operation, locations,
                    VerifyConfigurationRepair: selected is not null),
                defect == "dispatch-other-adapter" ? files.OtherAdapter : files.NativeAdapter);
            var reply = await worker.ExecuteAsync(actual);
            return defect switch
            {
                "dispatch-foreign-owner" or "dispatch-stale-revision" or "dispatch-original-configuration" or "dispatch-other-adapter" or "dispatch-apply" or
                    "dispatch-other-catalog" or "dispatch-other-music-root" or "display-ready-from-unavailable" => worker.PlausibleDisplay,
                "display-stale-readback" => InspectAvailableOwner(),
                "wrong-recovered-owner" when reply.Inspection is { } result => result with { Owner = Foreign },
                _ => reply.Inspection
            };
        }

        private Inspection ConfigurationIssue(string code, string subject) =>
            new(Local, null, [], new(code, DiagnosticAction.ReviewConfiguration, "Choose a valid configuration and preview it for this catalog.", RequestScope(subject)));

        private RecoveryTarget RequestScope(string subject) =>
            new(Local, files.Locations.Catalog, files.Locations.Configuration, files.Locations.MusicRoot, subject, NativeWorkerOperation.Inspect);

        private Inspection InspectAvailableOwner() => new(Local, new(tracks.Length, catalogAlbums.Length,
            tracks.Count(item => !item.Album.HasValue), tracks.Sum(item => item.Seconds)),
            [new(EntityKind.Item, "id", false), new(EntityKind.Item, "title", true), new(EntityKind.Album, "album", true)], null);

        private static bool HasPassage(Album album) => album.Title.Contains("Passage", StringComparison.Ordinal);
        private static bool IsArrival(Item item) => item.Title.Contains("Arrival", StringComparison.Ordinal);
        private static bool IsCedar(Item item) => string.Equals(item.Artist, "Cedar", StringComparison.Ordinal);
        private static bool IsJazz(Item item) => string.Equals(item.Genre, "Jazz", StringComparison.Ordinal);
        private static bool InYearRange(Item item) => item.Year is >= 2020 and <= 2021;
    }
}
