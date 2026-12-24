using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.NativeLibraryManagementReadAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class NativeLibraryManagementReadMockTests
{
    /// <summary>Follows a configuration or runtime recovery to the exact native owner and reads its fresh outcome.</summary>
    [Theory]
    [InlineData("invalid", true)]
    [InlineData("invalid-include", true)]
    [InlineData("failed", true)]
    [InlineData("invalid", false)]
    [InlineData("failed", false)]
    public Task NativeInspectionRetriesExactSelectedOwner(string scenario, bool available) =>
        CheckSelectedOwnerAsync(scenario, available, null, null);

    [Theory]
    [InlineData("invalid", true, "echo-without-dispatch", RequiredRecoveryDispatch)]
    [InlineData("failed", true, "echo-without-dispatch", RequiredRecoveryDispatch)]
    [InlineData("failed", true, "dispatch-foreign-owner", RecoveryDispatchScope)]
    [InlineData("invalid", true, "dispatch-stale-revision", RecoveryDispatchScope)]
    [InlineData("invalid-include", true, "dispatch-original-configuration", RecoveryDispatchScope)]
    [InlineData("invalid", true, "dispatch-other-catalog", RecoveryDispatchScope)]
    [InlineData("failed", true, "dispatch-other-music-root", RecoveryDispatchScope)]
    [InlineData("failed", true, "dispatch-other-adapter", RecoveryDispatchScope)]
    [InlineData("invalid", true, "dispatch-apply", RecoveryDispatchScope)]
    [InlineData("failed", false, "display-ready-from-unavailable", RecoveryOwnerUnavailable)]
    [InlineData("failed", true, "display-stale-readback", FreshRecoveryReadback)]
    public Task NativeInspectionRetriesExactSelectedOwnerRejectsInvalidProof(
        string scenario, bool available, string defect, string rejection) =>
        CheckSelectedOwnerAsync(scenario, available, defect, rejection);

    private static async Task CheckSelectedOwnerAsync(string scenario, bool available, string? defect, string? rejection)
    {
        using var files = new ReadFixture(scenario, freshOwner: true);
        var wanted = new Inspection(Local, new(7, 3, 2, 1_455), [new(EntityKind.Item, "id", false),
            new(EntityKind.Item, "title", true), new(EntityKind.Album, "album", true), new(EntityKind.Album, "year", false)], null);
        var expected = ExpectedInspection(scenario, files, wanted);
        var worker = new RecoveryOwner(files, available);
        var port = new ScriptedCatalog(files, scenario, defect, worker);
        var chosenConfiguration = scenario == "failed" ? null : files.RepairedConfiguration;
        await CheckAsync(rejection, () => VerifyInspectionAsync(expected, port, files.Locations, chosenConfiguration, wanted,
            new(files.NativeAdapter, worker.Read), available ? NativeWorkerStatus.Success : NativeWorkerStatus.Unavailable));
    }

    private sealed record RecoveryData(int Items, int Albums, int Singletons, int Seconds, string[] NativeFields);

    /// <summary>Owns the request journal and decodes the selected native response separately from the recovery preview.</summary>
    private sealed class RecoveryOwner(ReadFixture files, bool available = true)
    {
        private readonly List<RecoveryReadback> calls = [];
        internal RecoveryReadback[] Read() => [.. calls];

        // The fault controls use this to model a plausible UI result that did not come from the observed dispatch.
        internal Inspection PlausibleDisplay => ReadNativeCatalog(Local, files.Locations.Catalog);

        internal Task<RecoveryReadback> ExecuteAsync(RecoveryDispatch dispatch)
        {
            var request = dispatch.Request;
            var scopeIsReadable = request.Operation == NativeWorkerOperation.Inspect && File.Exists(dispatch.Adapter) &&
                ConfiguresRequestedOwners(request.Locations);
            var result = available && scopeIsReadable
                ? new RecoveryReadback(dispatch, NativeWorkerStatus.Success, ReadNativeCatalog(dispatch.Owner, request.Locations.CatalogPath))
                : new RecoveryReadback(dispatch, NativeWorkerStatus.Unavailable, null);
            calls.Add(result);
            return Task.FromResult(result);
        }

        private static bool ConfiguresRequestedOwners(NativeLibraryLocations locations)
        {
            var lines = File.ReadAllLines(locations.ConfigurationPath);
            if (!lines.Contains($"library: {locations.CatalogPath}", StringComparer.Ordinal)) return false;
            if (lines.Contains($"directory: {locations.MusicRoot}", StringComparer.Ordinal)) return true;
            var include = lines.Single(line => line.StartsWith("include: ", StringComparison.Ordinal))["include: ".Length..];
            var includePath = Path.Combine(Path.GetDirectoryName(locations.ConfigurationPath)!, include);
            return File.Exists(includePath) && File.ReadAllLines(includePath).Contains($"directory: {locations.MusicRoot}", StringComparer.Ordinal);
        }

        private static Inspection ReadNativeCatalog(Owner owner, string catalog)
        {
            var data = JsonSerializer.Deserialize<RecoveryData>(File.ReadAllBytes(catalog))!;
            var capabilities = data.NativeFields.Select(field =>
            {
                var parts = field.Split(':');
                return new Field(parts[0] == "album" ? EntityKind.Album : EntityKind.Item, parts[1], parts[2] == "write");
            });
            return new(owner, new(data.Items, data.Albums, data.Singletons, data.Seconds), [.. capabilities], null);
        }
    }
}
