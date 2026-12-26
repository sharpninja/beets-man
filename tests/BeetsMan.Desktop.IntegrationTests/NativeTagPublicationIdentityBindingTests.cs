using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;
using static BeetsMan.Testing.NativeUpdateWriteAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the native tag publication proof to the existing protected file owner.</summary>
/// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001
/// verify independent reopen and replay of the exact published tag replacement.</remarks>
public sealed class NativeTagPublicationIdentityBindingTests
{
    /// <summary>Publishes edited tags and reuses the exact recorded file when the operation is replayed.</summary>
    [Fact]
    public async Task PublishesAndReplaysTheVerifiedFile()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-tag-publication-");
        using var media = new NativeUpdateWriteEncodedMedia(root);
        const string path = "tag-fixture.flac";
        media.Seed(path, "Fixture", new Tags("Initial", 2001),
            new OtherFields("Artist", "Album", "Artist", 1, 1, "Untouched"),
            NativeUpdateWriteEncodedMedia.Signal.Write);
        if (OperatingSystem.IsWindows())
            File.SetCreationTimeUtc(Path.Combine(root.FullName, path), new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        var binding = new NativeLibraryBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Path.Combine(root.FullName, "config.yaml"), Path.Combine(root.FullName, "catalog.db"), root.FullName,
            "fixture-capability", null, 1);
        var effect = Guid.NewGuid();
        var original = Assert.IsType<NativeMaintenanceMedia>(
            await NativeSelectiveTagFileOwner.InspectAsync(root.FullName, path, token));
        var decodedBefore = media.DecodeFile(path).PcmSha256;
        NativeMaintenanceMedia? prepared = null;
        var result = await NativeSelectiveTagFileOwner.ReplaceAsync(binding, effect, original, null,
            [new NativeField("genre", NativeFieldKind.Text, "Revised")], RecordPreparation, token);
        var accepted = Assert.IsType<Outcome<NativeMaintenanceMedia>.Success>(result).Value;
        var persisted = Assert.IsType<NativeMaintenanceMedia>(prepared);
        var reopened = Assert.IsType<NativeMaintenanceMedia>(
            await NativeSelectiveTagFileOwner.InspectAsync(root.FullName, path, token));
        NativeTagPublicationAssertions.Verify(original, persisted, reopened, accepted);
        Assert.Equal("Revised", media.ReadTags(path).Tags.Genre);
        Assert.Equal(decodedBefore, media.DecodeFile(path).PcmSha256);

        var replay = await NativeSelectiveTagFileOwner.ReplaceAsync(binding, effect, original, persisted,
            [new NativeField("genre", NativeFieldKind.Text, "Revised")],
            (_, _) => throw new InvalidOperationException("An accepted replay must not prepare a new file."), token);
        Assert.Equal(persisted, Assert.IsType<Outcome<NativeMaintenanceMedia>.Success>(replay).Value);

        if (OperatingSystem.IsWindows())
        {
            var earlierProof = persisted with
            {
                OwnerIdentity = persisted.OwnerIdentity[..(persisted.OwnerIdentity.LastIndexOf(':') + 1)] + "0000000000000001"
            };
            var recovered = await NativeSelectiveTagFileOwner.ReplaceAsync(binding, effect, original, earlierProof,
                [new NativeField("genre", NativeFieldKind.Text, "Revised")],
                (_, _) => throw new InvalidOperationException("Recovery must not republish proven bytes."), token);
            NativeTagPublicationAssertions.VerifyWindowsRecovery(original, earlierProof, reopened,
                Assert.IsType<Outcome<NativeMaintenanceMedia>.Success>(recovered).Value);

            var noQuarantine = await NativeSelectiveTagFileOwner.ReplaceAsync(binding, Guid.NewGuid(), original, earlierProof,
                [new NativeField("genre", NativeFieldKind.Text, "Revised")],
                (_, _) => throw new InvalidOperationException("A missing ownership proof must not publish."), token);
            Assert.IsType<Outcome<NativeMaintenanceMedia>.DependencyFailure>(noQuarantine);
        }
        Task<Outcome<bool>> RecordPreparation(NativeMaintenanceMedia value, CancellationToken _)
        {
            Assert.Null(prepared);
            prepared = value;
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Success(true));
        }
    }
}
