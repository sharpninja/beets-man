using System.Runtime.Versioning;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the current-user CNG key lifetime with a fresh, isolated desktop store.</summary>
/// <remarks>2026-11-29: Bind TEST-PEERSYNC-001 identity persistence to the native Windows key provider.</remarks>
[Trait("Platform", "Windows")]
[SupportedOSPlatform("windows")]
public sealed class DirectPeerWindowsKeyVaultTests
{
    /// <summary>Reopens the same non-exportable Windows key and refuses to recreate it after loss.</summary>
    [Fact]
    public async Task CurrentUserCngKey_ReopensAndFailsClosedAfterLoss()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-peer-cng-");
        var path = Path.Combine(directory.FullName, "catalog.db");
        var vault = new OperatingSystemDirectPeerKeyVault();
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        string? fixtureKey = null;
        try
        {
            DirectPeerPublicIdentity first;
            using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            {
                var keyReference = $"BeetsMan.DirectPeer.{store.StoreId:N}";
                Assert.False(CngKey.Exists(keyReference, provider));
                fixtureKey = keyReference;
                var service = new DirectPeerIdentityService(store.StoreId, store, vault, TimeProvider.System);
                using var lease = Assert.IsType<Outcome<DirectPeerIdentityLease>.Success>(await service.OpenAsync(token)).Value;
                first = lease.Identity;
                using var key = CngKey.Open(fixtureKey, provider);
                Assert.Equal(CngExportPolicies.None, key.ExportPolicy);
                Assert.Throws<CryptographicException>(() => key.Export(CngKeyBlobFormat.Pkcs8PrivateBlob));
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
            var reader = new DirectPeerIdentityService(reopened.StoreId, reopened, vault, TimeProvider.System);
            using (var lease = Assert.IsType<Outcome<DirectPeerIdentityLease>.Success>(await reader.OpenAsync(token)).Value)
            {
                Assert.Equal(first.InstanceId, lease.Identity.InstanceId);
                Assert.True(first.SubjectPublicKeyInfo.AsSpan().SequenceEqual(lease.Identity.SubjectPublicKeyInfo.AsSpan()));
                var digest = new string('2', 64);
                Assert.True(DirectPeerAgreementProof.Verify(digest, first, lease.Sign(digest, DirectPeerProofKind.Approve)));
            }

            using (var key = CngKey.Open(fixtureKey, provider))
                key.Delete();
            var missing = Assert.IsType<Outcome<DirectPeerIdentityLease>.DependencyFailure>(await reader.OpenAsync(token));
            Assert.Equal("direct-peer-local-key-missing", missing.Code);
            Assert.False(CngKey.Exists(fixtureKey, provider));
            var retained = Assert.IsType<Outcome<DirectPeerIdentityRecord?>.Success>(await reader.ReadRememberedAsync(token)).Value;
            Assert.Equal(first.InstanceId, Assert.IsType<DirectPeerIdentityRecord>(retained).Identity.InstanceId);
        }
        finally
        {
            if (fixtureKey is not null && CngKey.Exists(fixtureKey, provider))
            {
                using var key = CngKey.Open(fixtureKey, provider);
                key.Delete();
            }
            directory.Delete(recursive: true);
        }
    }
}
