using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Stores local receiving choices and durable audio requests.</summary>
/// <remarks>2026-11-30: Connect the desktop request and progress query for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public interface IDirectPeerAudioWorkspace
{
    /// <summary>Approves or retrieves a locally selected directory without requiring a live peer.</summary>
    Task<Outcome<DirectPeerReceivingRoot>> ApproveReceivingRootAsync(string path, CancellationToken token);

    /// <summary>Lists available approved-root identities and their local paths.</summary>
    Task<Outcome<ImmutableArray<DirectPeerReceivingRoot>>> ReadReceivingRootsAsync(CancellationToken token);

    /// <summary>Reads the current request preconditions from the confirmed shared catalog.</summary>
    Task<Outcome<DirectPeerAudioTrackReview>> ReviewAudioAsync(DirectPeerPublicIdentity local, GetDirectPeerAudioTrack request, CancellationToken token);

    /// <summary>Admits the exact request once and returns its original receipt on replay.</summary>
    Task<Outcome<DirectPeerAudioAdmission>> RequestAudioAsync(DirectPeerPublicIdentity local, RequestDirectPeerAudio request, Guid operationId,
        CancellationToken token);

    /// <summary>Projects saved transfer progress for the current desktop and optional agreement.</summary>
    Task<Outcome<ImmutableArray<DirectPeerAudioAdmission>>> ReadAudioTransfersAsync(Guid localId, Guid? agreementId, CancellationToken token);
}

/// <summary>Maps the direct audio requests and queries onto the normal desktop dispatcher.</summary>
/// <remarks>2026-11-30: Admit approved audio while the peer is offline for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed partial class DirectPeerWorkspaceHandlers : ICommandHandler<ApproveDirectPeerReceivingRoot, DirectPeerReceivingRoot>,
    IQueryHandler<GetDirectPeerReceivingRoots, ImmutableArray<DirectPeerReceivingRoot>>,
    IQueryHandler<GetDirectPeerAudioTrack, DirectPeerAudioTrackReview>, ICommandHandler<RequestDirectPeerAudio, DirectPeerAudioAdmission>
{
    /// <inheritdoc />
    public Task<Outcome<DirectPeerReceivingRoot>> HandleAsync(ApproveDirectPeerReceivingRoot command, CommandContext context, CancellationToken token) =>
        WithAudioAsync(workspace => workspace.ApproveReceivingRootAsync(command.AbsolutePath, token), token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<DirectPeerReceivingRoot>>> HandleAsync(GetDirectPeerReceivingRoots query, RequestContext context,
        CancellationToken token) => WithAudioAsync(workspace => workspace.ReadReceivingRootsAsync(token), token);

    /// <inheritdoc />
    public Task<Outcome<DirectPeerAudioTrackReview>> HandleAsync(GetDirectPeerAudioTrack query, RequestContext context, CancellationToken token) =>
        audio is { } workspace ? WithLocalIdentityAsync(local => workspace.ReviewAudioAsync(local, query, token), token) :
            Task.FromResult(AudioUnavailable<DirectPeerAudioTrackReview>());

    /// <inheritdoc />
    public Task<Outcome<DirectPeerAudioAdmission>> HandleAsync(RequestDirectPeerAudio command, CommandContext context, CancellationToken token)
    {
        if (context.OperationId == Guid.Empty || context.Request.CorrelationId == Guid.Empty)
            return Task.FromResult<Outcome<DirectPeerAudioAdmission>>(new Outcome<DirectPeerAudioAdmission>.Invalid([new("direct-peer-audio-request-invalid")]));
        return audio is { } workspace ? WithLocalIdentityAsync(local => workspace.RequestAudioAsync(local, command, context.OperationId, token), token) :
            Task.FromResult(AudioUnavailable<DirectPeerAudioAdmission>());
    }

    private async Task<Outcome<T>> WithAudioAsync<T>(Func<IDirectPeerAudioWorkspace, Task<Outcome<T>>> action, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed)
                return WorkspaceClosed<T>();
            return audio is { } workspace ? await action(workspace).ConfigureAwait(false) : AudioUnavailable<T>();
        }
        finally { lane.Release(); }
    }

    private async Task<Outcome<DirectPeerState>> AttachAudioTransfersAsync(Outcome<DirectPeerState> result, Guid localId, Guid? agreementId,
        CancellationToken token)
    {
        if (result is not Outcome<DirectPeerState>.Success state || audio is null)
            return result;
        var read = await audio.ReadAudioTransfersAsync(localId, agreementId, token).ConfigureAwait(false);
        return read is Outcome<ImmutableArray<DirectPeerAudioAdmission>>.Success transfers
            ? new Outcome<DirectPeerState>.Success(state.Value with { Transfers = transfers.Value })
            : LibraryBatchHandlers.CopyFailure<ImmutableArray<DirectPeerAudioAdmission>, DirectPeerState>(read);
    }

    private static Outcome<T> AudioUnavailable<T>() => new Outcome<T>.DependencyFailure("direct-peer-audio-workspace-unavailable", false);
}
