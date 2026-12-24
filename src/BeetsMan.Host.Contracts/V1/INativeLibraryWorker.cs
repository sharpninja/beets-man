namespace BeetsMan.Host.Contracts.V1;

/// <summary>Invokes the installed native adapter against the caller's explicitly scoped locations.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract binds desktop and host owners to the same typed beets adapter.</remarks>
public interface INativeLibraryWorker
{
    /// <summary>Completes one native request and returns its typed outcome.</summary>
    /// <param name="request">The bounded operation and the approved locations and intent.</param>
    /// <param name="cancellationToken">Cancels the caller's wait and releases worker resources.</param>
    /// <returns>The owning native outcome or an actionable transport result.</returns>
    Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken);
}
