using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Tests;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the real peer identity service with a disposable LiteDB file and controllable keys.</summary>
/// <remarks>2026-11-29: Bind TEST-PEERSYNC-001 to FR-PEERSYNC-001#ac-mutual-agreement across restart and key loss.</remarks>
public sealed class DirectPeerIdentityPersistenceTests
{
    /// <summary>Verifies public identity storage, restart, and rejection of missing or changed platform keys.</summary>
    [Fact]
    public async Task IdentityLifetime_MatchesContract()
    {
        var directory = Directory.CreateTempSubdirectory("beets-peer-identity-");
        var token = TestContext.Current.CancellationToken;
        using var vault = new FixtureVault();
        try
        {
            var path = Path.Combine(directory.FullName, "desktop.db");
            DirectPeerPublicIdentity original;
            bool firstKeyPersisted;
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                var service = new DirectPeerIdentityService(store.StoreId, store, vault, TimeProvider.System);
                using var first = Assert.IsType<Outcome<DirectPeerIdentityLease>.Success>(await service.OpenAsync(token)).Value;
                original = first.Identity;
                var digest = new string('C', 64);
                var proof = first.Sign(digest, DirectPeerProofKind.Approve);
                using var certKey = first.Certificate.GetECDsaPublicKey();
                firstKeyPersisted = vault.CreateRequests == 1 && original.InstanceId != Guid.Empty && certKey is not null &&
                    certKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(original.SubjectPublicKeyInfo.AsSpan()) &&
                    DirectPeerAgreementProof.Verify(digest, original, proof);
            }

            bool sameAfterReopen;
            bool missingRejected;
            bool changedRejected;
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
            {
                var service = new DirectPeerIdentityService(store.StoreId, store, vault, TimeProvider.System);
                using var second = Assert.IsType<Outcome<DirectPeerIdentityLease>.Success>(await service.OpenAsync(token)).Value;
                sameAfterReopen = original.InstanceId == second.Identity.InstanceId &&
                    original.SubjectPublicKeyInfo.AsSpan().SequenceEqual(second.Identity.SubjectPublicKeyInfo.AsSpan());
                vault.SelectedKey = VaultKey.Missing;
                missingRejected = IsFailure(await service.OpenAsync(token), "direct-peer-local-key-missing");
                vault.SelectedKey = VaultKey.Different;
                changedRejected = IsFailure(await service.OpenAsync(token), "direct-peer-local-key-mismatch");
            }

            using var database = new LiteDatabase(path);
            var row = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
            Assert.Equal(new[] { "InstanceId", "KeyReference", "PublicKey", "Revision", "_id" }, row.Keys.Order(StringComparer.Ordinal));
            var pinUnchanged = row["InstanceId"].AsGuid == original.InstanceId && row["PublicKey"].AsBinary.AsSpan().SequenceEqual(original.SubjectPublicKeyInfo.AsSpan());
            DirectPeerIdentityAssertions.Verify(new(firstKeyPersisted, sameAfterReopen, missingRejected, changedRejected, pinUnchanged, vault.CreateRequests == 1));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static bool IsFailure(Outcome<DirectPeerIdentityLease> outcome, string code) =>
        outcome is Outcome<DirectPeerIdentityLease>.DependencyFailure { Retryable: false } failure && string.Equals(failure.Code, code, StringComparison.Ordinal);

    private enum VaultKey { Original, Missing, Different }

    /// <summary>Imitates a durable key vault while giving the test control of loss and replacement.</summary>
    private sealed class FixtureVault : IDirectPeerKeyVault, IDisposable
    {
        private readonly ECDsa original = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly ECDsa replacement = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        internal VaultKey SelectedKey { get; set; }
        internal int CreateRequests { get; private set; }

        public Task<ECDsa?> OpenAsync(string keyReference, bool canCreate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.StartsWith("BeetsMan.DirectPeer.", keyReference, StringComparison.Ordinal);
            if (canCreate)
                CreateRequests++;
            if (SelectedKey == VaultKey.Missing)
                return Task.FromResult<ECDsa?>(null);
            var source = SelectedKey == VaultKey.Original ? original : replacement;
            var material = source.ExportPkcs8PrivateKey();
            try
            {
                var key = ECDsa.Create();
                key.ImportPkcs8PrivateKey(material, out _);
                return Task.FromResult<ECDsa?>(key);
            }
            finally { CryptographicOperations.ZeroMemory(material); }
        }

        public void Dispose()
        {
            original.Dispose();
            replacement.Dispose();
        }
    }
}
