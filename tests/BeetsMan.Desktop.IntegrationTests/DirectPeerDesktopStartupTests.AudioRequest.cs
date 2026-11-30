using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;
using static BeetsMan.Testing.DirectPeerAudioStageAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class DirectPeerDesktopStartupTests
{
    /// <summary>Exercises the normal audio request, offline replay and worker publication.</summary>
    /// <remarks>2026-11-30: Bind the audio admission mock assertions to active desktops for TEST-PEERSYNC-001.</remarks>
    [Fact]
    public async Task AudioRequestKeepsItsIdentityWhileOfflineAndAfterPublication()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        var track = Guid.NewGuid();
        var privateLibrary = Guid.NewGuid();
        var profile = directory.CreateSubdirectory("audio-request-receiver");
        var approved = profile.CreateSubdirectory("Approved");
        var sourceSettings = await PrepareBaselineStoreAsync(directory, library, [BaselineTrack(track, "Available source")], token);
        var targetSettings = await PrepareBaselineStoreAsync(profile, privateLibrary, [BaselineTrack(track, "Private same ID")], token);
        var sourceMedia = Path.Combine(Directory.CreateDirectory(Path.Combine(sourceSettings.MusicRoot, "test")).FullName, "clip.flac");
        var privateMedia = Path.Combine(Directory.CreateDirectory(Path.Combine(targetSettings.MusicRoot, "test")).FullName, "clip.flac");
        await File.WriteAllBytesAsync(sourceMedia, Expected, token);
        byte[] privateBytes = [5, 13, 21];
        await File.WriteAllBytesAsync(privateMedia, privateBytes, token);

        using var leftVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        using var rightVault = new FixtureKeyVault(useWindowsKeyForTls: true);
        await using var source = CreateDesktop(leftVault);
        await using var receiver = CreateDesktop(rightVault, profile, privateLibrary);
        var left = await OpenAsync(source, token);
        var right = await OpenAsync(receiver, token);
        var root = Success(await right.SendAsync(new ApproveDirectPeerReceivingRoot(approved.FullName), Command(), token));
        Assert.Equal(root, Success(await right.SendAsync(new ApproveDirectPeerReceivingRoot(approved.FullName + Path.DirectorySeparatorChar), Command(), token)));
        Assert.Equal(root, Assert.Single(Success(await right.QueryAsync(new GetDirectPeerReceivingRoots(), Request(), token))));
        Assert.IsType<Outcome<DirectPeerReceivingRoot>.Invalid>(await right.SendAsync(new ApproveDirectPeerReceivingRoot("relative"), Command(), token));

        var (agreement, _) = await StartAuthoringPairAsync(left, right, token,
            DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, root.Id);
        var review = Success(await right.QueryAsync(new GetDirectPeerAudioTrack(agreement, track), Request(), token));
        Assert.Equal(root.Id, review.ReceivingRootId);
        var request = new RequestDirectPeerAudio(agreement, review.AgreementRevision, track, review.MediaVersion);
        var unbound = await left.SendAsync(request, Command(), token);
        var rootRequired = unbound is Outcome<DirectPeerAudioAdmission>.Invalid { Issues: [{ Code: "direct-peer-audio-root-required" }] };
        Success(await left.SendAsync(new SetPeerDiscoveryEnabled(false, 1), Command(), token));

        var operation = Guid.NewGuid();
        var initial = Success(await right.SendAsync(request, new(Request(), operation), token));
        var queued = Assert.Single(Success(await right.QueryAsync(new GetDirectPeerState(agreement), Request(), token)).Transfers);
        var changed = await right.SendAsync(request with { TrackId = Guid.NewGuid() }, new(Request(), operation), token);
        var stale = await right.SendAsync(request with { ReviewedMediaVersion = review.MediaVersion with { OperationId = Guid.NewGuid() } }, Command(), token);
        await receiver.DisposeAsync();

        await using var reopened = CreateDesktop(rightVault, profile, privateLibrary);
        var restarted = await OpenAsync(reopened, token);
        Assert.Equal(root, Assert.Single(Success(await restarted.QueryAsync(new GetDirectPeerReceivingRoots(), Request(), token))));
        var replay = Success(await restarted.SendAsync(request, new(Request(), operation), token));
        var afterRestart = Assert.Single(Success(await restarted.QueryAsync(new GetDirectPeerState(agreement), Request(), token)).Transfers);
        var destination = Path.Combine(approved.FullName, "test", "clip.flac");
        var offline = initial.Status == DirectPeerAudioStatus.Queued && initial == queued && initial == afterRestart && !File.Exists(destination);

        Success(await left.SendAsync(new SetPeerDiscoveryEnabled(true, 2), Command(), token));
        var available = await WaitForAsync(async () => Success(await restarted.QueryAsync(new GetDirectPeerState(agreement), Request(), token))
            .Transfers.SingleOrDefault(item => item.TransferId == operation && item.Status == DirectPeerAudioStatus.Available), token);
        Assert.Equal(Expected.Length, available.TotalBytes);
        Assert.Equal(Expected.Length, available.VerifiedBytes);
        Assert.Equal(Digest(Expected), available.ContentDigest);
        Assert.Equal(initial, Success(await restarted.SendAsync(request, new(Request(), operation), token)));
        Assert.Equal(privateBytes, await File.ReadAllBytesAsync(privateMedia, token));
        VerifyRequestAdmission(new(initial.TransferId, replay.TransferId, available.TransferId, offline,
            changed is Outcome<DirectPeerAudioAdmission>.Conflict { Code: "direct-peer-operation-reused" },
            stale is Outcome<DirectPeerAudioAdmission>.Conflict { Code: "direct-peer-audio-version-changed" }, rootRequired,
            await File.ReadAllBytesAsync(destination, token)), operation);
    }
}
