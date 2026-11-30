using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Exercises exact approval, refusal, and offline revocation through both standalone dispatchers.</summary>
    /// <remarks>2026-11-29: Bind TEST-PEERSYNC-001 decisions to actual LiteDB, TLS and discovery after restart.</remarks>
    [Fact]
    public async Task StandalonePairing_DecisionsConvergeAndOfflineRevocationSurvivesBothRestarts()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(42));
        var token = deadline.Token;
        using var sourceVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var targetVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        var targetDirectory = directory.CreateSubdirectory("target-decisions");
        await using var source = CreateDesktop(sourceVault);
        await using var target = CreateDesktop(targetVault, targetDirectory);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(target, token);
        Success(await left.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        Success(await right.SendAsync(new SetPeerDiscoveryEnabled(true, 0), Command(), token));
        var local = Assert.IsType<DirectPeerIdentity>((await ReadAsync(left, token)).LocalIdentity);
        var terms = new DirectPeerTerms(library, local.InstanceId, DirectPeerRecordKinds.Catalog,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
        var offered = await ProposeAsync(left, terms, token);
        var id = offered.Receipt.ProposalId;

        var initial = Decision(offered.Receipt);
        var wrong = await left.SendAsync(initial with { ConfirmedFingerprint = new string('0', 64) }, Command(), token);
        var stale = await left.SendAsync(initial with { ExpectedRevision = long.MaxValue }, Command(), token);
        Assert.Empty((await ReadAsync(left, token)).Agreements);
        Assert.Empty((await ReadAsync(right, token)).Agreements);
        var firstOperation = Command();
        var first = Success(await left.SendAsync(initial, firstOperation, token));
        var remotePending = await WaitProposalAsync(right, id, proposal => proposal.RemotelyApproved, token);
        Assert.Equal(DirectPeerProposalStatus.Pending, remotePending.Status);
        Assert.Empty((await ReadAsync(right, token)).Agreements);

        var second = Success(await right.SendAsync(Decision(remotePending), Command(), token));
        var localActive = await WaitAgreementAsync(left, id, revoked: false, token);
        var remoteActive = await WaitAgreementAsync(right, id, revoked: false, token);
        var replay = Success(await left.SendAsync(initial, new(Request(), firstOperation.OperationId), token));
        var changed = await left.SendAsync(initial with { Approve = false }, new(Request(), firstOperation.OperationId), token);

        var declined = await ProposeAsync(left, terms, token);
        var reviewedDecline = await WaitProposalAsync(right, declined.Receipt.ProposalId, _ => true, token);
        var refusal = Success(await right.SendAsync(Decision(reviewedDecline) with { Approve = false, ConfirmedFingerprint = null }, Command(), token));
        Assert.Null(refusal.AgreementId);
        var refused = await WaitProposalAsync(left, declined.Receipt.ProposalId, proposal => proposal.Status == DirectPeerProposalStatus.Refused, token);
        var approveRefused = await left.SendAsync(Decision(refused), Command(), token);

        Success(await left.SendAsync(new SetPeerDiscoveryEnabled(false, 1), Command(), token));
        var withdrawal = new RevokeDirectPeerAgreement(id, localActive.Revision);
        var revokeOperation = Command();
        var offline = Success(await left.SendAsync(withdrawal, revokeOperation, token));
        Assert.True(Assert.Single((await ReadAsync(left, token)).Agreements).IsRevoked);
        Assert.False(Assert.Single((await ReadAsync(right, token)).Agreements).IsRevoked);
        await source.DisposeAsync();
        await target.DisposeAsync();

        await using var reopenedSource = CreateDesktop(sourceVault);
        await using var reopenedTarget = CreateDesktop(targetVault, targetDirectory);
        var leftAgain = await OpenAsync(reopenedSource, token);
        var rightAgain = await OpenAsync(reopenedTarget, token);
        Assert.True(Assert.Single((await ReadAsync(leftAgain, token)).Agreements).IsRevoked);
        Assert.False(Assert.Single((await ReadAsync(rightAgain, token)).Agreements).IsRevoked);
        Success(await leftAgain.SendAsync(new SetPeerDiscoveryEnabled(true, 2), Command(), token));
        var rediscovered = await WaitForAsync(() => DiscoverAsync(leftAgain, token), token);
        Assert.NotEqual(offered.Request.CandidateId, rediscovered.Id);
        var rightRevoked = await WaitAgreementAsync(rightAgain, id, revoked: true, token);
        var leftRevoked = await WaitAgreementAsync(leftAgain, id, revoked: true, token);
        var observed = await WaitForAsync(async () =>
        {
            var result = Success(await leftAgain.SendAsync(withdrawal, new(Request(), revokeOperation.OperationId), token));
            return result.AwaitingPeerObservation ? null : result;
        }, token);

        var late = await leftAgain.SendAsync(initial with { ExpectedRevision = leftRevoked.Revision }, Command(), token);
        Assert.Contains(Assert.IsType<Outcome<DirectPeerProposalDecision>.Invalid>(late).Issues,
            issue => string.Equals(issue.Code, "agreement-revoked", StringComparison.Ordinal));
        DirectPeerDecisionAssertions.Verify(new(id, wrong, stale, first, replay, changed, second, localActive, remoteActive,
            offline, leftRevoked, rightRevoked, observed, refused, approveRefused));
    }

    private Task<CreatedOffer> ProposeAsync(IRequestDispatcher dispatcher, DirectPeerTerms terms, CancellationToken token)
    {
        var operation = Command();
        return WaitForAsync(async () =>
        {
            var candidate = await DiscoverAsync(dispatcher, token);
            if (candidate is null)
                return null;
            var command = new CreateDirectPeerProposal(candidate.Id, candidate.Revision, terms);
            var result = await dispatcher.SendAsync(command, operation, token);
            return result is Outcome<DirectPeerProposalReview>.Conflict { Code: "direct-peer-candidate-changed" }
                ? null : new CreatedOffer(command, Success(result));
        }, token);
    }

    private Task<DirectPeerProposalReview> WaitProposalAsync(IRequestDispatcher dispatcher, Guid id, Func<DirectPeerProposalReview, bool> eligible,
        CancellationToken token) => WaitForAsync(async () => (await ReadAsync(dispatcher, token).ConfigureAwait(false)).Proposals
            .FirstOrDefault(item => item.ProposalId == id && eligible(item)), token);

    private Task<DirectPeerAgreementProjection> WaitAgreementAsync(IRequestDispatcher dispatcher, Guid id, bool revoked, CancellationToken token) =>
        WaitForAsync(async () => (await ReadAsync(dispatcher, token).ConfigureAwait(false)).Agreements
            .FirstOrDefault(item => item.AgreementId == id && item.IsRevoked == revoked), token);

    private static DecideDirectPeerProposal Decision(DirectPeerProposalReview review) =>
        new(review.ProposalId, review.Revision, review.TermsDigest, true, review.Fingerprint);
}
