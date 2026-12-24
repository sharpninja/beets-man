using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using static BeetsMan.Native.NativeLibraryWorker;

namespace BeetsMan.Native;

/// <summary>Builds one immutable metadata baseline in an approved private receiver stage.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps the verified catalog and starting checkpoint outside the active profile until the owner publishes both.</remarks>
internal sealed class NativeReplicaBaselineWorker(PythonRuntime python, nint api, NativeCatalogProjection projection)
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Creates a fresh stage or reads back the already retained stage for the exact same approved intent.</summary>
    internal NativeWorkerReply Execute(NativeWorkerOperation operation, NativeApprovedReplicaBaseline approval, CancellationToken token)
    {
        var intent = approval.Intent;
        if (!Directory.Exists(intent.StagingRoot))
            return Reject(NativeWorkerStatus.Unavailable, "native-baseline-stage-root-unavailable");
        var catalog = intent.Locations.CatalogPath;
        var owner = catalog + ".intent.json";
        if (HasLinkedDirectory(intent.StagingRoot) || UnsafeDestination(catalog) || UnsafeDestination(owner))
            return Reject(NativeWorkerStatus.Conflict, "native-baseline-stage-scope-conflict");

        if (File.Exists(owner) && !MatchesOwner(owner, approval))
            return Reject(NativeWorkerStatus.Conflict, "native-baseline-owner-conflict");
        if (File.Exists(catalog))
            return File.Exists(owner) ? Verify(catalog, approval, token) : Reject(NativeWorkerStatus.Conflict, "native-baseline-catalog-occupied");
        if (operation == NativeWorkerOperation.ReadReplicaBaseline)
            return Reject(NativeWorkerStatus.Pending, "native-baseline-awaits-complete-stage");

        var scratch = Directory.CreateDirectory(Path.Combine(intent.StagingRoot, $".beetsman-building-{Guid.NewGuid():N}"));
        try
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(owner))
            {
                var stagedOwner = Path.Combine(scratch.FullName, "approved.json");
                using (var output = new FileStream(stagedOwner, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(output, approval, NativeWorkerJson.Default.NativeApprovedReplicaBaseline);
                    output.Flush(flushToDisk: true);
                }
                MoveIfAbsent(stagedOwner, owner);
            }
            if (UnsafeDestination(owner) || !MatchesOwner(owner, approval))
                return Reject(NativeWorkerStatus.Conflict, "native-baseline-owner-conflict");
            if (File.Exists(catalog))
                return Verify(catalog, approval, token);

            var working = Path.Combine(scratch.FullName, "library.db");
            Build(working, approval, token);
            var candidate = Verify(working, approval, token);
            if (candidate.Status != NativeWorkerStatus.Success) return candidate;

            token.ThrowIfCancellationRequested();
            using (var file = new FileStream(working, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) file.Flush(flushToDisk: true);
            MoveIfAbsent(working, catalog);
            return Verify(catalog, approval, token);
        }
        finally { scratch.Delete(recursive: true); }
    }

    /// <summary>Uses stock beets to create albums before items and resolves each approved relationship to its local native key.</summary>
    private void Build(string path, NativeApprovedReplicaBaseline approval, CancellationToken token)
    {
        var intent = approval.Intent;
        var library = Open(python, api, path, intent.Locations.MusicRoot);
        var albumType = python.Attr(api, "Album");
        var itemType = python.Attr(api, "Item");
        var albumKeys = new Dictionary<Guid, long>();
        try
        {
            foreach (var entry in intent.Records.OrderByDescending(entry => entry.Record.Kind).ThenBy(entry => entry.StableEntityId))
            {
                token.ThrowIfCancellationRequested();
                var record = LocalAssociation(entry, albumKeys);
                var key = python.Scoped(() => Create(library, record, entry.StableEntityId, approval.ApprovedIntentDigest,
                    record.Kind == NativeEntityKind.Album ? albumType : itemType));
                if (record.Kind == NativeEntityKind.Album) albumKeys.Add(entry.StableEntityId, key);
            }
        }
        finally { python.Method(library, "_close"); }
    }

    /// <summary>Creates one metadata-only model and retains its source creation and media timestamps when supplied.</summary>
    private long Create(nint library, NativeEntityRecord record, Guid stable, string digest, nint type)
    {
        var fields = projection.ModelFields(record, NativeCatalogMutation.IsMutable);
        fields.Add(NativeCatalogProjection.BaselineEntityField, python.Str(FormattableString.Invariant($"{digest}:{stable:N}")));
        var model = python.Call(type, [], fields);
        var key = python.Number(python.Method(library, "add", model));
        var timestamps = record.Fields.Where(field => !NativeCatalogMutation.IsMutable(field.Name)).ToArray();
        if (timestamps.Length == 0) return key;
        foreach (var timestamp in timestamps)
            python.Method(model, "__setitem__", python.Str(timestamp.Name), projection.ToPython(timestamp));
        if (record.Kind == NativeEntityKind.Item) python.Method(model, "store");
        else python.Call(python.Attr(model, "store"), [], new Dictionary<string, nint>(StringComparer.Ordinal) { ["inherit"] = python.Bool(false) });
        return key;
    }

    /// <summary>Independently verifies every native record, mapping, and relationship before returning a stage proof.</summary>
    private NativeWorkerReply Verify(string path, NativeApprovedReplicaBaseline approval, CancellationToken token)
    {
        if (UnsafeDestination(path)) return Reject(NativeWorkerStatus.Conflict, "native-baseline-stage-scope-conflict");
        if (!File.Exists(path)) return Reject(NativeWorkerStatus.Pending, "native-baseline-awaits-complete-stage");
        var before = Fingerprint(path);
        using var snapshot = new CatalogSnapshot(python, path, token);
        var intent = approval.Intent;
        var library = Open(python, api, snapshot.Path, intent.Locations.MusicRoot);
        NativeReplicaBaselineMapping[]? mappings;
        try { mappings = ReadMappings(library, approval, token); }
        finally { python.Method(library, "_close"); }
        if (mappings is null || !snapshot.WasCompatible())
            return Reject(NativeWorkerStatus.Conflict, "native-baseline-staged-metadata-conflict");
        if (!string.Equals(before, Fingerprint(path), StringComparison.Ordinal))
            return Reject(NativeWorkerStatus.Stale, "native-baseline-stage-changed");
        return new NativeWorkerReply(NativeWorkerStatus.Success, Baseline: new NativeReplicaBaselineReadback(intent.LocalCatalogId,
            approval.ApprovedIntentDigest, intent.StartingCheckpoint, intent.Locations, before, mappings));
    }

    private NativeReplicaBaselineMapping[]? ReadMappings(nint library, NativeApprovedReplicaBaseline approval, CancellationToken token)
    {
        var intent = approval.Intent;
        var expected = intent.Records.ToDictionary(entry => entry.StableEntityId);
        var mappings = new Dictionary<Guid, NativeReplicaBaselineMapping>();
        var albumKeys = new Dictionary<Guid, long>();
        var prefix = approval.ApprovedIntentDigest + ":";
        foreach (var kind in new[] { NativeEntityKind.Album, NativeEntityKind.Item })
        {
            foreach (var row in projection.ReadBaseline(library, kind, token))
            {
                if (!row.Identity.StartsWith(prefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(row.Identity.AsSpan(prefix.Length), "N", out var stable) || !expected.TryGetValue(stable, out var entry) ||
                    row.Record.Kind != entry.Record.Kind || row.Record.NativeKey <= 0 || mappings.ContainsKey(stable) ||
                    (entry.StableAlbumId.HasValue && !albumKeys.ContainsKey(entry.StableAlbumId.Value)) ||
                    !NativeCatalogMutation.MatchesAccepted(row.Record, LocalAssociation(entry, albumKeys), includeNativeTimestamps: true))
                    return null;
                mappings.Add(stable, new NativeReplicaBaselineMapping(stable, kind, row.Record.NativeKey, row.Record.IdentityDigest));
                if (kind == NativeEntityKind.Album) albumKeys.Add(stable, row.Record.NativeKey);
            }
        }
        if (mappings.Count != expected.Count) return null;
        return intent.Records.Select(entry => mappings[entry.StableEntityId]).ToArray();
    }

    private static NativeEntityRecord LocalAssociation(NativeReplicaBaselineEntry entry, Dictionary<Guid, long> albumKeys) =>
        entry.Record with { AlbumNativeKey = entry.StableAlbumId is { } association ? albumKeys[association] : null };

    /// <summary>Checks the exact owning path and immutable metadata scope before the worker opens beets.</summary>
    internal static bool Valid(NativeApprovedReplicaBaseline approval, NativeLibraryLocations scope)
    {
        if (approval.Intent is not { Version: 1, Key: { } key, Locations: { } locations, Records: { } entries } intent ||
            key.LibraryId == Guid.Empty || key.AgreementId == Guid.Empty || key.OriginInstanceId == Guid.Empty || key.OperationId == Guid.Empty ||
            intent.LocalCatalogId == Guid.Empty || intent.StartingCheckpoint < 0 || !IsSha256(intent.SourceManifestDigest) ||
            string.IsNullOrWhiteSpace(intent.StagingRoot) || !Path.IsPathFullyQualified(intent.StagingRoot) || locations != scope ||
            !string.Equals(NativeReplicaProvisioning.CatalogPath(Path.GetFullPath(intent.StagingRoot), key, intent.LocalCatalogId),
                scope.CatalogPath, PathComparison) || !string.Equals(approval.ApprovedIntentDigest, NativeReplicaProvisioning.ComputeDigest(intent), StringComparison.Ordinal))
            return false;

        if (entries.Any(entry => entry is null || entry.StableEntityId == Guid.Empty || entry.Record is null ||
            !Enum.IsDefined(entry.Record.Kind) || !NativeCatalogMutation.IsValidModel(entry.Record, entry.Record.Kind)))
            return false;
        var stable = new HashSet<Guid>();
        if (entries.Any(entry => !stable.Add(entry.StableEntityId))) return false;
        var albums = entries.Where(entry => entry.Record.Kind == NativeEntityKind.Album).ToDictionary(entry => entry.StableEntityId);
        return entries.All(entry => entry.Record.Kind == NativeEntityKind.Album
            ? entry.StableAlbumId is null && entry.Record.AlbumNativeKey is null && entry.Record.RelativeAudioPath is null
            : MatchingSourceAlbum(entry, albums));
    }

    private static bool MatchingSourceAlbum(NativeReplicaBaselineEntry entry, Dictionary<Guid, NativeReplicaBaselineEntry> albums)
    {
        if (entry.StableAlbumId is not { } albumId) return entry.Record.AlbumNativeKey is null;
        return albums.TryGetValue(albumId, out var album) &&
            (entry.Record.AlbumNativeKey is null || entry.Record.AlbumNativeKey == album.Record.NativeKey);
    }

    private static bool MatchesOwner(string path, NativeApprovedReplicaBaseline expected)
    {
        try
        {
            using var input = File.OpenRead(path);
            var owner = JsonSerializer.Deserialize(input, NativeWorkerJson.Default.NativeApprovedReplicaBaseline);
            return owner?.Intent is not null && string.Equals(owner.ApprovedIntentDigest, expected.ApprovedIntentDigest, StringComparison.Ordinal) &&
                string.Equals(NativeReplicaProvisioning.ComputeDigest(owner.Intent), expected.ApprovedIntentDigest, StringComparison.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    private static void MoveIfAbsent(string source, string target)
    {
        try { File.Move(source, target, overwrite: false); }
        catch (IOException) when (File.Exists(target)) { }
    }

    private static bool UnsafeDestination(string path) => Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static bool HasLinkedDirectory(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null) return true;
        }
        return false;
    }

    private static string Fingerprint(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
