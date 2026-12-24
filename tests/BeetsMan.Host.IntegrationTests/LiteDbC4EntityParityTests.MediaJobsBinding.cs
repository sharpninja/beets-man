using System.Text.Json;
using System.Text.Json.Nodes;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using LiteDB;
using Xunit;
using static BeetsMan.Host.Testing.LiteDbMediaJobParityAssertions;
using static BeetsMan.Host.Testing.LiteDbMediaJobPublicationSemantics;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks exact model and generated inventory agreement and binds the rendered listener entity.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserve optical platform meaning in the rendered model.</remarks>
    private static (string Role, string Collection) ReadMediaJobInventory()
    {
        var proof = VerifyMediaJobModel(Read(Prefix + "Slice003Model"), Read(Prefix + "Slice003Inventory"));
        VerifyDescription(MediaJobShape, "C4 model and generated inventory");
        var rendered = ReadRenderedMediaJobDescription(Read(Prefix + "DesktopListenerView"));
        VerifyDescription(rendered, "rendered entity");
        Assert.Contains(MediaJobShape, rendered, StringComparison.Ordinal);
        return proof;
    }

    /// <summary>Reads the desktop owner's saved key, revision and nested C4 relationship independently after reopening.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-RECORDS-002 verify the owning media job mapping and native import reference.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MediaJobCollectionMatchesDocumentedBsonAndOptionalNativeOwner(bool withImport)
    {
        var (_, collection) = ReadMediaJobInventory();
        var token = TestContext.Current.CancellationToken;
        await VerifyReopenedMediaJobAsync(collection, withImport, transfer: null, token);
        await VerifyReopenedMediaJobAsync(collection, withImport,
            new("published/two.part", "linux:00000000:0000002A:00000000000000A1:00000000000000B2:000000C3"), token);
    }

    /// <summary>Reopens the exact Linux reservation locator and actual Windows temporary path with the same typed and BSON readers.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-RECORDS-002 preserve the native import owner and both optical publication meanings.</remarks>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task MediaJobCollectionReopensLogicalAndNamedReservations(bool withImport, bool linux)
    {
        var (_, collection) = ReadMediaJobInventory();
        var transfer = linux
            ? new TransferEvidence("published/.beetsman-publication-c52c69eb0f014b839008a7b0a813816b-11111111111111111111111111111111.part",
                "linux:00000000:0000002A:00000000000000A1:00000000000000B2:000000C3")
            : new TransferEvidence("published/.beetsman-publication-c52c69eb0f014b839008a7b0a813816b-22222222222222222222222222222222.part",
                "win:0000002A:00000000000000A1:00000000000000B2");
        await VerifyReopenedMediaJobAsync(collection, withImport, transfer, TestContext.Current.CancellationToken);
    }

    /// <summary>Reopens typed snapshots and verifies raw BSON through an independently opened reader.</summary>
    /// <remarks>2026-12-13: TEST-RECORDS-002 checks typed repository and raw BSON readback through different readers.</remarks>
    private static async Task VerifyReopenedMediaJobAsync(string collection, bool withImport, TransferEvidence? transfer,
        CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("beets-media-c4-");
        var path = Path.Combine(folder.FullName, "desktop.db");
        try
        {
            var expected = ReviewedMediaJob(withImport, transfer);
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                IMediaJobRepository repository = store;
                Assert.True(Assert.IsType<Outcome<bool>.Success>(await repository.AddAsync(expected with { Revision = 1 }, token)).Value);
                Assert.True(Assert.IsType<Outcome<bool>.Success>(await repository.AdvanceAsync(expected, 1, token)).Value);
            }

            if (transfer is null)
                SeedLegacySnapshotWithoutTransfer(path, collection);
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var result = await ((IMediaJobRepository)store).ReadAsync(MediaJobId, token);
                var persisted = Assert.IsType<MediaJob>(Assert.IsType<Outcome<MediaJob?>.Success>(result).Value);
                Assert.Equal((expected.JobId, expected.Revision, expected.ImportTarget), (persisted.JobId, persisted.Revision, persisted.ImportTarget));
                var pending = Assert.IsType<PendingMediaPublication>(persisted.PendingPublication);
                Assert.Equal("two.stage", pending.StagedPath);
                Assert.Equal(MediaPendingDigest, pending.Output.Sha256);
                Assert.Null(Assert.Single(persisted.StagedDiscFiles).DiscTransfer);
                if (transfer is null)
                    Assert.Null(pending.DiscTransfer);
                else
                {
                    var owned = Assert.IsType<DiscPublicationTransfer>(pending.DiscTransfer);
                    Assert.Equal((transfer.Path, transfer.BirthIdentity), (owned.Path, owned.BirthIdentity));
                }
            }

            using var observer = new LiteDatabase(new ConnectionString { Filename = path, ReadOnly = true });
            var records = observer.GetCollection<BsonDocument>(collection);
            var row = Assert.IsType<BsonDocument>(records.FindById(MediaJobId));
            Assert.Equal(1, records.Count());
            VerifyMediaJobBson(row, withImport, transfer);
            if (transfer is null)
            {
                using var snapshot = JsonDocument.Parse(row["Snapshot"].AsString);
                Assert.False(snapshot.RootElement.GetProperty("PendingPublication").TryGetProperty("DiscTransfer", out _));
                Assert.False(Assert.Single(snapshot.RootElement.GetProperty("StagedDiscFiles").EnumerateArray())
                    .TryGetProperty("DiscTransfer", out _));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Creates a real version-one legacy row that predates the optional transfer property.</summary>
    /// <remarks>2026-12-13: TEST-RECORDS-002 checks missing-property read compatibility without calling the current serializer to fabricate the legacy shape.</remarks>
    private static void SeedLegacySnapshotWithoutTransfer(string path, string collection)
    {
        using var database = new LiteDatabase(new ConnectionString { Filename = path });
        var records = database.GetCollection<BsonDocument>(collection);
        var row = Assert.IsType<BsonDocument>(records.FindById(MediaJobId));
        var snapshot = Assert.IsType<JsonObject>(JsonNode.Parse(row["Snapshot"].AsString));
        var pending = Assert.IsType<JsonObject>(snapshot["PendingPublication"]);
        var staged = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(snapshot["StagedDiscFiles"])));
        pending.Remove("DiscTransfer");
        staged.Remove("DiscTransfer");
        row["Snapshot"] = snapshot.ToJsonString();
        Assert.True(records.Update(row));
    }

    private static MediaJob ReviewedMediaJob(bool withImport, TransferEvidence? transfer)
    {
        var tags = new MediaTags("Track two", "Artist", "Release", "Album artist", 2);
        var published = new MediaPublishedFile("one.flac", MediaOutputDigest, tags with { Title = "Track one", TrackNumber = 1 });
        var staging = new PendingMediaPublication("two.stage", new("two.flac", MediaPendingDigest, tags));
        return new(MediaJobId, 2, MediaJobState.Running,
            new MediaRuntime("ffmpeg", "ffprobe", "fixture", new('C', 64), new('D', 64), [], []),
            new MediaEncoding("flac", false, "flac", null, null), null,
            new("drive0", new('E', 64), [new(1, published.Path, published.Tags), new(2, staging.Output.Path, tags)], new("musicbrainz", "release-1")),
            withImport ? new(MediaLibraryId, MediaCatalogId) : null, [published])
        {
            DiscPublicationApproved = true,
            PendingPublication = transfer is null ? staging : staging with { DiscTransfer = new(transfer.Path, transfer.BirthIdentity) },
            StagedDiscFiles = [staging]
        };
    }
}
