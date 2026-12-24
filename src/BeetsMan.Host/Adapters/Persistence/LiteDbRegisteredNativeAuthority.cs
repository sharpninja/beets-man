using BeetsMan.Host.Application;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    private readonly SemaphoreSlim registeredNativeEffect = new(1, 1);

    /// <inheritdoc />
    ValueTask<IDisposable> IHostRegisteredNativeEditStore.EnterNativeEffectAsync(CancellationToken token) =>
        EnterRegisteredNativeEffectAsync(token);

    /// <summary>Shares the native effect boundary without holding the short database write lane across a worker call.</summary>
    /// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-mutual-enrollment orders physical apply and revocation on the same Host owner.</remarks>
    /// <param name="token">Cancels waiting to enter the effect boundary.</param>
    /// <returns>A lease released after the effect or consent update has committed.</returns>
    private async ValueTask<IDisposable> EnterRegisteredNativeEffectAsync(CancellationToken token)
    {
        await registeredNativeEffect.WaitAsync(token).ConfigureAwait(false);
        return new RegisteredNativeEffectLease(registeredNativeEffect);
    }

    private sealed class RegisteredNativeEffectLease(SemaphoreSlim owner) : IDisposable
    {
        private SemaphoreSlim? held = owner;

        public void Dispose() => Interlocked.Exchange(ref held, null)?.Release();
    }
}
