using System.Diagnostics;
using System.Text.Json;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed class NativeCatalogRemovalIntegrationTests
{
    /// <summary>Exercises the installed beets Library API through the desktop's private worker entry point.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review and ac-durable-reconciliation require exact catalog removal and an independent audio decision.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "NativeDesktop")]
    public async Task StockWorkerRemovesOnlyTheApprovedItemAndRestoresWithIndependentIdentity(bool foreignOwner)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var fixture = Directory.CreateTempSubdirectory("beets-native-item-removal-");
        try
        {
            var root = fixture.CreateSubdirectory("music").FullName;
            var stage = fixture.CreateSubdirectory("catalog").FullName;
            var key = new NativeReplicaOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var local = Guid.NewGuid();
            var paths = new NativeLibraryLocations(Path.Combine(stage, "beets.yaml"), NativeReplicaProvisioning.CatalogPath(stage, key, local), root);
            await File.WriteAllTextAsync(paths.ConfigurationPath, JsonSerializer.Serialize(new
            {
                directory = root, library = paths.CatalogPath, plugins = Array.Empty<string>()
            }), token);
            byte[] targetBytes = [31, 32, 33, 34];
            byte[] privateBytes = [41, 42, 43];
            var targetPath = Path.Combine(root, "approved.flac");
            var privatePath = Path.Combine(root, "private.flac");
            await File.WriteAllBytesAsync(targetPath, targetBytes, token);
            await File.WriteAllBytesAsync(privatePath, privateBytes, token);
            var album = Guid.NewGuid();
            var target = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
            var seed = new NativeReplicaProvisioningIntent(1, key, local, new string('A', 64), 0, stage, paths,
            [
                new(album, null, new(NativeEntityKind.Album, 21, "Approved album", "Artist", "Approved album", "Artist",
                    null, null, "Rock", 2026, 0, 0, 0, new string('B', 64), [])),
                new(target, album, Track(31, 21, "Approved item", "approved.flac")),
                new(Guid.Parse("00000000-0000-0000-0000-000000000001"), null, Track(32, null, "Private item", "private.flac"))
            ]);
            var staged = await RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, paths,
                Baseline: new(seed, NativeReplicaProvisioning.ComputeDigest(seed))), token);
            Assert.True(staged.Status == NativeWorkerStatus.Success, staged.Code);
            var original = await RunAsync(new(NativeWorkerOperation.Inspect, paths), token);
            Assert.True(original.Status == NativeWorkerStatus.Success, original.Code);
            var before = Assert.Single(original.Inspection!.Items, item => item.Title == "Approved item");
            var removal = new NativeApplyIntent(1, key with { OperationId = Guid.NewGuid() }, local, NativeEntityKind.Item, target, before, null, null, 1);
            var approval = new NativeApprovedOperation(removal, NativeApprovalDigest.Compute(removal));

            var unapproved = await RunAsync(new(NativeWorkerOperation.Apply, paths, approval with { ApprovedIntentDigest = new string('F', 64) }), token);
            Assert.Equal(NativeWorkerStatus.Invalid, unapproved.Status);
            var stale = removal with { Before = before with { Genre = "Unreviewed value" } };
            Assert.Equal(NativeWorkerStatus.Stale, (await RunAsync(new(NativeWorkerOperation.Apply, paths,
                new(stale, NativeApprovalDigest.Compute(stale))), token)).Status);
            Assert.Equal(NativeWorkerStatus.Pending, (await RunAsync(new(NativeWorkerOperation.ReadOutcome, paths, approval), token)).Status);

            var applied = await RunAsync(new(NativeWorkerOperation.Apply, paths, approval), token);
            Assert.True(applied.Status == NativeWorkerStatus.Success, applied.Code);
            Assert.Equal(new NativeMutationReadback(before.NativeKey, NativeEntityKind.Item, null, true, removal.Key, approval.ApprovedIntentDigest),
                applied.Mutation);

            var replayed = await RunAsync(new(NativeWorkerOperation.ReadOutcome, paths, approval), token);
            Assert.Equal((NativeWorkerStatus.Conflict, "native-removal-readback-unattributed"), (replayed.Status, replayed.Code));
            Assert.Null(replayed.Mutation);
            var reopened = await RunAsync(new(NativeWorkerOperation.Inspect, paths), token);
            Assert.True(reopened.Status == NativeWorkerStatus.Success, reopened.Code);
            Assert.Equal("Approved album", Assert.Single(reopened.Inspection!.Albums).Title);
            Assert.Equal("Private item", Assert.Single(reopened.Inspection.Items).Title);

            var keepLocal = removal with
            {
                Key = key with { OperationId = Guid.NewGuid() },
                Before = null,
                Accepted = NativeMetadataReplicaValues.Translate(before, null, null, before.AlbumNativeKey, null),
                ExpectedNativeRevision = 2,
                Restoration = new NativeRestorationFence(before.NativeKey, before.IdentityDigest, 2)
            };
            var restoreApproval = new NativeApprovedOperation(keepLocal, NativeApprovalDigest.Compute(keepLocal));
            if (foreignOwner)
            {
                var competitor = keepLocal with
                {
                    Key = key with { OperationId = Guid.NewGuid() }, StableEntityId = Guid.NewGuid(),
                    Accepted = keepLocal.Accepted! with
                    {
                        Title = "Other owner", RelativeAudioPath = "unrelated-path.flac",
                        Fields = [.. keepLocal.Accepted!.Fields.Select(field => field.Name == "title" ? field with { Value = "Other owner" } : field)]
                    },
                    ExpectedNativeRevision = null, Restoration = null
                };
                var foreign = await RunAsync(new(NativeWorkerOperation.Apply, paths,
                    new(competitor, NativeApprovalDigest.Compute(competitor))), token);
                Assert.True(foreign.Status == NativeWorkerStatus.Success, foreign.Code);
                Assert.Equal(before.NativeKey, foreign.Mutation!.NativeKey);
                Assert.NotEqual(before.IdentityDigest, foreign.Mutation.Record!.IdentityDigest);
                var refused = await RunAsync(new(NativeWorkerOperation.Apply, paths, restoreApproval), token);
                Assert.Equal((NativeWorkerStatus.Conflict, "native-restoration-retired-key-reoccupied"), (refused.Status, refused.Code));
                var afterRefused = await RunAsync(new(NativeWorkerOperation.Inspect, paths), token);
                Assert.Equal("Other owner", Assert.Single(afterRefused.Inspection!.Items, item => item.NativeKey == before.NativeKey).Title);
                Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath, token));
                Assert.Equal(privateBytes, await File.ReadAllBytesAsync(privatePath, token));
                return;
            }
            var restored = await RunAsync(new(NativeWorkerOperation.Apply, paths, restoreApproval), token);
            Assert.True(restored.Status == NativeWorkerStatus.Success, restored.Code);
            var restoredItem = Assert.IsType<NativeEntityRecord>(restored.Mutation!.Record);
            Assert.Equal(before.NativeKey, restoredItem.NativeKey);
            Assert.NotEqual(before.IdentityDigest, restoredItem.IdentityDigest);
            Assert.Equal(before.AlbumNativeKey, restoredItem.AlbumNativeKey);
            Assert.True(NativeMetadataReplicaValues.SameEditableValues(before, restoredItem));
            var restoredProof = await RunAsync(new(NativeWorkerOperation.ReadOutcome, paths, restoreApproval), token);
            Assert.True(restoredProof.Status == NativeWorkerStatus.Success, restoredProof.Code);
            Assert.Equal(restoredItem.IdentityDigest, restoredProof.Mutation!.Record!.IdentityDigest);
            Assert.Equal(keepLocal.Key, restoredProof.Mutation.OwningOperation);
            Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath, token));
            Assert.Equal(privateBytes, await File.ReadAllBytesAsync(privatePath, token));
        }
        finally { fixture.Delete(recursive: true); }
    }

    private static NativeEntityRecord Track(long nativeKey, long? nativeAlbum, string title, string path) =>
        new(NativeEntityKind.Item, nativeKey, title, "Artist", nativeAlbum.HasValue ? "Approved album" : string.Empty,
            nativeAlbum.HasValue ? "Artist" : string.Empty, nativeAlbum, path, "Rock", 2026, 1, 1, 12, new string('B', 64), []);

    /// <summary>Starts the Desktop worker with the resolved dependencies of the integration build.</summary>
    /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001 uses the same worker entry point with either standard or redirected Nuke outputs.</remarks>
    internal static ProcessStartInfo CreateStockWorkerStartInfo()
    {
        var tests = typeof(NativeCatalogRemovalIntegrationTests).Assembly.Location;
        var desktop = typeof(DesktopStartup).Assembly.Location;
        var executable = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        return new(executable)
        {
            ArgumentList =
            {
                "exec", "--runtimeconfig", Path.ChangeExtension(tests, ".runtimeconfig.json"),
                "--depsfile", Path.ChangeExtension(tests, ".deps.json"), desktop, NativeLibraryProcessClient.WorkerArgument
            },
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
    }

    internal static async Task<NativeWorkerReply> RunAsync(NativeWorkerRequest request, CancellationToken token)
    {
        using var worker = new Process { StartInfo = CreateStockWorkerStartInfo() };
        Assert.True(worker.Start());
        try
        {
            var diagnostic = worker.StandardError.ReadToEndAsync(token);
            await using (var input = worker.StandardInput.BaseStream)
                await JsonSerializer.SerializeAsync(input, request, NativeWorkerJson.Default.NativeWorkerRequest, token);
            var output = await worker.StandardOutput.ReadToEndAsync(token);
            await worker.WaitForExitAsync(token);
            var error = await diagnostic;
            Assert.True(worker.ExitCode == 0, error);
            return Assert.IsType<NativeWorkerReply>(JsonSerializer.Deserialize(output, NativeWorkerJson.Default.NativeWorkerReply));
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(entireProcessTree: true);
                await worker.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
