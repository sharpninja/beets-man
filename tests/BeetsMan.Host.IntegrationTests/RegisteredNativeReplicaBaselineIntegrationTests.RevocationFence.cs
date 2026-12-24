using System.Security.Cryptography;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.RegisteredHostRevocationFenceAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Verifies both orders at the production boundary between stock native effects and scoped consent.</summary>
    /// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-mutual-enrollment binds a durable revocation and verified publication.</remarks>
    /// <param name="revokeFirst">Whether to revoke during the initial native read or after effect admission.</param>
    [Theory]
    [Trait("Category", "NativeDesktop")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegisteredRevokeBetweenAdmissionAndNativeEffectLeavesNoWrite(bool revokeFirst)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var folder = Directory.CreateTempSubdirectory("beets-host-revoke-native-");
        try
        {
            var operation = Guid.Parse("1c064ed5-d920-436a-9175-ee5ff71f6c52");
            const string approved = "After reviewed mutation";
            var files = Prepare(folder.FullName);
            var stock = new StockRepointOwner();
            var locations = await SeedRepointHostAsync(folder.FullName, files.Database, files.Locations.MusicRoot, stock, token);
            var media = await OccupyAsync(locations, RepointPrevious, token);
            var expectedDigest = Convert.ToHexString(SHA256.HashData(new byte[] { 8, 5, 3 }));
            Assert.Equal(expectedDigest, Sha(media));
            var recipient = RegisteredDesktopFiles.Create(folder.FullName, Desktop);
            var prepared = await PrepareHostRecoveryAsync(files.Database, files.Stage, locations, recipient,
                new ObservedPreparedHostWorker(stock, pauseFirstApply: true), operation, token, approved);
            var resumed = new RevocationPausedWorker(stock, revokeFirst ? NativeWorkerOperation.ReadOutcome : NativeWorkerOperation.Apply);
            var key = new NativeReplicaOperationKey(Library, Agreement, Desktop, operation);
            var revoked = false;
            var accepted = false;
            var committedWhilePaused = false;
            using (var store = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                var edits = new HostRegisteredNativeEdits(Library, locations, resumed, store);
                var enrollment = (IHostNativeReplicaEnrollment)store;
                var applying = edits.SubmitAsync(Library, new AuthenticatedHostInstance(Library, Desktop), prepared.Source, token);
                await resumed.Entered.Task.WaitAsync(token);
                Task<HostOutcome<NativeReplicaEnrollmentSnapshot>> revoking;
                try
                {
                    var consent = prepared.Terms;
                    var command = new NativeReplicaEnrollmentRevocation(Guid.NewGuid(), consent.AgreementRevision, consent.ScopeDigest);
                    revoking = enrollment.RevokeAsync(Library, Agreement, Caller, command, token);
                    if (revokeFirst)
                        committedWhilePaused = Result(await revoking.WaitAsync(token)).State == NativeReplicaEnrollmentState.Revoked;
                    else
                        committedWhilePaused = revoking.IsCompletedSuccessfully &&
                            Result(await revoking).State == NativeReplicaEnrollmentState.Revoked;
                }
                finally { resumed.AllowEffect.TrySetResult(); }

                accepted = await applying is HostOutcome<RegisteredNativeEditReceipt>.Success;
                revoked = Result(await revoking.WaitAsync(token)).State == NativeReplicaEnrollmentState.Revoked;
                var read = Result(await store.ReadNativeApplyAsync(key, token));
                if (!revokeFirst)
                    Assert.Equal(key, read!.Verification!.Operation);
            }

            var finalOwner = Assert.Single((await stock.InspectAsync(locations, token)).Items);
            var stored = ReadRegisteredRecoveryStorage(files.Database, key);
            Verify(new(committedWhilePaused, revoked, accepted, [.. resumed.AppliedOperations],
                Enumerable.Repeat(key.OperationId, stored.Receipts).ToArray(), stored.FeedHead, finalOwner.Title, Sha(media)),
                revokeFirst, operation, 43, "Before", approved, expectedDigest);
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class RevocationPausedWorker(StockRepointOwner stock, NativeWorkerOperation paused) : INativeLibraryWorker
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowEffect { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<Guid> AppliedOperations { get; } = [];

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            if (request.Operation == paused && Entered.TrySetResult())
                await AllowEffect.Task.WaitAsync(token);
            var result = await stock.ExecuteAsync(request, token);
            if (request.Operation == NativeWorkerOperation.Apply && result.Status == NativeWorkerStatus.Success && request.Approval is { } approval)
                AppliedOperations.Add(approval.Intent.Key.OperationId);
            return result;
        }
    }
}
