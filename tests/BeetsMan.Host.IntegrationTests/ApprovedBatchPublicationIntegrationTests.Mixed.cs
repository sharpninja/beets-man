using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Exercises the legacy Registered mixed ordinary projection against an actual scoped Host.</summary>
/// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit binds the real ordered receipt and revision stream.</remarks>
public sealed class RegisteredMixedBatchHostIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedLegacyOrdinaryProjectionReplaysExactlyOnRealHost(bool interleaved)
    {
        using var fixture = new PlaylistHttpsIntegrationTests();
        await fixture.VerifyMixedLegacyOrdinaryProjectionAsync(interleaved);
    }
}

public sealed partial class PlaylistHttpsIntegrationTests
{
    /// <summary>Verifies canonical ordinary payload identity at the authenticated Host and its reopened receipt owner.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit preserves an old contiguous receipt and correctly projects interleaved local native rows.</remarks>
    internal async Task VerifyMixedLegacyOrdinaryProjectionAsync(bool interleaved)
    {
        var hostDb = Path.Combine(root, "mixed-ordinary-host.db");
        var desktopDb = Path.Combine(root, "mixed-ordinary-app.db");
        var music = Directory.CreateDirectory(Path.Combine(root, "mixed-music")).FullName;
        var track = Guid.NewGuid();
        SeedHost(hostDb);
        using (var database = new LiteDatabase(hostDb))
        {
            database.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
                { ["_id"] = track, ["LibraryId"] = library, ["Revision"] = 20L, ["BeetsTrackId"] = 21, ["Title"] = "Track", ["RelativePath"] = "track.flac" });
            database.GetCollection<BsonDocument>("revision_heads").Insert(new BsonDocument { ["_id"] = library, ["CurrentRevision"] = 20L });
        }
        using var certificate = CreateCertificate();
        var verifier = new ReplicaFixtureVerifier(new Dictionary<string, AuthenticatedHostInstance> { [secret] = new(library, instance) });
        var credentials = new MirrorNativeCredentials(library, Guid.NewGuid(), Guid.NewGuid());
        var scope = new LibraryBatchScope(library, instance);
        var approved = new LibraryBatchVersion(Guid.NewGuid(), 11);
        var reviewId = Guid.NewGuid();
        var commit = Guid.NewGuid();
        var one = Entry("Ocean");
        var two = Entry("Drive");
        var first = Native(1);
        var second = Native(3);
        ImmutableArray<LibraryBatchEntry> entries = interleaved
            ? [first, one with { Position = 2 }, second, two with { Position = 4 }]
            : [one with { Position = 1 }, two with { Position = 2 }, first with { Position = 3 }];
        var expected = new ApproveLibraryBatchRequest(instance, commit, approved.BatchId, approved.Revision, reviewId,
            [Wire(one, 1), Wire(two, 2)]);
        LibraryBatchCommitReceipt receipt;
        ApproveLibraryBatchRequest actual;
        using (var local = LiteDbDesktopPlaylistStore.Open(desktopDb, allowCreate: true))
        await using (var host = CreateHost())
        {
            await host.StartAsync(Token);
            var address = new Uri(host.Urls.Single());
            using var warmup = Client(address);
            if (!interleaved)
            {
                using var before = await warmup.PostAsJsonAsync(ApprovedLibraryBatchRoutes.ApprovePath(library), expected, Token);
                before.EnsureSuccessStatusCode();
            }

            using var observer = new BatchApprovalTransport(CreateClientHandler(certificate), loseFirst: true);
            using var http = new HttpClient(observer);
            var publisher = Publisher(local, http, address);
            var unconfirmed = await publisher.PublishAsync(scope, new(approved, reviewId, entries), commit, Token);
            Assert.Equal("library-batch-submit-host-unreachable",
                Assert.IsType<Outcome<LibraryBatchCommitReceipt>.DependencyFailure>(unconfirmed).Code);
            actual = Assert.Single(observer.Attempts);
        }

        using (var local = LiteDbDesktopPlaylistStore.Open(desktopDb, allowCreate: false))
        await using (var host = CreateHost())
        {
            await host.StartAsync(Token);
            var address = new Uri(host.Urls.Single());
            using var observer = new BatchApprovalTransport(CreateClientHandler(certificate), loseFirst: false);
            using var http = new HttpClient(observer);
            var publisher = Publisher(local, http, address);
            receipt = Assert.IsType<Outcome<LibraryBatchCommitReceipt>.Success>(
                await publisher.PublishAsync(scope, new(approved, reviewId, entries), commit, Token)).Value;
            var retried = Assert.Single(observer.Attempts);
            Assert.Equal(MixedNativeBatchWireAssertions.ExpectedFingerprint(library, actual),
                MixedNativeBatchWireAssertions.ExpectedFingerprint(library, retried));

            using var direct = Client(address);
            var wrong = expected with { Entries = [.. expected.Entries.Reverse().Select((entry, index) => entry with { Position = index + 1 })] };
            using var conflict = await direct.PostAsJsonAsync(ApprovedLibraryBatchRoutes.ApprovePath(library), wrong, Token);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            if (interleaved)
            {
                var gaps = expected with { Entries = [expected.Entries[0] with { Position = 2 }, expected.Entries[1] with { Position = 4 }] };
                using var malformed = await direct.PostAsJsonAsync(ApprovedLibraryBatchRoutes.ApprovePath(library), gaps, Token);
                Assert.False(malformed.IsSuccessStatusCode);
            }
        }

        using var reopened = new LiteDatabase(hostDb);
        var reservations = reopened.GetCollection<BsonDocument>("operation_receipts").FindAll().Where(row =>
            row["Receipt"].IsDocument && row["Receipt"].AsDocument["ApprovalOperationId"].IsGuid &&
            row["Receipt"].AsDocument["ApprovalOperationId"].AsGuid == commit).ToArray();
        Assert.Equal(3, reservations.Length);
        var owner = Assert.Single(reservations, row => row["OperationId"].AsGuid == commit &&
            string.Equals(row["Receipt"].AsDocument["Type"].AsString, "ApprovedLibraryBatch", StringComparison.Ordinal));
        Assert.Equal(new[] { one.OperationId, two.OperationId }.Order(),
            reservations.Where(row => string.Equals(row["Receipt"].AsDocument["Type"].AsString,
                    "LibraryBatchEntryReserved", StringComparison.Ordinal))
                .Select(row => row["OperationId"].AsGuid).Order());
        MixedNativeBatchWireAssertions.Verify(library, expected, actual, owner["IntentFingerprint"].AsString);
        Assert.Equal([one.OperationId, two.OperationId], receipt.Playlists.Select(row => row.EntryOperationId));
        Assert.Equal(21, receipt.CatalogRevision);
        Assert.Single(reopened.GetCollection<BsonDocument>("revision_changes").FindAll());
        Assert.Equal(2, reopened.GetCollection<BsonDocument>("saved_playlists").Count());

        LibraryBatchEntry Entry(string title) => new(Guid.NewGuid(), 0,
            new LibraryBatchChange.Playlist(Guid.NewGuid(), 1, null, title, [new(Guid.NewGuid(), track)]));
        LibraryBatchEntry Native(int position) => BeetsMan.Testing.NativeImportBatchHoldScenario.Create("Complete").Review.Entries[0]
            with { Position = position };
        static ApprovedBatchEntry Wire(LibraryBatchEntry entry, int position)
        {
            var playlist = Assert.IsType<LibraryBatchChange.Playlist>(entry.Change);
            return new(entry.OperationId, position, new ApprovedBatchChange.Playlist(new(PlaylistSaveSourceKind.Draft, playlist.DraftId), 1,
                null, null, playlist.Name, [.. playlist.Entries.Select(row => new PlaylistEntryData(row.EntryId, row.TrackId, row.AlbumContextId))]));
        }
        NativeLocalBatchPublisher Publisher(LiteDbDesktopPlaylistStore local, HttpClient http, Uri address) => new(local,
            new RefuseNativeProjectionWorker(), new HttpApprovedLibraryBatchPublisher(http, address, library, new TokenProvider(library, instance, secret)));
        HttpClient Client(Uri address)
        {
            var http = new HttpClient(CreateClientHandler(certificate)) { BaseAddress = address };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            return http;
        }
        WebApplication CreateHost()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            return LibraryHostStartup.Build(builder, new(library, hostDb, music, Path.Combine(root, "private"), Path.Combine(root, "work"), []),
                verifier, credentials, credentials);
        }
    }

    private sealed class RefuseNativeProjectionWorker : INativeLibraryWorker
    {
        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token) =>
            throw new InvalidOperationException("An ordinary owner projection cannot redispatch any native effect.");
    }
}
