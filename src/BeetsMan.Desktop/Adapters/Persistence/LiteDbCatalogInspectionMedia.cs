using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader : INativeLibraryInspectionMedia
{
    /// <inheritdoc />
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection and ac-native-update-write observe the actual scoped native files without altering them.</remarks>
    async Task<Outcome<NativeLibraryMediaAvailability>> INativeLibraryInspectionMedia.ReadAsync(NativeLibraryBinding binding,
        NativeEntityRecord[] items, RequestContext context, CancellationToken token)
    {
        var resolved = await ((INativeCatalogReadScopeResolver)this).ResolveAsync(context, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeLibraryBinding>.Success { Value: var verified })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeLibraryBinding, NativeLibraryMediaAvailability>(resolved);
        if (verified != binding)
            return new Outcome<NativeLibraryMediaAvailability>.Conflict("native-inspection-media-owner-changed", verified.Revision);

        return await store.ReadAsync<NativeLibraryMediaAvailability>(_ =>
        {
            var active = Volatile.Read(ref nativeCatalog);
            if (active is null || active.Rows.Binding != binding)
                return new Outcome<NativeLibraryMediaAvailability>.Conflict("native-inspection-media-owner-changed", binding.Revision);
            var mappings = active.Rows.NativeRecords.Where(row => row.Record.Kind == NativeEntityKind.Item)
                .ToDictionary(row => row.Record.NativeKey);
            var local = active.Rows.Media;
            var available = 0;
            var missing = 0;
            var unavailable = 0;
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                var status = mappings.TryGetValue(item.NativeKey, out var key) &&
                    string.Equals(key.Record.IdentityDigest, item.IdentityDigest, StringComparison.Ordinal)
                    ? ResolveNativeMedia(active, key.StableEntityId, item.RelativeAudioPath).Availability
                    : active.Agreement is null ? local.Resolve(item.RelativeAudioPath).Availability : TrackAvailability.Unknown;
                switch (status)
                {
                    case TrackAvailability.Downloaded: available++; break;
                    case TrackAvailability.Pending: missing++; break;
                    default: unavailable++; break;
                }
            }
            return ReferenceEquals(active, Volatile.Read(ref nativeCatalog))
                ? new Outcome<NativeLibraryMediaAvailability>.Success(new(available, missing, unavailable))
                : new Outcome<NativeLibraryMediaAvailability>.Conflict("native-inspection-media-owner-changed", binding.Revision);
        }, token).ConfigureAwait(false);
    }
}
