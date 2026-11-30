using System.Collections.Immutable;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Reads the authorized directory and matches the selected tracks to each share's evidence.</summary>
/// <remarks>2026-11-27: Show exact SCR41 share matches for FR-BEETS-001#ac-edit and FR-FILESYNC-001#ac-mirror, ac-safety.</remarks>
internal sealed class RemovalShareInventory(
    Func<Guid, AuthenticatedHostInstance, CancellationToken, Task<HostOutcome<MediaMirrorDirectory>>> readDirectory,
    Func<Guid, AuthenticatedHostInstance, Guid, CancellationToken, Task<HostOutcome<PublishedDeviceExportManifest>>> readManifest,
    Func<RegisteredPcMirror, IEnumerable<string>, CancellationToken, Task<HostOutcome<ImmutableDictionary<string, bool>>>> readMirror)
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(6);

    /// <summary>Returns PC receiver index matches and app-published Android manifest matches without changing any share.</summary>
    /// <remarks>2026-11-27: Keep unavailable inventories partial and scope every lookup to the selection for FR-BEETS-001#ac-edit.</remarks>
    internal async Task<RemovalShareMembership> ReadAsync(Guid library, AuthenticatedHostInstance caller,
        ImmutableArray<MaintenanceTrack> tracks, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(ReadBudget);
        try
        {
            var result = await readDirectory(library, caller, budget.Token).ConfigureAwait(false);
            if (result is not HostOutcome<MediaMirrorDirectory>.Success { Value: var directory })
                return new(false, []);

            var reads = directory.Mirrors.Select(binding => ReadShareAsync(() => CheckMirrorAsync(library, binding, tracks, budget.Token), budget.Token))
                .Concat(directory.Android.Select(peer => ReadShareAsync(() => CheckAndroidAsync(library, caller, peer.Target, peer.Name, tracks, budget.Token), budget.Token)));
            var checkedShares = await Task.WhenAll(reads).ConfigureAwait(false);
            return new(checkedShares.All(result => result.Checked), [.. checkedShares.Select(result => result.Match)
                .OfType<RemovalShareMatch>().OrderBy(share => share.Name, StringComparer.Ordinal).ThenBy(share => share.ShareId)]);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return new(false, []);
        }
    }

    /// <summary>Preserves completed share observations when another lookup reaches the preview deadline.</summary>
    private static async Task<(bool Checked, RemovalShareMatch? Match)> ReadShareAsync(
        Func<Task<(bool Checked, RemovalShareMatch? Match)>> read, CancellationToken token)
    {
        try { return await read().ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return (false, null); }
    }

    /// <summary>Uses only the exact registered PC receiver folder and current catalog paths.</summary>
    private async Task<(bool Checked, RemovalShareMatch? Match)> CheckMirrorAsync(Guid library, PcMirrorBinding binding,
        ImmutableArray<MaintenanceTrack> tracks, CancellationToken token)
    {
        if (binding.Native.LibraryId != library)
            return (false, null);
        var result = await readMirror(binding.Native, tracks.Select(track => track.RelativePath), token).ConfigureAwait(false);
        if (result is not HostOutcome<ImmutableDictionary<string, bool>>.Success { Value: var index })
            return (false, null);
        var matched = tracks.Where(track => index.GetValueOrDefault(track.RelativePath)).Select(track => track.TrackId).ToImmutableArray();
        return (tracks.All(track => index.ContainsKey(track.RelativePath)), matched.IsEmpty ? null : new(binding.ShareId, DisplayName(binding.Name, binding.ShareId), matched));
    }

    /// <summary>Uses only stable audio identities in the committed manifest for the exact Android share.</summary>
    private async Task<(bool Checked, RemovalShareMatch? Match)> CheckAndroidAsync(Guid library, AuthenticatedHostInstance caller,
        RegisteredAndroidExport target, string name, ImmutableArray<MaintenanceTrack> tracks, CancellationToken token)
    {
        if (target.LibraryId != library)
            return (false, null);
        var result = await readManifest(library, caller, target.DeviceId, token).ConfigureAwait(false);
        if (result is not HostOutcome<PublishedDeviceExportManifest>.Success { Value: var manifest } || manifest.LibraryId != library ||
            manifest.DeviceId != target.DeviceId || manifest.ShareId != target.ShareId || manifest.Files.IsDefault)
            return (false, null);
        var exported = manifest.Files.Where(file => file.Source.Kind == ExportContentKind.Audio).Select(file => file.Source.EntityId).ToHashSet();
        var matched = tracks.Select(track => track.TrackId).Where(exported.Contains).ToImmutableArray();
        return (true, matched.IsEmpty ? null : new(target.MediaShareId, DisplayName(name, target.MediaShareId), matched));
    }

    private static string DisplayName(string value, Guid share) => string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ? share.ToString("D") : value;
}
