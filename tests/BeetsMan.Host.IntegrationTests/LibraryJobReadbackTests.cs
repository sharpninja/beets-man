using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using Xunit.Sdk;
using Wire = BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Checks ownership and paging of persisted library job summaries.</summary>
/// <remarks>2026-11-26: Cover SCR38 scope and legacy job recovery under FR-BEETS-001#ac-recover and TEST-BEETS-002.</remarks>
public sealed class LibraryJobReadbackTests
{
    internal const int PageSize = 50;
    internal static readonly Guid OtherOwnerJob = Key(51);
    internal static readonly Guid OtherLibraryJob = Key(52);
    internal static readonly Guid SecondPageJob = Key(53);
    internal static readonly Guid UnrecognizedJob = Key(791);

    /// <summary>Verifies the same scoped readbacks before and after restarting the host.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("foreign job", "only the authorized desktop’s persisted jobs")]
    [InlineData("dropped cursor", "cursor must point to the last row")]
    [InlineData("wrong restart state", "reopening must retain the persisted phase")]
    [InlineData("foreign cursor allowed", "foreign or unknown cursor")]
    [InlineData("anonymous accepted", "anonymous and revoked access")]
    [InlineData("production", null)]
    public async Task ReadsOnlyOwnedDurableJobsAcrossRestart(string fixture, string? rejection)
    {
        var first = Enumerable.Range(1, PageSize).Select(index => new JobRecord(Key(index), index == 1 ? "GuidedImport" : "TrackTags",
            index == 1 ? "ReviewRequired" : "Published", index + 2L)).ToImmutableArray();
        var storage = new JobReadback(first, Key(PageSize), [new(SecondPageJob, "Organize", "Failed", 9)], null,
            first, [OtherOwnerJob], HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden);
        var observed = fixture switch
        {
            "production" => await ReadProductionAsync(),
            "foreign job" => storage with { First = [.. first[..^1], new(OtherOwnerJob, "TrackTags", "Published", 3)] },
            "dropped cursor" => storage with { Continuation = null },
            "wrong restart state" => storage with { Reopened = first.SetItem(0, first[0] with { Phase = "Accepted" }) },
            "foreign cursor allowed" => storage with { ForeignCursor = HttpStatusCode.OK },
            "anonymous accepted" => storage with { Anonymous = HttpStatusCode.OK },
            _ => storage
        };
        if (rejection is null)
            Check();
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Check).Message, StringComparison.OrdinalIgnoreCase);

        void Check()
        {
            Assert.True(first.SequenceEqual(observed.First) && observed.OtherDesktop.SequenceEqual([OtherOwnerJob]),
                "The roster must show only the authorized desktop’s persisted jobs.");
            Assert.True(observed.Continuation == Key(PageSize), "The cursor must point to the last row of the first page.");
            Assert.Equal([new JobRecord(SecondPageJob, "Organize", "Failed", 9)], observed.Second);
            Assert.Null(observed.FinalContinuation);
            Assert.True(first.SequenceEqual(observed.Reopened), "Reopening must retain the persisted phase for every row.");
            Assert.True(observed.ForeignCursor == HttpStatusCode.BadRequest && observed.OtherLibraryCursor == HttpStatusCode.BadRequest &&
                observed.UnknownCursor == HttpStatusCode.BadRequest, "A foreign or unknown cursor must be rejected without exposing its scope.");
            Assert.True(observed.Anonymous == HttpStatusCode.Unauthorized && observed.Revoked == HttpStatusCode.Forbidden,
                $"The roster must deny anonymous and revoked access. Received {observed.Anonymous} and {observed.Revoked}.");
        }
    }

    private static async Task<JobReadback> ReadProductionAsync()
    {
        using var fixture = new PlaylistHttpsIntegrationTests();
        return await fixture.ReadPersistedLibraryJobsAsync();
    }

    internal static Guid Key(int index) => new(index, 0, 0, new byte[8]);

    internal sealed record JobRecord(Guid Id, string Operation, string Phase, long Revision);

    internal sealed record JobReadback(ImmutableArray<JobRecord> First, Guid? Continuation, ImmutableArray<JobRecord> Second,
        Guid? FinalContinuation, ImmutableArray<JobRecord> Reopened, ImmutableArray<Guid> OtherDesktop, HttpStatusCode ForeignCursor,
        HttpStatusCode OtherLibraryCursor, HttpStatusCode UnknownCursor, HttpStatusCode Anonymous, HttpStatusCode Revoked);
}

public sealed partial class PlaylistHttpsIntegrationTests
{
    /// <summary>Reopens a version-one database through the real token, HTTPS and desktop CQRS boundaries.</summary>
    /// <remarks>2026-11-26: Verify persisted SCR38 job scopes and older rows without native work or test-only routes for FR-BEETS-001#ac-recover.</remarks>
    internal async Task<LibraryJobReadbackTests.JobReadback> ReadPersistedLibraryJobsAsync()
    {
        var peer = Guid.NewGuid();
        var revoked = Guid.NewGuid();
        using var certificate = CreateCertificate();
        var settings = RegistrationSettings(certificate, peer, revoked);
        using (var store = new LiteDatabase(Path.Combine(root, "instance-registry.db")))
        {
            var jobs = store.GetCollection<BsonDocument>("library_jobs");
            for (var index = 1; index <= LibraryJobReadbackTests.PageSize; index++)
            {
                var job = Row(LibraryJobReadbackTests.Key(index), library, instance, index == 1 ? "GuidedImport" : "TrackTagEdit",
                    index == 1 ? "ReviewRequired" : "Published", index + 2L);
                if (index > 1)
                    job["PublishedRevision"] = 185L;
                jobs.Insert(job);
            }
            var interrupted = Row(LibraryJobReadbackTests.SecondPageJob, library, instance, "LibraryMaintenance", "Failed", 9);
            interrupted["MaintenanceMode"] = nameof(LibraryMaintenanceKind.Organize);
            interrupted["AudioDeletionApproved"] = false;
            interrupted["FailureCode"] = "file-move-interrupted";
            interrupted["Retryable"] = true;
            jobs.Insert(interrupted);
            jobs.Insert(Row(LibraryJobReadbackTests.OtherOwnerJob, library, peer, "TrackTagEdit", "Skipped", 1));
            jobs.Insert(Row(LibraryJobReadbackTests.OtherLibraryJob, Guid.NewGuid(), instance, "TrackTagEdit", "Skipped", 1));
        }

        var path = ImportIntakeRoutes.JobsPath(library);
        Wire.LibraryJobsPage first;
        Wire.LibraryJobsPage next;
        ImmutableArray<Guid> other;
        HttpStatusCode foreignCursor, otherLibraryCursor, unknownCursor, anonymous, revocation;
        await using (var host = await OpenRegistrationHostAsync(settings, certificate))
        {
            var address = new Uri(host.Urls.Single());
            using var desktop = RegistrationClient(address, certificate, RegistryOperatorCredential);
            using var otherDesktop = RegistrationClient(address, certificate, RegistryListenerCredential);
            using var third = RegistrationClient(address, certificate, RegistryThirdCredential);
            using var visitor = new HttpClient(CreateClientHandler(certificate)) { BaseAddress = address };
            using var enrolled = await RegisterAsync(desktop, new(instance, Guid.NewGuid(), "Studio", 0));
            enrolled.EnsureSuccessStatusCode();
            using var enrolledPeer = await RegisterAsync(otherDesktop, new(peer, Guid.NewGuid(), "Travel", 1));
            enrolledPeer.EnsureSuccessStatusCode();
            using var enrolledThird = await RegisterAsync(third, new(revoked, Guid.NewGuid(), "Removed", 2));
            enrolledThird.EnsureSuccessStatusCode();
            using var removed = await RevokeAsync(desktop, new(instance, Guid.NewGuid(), revoked, 3));
            removed.EnsureSuccessStatusCode();

            using var firstReply = await desktop.GetAsync(path, Token);
            firstReply.EnsureSuccessStatusCode();
            Assert.True(firstReply.Headers.CacheControl?.NoStore);
            first = Assert.IsType<Wire.LibraryJobsPage>(await firstReply.Content.ReadFromJsonAsync<Wire.LibraryJobsPage>(Token));
            Assert.Equal((library, instance), (first.LibraryId, first.OriginInstanceId));
            next = Assert.IsType<Wire.LibraryJobsPage>(await desktop.GetFromJsonAsync<Wire.LibraryJobsPage>(ImportIntakeRoutes.JobsPath(library,
                first.NextAfterJobId), Token));
            var peerPage = Assert.IsType<Wire.LibraryJobsPage>(await otherDesktop.GetFromJsonAsync<Wire.LibraryJobsPage>(path, Token));
            Assert.Equal(peer, peerPage.OriginInstanceId);
            other = [.. peerPage.Jobs.Select(row => row.JobId)];
            foreignCursor = await StatusAsync(desktop, ImportIntakeRoutes.JobsPath(library, LibraryJobReadbackTests.OtherOwnerJob));
            otherLibraryCursor = await StatusAsync(desktop, ImportIntakeRoutes.JobsPath(library, LibraryJobReadbackTests.OtherLibraryJob));
            unknownCursor = await StatusAsync(desktop, ImportIntakeRoutes.JobsPath(library, LibraryJobReadbackTests.UnrecognizedJob));
            anonymous = await StatusAsync(visitor, path);
            revocation = await StatusAsync(third, path);
            await host.StopAsync(Token);
        }

        await using var restarted = await OpenRegistrationHostAsync(settings, certificate);
        using var http = new HttpClient(CreateClientHandler(certificate));
        var gateway = new HttpImportIntakeHost(http, new(restarted.Urls.Single()), library, new TokenProvider(library, instance, RegistryOperatorCredential));
        var dispatcher = new ImportIntakeHandlers(library, null, gateway).Register(new RequestDispatcher.Builder()).Build();
        var reopened = Assert.IsType<Outcome<BeetsMan.Desktop.Application.HostLibrary.LibraryJobsPage>.Success>(
            await dispatcher.QueryAsync(new ListLibraryJobs(library), new(Guid.NewGuid(), instance), Token)).Value;
        Assert.Equal(first.NextAfterJobId, reopened.NextAfterJobId);
        await restarted.StopAsync(Token);
        return new([.. first.Jobs.Select(Project)], first.NextAfterJobId, [.. next.Jobs.Select(Project)], next.NextAfterJobId,
            [.. reopened.Jobs.Select(row => new LibraryJobReadbackTests.JobRecord(row.Status.JobId, row.Kind.ToString(), row.Status.Phase.ToString(), row.Status.Revision))],
            other, foreignCursor, otherLibraryCursor, unknownCursor, anonymous, revocation);

        async Task<HttpStatusCode> StatusAsync(HttpClient client, string expectedPath)
        {
            using var reply = await client.GetAsync(expectedPath, Token);
            return reply.StatusCode;
        }

        static LibraryJobReadbackTests.JobRecord Project(Wire.LibraryJobListItem row) => new(row.JobId, row.Kind.ToString(), row.Phase.ToString(), row.Revision);

        static BsonDocument Row(Guid id, Guid libraryId, Guid desktop, string kind, string phase, long revision) => new()
        {
            ["_id"] = id, ["LibraryId"] = libraryId, ["OriginInstanceId"] = desktop, ["OperationId"] = Guid.NewGuid(),
            ["Kind"] = kind, ["Status"] = phase, ["Revision"] = revision
        };
    }
}
