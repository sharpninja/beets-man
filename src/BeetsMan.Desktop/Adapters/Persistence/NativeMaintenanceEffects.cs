using System.Buffers.Binary;
using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Observes real stock records and contained local audio before admitting any reviewed mutation.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove, use case 20029.</remarks>
internal sealed partial class NativeMaintenanceEffects(INativeLibraryBindingStore bindings, INativeLibraryWorker worker,
    INativeMaintenanceReviewStore reviews, INativeLocalAudioFileOwner audio, ILogger logger)
    : INativeMaintenanceEffectOwner
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <inheritdoc />
    public async Task<Outcome<NativeMaintenanceReview>> PreviewAsync(NativeLibraryBinding binding, NativeMaintenanceScope scope,
        MusicGridSelection selection, OpenNativeMaintenanceReview command, CancellationToken token)
    {
        var trackIds = selection.Rows.SelectMany(row => row.Record.TrackIds).Distinct().ToArray();
        if (trackIds.Length == 0 || trackIds.Contains(Guid.Empty) || !ValidInput(command, trackIds))
            return Invalid<NativeMaintenanceReview>("native-maintenance-selection-invalid");

        var stored = await bindings.ReadNativeEntityKeysAsync(binding.LibraryId, binding.LocalCatalogId, token).ConfigureAwait(false);
        if (stored is not Outcome<ImmutableArray<NativeEntityKey>>.Success { Value: var mappings })
            return CopyFailure<ImmutableArray<NativeEntityKey>, NativeMaintenanceReview>(stored);
        var trackKeys = mappings.Where(key => key.EntityKind == NativeEntityKind.Item).ToDictionary(key => key.StableEntityId);
        if (trackIds.Any(id => !trackKeys.ContainsKey(id)))
            return Invalid<NativeMaintenanceReview>("native-maintenance-item-mapping-missing");
        var selected = trackIds.Select(id => trackKeys[id]).ToArray();
        var observed = await InvokeAsync(binding, NativeWorkerOperation.PreviewMaintenancePaths,
            new(scope, Guid.Empty, [.. selected.Select(key => key.NativeKey)]), token).ConfigureAwait(false);
        if (observed.Status != NativeWorkerStatus.Success || observed.Maintenance is not { } native)
            return WorkerFailure<NativeMaintenanceReview>(observed);
        if (!selected.Select(key => (key.NativeKey, key.NativeIdentityDigest)).SequenceEqual(native.Items.Select(item => (item.NativeKey, item.IdentityDigest))) ||
            !selected.Select(key => key.NativeKey).SequenceEqual(native.Paths.Select(path => path.NativeKey)))
            return Invalid<NativeMaintenanceReview>("native-maintenance-item-mapping-changed");

        var albumKeys = mappings.Where(key => key.EntityKind == NativeEntityKind.Album).ToDictionary(key => key.NativeKey);
        if (native.Albums.Any(album => !albumKeys.TryGetValue(album.NativeKey, out var key) || key.NativeIdentityDigest != album.IdentityDigest))
            return Invalid<NativeMaintenanceReview>("native-maintenance-album-mapping-changed");

        try
        {
            var albums = native.Albums.Select(record => Entity(albumKeys[record.NativeKey], record, command.FieldChanges)).ToImmutableArray();
            var collisions = ImmutableArray.CreateBuilder<NativeMaintenanceCollision>();
            var targets = ImmutableArray.CreateBuilder<NativeMaintenanceItem>();
            var chosenPaths = new HashSet<string>(PathComparer);
            var sourcePaths = native.Items.Select(item => item.RelativeAudioPath).OfType<string>().ToHashSet(PathComparer);
            for (var index = 0; index < selected.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var record = native.Items[index];
                var key = selected[index];
                var album = record.AlbumNativeKey is { } albumKey ? albumKeys[albumKey].StableEntityId : (Guid?)null;
                var source = record.RelativeAudioPath is { } path ? await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, path, token).ConfigureAwait(false) : null;
                if (source is null && command.Action != NativeMaintenanceAction.RemoveCatalog)
                    return Invalid<NativeMaintenanceReview>("native-maintenance-source-file-missing");

                string? destinationPath = null;
                NativeMaintenanceMedia? destination = null;
                if (command.Action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Copy)
                {
                    var configured = native.Paths[index].RelativePath;
                    if (sourcePaths.Contains(configured))
                        return Invalid<NativeMaintenanceReview>("native-maintenance-source-is-destination");
                    var occupied = await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, configured, token).ConfigureAwait(false);
                    destinationPath = occupied is null && !chosenPaths.Contains(configured)
                        ? configured
                        : await FindKeepBothPathAsync(binding.MusicRoot, configured, sourcePaths, chosenPaths, token).ConfigureAwait(false);
                    if (occupied is not null)
                        collisions.Add(new(key.StableEntityId, occupied, destinationPath, NativeMaintenanceDisposition.KeepBoth, 1));
                    else if (!PathComparer.Equals(destinationPath, configured))
                        return Invalid<NativeMaintenanceReview>("native-maintenance-duplicate-configured-destination");
                }
                else if (command.Action == NativeMaintenanceAction.Repoint)
                {
                    destinationPath = command.Repoint.Single(row => row.ItemId == key.StableEntityId).RelativePath;
                    if (sourcePaths.Contains(destinationPath))
                        return Invalid<NativeMaintenanceReview>("native-maintenance-source-is-destination");
                    destination = await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, destinationPath, token).ConfigureAwait(false);
                    if (!SameBytes(source, destination))
                        return Invalid<NativeMaintenanceReview>("native-maintenance-repoint-content-mismatch");
                }
                if (destinationPath is not null && !chosenPaths.Add(destinationPath))
                    return Invalid<NativeMaintenanceReview>("native-maintenance-duplicate-destination");
                targets.Add(new(Entity(key, record, command.FieldChanges), album, source, destinationPath, destination));
            }

            var version = new NativeMaintenanceReviewVersion(Guid.Empty, 0,
                new(ObservationRevision(native.CatalogFingerprint), native.CatalogFingerprint, native.ConfigurationFingerprint), string.Empty);
            return new Outcome<NativeMaintenanceReview>.Success(new(scope, version, command.Action, native.EffectiveNamingRules,
                albums, targets.ToImmutable(), collisions.ToImmutable()));
        }
        catch (Exception error) when (IsFileError(error))
        {
            logger.LogWarning(error, "Could not inspect a native maintenance target for the selected catalog {CatalogId}", scope.LocalCatalogId);
            return new Outcome<NativeMaintenanceReview>.DependencyFailure("native-maintenance-file-inspection-unavailable", true);
        }
    }

    /// <inheritdoc />
    public Task<Outcome<NativeMaintenanceStatus?>> ValidateAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
        CancellationToken token) => ValidateEffectInputsAsync(binding, review, compareCatalog: true, token);

    private async Task<Outcome<NativeMaintenanceStatus?>> ValidateEffectInputsAsync(NativeLibraryBinding binding,
        NativeMaintenanceReview review, bool compareCatalog, CancellationToken token)
    {
        var observed = await InvokeAsync(binding, NativeWorkerOperation.PreviewMaintenancePaths,
            new(review.Scope, Guid.Empty, [.. review.Items.Select(item => item.Entity.Before.NativeKey)]), token).ConfigureAwait(false);
        if (observed.Status == NativeWorkerStatus.Stale)
            return Verdict(NativeMaintenanceStatus.Stale);
        if (observed.Status != NativeWorkerStatus.Success || observed.Maintenance is not { } native)
            return WorkerFailure<NativeMaintenanceStatus?>(observed);

        if (compareCatalog && native.CatalogFingerprint != review.Version.Owner.CatalogFingerprint ||
            !RecordsMatch(native.Items, review.Items.Select(item => item.Entity.Before)) ||
            !RecordsMatch(native.Albums, review.Albums.Select(album => album.Before)) ||
            native.ConfigurationFingerprint != review.Version.Owner.ConfigurationFingerprint ||
            !native.EffectiveNamingRules.SequenceEqual(review.EffectiveNamingRules))
            return Verdict(NativeMaintenanceStatus.Stale);
        try
        {
            foreach (var item in review.Items)
            {
                var previous = item.Entity.Before.RelativeAudioPath;
                var source = previous is null ? null : await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, previous, token).ConfigureAwait(false);
                if (item.Source != source)
                    return Verdict(NativeMaintenanceStatus.Stale);
                if (item.ProposedPath is not { } next)
                    continue;
                var destination = await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, next, token).ConfigureAwait(false);
                if (destination != item.ObservedDestination)
                    return Verdict(NativeMaintenanceStatus.CollisionChanged);
            }
            foreach (var collision in review.Collisions)
            {
                var observedFile = await NativeSelectiveTagFileOwner.InspectAsync(binding.MusicRoot, collision.Occupied.RelativePath, token).ConfigureAwait(false);
                if (collision.Disposition != NativeMaintenanceDisposition.KeepBoth || observedFile != collision.Occupied)
                    return Verdict(NativeMaintenanceStatus.CollisionChanged);
            }
            return Verdict(null);
        }
        catch (Exception error) when (IsFileError(error))
        {
            logger.LogWarning(error, "Could not verify native maintenance review {ReviewId} file preconditions", review.Version.ReviewId);
            return new Outcome<NativeMaintenanceStatus?>.DependencyFailure("native-maintenance-file-inspection-unavailable", true);
        }
    }

    private async Task<NativeWorkerReply> InvokeAsync(NativeLibraryBinding binding, NativeWorkerOperation operation,
        NativeMaintenanceWorkerRequest request, CancellationToken token) =>
        await worker.ExecuteAsync(new(operation, new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot), Maintenance: request), token).ConfigureAwait(false);

    private static NativeMaintenanceEntity Entity(NativeEntityKey key, NativeEntityRecord record, ImmutableArray<NativeMaintenanceFieldChange> requested) =>
        new(key.StableEntityId, key.LastObservedRevision, record, requested.IsDefaultOrEmpty ? [] :
            [.. requested.Where(change => change.Kind == record.Kind).Select(change => new NativeMaintenanceFieldDelta(
                ReviewedField(record, change.Value.Name), change.Value))]);

    private static NativeField? ReviewedField(NativeEntityRecord record, string field) =>
        field == "genre" ? new NativeField(field, NativeFieldKind.Text, record.Genre) : record.Fields.FirstOrDefault(value => value.Name == field);

    private static bool ValidInput(OpenNativeMaintenanceReview command, Guid[] targets)
    {
        if (!command.FieldChanges.IsDefaultOrEmpty &&
            (command.FieldChanges.Any(change => !Enum.IsDefined(change.Kind) || !NativeSelectiveTagFiles.Supports(change.Value)) ||
             command.FieldChanges.Select(change => (change.Kind, change.Value.Name)).Distinct().Count() != command.FieldChanges.Length))
            return false;
        return command.Action != NativeMaintenanceAction.Repoint ||
            (command.Repoint.Length == targets.Length && command.Repoint.Select(row => row.ItemId).ToHashSet().SetEquals(targets) &&
             command.Repoint.All(row => NativeReplicaMedia.IsSafeRelativePath(row.RelativePath)));
    }

    private static long ObservationRevision(string fingerprint) =>
        Math.Max(1, BinaryPrimitives.ReadInt64BigEndian(Convert.FromHexString(fingerprint)) & long.MaxValue);

    private static async Task<string> FindKeepBothPathAsync(string root, string configured, HashSet<string> sourcePaths,
        HashSet<string> chosenPaths, CancellationToken token)
    {
        var extension = Path.GetExtension(configured);
        var stem = configured[..(configured.Length - extension.Length)];
        for (var copy = 2; copy < 1001; copy++)
        {
            var path = FormattableString.Invariant($"{stem} ({copy}){extension}");
            if (!sourcePaths.Contains(path) && !chosenPaths.Contains(path) &&
                await NativeSelectiveTagFileOwner.InspectAsync(root, path, token).ConfigureAwait(false) is null)
                return path;
        }
        throw new IOException("No free reviewed keep-both name is available.");
    }

    private static bool RecordsMatch(ImmutableArray<NativeEntityRecord> observed, IEnumerable<NativeEntityRecord> expected) =>
        observed.Length == expected.Count() && observed.Zip(expected).All(pair =>
            pair.First with { Fields = pair.Second.Fields } == pair.Second && pair.First.Fields.SequenceEqual(pair.Second.Fields));

    private static bool SameBytes(NativeMaintenanceMedia? source, NativeMaintenanceMedia? destination) =>
        source is not null && destination is not null && source.Length == destination.Length && source.Sha256 == destination.Sha256;

    private static bool IsFileError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        PlatformNotSupportedException or EntryPointNotFoundException;

    private static Outcome<NativeMaintenanceStatus?> Verdict(NativeMaintenanceStatus? status) => new Outcome<NativeMaintenanceStatus?>.Success(status);
    private static Outcome<T> Invalid<T>(string code) => new Outcome<T>.Invalid([new(code)]);
    private static Outcome<T> WorkerFailure<T>(NativeWorkerReply response) =>
        response.Status == NativeWorkerStatus.Stale ? new Outcome<T>.Conflict(response.Code ?? "native-maintenance-review-stale", null) :
        new Outcome<T>.DependencyFailure(response.Code ?? "native-maintenance-worker-unavailable",
            response.Status is NativeWorkerStatus.Unavailable or NativeWorkerStatus.Pending);

    private static Outcome<TResult> CopyFailure<TSource, TResult>(Outcome<TSource> failure) => failure switch
    {
        Outcome<TSource>.Conflict conflict => new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TSource>.Invalid invalid => new Outcome<TResult>.Invalid(invalid.Issues),
        Outcome<TSource>.Cancelled => new Outcome<TResult>.Cancelled(),
        Outcome<TSource>.DependencyFailure unavailable => new Outcome<TResult>.DependencyFailure(unavailable.Code, unavailable.Retryable),
        _ => new Outcome<TResult>.DependencyFailure("native-maintenance-owner-response-invalid", false)
    };
}
