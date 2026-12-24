using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Owns recipient-only playlist review and the separately authenticated decision.</summary>
internal interface IHostRegisteredNativePlaylistRecipientConflicts
{
    Task<HostOutcome<RegisteredNativePlaylistRecipientReview>> ReadPlaylistRecipientConflictAsync(Guid library, AuthenticatedHostInstance caller,
        ReadRegisteredNativePlaylistRecipientConflict query, CancellationToken token);
    Task<HostOutcome<RegisteredNativePlaylistRecipientReceipt>> ResolvePlaylistRecipientConflictAsync(Guid library, AuthenticatedHostInstance caller,
        ResolveRegisteredNativePlaylistRecipientConflict request, CancellationToken token);
}
