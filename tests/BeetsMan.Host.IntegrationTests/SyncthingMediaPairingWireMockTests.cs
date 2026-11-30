using System.Text.Json;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Checks the native folder membership write independently of the production HTTP adapter.</summary>
/// <remarks>2026-11-27: Cover the STB10 invitation regression in TEST-FILESYNC-001 for FR-FILESYNC-001#ac-mirror, ac-layouts and ac-safety.</remarks>
public sealed class SyncthingMediaPairingWireMockTests
{
    /// <summary>Rejects an explicit local member, a missing or wrong receiver, and changes to an unrelated participant.</summary>
    /// <remarks>2026-11-27: Prove explicit plain sharing overrides native folder defaults for FR-FILESYNC-001#ac-mirror and ac-layouts.</remarks>
    [Theory]
    [InlineData("create", null)]
    [InlineData("append", null)]
    [InlineData("explicit sender", "omit the implicit sender")]
    [InlineData("wrong receiver", "exact receiver and previous participants")]
    [InlineData("lost prior", "exact receiver and previous participants")]
    [InlineData("changed prior", "preserve the previous participant record")]
    [InlineData("inherits native default", "explicitly disable native encryption for the new receiver")]
    [InlineData("whitespace password", "explicitly disable native encryption for the new receiver")]
    public void FolderWritePreservesNativeMembership(string sample, string? failure)
    {
        var local = JsonSerializer.SerializeToElement(new { deviceID = "source" });
        var prior = JsonSerializer.SerializeToElement(new { deviceID = "existing", introducedBy = "retained", marker = 42 });
        var receiver = JsonSerializer.SerializeToElement(new { deviceID = "phone", encryptionPassword = "" });
        JsonElement[] priorPeers = sample is "create" or "explicit sender" or "wrong receiver" ? [] : [prior];
        JsonElement[] requested = sample switch
        {
            "create" or "lost prior" => [receiver],
            "explicit sender" => [local, receiver],
            "wrong receiver" => [JsonSerializer.SerializeToElement(new { deviceID = "other" })],
            "changed prior" => [JsonSerializer.SerializeToElement(new { deviceID = "existing" }), receiver],
            "inherits native default" => [prior, JsonSerializer.SerializeToElement(new { deviceID = "phone" })],
            "whitespace password" => [prior, JsonSerializer.SerializeToElement(new { deviceID = "phone", encryptionPassword = "\n        " })],
            _ => [prior, receiver]
        };
        if (failure is not null)
        {
            Assert.Contains(failure, Assert.ThrowsAny<XunitException>(Check).Message, StringComparison.Ordinal);
            return;
        }
        Check();

        void Check()
        {
            var readback = SyncthingFolderMembershipFixture.VerifyAndApply(JsonSerializer.SerializeToElement(requested), local, "phone", priorPeers);
            Assert.True(JsonElement.DeepEquals(local, readback[0]));
            Assert.Equal("phone", readback[^1].GetProperty("deviceID").GetString());
            if (sample == "append")
                Assert.True(JsonElement.DeepEquals(prior, readback[1]));
        }
    }
}

/// <summary>Emulates the sender identity restored by native Syncthing after a remote membership write.</summary>
/// <remarks>2026-11-27: Share the discriminating mock assertions with the production adapter case for TEST-FILESYNC-001.</remarks>
internal static class SyncthingFolderMembershipFixture
{
    /// <summary>Requires the exact remote membership and synthesizes the readback including the local sender.</summary>
    /// <remarks>2026-11-27: Distinguish omitted, nonempty and explicitly empty passwords under FR-FILESYNC-001#ac-safety.</remarks>
    internal static JsonElement[] VerifyAndApply(JsonElement payload, JsonElement sender, string receiver, IReadOnlyList<JsonElement> previous)
    {
        var requested = payload.EnumerateArray().ToArray();
        var ids = requested.Select(Id).ToArray();
        Assert.True(!ids.Contains(Id(sender), StringComparer.Ordinal), "A folder write must omit the implicit sender.");
        Assert.True(ids.Length == previous.Count + 1 && ids.ToHashSet(StringComparer.Ordinal).SetEquals(previous.Select(Id).Append(receiver)),
            "A folder write must retain the exact receiver and previous participants.");
        foreach (var member in previous)
            Assert.True(requested.Any(next => JsonElement.DeepEquals(member, next)), "A folder write must preserve the previous participant record.");
        var added = Assert.Single(requested, member => Id(member) == receiver);
        Assert.True(added.TryGetProperty("encryptionPassword", out var password) && password.ValueKind == JsonValueKind.String &&
            password.GetString() == string.Empty, "A folder write must explicitly disable native encryption for the new receiver.");
        return [sender, .. requested];

        static string? Id(JsonElement value) => value.GetProperty("deviceID").GetString();
    }
}
