using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Dispatches the outgoing proposal and verifies the same durable review on both desktops.</summary>
    /// <remarks>2026-11-29: Bind the TEST-PEERSYNC-001 exact replay and stale selection checks to normal standalone startup.</remarks>
    [Fact]
    public async Task StandalonePairing_DispatchesOneExactOfferAndReplaysItOffline()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(24));
        var token = deadline.Token;
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        var recipientDirectory = directory.CreateSubdirectory("recipient");
        await using var source = CreateDesktop(sourceVault);
        await using var target = CreateDesktop(targetVault, recipientDirectory);
        var sourceWorkspace = await OpenAsync(source, token);
        var targetWorkspace = await OpenAsync(target, token);
        Success(await sourceWorkspace.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        Success(await targetWorkspace.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        var local = Assert.IsType<DirectPeerIdentity>((await ReadAsync(sourceWorkspace, token)).LocalIdentity);
        var remoteIdentity = Assert.IsType<DirectPeerIdentity>((await ReadAsync(targetWorkspace, token)).LocalIdentity);
        var terms = new DirectPeerTerms(library, local.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.InitiatorToResponder);
        var first = await WaitForAsync(() => DiscoverAsync(sourceWorkspace, token), token);
        var stale = await sourceWorkspace.SendAsync(new CreateDirectPeerProposal(first.Id, long.MaxValue, terms), Command(), token);
        Assert.Empty((await ReadAsync(targetWorkspace, token)).Proposals);

        var operation = Command();
        var created = await WaitForAsync(async () =>
        {
            var candidate = await DiscoverAsync(sourceWorkspace, token);
            if (candidate is null)
                return null;
            var command = new CreateDirectPeerProposal(candidate.Id, candidate.Revision, terms);
            var result = await sourceWorkspace.SendAsync(command, operation, token);
            return result is Outcome<DirectPeerProposalReview>.Conflict { Code: "direct-peer-candidate-changed" }
                ? null : new CreatedOffer(command, Success(result));
        }, token);

        var targetState = await ReadAsync(targetWorkspace, token);
        var remote = Assert.Single(targetState.Proposals);
        Assert.Equal(remoteIdentity, remote.Responder);
        Assert.Equal(local, remote.Initiator);
        await target.DisposeAsync();
        Success(await sourceWorkspace.SendAsync(new SetPeerDiscoveryEnabled(false, 1), Command(), token));
        await source.DisposeAsync();

        await using var reopened = CreateDesktop(sourceVault);
        var restoredWorkspace = await OpenAsync(reopened, token);
        var replay = Success(await restoredWorkspace.SendAsync(created.Request, new(Request(), operation.OperationId), token));
        var changed = await restoredWorkspace.SendAsync(created.Request with { Terms = terms with { AudioDirections = DirectPeerDirections.None } },
            new(Request(), operation.OperationId), token);
        var saved = await ReadAsync(restoredWorkspace, token);
        Assert.False(saved.Discovery.IsRunning);
        Assert.Equal(created.Receipt, Assert.Single(saved.Proposals));
        DirectPeerOfferAssertions.Verify(new(operation.OperationId, terms, created.Receipt, remote, replay, changed, stale,
            saved.Proposals.Length, targetState.Proposals.Length, saved.Agreements.Length + targetState.Agreements.Length));
    }

    private async Task<DirectPeerCandidate?> DiscoverAsync(IRequestDispatcher workspace, CancellationToken token) =>
        (await ReadAsync(workspace, token).ConfigureAwait(false)).Discovery.Candidates.FirstOrDefault(item =>
            string.Equals(item.DisplayName, Environment.MachineName, StringComparison.Ordinal));

    private sealed record CreatedOffer(CreateDirectPeerProposal Request, DirectPeerProposalReview Receipt);

    /// <summary>Recovers an interrupted offer with the original nonce pair and rejects a replaced responder ticket.</summary>
    /// <remarks>2026-11-29: Verify TEST-PEERSYNC-001 replay from durable store readback before and after recipient delivery.</remarks>
    [Fact]
    public async Task ProposalDelivery_RetainsExactTranscriptAcrossLostConnectionsAndRestarts()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(24));
        var token = deadline.Token;
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        var sourcePath = Path.Combine(directory.FullName, "outgoing.db");
        var targetPath = Path.Combine(directory.FullName, "incoming.db");
        var clock = TimeProvider.System;
        var proposal = Guid.NewGuid();
        DirectPeerProposalReview original;

        using (var sourceStore = LiteDbDesktopPlaylistStore.Open(sourcePath, allowCreate: true))
        using (var targetStore = LiteDbDesktopPlaylistStore.Open(targetPath, allowCreate: true))
        {
            var sourceJournal = new DirectPeerAgreementJournal(sourceStore, clock);
            var targetJournal = new DirectPeerAgreementJournal(targetStore, clock);
            using var source = Success(await new DirectPeerIdentityService(sourceStore.StoreId, sourceStore, sourceVault, clock).OpenAsync(token));
            using var target = Success(await new DirectPeerIdentityService(targetStore.StoreId, targetStore, targetVault, clock).OpenAsync(token));
            var terms = new DirectPeerTerms(library, source.Identity.InstanceId, DirectPeerRecordKinds.Playlist,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
            var command = new CreateDirectPeerProposal(Guid.NewGuid(), 1, terms);
            original = await ExchangeAsync(source, target, sourceJournal, targetJournal, async (sender, incoming, _, sendingChannel, cancellation) =>
            {
                var (transcript, ticket) = await sender.RequestOfferTicketAsync(proposal, terms, clock.GetUtcNow().AddMinutes(2), Guid.NewGuid(), cancellation);
                var admitted = Success(await sourceJournal.AdmitOfferAsync(command, transcript, source.Identity, target.Identity, ticket, cancellation));
                Assert.False(admitted.Delivered);
                await sendingChannel.DisposeAsync();
                Assert.IsType<Outcome<DirectPeerAgreementState>.Invalid>(await incoming);
                return admitted.Proposal.DescribeInitialOffer();
            }, token);
            Assert.Null(Success(await targetJournal.ReadAsync(proposal, token)));
        }

        using var sourceReopened = LiteDbDesktopPlaylistStore.Open(sourcePath, allowCreate: false);
        using var targetReopened = LiteDbDesktopPlaylistStore.Open(targetPath, allowCreate: false);
        var outgoing = new DirectPeerAgreementJournal(sourceReopened, clock);
        var incomingJournal = new DirectPeerAgreementJournal(targetReopened, clock);
        using var initiator = Success(await new DirectPeerIdentityService(sourceReopened.StoreId, sourceReopened, sourceVault, clock).OpenAsync(token));
        using var responder = Success(await new DirectPeerIdentityService(targetReopened.StoreId, targetReopened, targetVault, clock).OpenAsync(token));
        var retained = Assert.IsType<DirectPeerOfferAdmission>(Success(await outgoing.ReadOfferAsync(initiator.Identity.InstanceId, proposal, token)));
        Assert.False(retained.Delivered);

        var tampered = retained with { ResponderTicket = [0x30, .. retained.ResponderTicket] };
        await ExchangeAsync(initiator, responder, outgoing, incomingJournal, async (sender, incoming, receivingChannel, _, cancellation) =>
        {
            var publishing = sender.PublishOfferAsync(tampered, Guid.NewGuid(), cancellation);
            Assert.IsType<Outcome<DirectPeerAgreementState>.Invalid>(await incoming);
            await receivingChannel.DisposeAsync();
            await Assert.ThrowsAsync<InvalidDataException>(() => publishing);
            return true;
        }, token);
        Assert.Null(Success(await incomingJournal.ReadAsync(proposal, token)));

        // Leave the local admission pending after receiving the first response, as when the app stops before recording it.
        var delivered = await ExchangeAsync(initiator, responder, outgoing, incomingJournal, async (sender, incoming, _, _, cancellation) =>
        {
            var digest = await sender.PublishOfferAsync(retained, Guid.NewGuid(), cancellation);
            Assert.Equal(original.TermsDigest, digest);
            return Success(await incoming).DescribeInitialOffer();
        }, token);
        Assert.Equal(original, delivered);
        Assert.False(Assert.IsType<DirectPeerOfferAdmission>(Success(await outgoing.ReadOfferAsync(initiator.Identity.InstanceId, proposal, token))).Delivered);

        var confirmed = await ExchangeAsync(initiator, responder, outgoing, incomingJournal, async (sender, incoming, _, _, cancellation) =>
        {
            var digest = await sender.PublishOfferAsync(retained, Guid.NewGuid(), cancellation);
            Assert.Equal(original, Success(await incoming).DescribeInitialOffer());
            return Success(await outgoing.ConfirmOfferAsync(proposal, initiator.Identity, responder.Identity, digest, cancellation));
        }, token);
        Assert.True(confirmed.Delivered);
        Assert.Equal(original, confirmed.Proposal.DescribeInitialOffer());
        Assert.False(confirmed.Proposal.IsActive);
        Assert.Single(Success(await incomingJournal.ListAsync(null, token)));
    }

    private static Task<T> ExchangeAsync<T>(DirectPeerIdentityLease source, DirectPeerIdentityLease target, DirectPeerAgreementJournal outgoing,
        DirectPeerAgreementJournal incoming, Func<DirectPeerPairingSession, Task<Outcome<DirectPeerAgreementState>>, DirectPeerControlChannel,
            DirectPeerControlChannel, CancellationToken, Task<T>> exchange, CancellationToken token) =>
        DirectPeerControlChannelTests.WithPairAsync(target.Certificate, source.Certificate, source.Identity.SubjectPublicKeyInfo,
            target.Identity.SubjectPublicKeyInfo, async (accepting, initiating, cancellation) =>
            {
                var receiver = DirectPeerPairingSession.OpenAsync(accepting, incoming, target.Identity, source.Identity, cancellation);
                var sender = DirectPeerPairingSession.OpenAsync(initiating, outgoing, source.Identity, target.Identity, cancellation);
                await Task.WhenAll(receiver, sender).ConfigureAwait(false);
                var receiving = receiver.Result.ReceiveDesktopControlAsync(target, TimeProvider.System, cancellation);
                return await exchange(sender.Result, receiving, accepting, initiating, cancellation).ConfigureAwait(false);
            }, token);
}
