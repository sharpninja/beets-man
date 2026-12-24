using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using static BeetsMan.Native.NativeLibraryWorker;

namespace BeetsMan.Native;

/// <summary>Observes configured destinations and commits only exact reviewed catalog effects through stock beets.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract and FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove.</remarks>
internal sealed class NativeMaintenanceWorker(PythonRuntime python, nint api, NativeCatalogProjection projection,
    NativeLibraryLocations locations, NativeEffectiveOptions options, string configurationFingerprint)
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string optionsDigest = Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(options, NativeWorkerJson.Default.NativeEffectiveOptions)));
    private readonly nint none = python.Attr(python.Import("builtins"), "None");

    /// <summary>Executes a controlled preview, compare-and-apply, or independent owning readback.</summary>
    internal NativeWorkerReply Execute(NativeWorkerOperation operation, NativeMaintenanceWorkerRequest? request, CancellationToken token)
    {
        if (request is null || request.Scope.LibraryId == Guid.Empty || request.Scope.LocalCatalogId == Guid.Empty ||
            request.Scope.OriginInstanceId == Guid.Empty || !PathComparer.Equals(options.MusicRoot, locations.MusicRoot) ||
            request.ItemKeys.IsDefault || request.ItemKeys.IsEmpty && request.AlbumKeys.IsDefaultOrEmpty ||
            !ValidKeys(request.ItemKeys) || !request.AlbumKeys.IsDefault && !ValidKeys(request.AlbumKeys))
            return Reject(NativeWorkerStatus.Invalid, "native-maintenance-request-invalid");

        if (operation == NativeWorkerOperation.PreviewMaintenancePaths)
            return request.Review is null ? Inspect(request, token) : Reject(NativeWorkerStatus.Invalid, "native-maintenance-preview-read-only");
        if (request.Review is not { } review || request.OperationId == Guid.Empty || !ValidApproval(request, review))
            return Reject(NativeWorkerStatus.Invalid, "native-maintenance-approval-invalid");

        return operation == NativeWorkerOperation.ReadMaintenanceOutcome
            ? ReadOutcome(review, request.OperationId, token)
            : Apply(review, request.OperationId, token);
    }

    private NativeWorkerReply Inspect(NativeMaintenanceWorkerRequest request, CancellationToken token)
    {
        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = Open(python, api, snapshot.Path, locations.MusicRoot);
        try
        {
            var catalog = Capture(library, token);
            var items = catalog.Items.ToDictionary(row => row.NativeKey);
            if (request.ItemKeys.Any(key => !items.ContainsKey(key)))
                return Reject(NativeWorkerStatus.Stale, "native-maintenance-item-not-found");
            var chosen = request.ItemKeys.Select(key => items[key]).ToImmutableArray();
            var albumKeys = request.AlbumKeys.IsDefault
                ? [.. chosen.Select(row => row.AlbumNativeKey).OfType<long>().Distinct()]
                : request.AlbumKeys;
            var albums = catalog.Albums.ToDictionary(row => row.NativeKey);
            if (albumKeys.Any(key => !albums.ContainsKey(key)))
                return Reject(NativeWorkerStatus.Stale, "native-maintenance-album-not-found");
            var paths = chosen.Select(row => new NativeMaintenancePath(row.NativeKey,
                ReadDestination(Find(library, NativeEntityKind.Item, row.NativeKey)))).ToImmutableArray();
            return new(NativeWorkerStatus.Success,
                Maintenance: new(Fingerprint(catalog), configurationFingerprint, paths, [.. albumKeys.Select(key => albums[key])], chosen, [], EffectiveNamingRules: [.. options.PathRules]));
        }
        finally { python.Method(library, "_close"); }
    }

    private string ReadDestination(nint item)
    {
        var arguments = new Dictionary<string, nint>(StringComparer.Ordinal) { ["relative_to_libdir"] = python.Bool(true) };
        var proposed = python.Call(python.Attr(item, "destination"), [], arguments);
        var relative = python.Text(python.Method(python.Import("os"), "fsdecode", proposed)).Replace(Path.DirectorySeparatorChar, '/');
        if (!NativeReplicaMedia.IsSafeRelativePath(relative))
            throw new ArgumentException("The configured beets path does not belong to the approved media root.");
        return relative;
    }

    private NativeWorkerReply Apply(NativeMaintenanceReview review, Guid operationId, CancellationToken token)
    {
        if (review.Version.Owner.ConfigurationFingerprint != configurationFingerprint)
            return Reject(NativeWorkerStatus.Stale, "native-maintenance-configuration-changed");
        if (review.Action == NativeMaintenanceAction.Copy)
            return Reject(NativeWorkerStatus.Invalid, "native-maintenance-copy-has-no-catalog-effect");

        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = Open(python, api, snapshot.Path, locations.MusicRoot);
        python.Method(library, "_close");
        if (!snapshot.WasCompatible())
            return Reject(NativeWorkerStatus.Unsupported, "native-live-migration-required");

        NativeCatalogMutation.BindLiveConnection(python, library, locations.CatalogPath);
        try
        {
            var transaction = python.Method(library, "transaction");
            python.Method(transaction, "__enter__");
            python.Method(transaction, "query", python.Str("BEGIN IMMEDIATE"));
            NativeWorkerReply result;
            try { result = ApplyLocked(library, review, operationId, token); }
            catch
            {
                EndTransaction(library, transaction, commit: false);
                throw;
            }
            EndTransaction(library, transaction, commit: result.Status == NativeWorkerStatus.Success);
            if (result.Status != NativeWorkerStatus.Success)
                return result;
        }
        finally { python.Method(library, "_close"); }
        return ReadOutcome(review, operationId, token, removalCommitted: IsRemoval(review.Action));
    }

    private NativeWorkerReply ApplyLocked(nint library, NativeMaintenanceReview review, Guid operationId, CancellationToken token)
    {
        var recovered = ReadApplied(library, review, operationId, removalCommitted: false, token);
        if (recovered.Status != NativeWorkerStatus.Pending)
            return recovered;
        if (!BeforeMatches(library, review, token))
            return Reject(NativeWorkerStatus.Stale, "native-maintenance-target-changed");

        var marker = Marker(review.Scope, operationId);
        if (IsRemoval(review.Action))
        {
            foreach (var item in review.Items)
            {
                token.ThrowIfCancellationRequested();
                var model = Find(library, NativeEntityKind.Item, item.Entity.Before.NativeKey);
                python.Call(python.Attr(model, "remove"), [], new Dictionary<string, nint>(StringComparer.Ordinal)
                {
                    ["delete"] = python.Bool(false),
                    ["with_album"] = python.Bool(false)
                });
            }
        }
        else
        {
            foreach (var album in AffectedAlbums(review))
            {
                token.ThrowIfCancellationRequested();
                Write(library, review, operationId, album, null, marker);
            }
            foreach (var item in review.Items)
            {
                token.ThrowIfCancellationRequested();
                Write(library, review, operationId, item.Entity, AffectedPath(review.Action, item), marker);
            }
        }
        return ReadApplied(library, review, operationId, removalCommitted: IsRemoval(review.Action), token);
    }

    private bool BeforeMatches(nint library, NativeMaintenanceReview review, CancellationToken token)
    {
        foreach (var entity in review.Albums.Concat(review.Items.Select(item => item.Entity)))
        {
            token.ThrowIfCancellationRequested();
            var model = Find(library, entity.Before.Kind, entity.Before.NativeKey);
            if (model == none || !SameRecord(projection.Project(model, entity.Before.Kind), entity.Before) ||
                entity.Fields.Any(field => FindField(entity.Before, field.Proposed.Name) != field.Before))
                return false;
        }

        if (review.Action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Repoint)
        {
            var targetPaths = review.Items.Select(item => item.ProposedPath!).ToHashSet(PathComparer);
            if (targetPaths.Count != review.Items.Length || projection.Read(library, NativeEntityKind.Item, token)
                .Any(row => row.RelativeAudioPath is { } path && targetPaths.Contains(path)))
                return false;
        }
        return true;
    }

    private void Write(nint library, NativeMaintenanceReview review, Guid operationId,
        NativeMaintenanceEntity entity, string? path, string marker)
    {
        var model = Find(library, entity.Before.Kind, entity.Before.NativeKey);
        foreach (var value in entity.Fields)
        {
            var field = value.Proposed;
            if (field.Name == "genre")
            {
                python.Method(model, "__setitem__", python.Str("genres"), projection.ToPython(new("genres", field.Kind, field.Value)));
                if (entity.Before.Fields.Any(previous => previous.Name == "genre"))
                    python.Method(model, "__setitem__", python.Str("genre"), projection.ToPython(field));
            }
            else
                python.Method(model, "__setitem__", python.Str(field.Name), projection.ToPython(field));
        }
        if (path is not null)
            python.Method(model, "__setitem__", python.Str("path"), projection.PathValue(path));
        if (!entity.Fields.IsEmpty && entity.Before.Kind == NativeEntityKind.Item &&
            entity.Before.Fields.FirstOrDefault(field => field.Name == "mtime") is { } time)
            python.Method(model, "__setitem__", python.Str("mtime"), projection.ToPython(time));

        // The parent marker locates the reviewed group. The independently verifiable child marker belongs to the canonical native outbox intent.
        var after = projection.Project(model, entity.Before.Kind);
        NativeApprovedOperation? child = HasCatalogChanges(entity, path) ? ChildApproval(review, operationId, entity, after) : null;
        python.Method(model, "__setitem__", python.Str(marker), python.Str(review.Version.ReviewDigest));
        if (child is not null)
            python.Method(model, "__setitem__", python.Str(ChildMarker(child.Intent)), python.Str(child.ApprovedIntentDigest));
        if (entity.Before.Kind == NativeEntityKind.Album)
            python.Call(python.Attr(model, "store"), [], new Dictionary<string, nint>(StringComparer.Ordinal) { ["inherit"] = python.Bool(false) });
        else
            python.Method(model, "store");
    }

    private NativeWorkerReply ReadOutcome(NativeMaintenanceReview review, Guid operationId, CancellationToken token, bool removalCommitted = false)
    {
        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = Open(python, api, snapshot.Path, locations.MusicRoot);
        try { return ReadApplied(library, review, operationId, removalCommitted, token); }
        finally { python.Method(library, "_close"); }
    }

    private NativeWorkerReply ReadApplied(nint library, NativeMaintenanceReview review, Guid operationId, bool removalCommitted,
        CancellationToken token)
    {
        var marker = Marker(review.Scope, operationId);
        var catalog = Capture(library, token);
        if (IsRemoval(review.Action))
        {
            var removed = review.Items.Select(item => item.Entity.Before.NativeKey).ToImmutableArray();
            if (catalog.Items.Any(item => removed.Contains(item.NativeKey)))
                return Reject(NativeWorkerStatus.Pending, "native-maintenance-removal-pending");
            if (!removalCommitted)
                return Reject(NativeWorkerStatus.Conflict, "native-maintenance-removal-absence-unattributed");

            var removalEffects = review.Items.Select(item =>
            {
                var child = ChildApproval(review, operationId, item.Entity, null);
                return new NativeCatalogEffectProof(child, Readback(child, null));
            }).ToImmutableArray();
            return Committed(catalog, review, operationId, [], [], removed, removalEffects);
        }

        var observed = projection.FindOperation(library, marker, token)
            .ToDictionary(row => (row.Record.Kind, row.Record.NativeKey));
        if (observed.Count == 0)
            return Reject(NativeWorkerStatus.Pending, "native-maintenance-catalog-pending");

        var albums = ImmutableArray.CreateBuilder<NativeEntityRecord>();
        var items = ImmutableArray.CreateBuilder<NativeEntityRecord>();
        var effects = ImmutableArray.CreateBuilder<NativeCatalogEffectProof>();
        foreach (var album in AffectedAlbums(review))
        {
            if (!Collect(album, null, albums))
                return Reject(NativeWorkerStatus.Conflict, "native-maintenance-owned-readback-changed");
        }
        foreach (var item in review.Items)
        {
            if (!Collect(item.Entity, AffectedPath(review.Action, item), items))
                return Reject(NativeWorkerStatus.Conflict, "native-maintenance-owned-readback-changed");
        }
        return observed.Count == 0 ? Committed(catalog, review, operationId, albums.ToImmutable(), items.ToImmutable(), [], effects.ToImmutable()) :
            Reject(NativeWorkerStatus.Conflict, "native-maintenance-owned-readback-has-extra-targets");

        bool Collect(NativeMaintenanceEntity entity, string? path, ImmutableArray<NativeEntityRecord>.Builder output)
        {
            if (!observed.Remove((entity.Before.Kind, entity.Before.NativeKey), out var row) ||
                row.Digest != review.Version.ReviewDigest || !MatchesChanges(row.Record, entity, path))
                return false;
            if (HasCatalogChanges(entity, path))
            {
                var child = ChildApproval(review, operationId, entity, row.Record);
                var model = Find(library, entity.Before.Kind, entity.Before.NativeKey);
                if (!string.Equals(ReadDirectText(model, entity.Before.Kind, ChildMarker(child.Intent)),
                        child.ApprovedIntentDigest, StringComparison.Ordinal))
                    return false;
                effects.Add(new(child, Readback(child, row.Record)));
            }
            output.Add(row.Record);
            return true;
        }
    }

    private void EndTransaction(nint library, nint transaction, bool commit)
    {
        if (!commit)
        {
            try { python.Method(transaction, "query", python.Str("ROLLBACK")); }
            catch
            {
                python.Method(library, "_close");
                throw;
            }
        }
        python.Method(transaction, "__exit__", none, none, none);
    }

    private nint Find(nint library, NativeEntityKind kind, long key) =>
        python.Method(library, kind == NativeEntityKind.Album ? "get_album" : "get_item", python.Int(key));

    private NativeMaintenanceCatalogRows Capture(nint library, CancellationToken token) =>
        new([.. projection.Read(library, NativeEntityKind.Album, token).OrderBy(row => row.NativeKey)],
            [.. projection.Read(library, NativeEntityKind.Item, token).OrderBy(row => row.NativeKey)]);

    private static NativeWorkerReply Committed(NativeMaintenanceCatalogRows catalog, NativeMaintenanceReview review, Guid operationId,
        ImmutableArray<NativeEntityRecord> albums, ImmutableArray<NativeEntityRecord> items, ImmutableArray<long> removed,
        ImmutableArray<NativeCatalogEffectProof> effects) =>
        new(NativeWorkerStatus.Success,
            Maintenance: new(Fingerprint(catalog), review.Version.Owner.ConfigurationFingerprint, [], albums, items, removed,
                operationId, review.Version.ReviewDigest, CatalogEffects: effects));

    private static bool ValidApproval(NativeMaintenanceWorkerRequest request, NativeMaintenanceReview review)
    {
        if (request.Scope != review.Scope || review.Version.ReviewId == Guid.Empty || !Enum.IsDefined(review.Action) ||
            review.Action == NativeMaintenanceAction.Copy ||
            !string.Equals(review.Version.ReviewDigest, review.ComputeDigest(), StringComparison.Ordinal) ||
            !request.ItemKeys.SequenceEqual(review.Items.Select(item => item.Entity.Before.NativeKey)) ||
            !request.AlbumKeys.IsDefault && !request.AlbumKeys.SequenceEqual(review.Albums.Select(album => album.Before.NativeKey)) ||
            !review.Items.All(item => ValidEntity(item.Entity, NativeEntityKind.Item)) ||
            !review.Albums.All(album => ValidEntity(album, NativeEntityKind.Album)) ||
            review.Albums.Select(album => album.Before.NativeKey).Distinct().Count() != review.Albums.Length ||
            !review.Collisions.All(collision => collision.Disposition == NativeMaintenanceDisposition.KeepBoth))
            return false;
        return review.Action is NativeMaintenanceAction.WriteCatalogTags || !review.Items.IsEmpty &&
            (review.Action is not (NativeMaintenanceAction.Move or NativeMaintenanceAction.Repoint) ||
            review.Items.All(item => NativeReplicaMedia.IsSafeRelativePath(item.ProposedPath)));
    }

    private static bool ValidKeys(ImmutableArray<long> keys) => keys.All(key => key > 0) && keys.Distinct().Count() == keys.Length;

    private static bool ValidEntity(NativeMaintenanceEntity entity, NativeEntityKind kind) =>
        entity.StableId != Guid.Empty && entity.Before.NativeKey > 0 && NativeCatalogMutation.IsValidModel(entity.Before, kind) &&
        entity.Fields.Select(field => field.Proposed.Name).Distinct(StringComparer.Ordinal).Count() == entity.Fields.Length &&
        entity.Fields.All(field => field.Proposed.Name.Length > 0 && field.Proposed.Name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_') &&
            !NativeCatalogProjection.IsReservedMetadataField(field.Proposed.Name) && field.Proposed.Name is not ("id" or "path" or "album_id" or
                "added" or "mtime" or "length" or "artpath"));

    private static bool SameRecord(NativeEntityRecord observed, NativeEntityRecord before) =>
        observed with { Fields = before.Fields } == before && observed.Fields.SequenceEqual(before.Fields);

    private static bool MatchesChanges(NativeEntityRecord record, NativeMaintenanceEntity owner, string? path)
    {
        if (record.Kind != owner.Before.Kind || record.NativeKey != owner.Before.NativeKey ||
            record.IdentityDigest != owner.Before.IdentityDigest || record.AlbumNativeKey != owner.Before.AlbumNativeKey ||
            !PathComparer.Equals(record.RelativeAudioPath, path ?? owner.Before.RelativeAudioPath) ||
            !owner.Fields.All(change => FindField(record, change.Proposed.Name) == change.Proposed))
            return false;

        var writesGenre = owner.Fields.Any(change => change.Proposed.Name == "genre");
        if (writesGenre && !RecordedGenresMatch(record))
            return false;
        return owner.Before.Fields.Where(before => !writesGenre || before.Name is not ("genres" or "genre"))
            .Where(before => owner.Fields.All(change => change.Proposed.Name != before.Name))
            .All(before => FindField(record, before.Name) == before);
    }

    private static bool RecordedGenresMatch(NativeEntityRecord record)
    {
        var value = record.Fields.FirstOrDefault(field => field.Name == "genres");
        if (value is not { Kind: NativeFieldKind.Json, Value: { } json })
            return false;
        using var native = JsonDocument.Parse(json);
        return native.RootElement.ValueKind == JsonValueKind.Array &&
            string.Equals(string.Join("; ", native.RootElement.EnumerateArray().Select(genre => genre.GetString())), record.Genre, StringComparison.Ordinal);
    }

    private static NativeField? FindField(NativeEntityRecord record, string field) =>
        field == "genre" ? new NativeField(field, NativeFieldKind.Text, record.Genre) : record.Fields.FirstOrDefault(value => value.Name == field);

    private string ReadDirectText(nint model, NativeEntityKind kind, string field)
    {
        var value = kind == NativeEntityKind.Item
            ? python.Method(model, "get", python.Str(field), none, python.Bool(false))
            : python.Method(model, "get", python.Str(field), none);
        return value == none ? string.Empty : python.Text(value);
    }

    private NativeApprovedOperation ChildApproval(NativeMaintenanceReview review, Guid parentOperationId,
        NativeMaintenanceEntity entity, NativeEntityRecord? accepted)
    {
        var child = NativeGroupEffectIdentity.Operation(parentOperationId, entity.Before.Kind, entity.StableId);
        var scope = review.Scope;
        var key = new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId ?? scope.LibraryId, scope.OriginInstanceId, child);
        var policy = review.Action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Repoint
            ? new NativeConfiguredItemPolicy(optionsDigest, null, null) : null;
        var intent = new NativeApplyIntent(1, key, scope.LocalCatalogId, entity.Before.Kind, entity.StableId, entity.Before, accepted,
            null, entity.Revision, Configuration: policy);
        return new(intent, NativeApprovalDigest.Compute(intent));
    }

    private static bool HasCatalogChanges(NativeMaintenanceEntity entity, string? path) => !entity.Fields.IsEmpty || path is not null;

    private static NativeMutationReadback Readback(NativeApprovedOperation child, NativeEntityRecord? observed) =>
        new(child.Intent.Before!.NativeKey, child.Intent.TargetKind, observed, observed is null, child.Intent.Key,
            child.ApprovedIntentDigest, child.Intent.Configuration);

    private static string ChildMarker(NativeApplyIntent child) => NativeCatalogProjection.OperationFieldPrefix +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"beetsman-native-ownership-v1\n{child.Key.LibraryId:N}\n{child.Key.AgreementId:N}\n{child.Key.OriginInstanceId:N}\n{child.Key.OperationId:N}\n{child.LocalCatalogId:N}"))));

    private static string? AffectedPath(NativeMaintenanceAction action, NativeMaintenanceItem item) =>
        action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Repoint ? item.ProposedPath : null;
    private static IEnumerable<NativeMaintenanceEntity> AffectedAlbums(NativeMaintenanceReview review) =>
        review.Action == NativeMaintenanceAction.WriteCatalogTags ? review.Albums.Where(album => !album.Fields.IsDefaultOrEmpty) : [];
    private static bool IsRemoval(NativeMaintenanceAction action) => action is NativeMaintenanceAction.RemoveCatalog or NativeMaintenanceAction.DeleteAudio;

    private static string Fingerprint(NativeMaintenanceCatalogRows catalog) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(catalog, NativeMaintenanceJson.Default.NativeMaintenanceCatalogRows)));

    private static string Marker(NativeMaintenanceScope scope, Guid operationId) => NativeCatalogProjection.OperationFieldPrefix +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"native-maintenance-v1\n{scope.LibraryId:N}\n{scope.LocalCatalogId:N}\n{scope.OriginInstanceId:N}\n{scope.AgreementId:N}\n{operationId:N}"))));
}
