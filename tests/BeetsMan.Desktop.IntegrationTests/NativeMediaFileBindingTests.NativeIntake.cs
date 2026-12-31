using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeMediaFileBindingTests
{
    /// <summary>Imports a real published transcode into stock beets through a separately approved native review.</summary>
    /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-convert-extract and FR-NATIVELIBRARY-001#ac-import-retag bind the producer revision, target catalog, and exact copied bytes across both repositories.</remarks>
    /// <remarks>2026-12-31: FR-MEDIAWORKFLOW-001#ac-convert-extract and FR-NATIVELIBRARY-001#ac-import-retag also verify that stock beets reads the reviewed M4A tags from the exact published bytes.</remarks>
    [Theory]
    [InlineData("flac", "flac", "compression", 5)]
    [InlineData("m4a", "aac", "bitrate-kbps", 96)]
    public async Task PublishedTranscodeUsesTheVerifiedRevisionForSeparateStockImport(
        string container, string encoder, string quality, int qualityValue)
    {
        var token = TestContext.Current.CancellationToken;
        using var native = new NativeGuidedImportIntegrationTests.IntakeFixture();
        using var media = new Fixture();
        await native.PrepareAsync(token);
        await native.AddMediaAsync("intake/handoff-source.flac", "Harbor Return", "Harbor Sessions", "Cedar Array", token);
        var source = native.At("intake/handoff-source.flac");
        var output = native.At($"intake/handoff-transcoded.{container}");
        var original = await File.ReadAllBytesAsync(source, token);
        var baseline = await native.ObserveAsync(token);

        Guid jobId;
        Guid profileId;
        Guid reviewId;
        Guid operationId;
        string importedPath;
        string importedHash;
        using (var store = LiteDbDesktopPlaylistStore.Open(native.AppDatabase, true))
        {
            var binding = await native.BindAsync(store, token);
            profileId = binding.ProfileId;
            var target = new MediaImportTarget(binding.LibraryId, binding.LocalCatalogId);
            var routes = media.Routes(store);
            var context = native.Command();
            var reviewed = Accepted(await routes.SendAsync(new ReviewMediaConversion(MediaConversionMode.AudioTranscode,
                source, 0, output, new(container, false, encoder, quality, qualityValue), target, true), context, token));
            Assert.False(File.Exists(output));
            Assert.IsType<Outcome<MediaImportDraft>.Invalid>(await routes.SendAsync(
                new PrepareMediaJobImport(reviewed.JobId, reviewed.Revision), context, token));
            var completed = Accepted(await routes.SendAsync(new RunReviewedMediaJob(reviewed.JobId, reviewed.Revision), context, token));
            jobId = completed.JobId;
            Assert.Equal(MediaJobState.Published, completed.State);
            var produced = Assert.Single(completed.Published);
            Assert.Equal(output, produced.Path);
            Assert.Equal("Harbor Return", produced.Tags.Title);

            var draft = Accepted(await routes.SendAsync(new PrepareMediaJobImport(jobId, completed.Revision), context, token));
            Assert.Equal(target, draft.Target);
            Assert.Equal(produced, Assert.Single(draft.Files));
            var intake = native.Create(store, binding, prepareMedia: (request, command, cancellation) =>
                routes.SendAsync(request, command, cancellation));
            var input = new NativeImportInput.PublishedMedia(jobId, completed.Revision, [new(0, produced.Sha256)]);
            Assert.False(await intake.HandleAsync(new BeginNativeImport(native.Intake,
                input with { JobRevision = reviewed.Revision }), context, token) is Outcome<NativeImportReview>.Success);
            Assert.False(await intake.HandleAsync(new BeginNativeImport(native.Intake,
                input with { Members = [new(0, new string('0', 64))] }), context, token) is Outcome<NativeImportReview>.Success);

            var preview = Accepted(await intake.HandleAsync(new BeginNativeImport(native.Intake, input), context, token));
            var member = Assert.Single(preview.Sources);
            Assert.Equal(produced.Sha256, Assert.Single(member.Members).MediaSha256);
            var approved = Accepted(await intake.HandleAsync(new ReviseNativeImport(preview.Id, preview.Revision,
                [member.Decision with { Mode = NativeGuidedImportMode.Copy, Choice = ImportChoiceKind.KeepTags }]), context, token));
            var approval = Assert.IsType<NativeImportApproval>(approved.Approval);
            reviewId = approval.ReviewId;
            var beforeApply = await native.ObserveAsync(token);
            Assert.Equal(baseline.Catalog.AsEnumerable(), beforeApply.Catalog.AsEnumerable());
            Assert.Equal(baseline.Albums.AsEnumerable(), beforeApply.Albums.AsEnumerable());
            Assert.Empty(native.WorkerApplyRequests);

            var receipt = Accepted(await intake.HandleAsync(new ApplyNativeImport(approval), context, token));
            operationId = receipt.OperationId;
            var imported = Assert.Single(receipt.Sources);
            Assert.Equal(NativeImportDisposition.Imported, imported.Disposition);
            var importedItem = Assert.Single(imported.Items);
            Assert.Equal(("Harbor Return", "Cedar Array", "Harbor Sessions"),
                (importedItem.Title, importedItem.Artist, importedItem.Album));
            var file = Assert.Single(imported.Files);
            Assert.Equal(produced.Sha256, file.Sha256);
            importedHash = file.Sha256;
            importedPath = "library/" + file.RelativePath;
            Assert.Single(native.WorkerApplyRequests);
            await native.VerifyMemberReadbacksAsync(store, binding, token);
        }

        var final = await native.ObserveAsync(token);
        var track = Assert.Single(final.Catalog, item => item.Path == importedPath);
        Assert.Equal("Harbor Return", track.Title);
        Assert.Equal("Harbor Sessions", track.Album);
        Assert.Null(track.AlbumKey);
        Assert.Equal(baseline.Albums.AsEnumerable(), final.Albums.AsEnumerable());
        Assert.Equal(importedHash, Assert.Single(final.Files, file => file.Path == importedPath).Payload);
        Assert.Equal(importedHash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(output, token))));
        Assert.Equal(original, await File.ReadAllBytesAsync(source, token));
        using var reopened = LiteDbDesktopPlaylistStore.Open(native.AppDatabase, false);
        var persisted = Accepted(await media.Routes(reopened).QueryAsync(new GetMediaJob(jobId), native.Command().Request, token));
        Assert.Equal(importedHash, Assert.Single(persisted.Published).Sha256);
        var reopenedBinding = Assert.IsType<NativeLibraryBinding>(Accepted(await ((INativeLibraryBindingStore)reopened)
            .ReadNativeLibraryBindingAsync(profileId, token)));
        var import = Accepted(await native.Create(reopened, reopenedBinding).HandleAsync(new GetNativeImport(reviewId), native.Command().Request, token));
        Assert.Equal(operationId, Assert.IsType<NativeImportReceipt>(import.Receipt).OperationId);
    }
}
