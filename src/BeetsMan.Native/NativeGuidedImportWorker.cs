using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using static BeetsMan.Native.NativeLibraryWorker;

namespace BeetsMan.Native;

/// <summary>Plans and applies one approved media group through the selected stock beets library.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and TR-NATIVELIBRARY-ARCH-001#ac-contract keep catalog mutations and exact media effects independently observable.</remarks>
internal sealed class NativeGuidedImportWorker(PythonRuntime python, nint api, NativeCatalogProjection projection,
    NativeLibraryLocations locations, string configurationFingerprint)
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly nint none = python.Attr(python.Import("builtins"), "None");

    /// <summary>Dispatches one typed request and never invokes beets file mutation commands.</summary>
    internal static NativeWorkerReply Execute(PythonRuntime python, nint api, NativeCatalogProjection projection,
        NativeLibraryLocations locations, NativeEffectiveOptions options, string? configurationFingerprint,
        NativeWorkerOperation operation, NativeWorkerImportGroupRequest request, CancellationToken token)
    {
        var fingerprint = configurationFingerprint ?? Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(options, NativeWorkerJson.Default.NativeEffectiveOptions)));
        var worker = new NativeGuidedImportWorker(python, api, projection, locations, fingerprint);
        if (operation == NativeWorkerOperation.PreviewImportGroup && request is { Preview: { } preview, Approval: null })
            return ValidPreview(preview) ? worker.Inspect(preview, token) :
                Reject(NativeWorkerStatus.Invalid, "native-import-preview-invalid");
        if (operation is not (NativeWorkerOperation.ApplyImportGroup or NativeWorkerOperation.ReadImportGroupOutcome) ||
            request is not { Preview: null, Approval: { } approval } || !ValidApproval(approval, locations))
            return Reject(NativeWorkerStatus.Invalid, "native-import-approval-invalid");
        return operation == NativeWorkerOperation.ApplyImportGroup ? worker.Apply(approval, token) :
            worker.ReadOutcome(approval, token);
    }

    private NativeWorkerReply Inspect(NativeImportGroupPreview input, CancellationToken token)
    {
        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = Open(python, api, snapshot.Path, locations.MusicRoot);
        try { return BuildPlan(library, input, token); }
        finally { python.Method(library, "_close"); }
    }

    private NativeWorkerReply BuildPlan(nint library, NativeImportGroupPreview input, CancellationToken token)
    {
        var items = new NativeImportGroupMember[input.Members.Length];
        var usesDestination = input.Mode is NativeGuidedImportMode.Copy or NativeGuidedImportMode.Move;
        var targets = new HashSet<string>(PathComparer);
        for (var index = 0; index < input.Members.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var member = input.Members[index];
            var relative = usesDestination ? Destination(library, member, input.Album is not null) : member.Proposed.RelativeAudioPath;
            if (!NativeReplicaMedia.IsSafeRelativePath(relative) || !targets.Add(relative!))
                return Reject(NativeWorkerStatus.Conflict, "native-import-destination-conflict");
            if (input.Mode == NativeGuidedImportMode.Retag)
            {
                var model = python.Method(library, "get_item", python.Int(member.Before!.NativeKey));
                if (model == none || !MatchesBefore(projection.Project(model, NativeEntityKind.Item), member.Before))
                    return Reject(NativeWorkerStatus.Stale, "native-import-retag-item-changed");
            }
            items[index] = member with { Proposed = member.Proposed with { RelativeAudioPath = relative } };
        }
        var duplicate = input.Mode == NativeGuidedImportMode.Retag ? null : FindDuplicate(library, targets, input.Album, token);
        if (input.Collision is { } collision)
            return ResolveCollision(library, input, collision, items, duplicate, token);
        var plan = new NativeImportGroupPlan(input.Mode, configurationFingerprint, items, input.Album, duplicate);
        return new NativeWorkerReply(NativeWorkerStatus.Success, ImportGroup: new(Plan: plan));
    }

    private NativeWorkerReply ResolveCollision(nint library, NativeImportGroupPreview request, NativeImportCollisionPlan choice,
        NativeImportGroupMember[] ordinaryMembers, NativeImportDuplicate? current, CancellationToken token)
    {
        if (!SameDuplicate(choice.Incumbent, current) || choice.Targets.Length != ordinaryMembers.Length)
            return Reject(NativeWorkerStatus.Stale, "native-import-duplicate-review-changed");

        var records = projection.Read(library, NativeEntityKind.Item, token)
            .Where(item => item.RelativeAudioPath is not null).ToLookup(item => item.RelativeAudioPath!, PathComparer);
        var usedPaths = new HashSet<string>(PathComparer);
        for (var index = 0; index < ordinaryMembers.Length; index++)
        {
            var member = ordinaryMembers[index];
            var target = choice.Targets[index];
            if (target is null || target.MemberId != member.MemberId || !NativeReplicaMedia.IsSafeRelativePath(target.RelativePath) ||
                !usedPaths.Add(target.RelativePath))
                return Reject(NativeWorkerStatus.Invalid, "native-import-duplicate-target-invalid");
            var occupying = records[target.RelativePath].Take(2).ToArray();
            if (choice.Choice == NativeImportCollisionChoice.KeepBoth)
            {
                if (target is not { Existing: null, Audio: null, StableTrackId: null, ExpectedTrackRevision: null } || occupying.Length != 0)
                    return Reject(NativeWorkerStatus.Stale, "native-import-duplicate-alternate-occupied");
                ordinaryMembers[index] = member with { Proposed = member.Proposed with { RelativeAudioPath = target.RelativePath } };
                continue;
            }
            if (request.Mode is not (NativeGuidedImportMode.Copy or NativeGuidedImportMode.Move) ||
                target.Existing is not { } before || target.Audio is not { } audio || target.StableTrackId is not { } stable ||
                stable == Guid.Empty || target.ExpectedTrackRevision is not > 0 ||
                !PathComparer.Equals(member.Proposed.RelativeAudioPath, target.RelativePath) ||
                !PathComparer.Equals(audio.RelativePath, target.RelativePath) || audio.Size < 0 || !IsDigest(audio.Sha256) ||
                string.IsNullOrWhiteSpace(audio.FileIdentity) || occupying is not [var existing] || !MatchesBefore(existing, before) ||
                current is null || !current.Items.Any(row => MatchesBefore(row, before)))
                return Reject(NativeWorkerStatus.Stale, "native-import-replace-target-changed");

            ordinaryMembers[index] = member with
            {
                Before = before,
                StableTrackId = stable,
                ExpectedTrackRevision = target.ExpectedTrackRevision,
                Proposed = member.Proposed with
                {
                    NativeKey = before.NativeKey, IdentityDigest = before.IdentityDigest, AlbumNativeKey = before.AlbumNativeKey,
                    RelativeAudioPath = target.RelativePath
                }
            };
        }

        var album = choice.Choice == NativeImportCollisionChoice.Replace ? null : request.Album;
        return new NativeWorkerReply(NativeWorkerStatus.Success,
            ImportGroup: new(Plan: new(request.Mode, configurationFingerprint, ordinaryMembers, album, Collision: choice)));
    }

    private static bool SameDuplicate(NativeImportDuplicate approved, NativeImportDuplicate? current) =>
        approved is { Items: { } items } &&
        (current is null ? approved.Album is null && items.Length == 0 :
            (approved.Album is null ? current.Album is null : current.Album is { } album && MatchesBefore(album, approved.Album)) &&
            items.Length == current.Items.Length && items.OrderBy(row => row.NativeKey)
                .Zip(current.Items.OrderBy(row => row.NativeKey)).All(rows => MatchesBefore(rows.Second, rows.First)));

    private string Destination(nint library, NativeImportGroupMember member, bool albumMember)
    {
        var proposed = member.Proposed with
        {
            RelativeAudioPath = "source" + member.Extension,
            AlbumNativeKey = albumMember ? -1 : null
        };
        var item = CreateModel(library, proposed, null);
        // Stock destination expects a database-bound model with a row identity. The transient
        // negative key selects no real row and is never included in the approved catalog write.
        python.Method(item, "__setitem__", python.Str("id"), python.Int(-1));
        var destination = python.Call(python.Attr(item, "destination"), [],
            new Dictionary<string, nint>(StringComparer.Ordinal) { ["relative_to_libdir"] = python.Bool(true) });
        return python.Text(python.Method(python.Import("os"), "fsdecode", destination))
            .Replace(Path.DirectorySeparatorChar, '/');
    }

    private NativeImportDuplicate? FindDuplicate(nint library, HashSet<string> paths, NativeEntityRecord? proposedAlbum,
        CancellationToken token)
    {
        NativeEntityRecord? album = null;
        if (proposedAlbum is not null)
        {
            var sameIdentityAlbums = projection.Read(library, NativeEntityKind.Album, token)
                .Where(current => SameAlbumIdentity(current, proposedAlbum)).Take(2).ToArray();
            if (sameIdentityAlbums.Length == 1) album = sameIdentityAlbums[0];
        }
        var items = projection.Read(library, NativeEntityKind.Item, token)
            .Where(row => row.RelativeAudioPath is { } path && paths.Contains(path) ||
                album is not null && row.AlbumNativeKey == album.NativeKey).ToArray();
        return album is null && items.Length == 0 ? null : new NativeImportDuplicate(album, items);
    }

    private static bool SameAlbumIdentity(NativeEntityRecord current, NativeEntityRecord proposed)
    {
        const string releaseField = "mb_albumid";
        var release = proposed.Fields.FirstOrDefault(field => field.Name == releaseField)?.Value;
        var existingRelease = current.Fields.FirstOrDefault(field => field.Name == releaseField)?.Value;
        return !string.IsNullOrEmpty(release) && !string.IsNullOrEmpty(existingRelease)
            ? string.Equals(release, existingRelease, StringComparison.Ordinal)
            : string.Equals(current.Album, proposed.Album, StringComparison.OrdinalIgnoreCase) &&
              string.Equals(current.AlbumArtist, proposed.AlbumArtist, StringComparison.OrdinalIgnoreCase);
    }

    private NativeWorkerReply Apply(NativeApprovedImportGroup approval, CancellationToken token)
    {
        if (!string.Equals(approval.Intent.Plan.ConfigurationFingerprint, configurationFingerprint, StringComparison.Ordinal))
            return Reject(NativeWorkerStatus.Stale, "native-import-configuration-changed");
        using (var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token))
        {
            var library = Open(python, api, snapshot.Path, locations.MusicRoot);
            python.Method(library, "_close");
            if (!snapshot.WasCompatible())
                return Reject(NativeWorkerStatus.Unsupported, "native-live-migration-required");
            try
            {
                NativeCatalogMutation.BindLiveConnection(python, library, locations.CatalogPath);
                var failure = ApplyTransaction(library, approval, token);
                if (failure is not null) return failure;
            }
            finally { python.Method(library, "_close"); }
        }
        return ReadOutcome(approval, token);
    }

    private NativeWorkerReply? ApplyTransaction(nint library, NativeApprovedImportGroup approval, CancellationToken token)
    {
        var transaction = python.Method(library, "transaction");
        python.Method(transaction, "__enter__");
        python.Method(transaction, "query", python.Str("BEGIN IMMEDIATE"));
        var committed = false;
        try
        {
            var field = OperationField(approval.Intent.Key);
            var existing = FindOutcome(library, approval, field, token);
            if (existing is not null) return existing.Status == NativeWorkerStatus.Success ? null : existing;
            var plan = approval.Intent.Plan;
            var recalculated = BuildPlan(library, plan.ToPreview(), token);
            if (recalculated.Status != NativeWorkerStatus.Success) return recalculated;
            if (recalculated.ImportGroup?.Plan is not { Duplicate: null } current ||
                !string.Equals(NativeApprovedImportGroup.ComputeDigest(approval.Intent with { Plan = current }),
                    approval.Digest, StringComparison.Ordinal))
                return Reject(NativeWorkerStatus.Stale, "native-import-native-plan-changed");

            var album = plan.Album;
            var albumKey = album is null ? (long?)null : SaveModel(library, album, null, field, approval.Digest, null);
            if (album is not null && albumKey is { } newAlbumKey)
                StampEffect(library, approval, album, null, null, newAlbumKey);
            foreach (var member in plan.Members)
            {
                token.ThrowIfCancellationRequested();
                var proposed = member.Proposed with { AlbumNativeKey = member.Before?.AlbumNativeKey ?? albumKey };
                var marker = MemberMarker(approval.Digest, member.MemberId);
                var key = SaveModel(library, proposed, member.Before, field, marker, member.Before?.NativeKey);
                StampEffect(library, approval, proposed, member.Before, member, key);
            }
            if (FindOutcome(library, approval, field, token) is not { Status: NativeWorkerStatus.Success })
                return Reject(NativeWorkerStatus.Conflict, "native-import-native-effect-unverified");

            python.Method(transaction, "__exit__", none, none, none);
            committed = true;
            return null;
        }
        finally
        {
            if (!committed)
            {
                python.Method(transaction, "query", python.Str("ROLLBACK"));
                python.Method(transaction, "__exit__", none, none, none);
            }
        }
    }

    private long SaveModel(nint library, NativeEntityRecord proposed, NativeEntityRecord? before, string owner,
        string marker, long? existingKey)
    {
        if (existingKey is not { } key)
        {
            var model = CreateModel(library, proposed, (owner, marker));
            return python.Number(python.Method(library, "add", model));
        }
        var item = python.Method(library, "get_item", python.Int(key));
        if (before is null || item == none || !MatchesBefore(projection.Project(item, NativeEntityKind.Item), before))
            throw new InvalidOperationException("The owning retag record changed.");
        foreach (var (name, value) in projection.ModelFields(proposed, NativeCatalogMutation.IsMutable))
            python.Method(item, "__setitem__", python.Str(name), value);
        python.Method(item, "__setitem__", python.Str(owner), python.Str(marker));
        python.Method(item, "store");
        return key;
    }

    private nint CreateModel(nint library, NativeEntityRecord proposed, (string Field, string Value)? ownership)
    {
        var fields = projection.ModelFields(proposed, NativeCatalogMutation.IsMutable);
        if (ownership is { } marker) fields.Add(marker.Field, python.Str(marker.Value));
        var model = python.Call(python.Attr(api, proposed.Kind == NativeEntityKind.Item ? "Item" : "Album"), [], fields);
        python.SetAttr(model, "_db", library);
        return model;
    }

    private void StampEffect(nint library, NativeApprovedImportGroup group, NativeEntityRecord proposed,
        NativeEntityRecord? before, NativeImportGroupMember? member, long key)
    {
        var model = python.Method(library, proposed.Kind == NativeEntityKind.Album ? "get_album" : "get_item", python.Int(key));
        if (model == none) throw new InvalidOperationException("The newly owned import record was not found.");
        var observed = projection.Project(model, proposed.Kind);
        if (!NativeCatalogMutation.MatchesAccepted(observed, proposed))
            throw new InvalidOperationException("The owning stock row differs from the approved import effect.");
        var approval = EffectApproval(group, before, member, observed);
        var field = NativeCatalogMutation.OwnershipField(approval.Intent.Key, approval.Intent.LocalCatalogId);
        python.Method(model, "__setitem__", python.Str(field), python.Str(approval.ApprovedIntentDigest));
        if (proposed.Kind == NativeEntityKind.Item) python.Method(model, "store");
        else python.Call(python.Attr(model, "store"), [], new Dictionary<string, nint>(StringComparer.Ordinal)
        {
            ["inherit"] = python.Bool(false)
        });
    }

    private static NativeApprovedOperation EffectApproval(NativeApprovedImportGroup group, NativeEntityRecord? before,
        NativeImportGroupMember? member, NativeEntityRecord observed)
    {
        var scope = group.Intent.Key;
        var stable = member?.StableTrackId ?? member?.MemberId ??
            NativeGroupEffectIdentity.ImportedAlbum(scope.LibraryId, scope.OriginInstanceId, scope.OperationId, scope.SourceId);
        var operation = NativeGroupEffectIdentity.Operation(scope.OperationId, observed.Kind, stable);
        var replica = new NativeReplicaOperationKey(scope.LibraryId, scope.AgreementId ?? scope.LibraryId, scope.OriginInstanceId, operation);
        var intent = new NativeApplyIntent(1, replica, scope.LocalCatalogId, observed.Kind, stable, before, observed, null,
            ExpectedNativeRevision: member?.ExpectedTrackRevision);
        return new(intent, NativeApprovalDigest.Compute(intent));
    }

    private NativeCatalogEffectProof? ReadEffect(nint library, NativeApprovedImportGroup group, NativeImportGroupMember? member,
        NativeEntityRecord observed, CancellationToken token)
    {
        var approval = EffectApproval(group, member?.Before, member, observed);
        var ownership = NativeCatalogMutation.OwnershipField(approval.Intent.Key, approval.Intent.LocalCatalogId);
        var matches = projection.FindOperation(library, ownership, token).Take(2).ToArray();
        if (matches is not [var match] || match.Record.Kind != observed.Kind || match.Record.NativeKey != observed.NativeKey ||
            !string.Equals(match.Record.IdentityDigest, observed.IdentityDigest, StringComparison.Ordinal) ||
            !string.Equals(match.Digest, approval.ApprovedIntentDigest, StringComparison.Ordinal))
            return null;
        return new(approval, new(observed.NativeKey, observed.Kind, match.Record, false, approval.Intent.Key, approval.ApprovedIntentDigest));
    }

    private NativeWorkerReply ReadOutcome(NativeApprovedImportGroup approval, CancellationToken token)
    {
        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = Open(python, api, snapshot.Path, locations.MusicRoot);
        try
        {
            return FindOutcome(library, approval, OperationField(approval.Intent.Key), token) ??
                Reject(NativeWorkerStatus.Pending, "native-import-owned-result-pending");
        }
        finally { python.Method(library, "_close"); }
    }

    private NativeWorkerReply? FindOutcome(nint library, NativeApprovedImportGroup approval, string field, CancellationToken token)
    {
        var plan = approval.Intent.Plan;
        var marked = projection.FindOperation(library, field, token).ToArray();
        if (marked.Length == 0) return null;
        if (marked.Length != plan.Members.Length + (plan.Album is null ? 0 : 1) ||
            marked.Select(entry => entry.Digest).Distinct(StringComparer.Ordinal).Count() != marked.Length)
            return Reject(NativeWorkerStatus.Conflict, "native-import-owned-result-conflict");
        var records = marked.ToDictionary(entry => entry.Digest, entry => entry.Record, StringComparer.Ordinal);
        NativeEntityRecord? album = null;
        if (plan.Album is { } expectedAlbum && (!records.TryGetValue(approval.Digest, out album) ||
            !NativeCatalogMutation.MatchesAccepted(album, expectedAlbum)))
            return Reject(NativeWorkerStatus.Conflict, "native-import-owned-album-changed");
        var effects = new List<NativeCatalogEffectProof>(marked.Length);
        if (album is not null)
        {
            if (ReadEffect(library, approval, null, album, token) is not { } effect)
                return Reject(NativeWorkerStatus.Conflict, "native-import-owned-album-proof-changed");
            effects.Add(effect);
        }
        var results = new NativeEntityRecord[plan.Members.Length];
        for (var index = 0; index < plan.Members.Length; index++)
        {
            var member = plan.Members[index];
            if (!records.TryGetValue(MemberMarker(approval.Digest, member.MemberId), out var record) ||
                member.Before is { } prior && (record.NativeKey != prior.NativeKey || record.IdentityDigest != prior.IdentityDigest) ||
                !NativeCatalogMutation.MatchesAccepted(record,
                    member.Proposed with { AlbumNativeKey = member.Before?.AlbumNativeKey ?? album?.NativeKey }))
                return Reject(NativeWorkerStatus.Conflict, "native-import-owned-item-changed");
            if (ReadEffect(library, approval, member, record, token) is not { } effect)
                return Reject(NativeWorkerStatus.Conflict, "native-import-owned-item-proof-changed");
            effects.Add(effect);
            results[index] = record;
        }
        return new NativeWorkerReply(NativeWorkerStatus.Success,
            ImportGroup: new(Readback: new NativeImportGroupReadback(approval.Intent.Key, approval.Digest, album, results, [.. effects])));
    }

    private static bool ValidApproval(NativeApprovedImportGroup approval, NativeLibraryLocations locations) =>
        approval.Intent is { Key: { } key, Plan: { Duplicate: null } plan } intent && intent.Locations == locations &&
        key.LibraryId != Guid.Empty && key.LocalCatalogId != Guid.Empty && key.OriginInstanceId != Guid.Empty &&
        key.OperationId != Guid.Empty && key.SourceId != Guid.Empty && key.AgreementId != Guid.Empty &&
        IsDigest(plan.ConfigurationFingerprint) && ValidPreview(plan.ToPreview()) &&
        plan.Members.All(member => NativeReplicaMedia.IsSafeRelativePath(member.Proposed.RelativeAudioPath)) &&
        string.Equals(approval.Digest, NativeApprovedImportGroup.ComputeDigest(intent), StringComparison.Ordinal);

    private static bool ValidPreview(NativeImportGroupPreview preview)
    {
        if (!Enum.IsDefined(preview.Mode) || preview.Members is not { Length: > 0 } members ||
            preview.Album is { } album && (preview.Mode == NativeGuidedImportMode.Retag || album.NativeKey != 0 ||
                album.RelativeAudioPath is not null || album.AlbumNativeKey is not null ||
                !NativeCatalogMutation.IsValidModel(album, NativeEntityKind.Album)))
            return false;
        if (preview.Collision is { } collision && (preview.Mode == NativeGuidedImportMode.Retag ||
            collision.Choice is not (NativeImportCollisionChoice.KeepBoth or NativeImportCollisionChoice.Replace) ||
            collision.Incumbent is null || collision.Targets is null)) return false;
        var ids = new HashSet<Guid>();
        for (var index = 0; index < members.Length; index++)
        {
            var member = members[index];
            if (member is null || member.Ordinal != index || member.MemberId == Guid.Empty || !ids.Add(member.MemberId) ||
                !IsDigest(member.MediaSha256) || member.MediaSize <= 0 || member.Extension is not { Length: >= 2 and <= 10 } extension ||
                extension[0] != '.' || !extension.Skip(1).All(char.IsAsciiLetterOrDigit) ||
                member.Proposed is not { } proposed || !NativeCatalogMutation.IsValidModel(proposed, NativeEntityKind.Item))
                return false;
            if (preview.Mode == NativeGuidedImportMode.Retag)
            {
                if (member.StableTrackId is not { } stable || stable == Guid.Empty || member.ExpectedTrackRevision is not > 0 ||
                    member.Before is not { NativeKey: > 0 } before || !NativeCatalogMutation.IsValidModel(before, NativeEntityKind.Item) ||
                    before.NativeKey != proposed.NativeKey || before.IdentityDigest != proposed.IdentityDigest ||
                    before.AlbumNativeKey != proposed.AlbumNativeKey || !PathComparer.Equals(before.RelativeAudioPath, proposed.RelativeAudioPath))
                    return false;
            }
            else if (member.Before is not null || member.StableTrackId is not null || member.ExpectedTrackRevision is not null ||
                proposed.NativeKey != 0 || proposed.AlbumNativeKey is not null ||
                preview.Mode == NativeGuidedImportMode.InPlace && !NativeReplicaMedia.IsSafeRelativePath(proposed.RelativeAudioPath))
                return false;
        }
        return true;
    }

    private static bool MatchesBefore(NativeEntityRecord observed, NativeEntityRecord expected) =>
        observed.NativeKey == expected.NativeKey && observed.IdentityDigest == expected.IdentityDigest &&
        NativeCatalogMutation.MatchesAccepted(observed, expected, includeNativeTimestamps: true) &&
        observed.Fields.SequenceEqual(expected.Fields);

    private static string OperationField(NativeImportOperationKey key)
    {
        var scope = FormattableString.Invariant(
            $"beetsman-native-import-v1\n{key.LibraryId:N}\n{key.LocalCatalogId:N}\n{key.OriginInstanceId:N}\n{key.AgreementId:N}\n{key.OperationId:N}\n{key.SourceId:N}");
        return NativeCatalogProjection.OperationFieldPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

    private static string MemberMarker(string digest, Guid member) =>
        FormattableString.Invariant($"{digest}:{member:N}");

    private static bool IsDigest(string? value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');
}
