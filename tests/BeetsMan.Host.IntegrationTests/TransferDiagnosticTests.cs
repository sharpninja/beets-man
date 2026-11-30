using System.Text.Json;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Verifies the source-backed recovery fields supplied to SCR55.</summary>
/// <remarks>2026-11-26: Cover the receiving folder and verified progress for FR-FILESYNC-001#ac-safety.</remarks>
public sealed class TransferDiagnosticTests
{
    internal const string Folder = "/storage/emulated/0/Music/Beets";
    internal static readonly DateTimeOffset Observation = new(2026, 11, 26, 16, 52, 0, TimeSpan.Zero);

    /// <summary>Runs the existing publication and retry scenario with actual HTTPS and persisted diagnostics.</summary>
    /// <remarks>2026-11-26: Bind the SCR55 contract through production for FR-FILESYNC-001#ac-safety.</remarks>
    [Fact]
    public async Task DesktopInspectsAndRetriesTheSamePublishedTransferOverHttps()
    {
        using var host = new PlaylistHttpsIntegrationTests();
        await host.VerifyTransferRecoveryAgainstHttpsAsync();
    }

    /// <summary>Checks that a failed observation and its retry retain the last verified file count and timestamp.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong folder", "registered receiving folder")]
    [InlineData("lost files", "verified file counts")]
    [InlineData("advanced time", "last successful observation time")]
    public async Task FailureAndRetryPreserveVerifiedReceiverDiagnostics(string fixture, string? rejection)
    {
        var before = JsonSerializer.SerializeToElement(new { ReceivingFolder = Folder }, JsonSerializerOptions.Web);
        var failed = Snapshot(fixture == "wrong folder" ? "/tmp/elsewhere" : Folder, fixture == "lost files" ? null : 1,
            fixture == "advanced time" ? Observation.AddSeconds(11) : Observation);
        var retry = Snapshot(Folder, 1, Observation);
        Task Check()
        {
            Verify(before, Folder, null, null, null);
            Verify(failed, Folder, 1, 2, Observation);
            Verify(retry, Folder, 1, 2, Observation);
            return Task.CompletedTask;
        }
        if (rejection is null)
            await Check();
        else
            Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);

        static JsonElement Snapshot(string folder, int? verified, DateTimeOffset observation) => JsonSerializer.SerializeToElement(new
        {
            ReceivingFolder = folder, FilesVerified = verified, TotalFiles = 2, LastVerifiedAt = observation
        }, JsonSerializerOptions.Web);
    }

    /// <summary>Checks the same optional wire fields from the independent fixture or the authenticated host.</summary>
    /// <remarks>2026-11-26: Treat older checkpoints without FR-FILESYNC-001#ac-safety observations as unknown.</remarks>
    internal static void Verify(JsonElement checkpoint, string folder, int? verified, int? total, DateTimeOffset? observed)
    {
        Assert.True(checkpoint.TryGetProperty("receivingFolder", out var actual) && actual.GetString() == folder,
            "The transfer must show the registered receiving folder.");
        Assert.True(ReadCount("filesVerified") == verified && ReadCount("totalFiles") == total,
            "The transfer must retain the verified file counts.");
        DateTimeOffset? actualTime = checkpoint.TryGetProperty("lastVerifiedAt", out var time) && time.ValueKind == JsonValueKind.String
            ? time.GetDateTimeOffset() : null;
        Assert.True(actualTime == observed, "The transfer must retain the last successful observation time.");
        Assert.False(checkpoint.TryGetProperty("receiverEndpoint", out _));
        Assert.False(checkpoint.TryGetProperty("syncthingDeviceId", out _));

        int? ReadCount(string field) => checkpoint.TryGetProperty(field, out var count) && count.ValueKind == JsonValueKind.Number
            ? count.GetInt32() : null;
    }
}
