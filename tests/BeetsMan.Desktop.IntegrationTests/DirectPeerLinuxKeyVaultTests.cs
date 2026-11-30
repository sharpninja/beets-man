using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the Linux Secret Service adapter on the isolated fixture bus.</summary>
/// <remarks>2026-11-29: Verify actual Linux key provisioning for TEST-PEERSYNC-001 and FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
[Trait("Platform", "Linux")]
[Trait("Category", "NativeDesktop")]
public sealed class DirectPeerLinuxKeyVaultTests
{
    /// <summary>Persists an isolated platform key, disposes the first service, and reopens the same signing identity.</summary>
    [Fact]
    public async Task SecretServiceReopensSamePlatformKey()
    {
        var fixture = Environment.GetEnvironmentVariable("BEETSMAN_TEST_PEER_VAULT_ROOT");
        Assert.False(string.IsNullOrWhiteSpace(fixture));
        Assert.Equal(Path.Combine(fixture, "data"), Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
        Assert.Equal(Path.Combine(fixture, "config"), Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
        var path = Path.Combine(fixture, "identity-fixture.db");
        var token = TestContext.Current.CancellationToken;
        DirectPeerPublicIdentity initial;
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
        {
            using var created = await OpenIdentityAsync(store, token);
            initial = created.Identity;
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        using (var current = await OpenIdentityAsync(reopened, token))
        {
            Assert.Equal(initial.InstanceId, current.Identity.InstanceId);
            Assert.True(initial.SubjectPublicKeyInfo.AsSpan().SequenceEqual(current.Identity.SubjectPublicKeyInfo.AsSpan()));
            var digest = new string('D', 64);
            var proof = current.Sign(digest, DirectPeerProofKind.Approve);
            Assert.True(DirectPeerAgreementProof.Verify(digest, initial, proof));
            using var certificateKey = current.Certificate.GetECDsaPublicKey();
            Assert.NotNull(certificateKey);
            Assert.True(certificateKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(initial.SubjectPublicKeyInfo.AsSpan()));
        }

        var reference = $"BeetsMan.DirectPeer.{reopened.StoreId:N}";
        await ClearFixtureKeyAsync(reference, token);
        var vault = new OperatingSystemDirectPeerKeyVault();
        var result = await new DirectPeerIdentityService(reopened.StoreId, reopened, vault, TimeProvider.System).OpenAsync(token);
        Assert.Equal("direct-peer-local-key-missing", Assert.IsType<Outcome<DirectPeerIdentityLease>.DependencyFailure>(result).Code);
        using var replacement = await vault.OpenAsync(reference, canCreate: false, token);
        Assert.Null(replacement);
    }

    private static async Task<DirectPeerIdentityLease> OpenIdentityAsync(LiteDbDesktopPlaylistStore store, CancellationToken token)
    {
        var result = await new DirectPeerIdentityService(store.StoreId, store, new OperatingSystemDirectPeerKeyVault(), TimeProvider.System).OpenAsync(token).ConfigureAwait(false);
        return Assert.IsType<Outcome<DirectPeerIdentityLease>.Success>(result).Value;
    }

    private static async Task ClearFixtureKeyAsync(string reference, CancellationToken token)
    {
        var start = new ProcessStartInfo("/usr/bin/secret-tool") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "clear", "application", "beets-man", "reference", reference })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the fixture key removal.");
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token), process.StandardError.BaseStream.CopyToAsync(Stream.Null, token),
            process.WaitForExitAsync(token)).ConfigureAwait(false);
        Assert.Equal(0, process.ExitCode);
    }
}
