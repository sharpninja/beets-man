using System.Security.Cryptography;
using System.Text;
using BeetsMan.Host.Contracts.V1;
using static BeetsMan.Native.NativeLibraryWorker;

namespace BeetsMan.Native;

/// <summary>Applies only an approved metadata operation and recovers its independently read owner result.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation requires an exact ownership marker, fresh readback and a positive precondition.</remarks>
internal sealed class NativeCatalogMutation(PythonRuntime python, nint api, NativeCatalogProjection projection, NativeLibraryLocations locations,
    NativeConfiguredItemPlanner configurations)
{
    private static readonly StringComparer LocalPathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly nint none = python.Attr(python.Import("builtins"), "None");

    /// <summary>Applies an exact owner mutation or resolves the existing owning result without writing.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract separates an Item catalog removal from the independently reviewed file effect.</remarks>
    internal NativeWorkerReply Execute(NativeWorkerRequest request, CancellationToken token)
    {
        var approval = request.Approval;
        if (approval is null || !IsValid(approval.Intent, approval.ApprovedIntentDigest))
            return Reject(NativeWorkerStatus.Invalid, "native-approval-invalid");
        var intent = approval.Intent;
        if (intent.FileEffect is not null)
            return Reject(NativeWorkerStatus.Unsupported, "native-effect-unsupported");
        if (intent.Accepted is null && !NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent))
            return Reject(NativeWorkerStatus.Invalid, "native-removal-item-required");
        var field = OwnershipField(intent.Key, intent.LocalCatalogId);
        var digest = approval.ApprovedIntentDigest;
        if (request.Operation == NativeWorkerOperation.ReadOutcome) return ReadOutcome(intent, field, digest, token);

        using (var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token))
        {
            var library = Open(python, api, snapshot.Path, locations.MusicRoot);
            python.Method(library, "_close");
            if (!snapshot.WasCompatible())
                return Reject(NativeWorkerStatus.Unsupported, "native-live-migration-required");

            BindLiveConnection(python, library, locations.CatalogPath);
            try
            {
                var result = Apply(library, intent, field, digest, token);
                if (result is not null) return result;
            }
            finally { python.Method(library, "_close"); }
        }
        return ReadOutcome(intent, field, digest, token, removalCommitted: intent.Accepted is null);
    }

    /// <summary>Reads the accepted metadata or independently attributes the removal to the current completed stock transaction.</summary>
    private NativeWorkerReply ReadOutcome(NativeApplyIntent intent, string field, string digest, CancellationToken token, bool removalCommitted = false)
    {
        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = Open(python, api, snapshot.Path, locations.MusicRoot);
        try
        {
            if (intent.Accepted is null)
            {
                var before = intent.Before!;
                var observed = python.Method(library, "get_item", python.Int(before.NativeKey));
                if (observed == none)
                    return removalCommitted
                        ? new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: new(before.NativeKey, before.Kind, null, true, intent.Key, digest))
                        : Reject(NativeWorkerStatus.Conflict, "native-removal-readback-unattributed");
                return !removalCommitted && MatchesBefore(projection.Project(observed, before.Kind), before)
                    ? Reject(NativeWorkerStatus.Pending, "native-owned-result-pending")
                    : Reject(NativeWorkerStatus.Conflict, "native-before-record-changed");
            }
            return FindOutcome(library, intent, field, digest, token) ?? Reject(NativeWorkerStatus.Pending, "native-owned-result-pending");
        }
        finally { python.Method(library, "_close"); }
    }

    /// <summary>Locks the live catalog before reading the write precondition and commits only an exact native result.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation protects the observed before record from concurrent SQLite writers.</remarks>
    private NativeWorkerReply? Apply(nint library, NativeApplyIntent intent, string field, string digest, CancellationToken token)
    {
        var transaction = python.Method(library, "transaction");
        python.Method(transaction, "__enter__");
        try
        {
            // Transaction control only. All record reads and writes use the stock Library API.
            python.Method(transaction, "query", python.Str("BEGIN IMMEDIATE"));
        }
        catch
        {
            python.Method(library, "_close");
            throw;
        }

        NativeWorkerReply? result;
        try
        {
            result = intent.Accepted is null ? Remove(library, intent.Before!, field, token) :
                FindOutcome(library, intent, field, digest, token) ?? Write(library, intent, field, digest, token);
        }
        catch
        {
            Rollback(library, transaction);
            throw;
        }
        if (result is null) python.Method(transaction, "__exit__", none, none, none);
        else Rollback(library, transaction);
        return result;
    }

    /// <summary>Removes exactly the approved Item while preserving its audio and parent Album.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review leaves physical removal to a separate reviewed owner.</remarks>
    private NativeWorkerReply? Remove(nint library, NativeEntityRecord before, string operationField, CancellationToken token)
    {
        if (projection.FindOperation(library, operationField, token).Any())
            return Reject(NativeWorkerStatus.Conflict, "native-owned-result-conflicts");
        var item = python.Method(library, "get_item", python.Int(before.NativeKey));
        if (item == none)
            return Reject(NativeWorkerStatus.Conflict, "native-removal-readback-unattributed");
        if (!MatchesBefore(projection.Project(item, before.Kind), before))
            return Reject(NativeWorkerStatus.Stale, "native-before-record-changed");

        token.ThrowIfCancellationRequested();
        python.Call(python.Attr(item, "remove"), [], new Dictionary<string, nint>(StringComparer.Ordinal)
        {
            ["delete"] = python.Bool(false),
            ["with_album"] = python.Bool(false)
        });
        return python.Method(library, "get_item", python.Int(before.NativeKey)) == none ? null :
            Reject(NativeWorkerStatus.Conflict, "native-removal-still-present");
    }

    /// <summary>Prevents stock transaction disposal from committing a partially applied change.</summary>
    private void Rollback(nint library, nint transaction)
    {
        // Stock beets commits its outer transaction even when a model operation throws.
        try { python.Method(transaction, "query", python.Str("ROLLBACK")); }
        catch
        {
            // Closing a failed transaction releases the owning connection without committing.
            python.Method(library, "_close");
            throw;
        }
        python.Method(transaction, "__exit__", none, none, none);
    }

    /// <summary>Checks operation ownership and exact approved state against the current owner transaction.</summary>
    private NativeWorkerReply? FindOutcome(nint library, NativeApplyIntent intent, string field, string digest, CancellationToken token)
    {
        var candidates = projection.FindOperation(library, field, token).Take(2).ToArray();
        if (candidates.Length == 0) return null;
        var record = candidates[0].Record;
        if (candidates.Length != 1 || record.Kind != intent.TargetKind || !string.Equals(candidates[0].Digest, digest, StringComparison.Ordinal) ||
            (intent.Before is not null && record.NativeKey != intent.Before.NativeKey))
            return Reject(NativeWorkerStatus.Conflict, "native-owned-result-conflicts");
        if (!MatchesAccepted(record, intent.Accepted!) || intent.Restoration is { } retired && !retired.HasFreshIdentity(record))
            return Reject(NativeWorkerStatus.Conflict, "native-owned-result-superseded");
        return new NativeWorkerReply(NativeWorkerStatus.Success, Mutation: new NativeMutationReadback(record.NativeKey, record.Kind, record, false,
            OwningOperation: intent.Key, OwningApprovalDigest: digest, Configuration: intent.Configuration));
    }

    /// <summary>Creates or edits an exact metadata model without invoking any stock media-file operations.</summary>
    private NativeWorkerReply? Write(nint library, NativeApplyIntent intent, string ownershipField, string digest, CancellationToken token)
    {
        var accepted = intent.Accepted!;
        var before = intent.Before;
        var getModel = accepted.Kind == NativeEntityKind.Item ? "get_item" : "get_album";
        var model = before is null ? none : python.Method(library, getModel, python.Int(before.NativeKey));
        if (before is not null && (model == none || !MatchesBefore(projection.Project(model, before.Kind), before)))
            return Reject(NativeWorkerStatus.Stale, "native-before-record-changed");
        var registeredRepoint = intent.RegisteredSourceApprovalDigest is not null;
        if (registeredRepoint && !configurations.HasNoLocalMedia(before!.RelativeAudioPath!, accepted.RelativeAudioPath!))
            return Reject(NativeWorkerStatus.Unavailable, RegisteredNativePathTransfer.MediaUnavailable);
        if (intent.Configuration is { } configured && configurations.VerifyWrite(library, model, accepted, configured) is { } invalid)
            return invalid;
        if (intent.Restoration is { } retired && python.Method(library, "get_item", python.Int(retired.RetiredNativeKey)) != none)
            return Reject(NativeWorkerStatus.Conflict, "native-restoration-retired-key-reoccupied");
        if (accepted.Kind == NativeEntityKind.Item && accepted.AlbumNativeKey is { } album &&
            python.Method(library, "get_album", python.Int(album)) == none)
            return Reject(NativeWorkerStatus.Conflict, "native-album-association-unavailable");
        if (projection.Read(library, accepted.Kind, token).Any(row => row.NativeKey != before?.NativeKey && Overlaps(row, accepted)))
            return Reject(NativeWorkerStatus.Conflict, "native-destination-already-owned");

        var fields = projection.ModelFields(accepted, IsMutable);
        fields[ownershipField] = python.Str(digest);
        if (before is null)
        {
            var modelType = python.Attr(api, accepted.Kind == NativeEntityKind.Item ? "Item" : "Album");
            model = python.Call(modelType, [], fields);
            python.Method(library, "add", model);
        }
        else
        {
            foreach (var field in before.Fields.Where(field => IsMutable(field.Name) && !fields.ContainsKey(field.Name)))
                python.Method(model, "__delitem__", python.Str(field.Name));
            foreach (var (name, value) in fields)
                python.Method(model, "__setitem__", python.Str(name), value);
            if (accepted.Kind == NativeEntityKind.Item) python.Method(model, "store");
            else python.Call(python.Attr(model, "store"), [], new Dictionary<string, nint>(StringComparer.Ordinal) { ["inherit"] = python.Bool(false) });
        }
        // Verify the database's actual coercions inside the transaction. A mismatch rolls back.
        var observed = python.Method(library, getModel, python.Get(model, "id"));
        if (observed == none || !MatchesAccepted(projection.Project(observed, accepted.Kind), accepted) ||
            intent.Restoration is { } restoring && !restoring.HasFreshIdentity(projection.Project(observed, accepted.Kind)) ||
            !string.Equals(projection.String(observed, ownershipField), digest, StringComparison.Ordinal))
            return Reject(NativeWorkerStatus.Conflict, "native-accepted-values-not-stored");
        return registeredRepoint && !configurations.HasNoLocalMedia(before!.RelativeAudioPath!, accepted.RelativeAudioPath!)
            ? Reject(NativeWorkerStatus.Unavailable, RegisteredNativePathTransfer.MediaUnavailable)
            : null;
    }

    /// <summary>Opens the proven existing catalog without allowing stock constructor migrations on the live path.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open constructs stock Library only on the snapshot, then binds its worker-thread connection.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and ac-organize-remove share the same connection fence for approved groups.</remarks>
    internal static void BindLiveConnection(PythonRuntime python, nint library, string catalogPath)
    {
        var sqlite = python.Import("sqlite3");
        var liveUri = new Uri(catalogPath).AbsoluteUri + "?mode=rw";
        var connection = python.Call(python.Attr(sqlite, "connect"), [python.Str(liveUri)], new Dictionary<string, nint>(StringComparer.Ordinal)
        {
            ["uri"] = python.Bool(true),
            ["timeout"] = python.Int(2)
        });
        try
        {
            python.Method(library, "add_functions", connection);
            python.SetAttr(connection, "row_factory", python.Attr(sqlite, "Row"));
            var thread = python.Method(python.Import("threading"), "get_ident");
            python.Method(python.Attr(library, "_connections"), "__setitem__", thread, connection);
        }
        catch
        {
            python.Method(connection, "close");
            throw;
        }
    }

    /// <summary>Formats the private stock beets marker for an independently attributable native operation.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and FR-NATIVELIBRARY-001#ac-import-retag share the established byte format for ordinary and group member effects.</remarks>
    internal static string OwnershipField(NativeReplicaOperationKey key, Guid localCatalogId)
    {
        var scope = FormattableString.Invariant($"beetsman-native-ownership-v1\n{key.LibraryId:N}\n{key.AgreementId:N}\n{key.OriginInstanceId:N}\n{key.OperationId:N}\n{localCatalogId:N}");
        return NativeCatalogProjection.OperationFieldPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

    private static bool IsValid(NativeApplyIntent? intent, string? digest) => intent is not null && intent.Version == 1 &&
        intent.Key is { } key && key.LibraryId != Guid.Empty && key.AgreementId != Guid.Empty &&
        key.OriginInstanceId != Guid.Empty && key.OperationId != Guid.Empty && intent.LocalCatalogId != Guid.Empty &&
        intent.StableEntityId != Guid.Empty && Enum.IsDefined(intent.TargetKind) &&
        (intent.Before is null || intent.Before.NativeKey > 0 && IsValidModel(intent.Before, intent.TargetKind)) &&
        (intent.Restoration is null || intent.Restoration.Matches(intent)) &&
        (intent.Configuration is null || intent.TargetKind == NativeEntityKind.Item && intent.Before is not null && intent.Accepted is not null &&
            intent.Restoration is null && intent.FileEffect is null) &&
        (intent.Accepted is null || IsValidModel(intent.Accepted, intent.TargetKind)) &&
        (intent.RegisteredSourceApprovalDigest is null || RegisteredNativePathTransfer.IsDestinationRepoint(intent)) &&
        string.Equals(digest, NativeApprovalDigest.Compute(intent), StringComparison.Ordinal);

    internal static bool IsValidModel(NativeEntityRecord record, NativeEntityKind kind) => record.Kind == kind &&
        record.Title is not null && record.Artist is not null && record.Album is not null && record.AlbumArtist is not null &&
        record.Genre is not null && record.AlbumNativeKey is null or > 0 && double.IsFinite(record.DurationSeconds) &&
        record.Fields is not null && record.Fields.All(field => field is not null && IsFieldName(field.Name) && Enum.IsDefined(field.Kind)) &&
        record.Fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() == record.Fields.Length;

    private static bool IsFieldName(string? name) => !string.IsNullOrWhiteSpace(name) &&
        name is not ("id" or "album_id" or "path") && !NativeCatalogProjection.IsReservedMetadataField(name) && !name.Any(char.IsControl);

    internal static bool IsMutable(string name) => name is not ("added" or "mtime");

    private static bool MatchesBefore(NativeEntityRecord actual, NativeEntityRecord expected) =>
        actual.NativeKey == expected.NativeKey && string.Equals(actual.IdentityDigest, expected.IdentityDigest, StringComparison.Ordinal) &&
        SameValues(actual, expected) && actual.Fields.SequenceEqual(expected.Fields);

    internal static bool MatchesAccepted(NativeEntityRecord actual, NativeEntityRecord accepted, bool includeNativeTimestamps = false)
    {
        if (!SameValues(actual, accepted)) return false;
        var fields = actual.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        return accepted.Fields.Where(field => includeNativeTimestamps || IsMutable(field.Name))
            .All(field => fields.TryGetValue(field.Name, out var observed) && observed == field);
    }

    private static bool SameValues(NativeEntityRecord actual, NativeEntityRecord expected) =>
        actual.Kind == expected.Kind && string.Equals(actual.Title, expected.Title, StringComparison.Ordinal) &&
        string.Equals(actual.Artist, expected.Artist, StringComparison.Ordinal) && string.Equals(actual.Album, expected.Album, StringComparison.Ordinal) &&
        string.Equals(actual.AlbumArtist, expected.AlbumArtist, StringComparison.Ordinal) && actual.AlbumNativeKey == expected.AlbumNativeKey &&
        LocalPathComparer.Equals(actual.RelativeAudioPath, expected.RelativeAudioPath) && string.Equals(actual.Genre, expected.Genre, StringComparison.Ordinal) &&
        actual.Year == expected.Year && actual.TrackNumber == expected.TrackNumber && actual.DiscNumber == expected.DiscNumber &&
        actual.DurationSeconds.Equals(expected.DurationSeconds);

    private static bool Overlaps(NativeEntityRecord existing, NativeEntityRecord accepted) => accepted.Kind == NativeEntityKind.Item
        ? accepted.RelativeAudioPath is not null && LocalPathComparer.Equals(existing.RelativeAudioPath, accepted.RelativeAudioPath)
        : string.Equals(existing.Album, accepted.Album, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.AlbumArtist, accepted.AlbumArtist, StringComparison.OrdinalIgnoreCase);
}
