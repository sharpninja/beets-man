using LiteDB;
using Xunit;
using static BeetsMan.Testing.Slice003RetainedMapperAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class PlaylistHttpsIntegrationTests
{
    /// <summary>Checks the catalog cursor reaches the exact listening and shared default rows committed by the Host feed.</summary>
    private void VerifyRetainedRecordTargets(LiteDatabase database, Guid recipient, Guid favorite, Guid firstPlay, Guid secondPlay, Guid setting)
    {
        const string collection = "sync_checkpoints";
        var key = $"{library:N}/catalog";
        var cursor = Assert.IsType<BsonDocument>(database.GetCollection<BsonDocument>(collection).FindById(key));
        var listening = ResolveRecordedTargets("listening_records", "desktopListening");
        var shared = ResolveRecordedTargets("shared_preference_cache", "desktopSharedPreference");
        Verify(new("Desktop", collection, new BsonDocument
        {
            ["_id"] = key, ["LibraryId"] = library, ["OriginInstanceId"] = recipient, ["Feed"] = "catalog",
            ["AppliedRevision"] = 4L, ["SnapshotRequired"] = false
        }, [new("desktopListening", favorite), new("desktopListening", firstPlay), new("desktopListening", secondPlay), new("desktopSharedPreference", setting)]),
            new("Desktop", collection, cursor, [.. listening, .. shared]));

        IEnumerable<Edge> ResolveRecordedTargets(string table, string relation) =>
            database.GetCollection<BsonDocument>(table).FindAll()
                .Where(row => row["LibraryId"].Equals(cursor["LibraryId"]) && row["SourceRevision"].AsInt64 <= cursor["AppliedRevision"].AsInt64)
                .Select(row => new Edge(relation, row["_id"]));
    }
}
