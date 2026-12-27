using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Reads the desktop-local playback options and reusable profile choices.</summary>
/// <remarks>2026-12-27: Project FR-PLAYBACKPROFILE-001#ac-loudness and ac-genre-eq to Playback Settings.</remarks>
public sealed record GetNativePlaybackSettings : IQuery<NativePlaybackSettingsSnapshot>;

/// <summary>Applies the reviewed local policy draft with its original snapshot.</summary>
/// <remarks>2026-12-27: Protect saved genre order and target from stale Settings edits for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public sealed record SaveNativePlaybackSettings(NativePlaybackPolicy Original, NativePlaybackPolicy Draft) : ICommand<NativePlaybackSettingsSnapshot>;

/// <summary>Contains the exact current playback settings and profile choices.</summary>
/// <remarks>2026-12-27: Use a single typed readback for FR-PLAYBACKPROFILE-001#ac-loudness and ac-genre-eq.</remarks>
public sealed record NativePlaybackSettingsSnapshot(NativePlaybackPolicy Policy, ImmutableArray<NativePlaybackProfile> Profiles);

/// <summary>Routes Playback Settings reads and writes to the desktop-local playback owner.</summary>
/// <remarks>2026-12-27: Bind scoped app-owned preferences before playback preparation for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
public sealed class NativePlaybackSettingsHandlers(INativePlaybackPolicyStore store) :
    IQueryHandler<GetNativePlaybackSettings, NativePlaybackSettingsSnapshot>,
    ICommandHandler<SaveNativePlaybackSettings, NativePlaybackSettingsSnapshot>
{
    /// <summary>Registers the approved private playback settings routes.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterQuery<GetNativePlaybackSettings, NativePlaybackSettingsSnapshot>(this)
        .RegisterCommand<SaveNativePlaybackSettings, NativePlaybackSettingsSnapshot>(this);

    /// <inheritdoc />
    public async Task<Outcome<NativePlaybackSettingsSnapshot>> HandleAsync(GetNativePlaybackSettings query, RequestContext context, CancellationToken token) =>
        await ProjectAsync(await store.ReadPolicyAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Outcome<NativePlaybackSettingsSnapshot>> HandleAsync(SaveNativePlaybackSettings command, CommandContext context,
        CancellationToken token)
    {
        // Read profile choices before the transaction so their read cannot turn an accepted write into a reported failure.
        var profiles = await store.ListProfilesAsync(token).ConfigureAwait(false);
        if (profiles is not Outcome<ImmutableArray<NativePlaybackProfile>>.Success { Value: var available })
            return TransferFailure(profiles);
        var saved = await store.SavePolicyAsync(command.Original, command.Draft, token).ConfigureAwait(false);
        return saved is Outcome<NativePlaybackPolicy>.Success { Value: var policy }
            ? new Outcome<NativePlaybackSettingsSnapshot>.Success(new(policy, available)) : TransferFailure(saved);
    }

    /// <summary>Reads reusable profiles alongside the currently accepted global policy.</summary>
    private async Task<Outcome<NativePlaybackSettingsSnapshot>> ProjectAsync(Outcome<NativePlaybackPolicy> result, CancellationToken token)
    {
        if (result is not Outcome<NativePlaybackPolicy>.Success { Value: var policy })
            return TransferFailure(result);
        var profiles = await store.ListProfilesAsync(token).ConfigureAwait(false);
        return profiles is Outcome<ImmutableArray<NativePlaybackProfile>>.Success { Value: var available }
            ? new Outcome<NativePlaybackSettingsSnapshot>.Success(new(policy, available)) : TransferFailure(profiles);
    }

    /// <summary>Preserves typed storage failures when adapting the result for the application route.</summary>
    private static Outcome<NativePlaybackSettingsSnapshot> TransferFailure<T>(Outcome<T> result) => result switch
    {
        Outcome<T>.Cancelled => new Outcome<NativePlaybackSettingsSnapshot>.Cancelled(),
        Outcome<T>.Invalid invalid => new Outcome<NativePlaybackSettingsSnapshot>.Invalid(invalid.Issues),
        Outcome<T>.Conflict conflict => new Outcome<NativePlaybackSettingsSnapshot>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.DependencyFailure failure => new Outcome<NativePlaybackSettingsSnapshot>.DependencyFailure(failure.Code, failure.Retryable),
        _ => throw new InvalidOperationException("Unexpected playback Settings result.")
    };
}
