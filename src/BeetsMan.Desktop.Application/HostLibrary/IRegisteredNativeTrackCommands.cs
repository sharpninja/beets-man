using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.HostLibrary;

/// <summary>Routes tag editing to the selected registered replica when it owns the request.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review leaves legacy Host-only actions on their existing routes.</remarks>
public interface IRegisteredNativeTrackCommands
{
    /// <summary>Reads tags from the selected replica, or returns null when no native replica owns the view.</summary>
    Task<Outcome<TrackTagSnapshot>?> TryReadTagsAsync(GetTrackTags query, RequestContext context, CancellationToken token);

    /// <summary>Edits the selected native owner locally, or returns null when no native replica owns the view.</summary>
    Task<Outcome<LibraryJobReceipt>?> TryEditTagsAsync(EditTrackTags command, CommandContext context, CancellationToken token);

    /// <summary>Reads a local native edit job, or returns null when the job belongs to the Host.</summary>
    Task<Outcome<LibraryJobStatus>?> TryReadJobAsync(GetLibraryJob query, RequestContext context, CancellationToken token);
}
