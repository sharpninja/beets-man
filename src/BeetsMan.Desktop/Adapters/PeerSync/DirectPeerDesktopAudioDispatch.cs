using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed partial class DirectPeerDesktopNetwork
{
    /// <summary>Resumes accepted audio requests over live routes while the desktop is opted in.</summary>
    /// <remarks>2026-11-30: Keep audio retries independent of decisions and revocations for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    private async Task RunAudioDispatchAsync(DirectPeerIdentityLease identity, CancellationToken token)
    {
        using var timer = new PeriodicTimer(ControlRetryInterval, clock);
        do
        {
            var available = index.Read(true, 0);
            if (!available.IsRunning || available.Candidates.IsEmpty)
                continue;
            if (nativeMedia is not null)
                await ReceiveNativeAudioAsync(identity, token).ConfigureAwait(false);
            var pending = await audio.Store.PendingAudioRequestsAsync(identity.Identity, token).ConfigureAwait(false);
            if (pending is not Outcome<ImmutableArray<DirectPeerPendingAudio>>.Success current)
                continue;
            foreach (var request in current.Value)
            {
                token.ThrowIfCancellationRequested();
                await DeliverDataAsync(identity, request.Peer, (session, wire) => ReceiveRequestedAudioAsync(identity.Identity.InstanceId, request,
                    session, wire, token), token).ConfigureAwait(false);
            }
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    /// <summary>Opens the local stage after authenticating the sender and records permanent failures.</summary>
    /// <remarks>2026-11-30: Retain verified bytes on disconnect and expose terminal errors for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    private async Task ReceiveRequestedAudioAsync(Guid localId, DirectPeerPendingAudio request, DirectPeerPairingSession session,
        CancellationToken wire, CancellationToken lifetime)
    {
        var pull = request.Pull;
        string? failure;
        try
        {
            using var directory = DirectPeerAudioDestination.OpenStaging(request.Root, pull.Describe.AgreementId, pull.TransferId);
            await using var staging = directory.OpenStagingStream();
            var result = await session.ReceiveAudioToAsync(pull, audio.Store, request.Root, staging, wire).ConfigureAwait(false);
            failure = LiteDbDesktopPlaylistStore.AudioFailureCode(result);
        }
        catch (InvalidDataException error)
        {
            logger.LogWarning(error, "An audio request found an invalid local staging path.");
            failure = "direct-peer-audio-staging-invalid";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(error, "The private audio staging path is temporarily unavailable.");
            return;
        }
        if (failure is not null)
            await audio.Store.FailAudioRequestAsync(localId, pull.TransferId, failure, lifetime).ConfigureAwait(false);
    }
}
