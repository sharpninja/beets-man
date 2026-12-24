using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Offers exact audio only from a verified Registered Host metadata baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume separates native catalog readiness from each independently read range.</remarks>
internal sealed class HostRegisteredNativeReplicaAudio(Guid library, string musicRoot, HostNativeReplicaBaseline baseline,
    IHostRegisteredNativeReplicaAudioStore store, HostRegisteredEditMedia? edits = null)
{
    private readonly SemaphoreSlim captureLane = new(1, 1);

    /// <summary>Pins the exact original native item memberships and source audio content identities.</summary>
    internal async Task<HostOutcome<NativeApprovedReplicaMedia>> ReadManifestAsync(Guid requestedLibrary, Guid snapshot,
        AuthenticatedHostInstance caller, RegisteredNativeReplicaAudioRequest request, CancellationToken token)
    {
        if (requestedLibrary != library || caller.LibraryId != library)
            return new HostOutcome<NativeApprovedReplicaMedia>.Forbidden();
        if (!ValidRequest(requestedLibrary, snapshot, caller, request))
            return new HostOutcome<NativeApprovedReplicaMedia>.Rejected("invalid-native-replica-audio-request");

        try
        {
            var read = await store.ReadRegisteredAudioManifestAsync(request, caller, token).ConfigureAwait(false);
            if (read is not HostOutcome<NativeApprovedReplicaMedia?>.Success { Value: var current })
                return Forward<NativeApprovedReplicaMedia?, NativeApprovedReplicaMedia>(read);
            if (current is not null)
                return new HostOutcome<NativeApprovedReplicaMedia>.Success(current);
            await captureLane.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await CaptureAsync(snapshot, caller, request, token).ConfigureAwait(false);
            }
            finally { captureLane.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new HostOutcome<NativeApprovedReplicaMedia>.Cancelled();
        }
        catch (Exception exception) when (IsSourceUnavailable(exception))
        {
            return new HostOutcome<NativeApprovedReplicaMedia>.Unavailable("native-replica-audio-source-unavailable");
        }
    }

    /// <summary>Reads a measured source range and checks current enrollment again before releasing bytes.</summary>
    internal async Task<HostOutcome<NativeReplicaMediaRange>> ReadRangeAsync(Guid requestedLibrary, Guid snapshot, Guid fileId,
        AuthenticatedHostInstance caller, RegisteredNativeReplicaAudioRangeRead request, CancellationToken token)
    {
        if (requestedLibrary != library || caller.LibraryId != library)
            return new HostOutcome<NativeReplicaMediaRange>.Forbidden();
        if (request is null || !ValidRequest(requestedLibrary, snapshot, caller, request.Authority) ||
            fileId == Guid.Empty || request.Offset < 0 || request.Offset % NativeReplicaMedia.RangeBytes != 0 ||
            !NativeReplicaMedia.IsDigest(request.ApprovedManifestDigest))
            return new HostOutcome<NativeReplicaMediaRange>.Rejected("invalid-native-replica-audio-range");
        try
        {
            var read = await store.ReadRegisteredAudioRangeAsync(request, fileId, caller, token).ConfigureAwait(false);
            if (read is not HostOutcome<RegisteredNativeAudioSourceRange>.Success { Value: var expected })
                return Forward<RegisteredNativeAudioSourceRange, NativeReplicaMediaRange>(read);

            var key = new NativeReplicaMediaFileKey(request.Authority.Scope, request.ApprovedManifestDigest, fileId);
            var range = await ReadPinnedRangeAsync(expected, key, request.Offset, token)
                .ConfigureAwait(false);
            var permission = await store.AuthorizeRegisteredAudioAsync(request.Authority, caller, token).ConfigureAwait(false);
            return permission is HostOutcome<bool>.Success
                ? new HostOutcome<NativeReplicaMediaRange>.Success(range)
                : Forward<bool, NativeReplicaMediaRange>(permission);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new HostOutcome<NativeReplicaMediaRange>.Cancelled();
        }
        catch (Exception exception) when (IsSourceUnavailable(exception))
        {
            return new HostOutcome<NativeReplicaMediaRange>.Unavailable("native-replica-audio-source-unavailable");
        }
    }

    private Task<NativeReplicaMediaRange> ReadPinnedRangeAsync(RegisteredNativeAudioSourceRange expected, NativeReplicaMediaFileKey key,
        long offset, CancellationToken token) => expected.Edited is { } edited
        ? edits is not null ? edits.ReadBaselineRangeAsync(edited, key, expected.File, offset, expected.Digest, token)
            : throw new InvalidDataException("The exact registered edit media source is unavailable.")
        : NativeReplicaMediaSource.ReadPinnedAsync(musicRoot, key, expected.File, offset, expected.Digest, token);

    private async Task<HostOutcome<NativeApprovedReplicaMedia>> CaptureAsync(Guid snapshot, AuthenticatedHostInstance caller,
        RegisteredNativeReplicaAudioRequest request, CancellationToken token)
    {
        var read = await store.ReadRegisteredAudioManifestAsync(request, caller, token).ConfigureAwait(false);
        if (read is not HostOutcome<NativeApprovedReplicaMedia?>.Success { Value: var current })
            return Forward<NativeApprovedReplicaMedia?, NativeApprovedReplicaMedia>(read);
        if (current is not null)
            return new HostOutcome<NativeApprovedReplicaMedia>.Success(current);

        var binding = request.Scope.Baseline;
        var access = new NativeReplicaEnrollmentAccess(library, binding.AgreementId, request.AgreementRevision, request.ScopeDigest);
        var source = await baseline.ReadPinnedManifestAsync(access, snapshot, caller, token).ConfigureAwait(false);
        if (source is not HostOutcome<NativeReplicaBaselineManifest>.Success { Value: var metadata })
            return Forward<NativeReplicaBaselineManifest, NativeApprovedReplicaMedia>(source);

        IReadOnlyDictionary<Guid, HostRegisteredEditMediaCheckpoint> editedFiles = new Dictionary<Guid, HostRegisteredEditMediaCheckpoint>();
        if (edits is not null)
        {
            var latest = await edits.ReadBaselineSourcesAsync(request, metadata.StartingCheckpoint, caller, token).ConfigureAwait(false);
            if (latest is not HostOutcome<IReadOnlyList<HostRegisteredEditMediaCheckpoint>>.Success { Value: var retained })
                return Forward<IReadOnlyList<HostRegisteredEditMediaCheckpoint>, NativeApprovedReplicaMedia>(latest);
            editedFiles = retained.ToDictionary(item => item.Progress.Reference.StableItemId);
        }
        var files = new List<RegisteredNativeAudioSourceFile>();
        var sourcePaths = metadata.Records.Where(entry => entry.Record.Kind == NativeEntityKind.Item && entry.Record.RelativeAudioPath is not null)
            .GroupBy(entry => entry.Record.RelativeAudioPath!, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal);
        foreach (var path in sourcePaths)
        {
            if (!NativeReplicaMedia.IsSafeRelativePath(path.Key))
                return new HostOutcome<NativeApprovedReplicaMedia>.Rejected("native-replica-audio-source-path-invalid");
            var permission = await store.AuthorizeRegisteredAudioAsync(request, caller, token).ConfigureAwait(false);
            if (permission is not HostOutcome<bool>.Success)
                return Forward<bool, NativeApprovedReplicaMedia>(permission);
            var stableItems = path.Select(item => item.StableEntityId).Order().ToArray();
            var fileId = NativeReplicaMedia.FileId(request.Scope, path.Key);
            var expected = stableItems.Select(id => editedFiles.GetValueOrDefault(id)).OfType<HostRegisteredEditMediaCheckpoint>()
                .Where(item => string.Equals(item.Progress.Reference.Media.RelativePath, path.Key, StringComparison.Ordinal)).ToArray();
            if (expected.Length > 0)
            {
                if (CaptureEditedSource(fileId, path.Key, stableItems, expected) is not { } pinned)
                    return new HostOutcome<NativeApprovedReplicaMedia>.Unavailable("native-replica-edited-audio-pending");
                files.Add(pinned);
                continue;
            }

            var content = await NativeReplicaMediaSource.MeasureAsync(musicRoot, path.Key, token).ConfigureAwait(false);
            var file = new NativeReplicaMediaFile(fileId, path.Key, content.Length, content.Sha256, stableItems);
            files.Add(new(file, [.. content.RangeDigests.SelectMany(digest => digest)]));
        }
        return await store.SaveRegisteredAudioManifestAsync(request, caller, files, token).ConfigureAwait(false);
    }

    private static RegisteredNativeAudioSourceFile? CaptureEditedSource(Guid fileId, string path, Guid[] items,
        HostRegisteredEditMediaCheckpoint[] expected)
    {
        var source = expected[0];
        var media = source.Progress.Reference.Media;
        if (!source.Progress.Complete || source.FileIdentity is not { } identity ||
            expected.Any(item => item.Progress.Reference.Media.Length != media.Length ||
                !string.Equals(item.Progress.Reference.Media.Sha256, media.Sha256, StringComparison.Ordinal)))
            return null;
        return new(new(fileId, path, media.Length, media.Sha256, items), source.RangeDigests,
            new(source.Progress.Reference, identity));
    }

    private static bool ValidRequest(Guid library, Guid snapshot, AuthenticatedHostInstance caller, RegisteredNativeReplicaAudioRequest? request) =>
        request is { AgreementRevision: > 0, Scope: { Baseline: { } binding } scope } && snapshot != Guid.Empty &&
        binding.LibraryId == library && binding.OperationId == snapshot && binding.AgreementId != Guid.Empty &&
        binding.OriginInstanceId != Guid.Empty && binding.OriginInstanceId != caller.InstanceId && scope.LocalCatalogId != Guid.Empty &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(request.ScopeDigest) && NativeReplicaMedia.IsDigest(scope.SourceManifestDigest) &&
        NativeReplicaMedia.IsDigest(scope.MetadataApprovalDigest);

    private static bool IsSourceUnavailable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    private static HostOutcome<TDestination> Forward<TSource, TDestination>(HostOutcome<TSource> failure) => failure switch
    {
        HostOutcome<TSource>.Forbidden => new HostOutcome<TDestination>.Forbidden(),
        HostOutcome<TSource>.Cancelled => new HostOutcome<TDestination>.Cancelled(),
        HostOutcome<TSource>.Rejected rejected => new HostOutcome<TDestination>.Rejected(rejected.Code, rejected.ActualRevision, rejected.Conflict),
        HostOutcome<TSource>.Unavailable unavailable => new HostOutcome<TDestination>.Unavailable(unavailable.Code),
        _ => throw new InvalidOperationException("A successful media outcome cannot be forwarded as a failure.")
    };
}
