using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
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
using static BeetsMan.Testing.RegisteredHostRevocationFenceAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Drives one revocation-first native edit on HTTPS and inspects both physical owners after retry.</summary>
    /// <remarks>2026-12-12: FR-LIBRARYREPLICA-001#ac-mutual-enrollment retains the exact pending operation, local bytes and cursor after denial.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task RegisteredRevocationDeniesOriginalAndRetryWithoutChangingReopenedRecipient()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var folder = Directory.CreateTempSubdirectory("beets-host-revoke-recipient-");
        try
        {
            var operation = Guid.Parse("1c064ed5-d920-436a-9175-ee5ff71f6c52");
            const string approvedTitle = "After reviewed mutation";
            var files = Prepare(folder.FullName);
            var stock = new StockRepointOwner();
            var locations = await SeedRepointHostAsync(folder.FullName, files.Database, files.Locations.MusicRoot, stock, token);
            var hostAudio = await OccupyAsync(locations, RepointPrevious, token);
            var desktop = RegisteredDesktopFiles.Create(folder.FullName, Desktop);
            var prepared = await PrepareHostRecoveryAsync(files.Database, files.Stage, locations, desktop,
                new ObservedPreparedHostWorker(stock, pauseFirstApply: true), operation, token, approvedTitle);
            var selected = await ReadRevocationRecipientAuthorityAsync(desktop, token);
            var desktopOwner = Locations(selected);
            var desktopAudio = await OccupyAsync(desktopOwner, Assert.IsType<string>(prepared.Source.Edit.Readback.Record!.RelativeAudioPath), token);
            var privateFile = Path.Combine(desktop.Stage, "unshared-note.txt");
            await File.WriteAllTextAsync(privateFile, "private Desktop data", token);
            var desktopBefore = ReadRevocationOwnerFiles(desktopOwner, desktopAudio, privateFile);
            var hostBefore = ReadRevocationOwnerFiles(locations, hostAudio, Path.Combine(locations.MusicRoot, "other.flac"));
            var exact = DescribeRevocationSubmission(prepared.Source, Operator, JsonSerializer.SerializeToUtf8Bytes(
                prepared.Source, RegisteredNativeEditJson.Default.SubmitRegisteredNativeEdit));
            Assert.Equal((Library, Agreement, Desktop, operation, selected.Binding.LocalCatalogId, selected.Access.SnapshotId, 1L),
                (exact.Library, exact.Agreement, exact.Origin, exact.Operation, exact.Catalog, exact.Snapshot, exact.Position));

            var resumed = new RevocationPausedWorker(stock, NativeWorkerOperation.ReadOutcome);
            var race = await RevokeBeforeRegisteredEffectAndRetryAsync(files.Database, locations, resumed, desktop,
                prepared.Terms, prepared.Journal, token);
            var received = await ObserveReopenedRevokedRecipientAsync(desktop, desktopAudio, privateFile, race.Attempts, token);
            VerifyReopenedRecipient(received, exact, 43, approvedTitle, desktopBefore);

            var key = new NativeReplicaOperationKey(Library, Agreement, Desktop, operation);
            var hostEffect = ReadRegisteredRecoveryStorage(files.Database, key);
            var hostTitle = Assert.Single((await stock.InspectAsync(locations, token)).Items).Title;
            Assert.Equal(hostBefore, ReadRevocationOwnerFiles(locations, hostAudio, Path.Combine(locations.MusicRoot, "other.flac")));
            Verify(new(race.RevokedWhilePaused, race.Revoked, race.Accepted, [.. resumed.AppliedOperations], Enumerable.Repeat(operation, hostEffect.Receipts).ToArray(),
                hostEffect.FeedHead, hostTitle, Sha(hostAudio)), true, operation, 43, "Before", approvedTitle, hostBefore.Audio);
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Reopens the Desktop after the denied request and resubmits through the real authenticated reconciler.</summary>
    /// <remarks>2026-12-12: FR-LIBRARYREPLICA-001#ac-mutual-enrollment observes exact request payloads and HTTP statuses without replacing the transport.</remarks>
    private static async Task<RevocationRace> RevokeBeforeRegisteredEffectAndRetryAsync(string database, NativeLibraryLocations locations,
        RevocationPausedWorker worker, RegisteredDesktopFiles desktop, NativeReplicaEnrollmentSnapshot approved, NativeApplyRecord pinned,
        CancellationToken token)
    {
        using var host = LiteDbHostPlaylistStore.Open(database, false, new Clock());
        using var certificate = LoopbackHttpsFixture.CreateCertificate();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
        builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
        builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
        builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, locations, worker, host));
        await using var web = builder.Build();
        web.MapNativeReplicaEnrollment();
        web.MapRegisteredNativeEdits();
        await web.StartAsync(token);
        var uri = new Uri(web.Urls.Single());
        using var observer = new RevocationWireObserver(LoopbackHttpsFixture.CreateClientHandler(certificate));
        using var publication = new HttpClient(observer, disposeHandler: false);
        using var consent = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
        var metadata = new HttpRegisteredNativeEditsHost(publication, uri, Library, Desktop, new MetadataToken(Desktop));
        var enrollment = new HttpRegisteredNativeReplicaEnrollmentHost(consent, uri, Library, Desktop, new MetadataToken(Desktop));
        bool revokedWhilePaused;
        Outcome<RegisteredNativeCatalogRefresh?> raced;
        using (var local = LiteDbDesktopPlaylistStore.Open(desktop.Store, false))
        {
            var applying = CatchUpRegisteredAsync(local, new StockRepointOwner(), metadata, Desktop, token);
            try
            {
                await worker.Entered.Task.WaitAsync(token);
                var revoke = new NativeReplicaEnrollmentRevocation(Guid.NewGuid(), approved.AgreementRevision, approved.ScopeDigest);
                var revoked = DesktopAccepted(await enrollment.RevokeAsync(approved.Terms, revoke, token));
                Assert.Equal(approved.Terms, revoked.Terms);
                revokedWhilePaused = revoked.State == NativeReplicaEnrollmentState.Revoked && !applying.IsCompleted;
            }
            finally { worker.AllowEffect.TrySetResult(); }
            raced = await applying;
            AssertRevocationDenied(raced);
        }
        using (var reopened = LiteDbDesktopPlaylistStore.Open(desktop.Store, false))
            AssertRevocationDenied(await CatchUpRegisteredAsync(reopened, new StockRepointOwner(), metadata, Desktop, token));

        var journal = Assert.IsType<NativeApplyRecord>(Result(await host.ReadNativeApplyAsync(pinned.Approval.Intent.Key, token)));
        Assert.Equal((NativeApplyState.Prepared, pinned.Approval.ApprovedIntentDigest), (journal.State, journal.Approval.ApprovedIntentDigest));
        Assert.Null(journal.Verification);
        var consentReadback = DesktopAccepted(await enrollment.ReadAsync(approved.Terms, token));
        return new([.. observer.Attempts], revokedWhilePaused, consentReadback.State == NativeReplicaEnrollmentState.Revoked,
            raced is Outcome<RegisteredNativeCatalogRefresh?>.Success);
    }

    /// <summary>Reads durable outbox, cursor, and native owner bytes from new Desktop repository and worker instances.</summary>
    private static async Task<ReopenedRecipient> ObserveReopenedRevokedRecipientAsync(RegisteredDesktopFiles desktop,
        string audio, string privateFile, SubmissionAttempt[] attempts, CancellationToken token)
    {
        using var reopened = LiteDbDesktopPlaylistStore.Open(desktop.Store, false);
        var authority = Assert.IsType<RegisteredNativeEditAuthority>(
            DesktopAccepted(await reopened.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token)));
        var pending = Assert.IsType<RegisteredNativeAuthorEdit>(DesktopAccepted(await reopened.ReadRegisteredNativeEditOutboundAsync(authority, token)));
        var scoped = new SubmitRegisteredNativeEdit(authority.Access, pending);
        var persisted = Assert.IsType<NativeEditDelivery>(DesktopAccepted(await ((INativeEditOutbox)reopened).ReadNativeEditDeliveryAsync(
            Library, Agreement, Desktop, Operator, pending.Position, token)));
        var operation = pending.Approval.Intent.Key;
        Assert.Equal((operation.LibraryId, operation.OriginInstanceId, operation.OperationId, pending.Approval.ApprovedIntentDigest),
            (persisted.Key.LibraryId, persisted.Key.OriginInstanceId, persisted.Key.OperationId, persisted.Approval.ApprovedIntentDigest));
        var state = DesktopAccepted(await reopened.ReadReplicaAsync(Library, Desktop, token));
        var locations = Locations(authority);
        var stock = Assert.Single((await new StockRepointOwner().InspectAsync(locations, token)).Items);
        var mapping = Assert.IsType<NativeEntityKey>(DesktopAccepted(await ((INativeLibraryBindingStore)reopened).ReadNativeEntityKeyAsync(
            Library, authority.Binding.LocalCatalogId, NativeEntityKind.Item, StableItem, token)));
        Assert.Equal((stock.NativeKey, stock.IdentityDigest), (mapping.NativeKey, mapping.NativeIdentityDigest));
        var retained = DescribeRevocationSubmission(scoped, persisted.RecipientInstanceId,
            JsonSerializer.SerializeToUtf8Bytes(scoped, RegisteredNativeEditJson.Default.SubmitRegisteredNativeEdit));
        return new(attempts, retained, persisted.AcknowledgedNativeRevision, state.Cursor, stock.Title,
            ReadRevocationOwnerFiles(locations, audio, privateFile));
    }

    private static async Task<RegisteredNativeEditAuthority> ReadRevocationRecipientAuthorityAsync(RegisteredDesktopFiles files, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(files.Store, false);
        return Assert.IsType<RegisteredNativeEditAuthority>(DesktopAccepted(await store.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token)));
    }

    private static void AssertRevocationDenied(Outcome<RegisteredNativeCatalogRefresh?> result)
    {
        var denied = Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.Invalid>(result);
        Assert.Equal("registered-native-edit-submit-access-denied", Assert.Single(denied.Issues).Code);
    }

    private static RecipientFiles ReadRevocationOwnerFiles(NativeLibraryLocations owner, string audio, string privateFile) =>
        new(Sha(owner.ConfigurationPath), Sha(owner.CatalogPath), Sha(audio), Sha(privateFile));

    private static RevokedEdit DescribeRevocationSubmission(SubmitRegisteredNativeEdit source, Guid host, byte[] body)
    {
        var key = source.Edit.Approval.Intent.Key;
        return new(key.LibraryId, key.AgreementId, key.OriginInstanceId, host, key.OperationId, source.Access.LocalCatalogId,
            source.Access.SnapshotId, source.Edit.Position, source.Edit.Approval.ApprovedIntentDigest, Convert.ToHexString(SHA256.HashData(body)));
    }

    private sealed record RevocationRace(SubmissionAttempt[] Attempts, bool RevokedWhilePaused, bool Revoked, bool Accepted);

    private sealed class RevocationWireObserver(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal List<SubmissionAttempt> Attempts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!string.Equals(request.RequestUri?.AbsolutePath, "/" + RegisteredNativeEditRoutes.SubmitPath(Library), StringComparison.Ordinal))
                return await base.SendAsync(request, token);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var body = await request.Content!.ReadAsByteArrayAsync(token);
            var source = Assert.IsType<SubmitRegisteredNativeEdit>(JsonSerializer.Deserialize(body, RegisteredNativeEditJson.Default.SubmitRegisteredNativeEdit));
            var response = await base.SendAsync(request, token);
            Attempts.Add(new(DescribeRevocationSubmission(source, Operator, body), (int)response.StatusCode));
            return response;
        }
    }
}
