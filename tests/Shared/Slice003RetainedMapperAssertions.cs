using LiteDB;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks a scoped LiteDB document and the exact target identities resolved by its owning route.</summary>
internal static class Slice003RetainedMapperAssertions
{
    internal sealed record Edge(string Target, BsonValue Key);

    internal sealed record Witness(string Role, string Collection, BsonDocument Document, Edge[] Edges);

    /// <summary>Compares independently specified persisted values and relationship targets.</summary>
    /// <param name="expected">Role, collection, scoped BSON values and resolved target keys required by the fixture.</param>
    /// <param name="actual">Observations from the reopened database and owning readers.</param>
    internal static void Verify(Witness expected, Witness actual)
    {
        Assert.True(expected.Role == actual.Role && expected.Collection == actual.Collection, "exact mapper role and collection");
        Assert.True(SameValue(expected.Document["_id"], actual.Document["_id"]), "exact typed document key");
        foreach (var field in expected.Document.Keys.Where(field => field != "_id"))
        {
            Assert.True(actual.Document.ContainsKey(field) && SameValue(expected.Document[field], actual.Document[field]),
                "exact scoped BSON field: " + field);
        }
        Assert.True(expected.Edges.Length == actual.Edges.Length, "exact outbound target count");
        foreach (var edge in expected.Edges)
        {
            Assert.True(actual.Edges.Count(candidate => candidate.Target == edge.Target && SameValue(edge.Key, candidate.Key)) == 1,
                "exact outbound target: " + edge.Target);
        }
    }

    private static bool SameValue(BsonValue expected, BsonValue actual) => expected.Type == actual.Type && (expected.Type switch
    {
        BsonType.Document => expected.AsDocument.Keys.SequenceEqual(actual.AsDocument.Keys) &&
            expected.AsDocument.Keys.All(key => SameValue(expected.AsDocument[key], actual.AsDocument[key])),
        BsonType.Array => expected.AsArray.Count == actual.AsArray.Count && expected.AsArray.Zip(actual.AsArray).All(pair => SameValue(pair.First, pair.Second)),
        _ => expected.Equals(actual)
    });
}
