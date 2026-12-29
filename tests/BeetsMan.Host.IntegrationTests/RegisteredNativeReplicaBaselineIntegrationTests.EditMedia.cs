using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Verifies real Registered HTTPS, LiteDB upload/readback and fresh baseline selection independently of native metadata arrival.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation, ac-native-pending-track and ac-mutual-enrollment preserve ordered metadata and never serve prior same-path bytes under a new Item edition.</remarks>
    [Fact]
    public async Task RegisteredMetadataAndLaterGenerationAudioUseIndependentDurableProof()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-edit-media-");
        try
        {
            var files = Prepare(folder.FullName);
            var stock = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var native = new RegisteredMetadataOwner(stock.Inspection!);
            using var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var authorGrant = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
            var receiverGrant = await ApproveRegisteredMetadataAsync(host, OtherDesktop, Guid.NewGuid(), token);
            var baseline = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, native, host);
            var author = await EditMediaAccessAsync(baseline, authorGrant, Caller, Snapshot, token);
            var receiverCaller = new AuthenticatedHostInstance(Library, OtherDesktop);
            var receiver = await EditMediaAccessAsync(baseline, receiverGrant, receiverCaller, Guid.NewGuid(), token);
            var spool = new HostRegisteredEditMedia(files.Stage, host);
            var bytes = Enumerable.Range(0, NativeReplicaMedia.RangeBytes + 17).Select(index => (byte)(index % 229)).ToArray();
            const string relative = "Album/track-1.flac";
            var hostResident = Path.Combine(files.Locations.MusicRoot, "Album", "track-1.flac");
            var before = await File.ReadAllBytesAsync(hostResident, token);
            var descriptor = new NativeImportedMedia(relative, bytes.Length, MediaDigest(bytes), MediaDigest(before));

            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, files.Locations, native, host));
            builder.Services.AddSingleton(spool);
            await using var web = builder.Build();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            var endpoint = new Uri(web.Urls.Single());
            var send = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var read = new HttpRegisteredNativeEditsHost(client, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            var reference = await ApproveEditWithMediaAsync(send, read, author, receiver, native.Item, descriptor, token);
            Assert.Equal("Replacement audio title", native.Item.Title);
            Assert.Equal(before, await File.ReadAllBytesAsync(hostResident, token));

            var late = await EditMediaAccessAsync(baseline, receiverGrant, receiverCaller, Guid.NewGuid(), token);
            var baselineAudio = new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, baseline, host, spool);
            var lateRequest = new RegisteredNativeReplicaAudioRequest(late.Enrollment.AgreementRevision, late.Enrollment.ScopeDigest,
                new(new(Library, late.Enrollment.AgreementId, Operator, late.SnapshotId), late.LocalCatalogId, late.ManifestDigest, late.LocalApprovalDigest));
            var pending = Assert.IsType<HostOutcome<NativeApprovedReplicaMedia>.Unavailable>(
                await baselineAudio.ReadManifestAsync(Library, late.SnapshotId, receiverCaller, lateRequest, token));
            Assert.Equal("native-replica-edited-audio-pending", pending.Code);

            await VerifyRegisteredEditUploadRangesAsync(send, read, spool, author, receiver, reference, bytes, token);
            var newBaseline = Result(await baselineAudio.ReadManifestAsync(Library, late.SnapshotId, receiverCaller, lateRequest, token));
            var available = Assert.Single(newBaseline.Manifest.Files);
            Assert.Equal((relative, bytes.LongLength, MediaDigest(bytes)), (available.RelativePath, available.Length, available.Sha256));
            var last = await baselineAudio.ReadRangeAsync(Library, late.SnapshotId, available.FileId, receiverCaller,
                new(lateRequest, newBaseline.ApprovedManifestDigest, NativeReplicaMedia.RangeBytes), token);
            Assert.Equal(bytes[NativeReplicaMedia.RangeBytes..], Result(last).Bytes.ToArray());
            Assert.Equal(before, await File.ReadAllBytesAsync(hostResident, token));
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Exercises the real recipient metadata, playback generation, protected audio and independent file readback through Registered HTTPS.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track rejects old same-path playback and protects a competing local file identity.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredRecipientInstallsOnlyTheCurrentApprovedFileGeneration(bool competing) =>
        VerifyRegisteredRecipientGenerationAsync(competing, useDeepReceiverRoot: false);

    /// <summary>Publishes and verifies authorized replacement audio below a deeply nested replica root.</summary>
    /// <remarks>2026-12-29: FR-LIBRARYREPLICA-001#ac-native-pending-track covers the Windows native path limit at the private quarantine file.</remarks>
    [Fact]
    public Task RegisteredRecipientInstallsCurrentGenerationAtLongNativePath() =>
        VerifyRegisteredRecipientGenerationAsync(competing: false, useDeepReceiverRoot: true);

    /// <summary>Verifies exact replacement and previous-file ownership in the selected receiver directory.</summary>
    /// <remarks>2026-12-29: Reuse the original native readback assertions for the long Windows destination regression.</remarks>
    private static async Task VerifyRegisteredRecipientGenerationAsync(bool competing, bool useDeepReceiverRoot)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-edit-receiver-");
        try
        {
            var files = Prepare(folder.FullName);
            var stock = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var native = new RegisteredMetadataOwner(stock.Inspection!);
            using var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var authorGrant = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
            var receiverGrant = await ApproveRegisteredMetadataAsync(host, OtherDesktop, Guid.NewGuid(), token);
            var baseline = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, native, host);
            var spool = new HostRegisteredEditMedia(files.Stage, host);
            var baselineAudio = new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, baseline, host, spool);
            var author = await EditMediaAccessAsync(baseline, authorGrant, Caller, Snapshot, token);
            var worker = new RegisteredMetadataOwner(nativeKeyStart: 400);
            var receiverRoot = useDeepReceiverRoot
                ? Path.Combine(folder.FullName, "registered-receiver-with-a-nested-application-data-directory")
                : folder.FullName;
            var recipientFiles = RegisteredDesktopFiles.Create(receiverRoot, OtherDesktop);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, files.Locations, native, host));
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
            builder.Services.AddSingleton(baseline);
            builder.Services.AddSingleton(baselineAudio);
            builder.Services.AddSingleton(spool);
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            var endpoint = new Uri(web.Urls.Single());
            var sender = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, new MetadataToken(Desktop));
            var recipient = new HttpRegisteredNativeEditsHost(client, endpoint, Library, OtherDesktop, new MetadataToken(OtherDesktop));
            await InstallRegisteredMetadataBaselineAsync(recipientFiles, worker, client, endpoint, receiverGrant, token);
            using var desktop = LiteDbDesktopPlaylistStore.Open(recipientFiles.Store, false);
            var authority = Assert.IsType<RegisteredNativeEditAuthority>(
                DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, OtherDesktop, token)));
            await InstallPreviousEditAudioAsync(desktop, authority, receiverGrant, client, endpoint, recipientFiles.Stage, token);

            var path = "Album/track-1.flac";
            var localAudio = Path.Combine(recipientFiles.Music, "Album", "track-1.flac");
            var previous = await File.ReadAllBytesAsync(localAudio, token);
            var incoming = Enumerable.Range(0, NativeReplicaMedia.RangeBytes + 23).Select(index => (byte)(index % 223)).ToArray();
            var approved = await ApproveEditWithMediaAsync(sender, recipient, author, authority.Access, native.Item,
                new(path, incoming.Length, MediaDigest(incoming), MediaDigest(previous)), token);
            if (useDeepReceiverRoot && OperatingSystem.IsWindows())
            {
                var quarantine = Path.Combine(recipientFiles.Music, ".beetsman-peer",
                    $"delete-{Library:N}-{authority.Binding.LocalCatalogId:N}-{approved.Metadata.OperationId:N}.quarantine");
                Assert.True(quarantine.Length >= 260, "The receiver must exercise the extended-length Windows quarantine path.");
            }
            var reconciler = new RegisteredNativeMetadataReconciler(Library, OtherDesktop, desktop, recipient, worker);
            var before = DesktopAccepted(await desktop.ReadReplicaAsync(Library, OtherDesktop, token));
            var after = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await reconciler.RefreshAsync(before, token)));
            Assert.Equal(approved.Metadata.HostPosition, after.State.Cursor);
            Assert.Equal("Replacement audio title", worker.Item.Title);
            Assert.Equal((TrackAvailability.Pending, (string?)null), desktop.ReadNativeImportGenerationAvailability(authority.Binding, StableItem, path, true));
            Assert.Equal(previous, await File.ReadAllBytesAsync(localAudio, token));

            if (competing)
            {
                var unrelated = Path.Combine(recipientFiles.Music, "same-digest-unrelated.flac");
                await File.WriteAllBytesAsync(unrelated, previous, token);
                File.Move(unrelated, localAudio, overwrite: true);
            }
            var oldPhysicalIdentity = ReadPhysicalIdentity(recipientFiles.Music, path);
            await VerifyRegisteredEditUploadRangesAsync(sender, recipient, spool, author, authority.Access, approved, incoming, token);
            await WaitForRegisteredEditMediaAsync(reconciler, desktop, authority, after, path,
                competing ? TrackAvailability.Unavailable : TrackAvailability.Downloaded, token);
            Assert.Equal(competing ? previous : incoming, await File.ReadAllBytesAsync(localAudio, token));
            if (competing)
                Assert.Equal(oldPhysicalIdentity, ReadPhysicalIdentity(recipientFiles.Music, path));
            else
                Assert.NotEqual(oldPhysicalIdentity, ReadPhysicalIdentity(recipientFiles.Music, path));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task InstallPreviousEditAudioAsync(LiteDbDesktopPlaylistStore desktop, RegisteredNativeEditAuthority authority,
        NativeReplicaEnrollmentSnapshot grant, HttpClient client, Uri endpoint, string stage, CancellationToken token)
    {
        var credentials = new MetadataToken(authority.Recipient);
        var owner = new RegisteredNativeReplicaAudioWorkspace(desktop,
            new HttpRegisteredNativeReplicaEnrollmentHost(client, endpoint, Library, authority.Recipient, credentials),
            new HttpRegisteredNativeReplicaAudioHost(client, endpoint, Library, authority.Recipient, credentials), stage);
        var result = DesktopAccepted(await owner.StartAsync(new(grant, authority.Access.SnapshotId, authority.Binding.LocalCatalogId), token));
        Assert.True(result.AudioComplete);
    }

    private static async Task WaitForRegisteredEditMediaAsync(RegisteredNativeMetadataReconciler reconciler, LiteDbDesktopPlaylistStore desktop,
        RegisteredNativeEditAuthority authority, RegisteredNativeCatalogRefresh initial, string path, TrackAvailability expected, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(15));
        var latest = initial;
        while (desktop.ReadNativeImportGenerationAvailability(authority.Binding, StableItem, path, verifyContent: true)?.Availability != expected)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(35), wait.Token);
            latest = Assert.IsType<RegisteredNativeCatalogRefresh>(DesktopAccepted(await reconciler.RefreshAsync(latest.State, wait.Token)));
        }
    }

    private static string ReadPhysicalIdentity(string root, string path)
    {
        using var slot = DirectPeerAudioDestination.Open(root, path, createDirectories: false);
        using var file = Assert.IsType<FileStream>(slot.OpenExisting());
        return DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file).Identity;
    }

    private static async Task<RegisteredNativeEditAccess> EditMediaAccessAsync(HostNativeReplicaBaseline baseline,
        NativeReplicaEnrollmentSnapshot grant, AuthenticatedHostInstance caller, Guid snapshot, CancellationToken token)
    {
        var pinned = Result(await baseline.ReadAsync(Library, snapshot, caller, Read(grant, 0), token));
        return new(new(Library, grant.Terms.AgreementId, grant.AgreementRevision, grant.ScopeDigest), snapshot, Guid.NewGuid(),
            pinned.StartingCheckpoint, pinned.ManifestDigest, new string('D', 64));
    }

    private static async Task<RegisteredNativeEditMediaReference> ApproveEditWithMediaAsync(HttpRegisteredNativeEditsHost send,
        HttpRegisteredNativeEditsHost read, RegisteredNativeEditAccess author, RegisteredNativeEditAccess receiver,
        NativeEntityRecord original, NativeImportedMedia media, CancellationToken token)
    {
        var key = new NativeReplicaOperationKey(Library, author.Enrollment.AgreementId, Desktop, Guid.NewGuid());
        var intent = new NativeApplyIntent(1, key, author.LocalCatalogId, NativeEntityKind.Item, StableItem, original,
            original with { Title = "Replacement audio title" }, null, 41);
        var proof = new NativeApprovedOperation(intent, NativeApprovalDigest.Compute(intent));
        var readback = new NativeMutationReadback(original.NativeKey, original.Kind, intent.Accepted, false, key, proof.ApprovedIntentDigest);
        var legacy = new RegisteredNativeAuthorEdit(1, 1, proof, readback, 42, StableAlbum, StableAlbum);
        Assert.DoesNotContain("\"ImportMedia\"", JsonSerializer.Serialize(new SubmitRegisteredNativeEdit(author, legacy),
            RegisteredNativeEditJson.Default.SubmitRegisteredNativeEdit), StringComparison.Ordinal);

        var edit = new SubmitRegisteredNativeEdit(author, legacy with { ImportMedia = media });
        var receipt = DesktopAccepted(await send.SubmitAsync(edit, token));
        Assert.Equal(receipt, DesktopAccepted(await send.SubmitAsync(edit, token)));
        var page = DesktopAccepted(await read.ReadAsync(new(receiver, receiver.StartingCheckpoint), token));
        var published = Assert.IsType<RegisteredNativeEditPublication>(page.Native);
        Assert.Equal(receiver.StartingCheckpoint + 1, page.ThroughPosition);
        Assert.Equal((receipt, media), (published.Receipt, published.Author.ImportMedia));
        Assert.Equal(proof.ApprovedIntentDigest, published.Author.Approval.ApprovedIntentDigest);
        return new(receipt, StableItem, media);
    }

    private static async Task VerifyRegisteredEditUploadRangesAsync(HttpRegisteredNativeEditsHost send, HttpRegisteredNativeEditsHost read,
        HostRegisteredEditMedia spool, RegisteredNativeEditAccess author, RegisteredNativeEditAccess receiver,
        RegisteredNativeEditMediaReference reference, byte[] bytes, CancellationToken token)
    {
        var fetch = new ReadRegisteredNativeEditMediaRange(receiver, reference, 0);
        Assert.IsType<Outcome<RegisteredNativeEditMediaRange>.DependencyFailure>(await read.ReadMediaRangeAsync(fetch, token));
        var first = bytes[..NativeReplicaMedia.RangeBytes];
        var push = new UploadRegisteredNativeEditMediaRange(author, reference, 0, first, MediaDigest(first));
        Assert.IsType<Outcome<RegisteredNativeEditMediaProgress>.Conflict>(await send.UploadMediaRangeAsync(
            push with { Reference = reference with { StableItemId = Guid.NewGuid() } }, token));
        Assert.IsType<Outcome<RegisteredNativeEditMediaProgress>.Conflict>(await send.UploadMediaRangeAsync(push with { Sha256 = new string('A', 64) }, token));
        var partial = DesktopAccepted(await send.UploadMediaRangeAsync(push, token));
        Assert.Equal((first.LongLength, MediaDigest(first), false), (partial.VerifiedBytes, partial.PrefixSha256, partial.Complete));
        Assert.Equal(partial, Result(await spool.UploadAsync(Library, Caller, push, token)));
        Assert.Equal(partial, DesktopAccepted(await send.UploadMediaRangeAsync(push, token)));
        Assert.IsType<Outcome<RegisteredNativeEditMediaRange>.DependencyFailure>(await read.ReadMediaRangeAsync(fetch, token));

        var tail = bytes[NativeReplicaMedia.RangeBytes..];
        var complete = DesktopAccepted(await send.UploadMediaRangeAsync(push with { Offset = first.Length, Bytes = tail, Sha256 = MediaDigest(tail) }, token));
        Assert.Equal((bytes.LongLength, MediaDigest(bytes), true), (complete.VerifiedBytes, complete.PrefixSha256, complete.Complete));
        Assert.Equal(first, DesktopAccepted(await read.ReadMediaRangeAsync(fetch, token)).Bytes);
        Assert.Equal(tail, DesktopAccepted(await read.ReadMediaRangeAsync(fetch with { Offset = first.Length }, token)).Bytes);
        Assert.IsType<Outcome<RegisteredNativeEditMediaRange>.Conflict>(await read.ReadMediaRangeAsync(
            fetch with { Access = receiver with { LocalCatalogId = Guid.NewGuid() } }, token));
    }

    private static string MediaDigest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
