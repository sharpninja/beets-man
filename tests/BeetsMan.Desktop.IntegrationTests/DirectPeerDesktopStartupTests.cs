using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the direct sync routes and socket lifetime from the standalone desktop entry point.</summary>
/// <remarks>2026-11-29: Bind TEST-PEERSYNC-001 to isolated profiles and a disposable signing key vault.</remarks>
[Trait("Category", "NetworkIntegration")]
public sealed partial class DirectPeerDesktopStartupTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-peer-startup-");
    private readonly Guid library = Guid.NewGuid();
    private readonly Guid origin = Guid.NewGuid();

    /// <summary>Persists opt-in and opt-out through startup, retry, and shutdown without needing a library host.</summary>
    [Fact]
    public async Task StandaloneDiscovery_RecoversAndRestoresOnlyTheSavedChoice()
    {
        using var vault = new FixtureKeyVault(failFirst: true);
        var token = TestContext.Current.CancellationToken;
        DirectPeerDiscoveryState initial;
        Outcome<DirectPeerDiscoveryState> stale;
        Outcome<DirectPeerDiscoveryState> failed;
        DirectPeerDiscoveryState idle;
        DirectPeerDiscoveryState retried;
        await using (var desktop = CreateDesktop(vault))
        {
            var workspace = await OpenAsync(desktop, token);
            initial = (await ReadAsync(workspace, token)).Discovery;
            Assert.Empty(vault.CreateAttempts);
            // Generic preference mutation does not get to activate discovery or persist consent.
            Assert.IsType<Outcome<EffectivePreference>.Invalid>(await workspace.SendAsync(
                new SetLocalOverride("direct-peer.discoveryEnabled", new PreferenceValue.Flag(true), 0), Command(), token));
            stale = await workspace.SendAsync(new SetPeerDiscoveryEnabled(true, 99), Command(), token);
            Assert.Empty(vault.CreateAttempts);
            failed = await workspace.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token);
            idle = (await ReadAsync(workspace, token)).Discovery;
            retried = Success(await workspace.SendAsync(new SetPeerDiscoveryEnabled(true, idle.PreferenceRevision), Command(), token));
        }

        DirectPeerDiscoveryState restarted;
        DirectPeerDiscoveryState disabled;
        await using (var desktop = CreateDesktop(vault))
        {
            var workspace = await OpenAsync(desktop, token);
            restarted = (await ReadAsync(workspace, token)).Discovery;
            disabled = Success(await workspace.SendAsync(new SetPeerDiscoveryEnabled(false, restarted.PreferenceRevision), Command(), token));
        }

        await using var reopened = CreateDesktop(vault);
        var reopenedWorkspace = await OpenAsync(reopened, token);
        var reopenedOff = (await ReadAsync(reopenedWorkspace, token)).Discovery;
        DirectPeerActivationAssertions.Verify(new(initial, stale, failed, idle, retried, restarted, disabled, reopenedOff, [.. vault.CreateAttempts]));
    }

    /// <summary>Finds the real advertised endpoint and exposes its received proposal as pending without granting agreement authority.</summary>
    [Fact]
    public async Task StandaloneDiscovery_AdvertisedPortAcceptsAnAuthenticatedPendingProposal()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var clock = TimeProvider.System;
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var target = CreateDesktop(targetVault);
        var workspace = await OpenAsync(target, token);
        Success(await workspace.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));

        using var probeVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var probeStore = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "probe.db"), allowCreate: true);
        var probeJournal = new DirectPeerAgreementJournal(probeStore, clock);
        using var probeIdentity = Success(await new DirectPeerIdentityService(probeStore.StoreId, probeStore, probeVault, clock).OpenAsync(token));
        var probeIndex = new DirectPeerDiscoveryIndex(clock);
        await using var browse = DirectPeerLanDiscovery.Start($"Proposal fixture {Guid.NewGuid():N}", 17841, probeIndex, clock, NullLogger.Instance);
        var advertised = await WaitForAsync(() => probeIndex.Read(true, 1).Candidates
            .Where(candidate => string.Equals(candidate.DisplayName, Environment.MachineName, StringComparison.Ordinal))
            .Select(candidate => probeIndex.Resolve(candidate.Id, candidate.Revision))
            .OfType<Outcome<DirectPeerAdvertisement>.Success>().Select(route => route.Value).FirstOrDefault(), token);

        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(IPAddress.Parse(advertised.Address), advertised.Port, token);
        await using var channel = await DirectPeerControlChannel.ConnectAsync(tcp.GetStream(), probeIdentity.Certificate, targetVault.PublicKey, clock, token);
        var sender = await DirectPeerPairingSession.OpenAsync(channel, probeJournal, probeIdentity.Identity, expectedPeer: null, token);
        var proposalId = Guid.NewGuid();
        var terms = new DirectPeerTerms(library, probeIdentity.Identity.InstanceId, DirectPeerRecordKinds.Catalog,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var offered = Success(await sender.OfferAsync(proposalId, terms, clock.GetUtcNow().AddMinutes(2), Guid.NewGuid(), token));

        DirectPeerState? current = null;
        var review = await WaitForAsync(async () =>
        {
            current = await ReadAsync(workspace, token);
            return current.Proposals.FirstOrDefault(item => item.ProposalId == proposalId);
        }, token);
        Assert.Equal(offered.TermsDigest, review.TermsDigest);
        Assert.Equal(terms, review.Terms);
        Assert.Equal(sender.Peer.InstanceId, review.Responder.InstanceId);
        Assert.Equal(probeIdentity.Identity.InstanceId, review.Initiator.InstanceId);
        Assert.Equal(DirectPeerProposalStatus.Pending, review.Status);
        Assert.False(review.LocallyApproved);
        Assert.False(review.RemotelyApproved);
        Assert.Empty(Assert.IsType<DirectPeerState>(current).Agreements);
        Assert.IsType<Outcome<DirectPeerState>.Invalid>(await workspace.QueryAsync(new GetDirectPeerState(proposalId), Request(), token));

        Success(await workspace.SendAsync(new SetPeerDiscoveryEnabled(false, 1), Command(), token));
        var retained = await ReadAsync(workspace, token);
        Assert.False(retained.Discovery.IsRunning);
        Assert.Equal(review, Assert.Single(retained.Proposals));
        using var staleRoute = new TcpClient(AddressFamily.InterNetwork);
        await Assert.ThrowsAsync<SocketException>(async () => await staleRoute.ConnectAsync(IPAddress.Parse(advertised.Address), advertised.Port, token));
    }

    private DesktopStartup CreateDesktop(IDirectPeerKeyVault vault, DirectoryInfo? profile = null, Guid? configuredLibrary = null,
        IDesktopPlaybackOutput? output = null, IUiScheduler? presentationScheduler = null)
    {
        var root = (profile ?? directory).FullName;
        var defaults = JsonBootstrapFile.ResolveDefaults(root, Path.Combine(root, "Music"));
        return new(defaults, [], configuredLibrary ?? library, origin, _ => output ?? new PluginWorkerIntegrationTests.TestPlaybackOutput(),
            presentationScheduler: presentationScheduler, directPeerKeyVault: vault);
    }

    private static async Task<IRequestDispatcher> OpenAsync(DesktopStartup desktop, CancellationToken token) =>
        Assert.IsAssignableFrom<IRequestDispatcher>(Success(await desktop.StartAsync(token)).Workspace);

    private async Task<DirectPeerState> ReadAsync(IRequestDispatcher workspace, CancellationToken token) =>
        Success(await workspace.QueryAsync(new GetDirectPeerState(), Request(), token));

    private RequestContext Request() => new(Guid.NewGuid(), origin);

    private CommandContext Command() => new(Request(), Guid.NewGuid());

    private static T Success<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    private static Task<T> WaitForAsync<T>(Func<T?> lookup, CancellationToken token) where T : class =>
        WaitForAsync(() => Task.FromResult(lookup()), token);

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> lookup, CancellationToken token) where T : class
    {
        while (true)
        {
            if (await lookup().ConfigureAwait(false) is { } found)
                return found;
            await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose() => directory.Delete(recursive: true);

    private sealed class FixtureKeyVault(bool failFirst = false, bool useWindowsKeyForTls = false) : IDirectPeerKeyVault, IDisposable
    {
        private readonly OperatingSystemDirectPeerKeyVault nativeVault = new();
        private ECDsa? key;
        private string? nativeReference;
        internal List<bool> CreateAttempts { get; } = [];
        internal ImmutableArray<byte> PublicKey { get; private set; }

        public async Task<ECDsa?> OpenAsync(string keyReference, bool canCreate, CancellationToken token)
        {
            CreateAttempts.Add(canCreate);
            if (failFirst && CreateAttempts.Count == 1)
                throw new IOException("Fixture vault unavailable.");

            // Schannel needs an OS key reference. The fixture uses its own random store ID and removes only that key.
            if (useWindowsKeyForTls && OperatingSystem.IsWindows())
            {
                if (nativeReference is null && canCreate)
                {
                    Assert.False(CngKey.Exists(keyReference, CngProvider.MicrosoftSoftwareKeyStorageProvider));
                    nativeReference = keyReference;
                }
                var native = await nativeVault.OpenAsync(keyReference, canCreate, token).ConfigureAwait(false);
                if (native is not null)
                    PublicKey = [.. native.ExportSubjectPublicKeyInfo()];
                return native;
            }

            if (key is null && canCreate)
                key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            if (key is null)
                return null;
            PublicKey = [.. key.ExportSubjectPublicKeyInfo()];
            return ECDsa.Create(key.ExportParameters(includePrivateParameters: true));
        }

        public void Dispose()
        {
            key?.Dispose();
            if (OperatingSystem.IsWindows() && nativeReference is { } reference && CngKey.Exists(reference, CngProvider.MicrosoftSoftwareKeyStorageProvider))
            {
                using var retained = CngKey.Open(reference, CngProvider.MicrosoftSoftwareKeyStorageProvider);
                retained.Delete();
            }
        }
    }
}
