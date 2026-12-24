using System.Text.Json;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore : IHostRegisteredNativeMetadataSettlementStore
{
    private const string RegisteredMetadataSettlementType = "RegisteredNativeMetadataSettlement";
    private const string RegisteredMetadataSettlementFeedKind = "NativeMetadataSettlement";
    private const string RegisteredMetadataSettledAuthor = "RegisteredMetadataSettledAuthor";

    /// <inheritdoc />
    Task<HostOutcome<RegisteredMetadataHostAnchor>> IHostRegisteredNativeMetadataSettlementStore.ReadMetadataAnchorAsync(
        ReadRegisteredNativeMetadataSettlement query, AuthenticatedHostInstance caller, CancellationToken token) =>
        ExecuteAsync<RegisteredMetadataHostAnchor>(_ => ReadRegisteredMetadataAnchor(query, caller, token), token);

    /// <inheritdoc />
    Task<HostOutcome<PreparedRegisteredMetadataHostSettlement?>> IHostRegisteredNativeMetadataSettlementStore.ReadMetadataSettlementAsync(
        ResolveRegisteredNativeMetadataSettlement request, AuthenticatedHostInstance caller, CancellationToken token) =>
        ExecuteAsync<PreparedRegisteredMetadataHostSettlement?>(_ => ReadRegisteredMetadataSettlement(request, caller, token), token);

    /// <inheritdoc />
    Task<HostOutcome<PreparedRegisteredMetadataHostSettlement>> IHostRegisteredNativeMetadataSettlementStore.PrepareMetadataSettlementAsync(
        ResolveRegisteredNativeMetadataSettlement request, AuthenticatedHostInstance caller, RegisteredNativeMetadataEdition observed,
        NativeApprovedOperation? approval, CancellationToken token) =>
        ExecuteAsync<PreparedRegisteredMetadataHostSettlement>(_ => PrepareRegisteredMetadataSettlement(request, caller, observed, approval, token), token);

    /// <inheritdoc />
    Task<HostOutcome<RegisteredNativeMetadataSettlementReceipt>> IHostRegisteredNativeMetadataSettlementStore.CommitMetadataSettlementAsync(
        ResolveRegisteredNativeMetadataSettlement request, AuthenticatedHostInstance caller, RegisteredNativeMetadataEdition observed,
        NativeApplyVerification? verified, CancellationToken token) =>
        ExecuteAsync<RegisteredNativeMetadataSettlementReceipt>(_ => CommitRegisteredMetadataSettlement(request, caller, observed, verified, token), token);

    /// <summary>Reads the exact held Host author operation or immutable Host publication under current authorized enrollment.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment verifies the real scoped original coordinates before opening any owner evidence.</remarks>
    private HostOutcome<RegisteredMetadataHostAnchor> ReadRegisteredMetadataAnchor(ReadRegisteredNativeMetadataSettlement query,
        AuthenticatedHostInstance caller, CancellationToken token)
    {
        if (query is not { Access.Enrollment: { } scope, Original: { } original, Position: > 0 } ||
            original.LibraryId != caller.LibraryId || original.AgreementId == Guid.Empty || scope.LibraryId != original.LibraryId ||
            !NativeReplicaEnrollmentProtocol.IsScopeDigest(query.OriginalApprovalDigest))
            return new HostOutcome<RegisteredMetadataHostAnchor>.Rejected("registered-native-metadata-review-invalid");
        var authority = CheckRegisteredNativeEditAccess(query.Access, caller);
        if (authority is not HostOutcome<bool>.Success)
            return authority.PropagateFailure<RegisteredMetadataHostAnchor>();
        Guid stable;
        NativeEntityKind kind;
        string sourceProof;
        Guid? conflictId = null;
        string? ownerDigest = null;
        NativeMutationReadback? held = null;
        RegisteredNativeMetadataEdition initial;
        RegisteredNativeMetadataEdition? current = null;
        RegisteredNativeMetadataLineage? lineage = null;
        if (query.Location == RegisteredNativeMetadataConflictLocation.HostAuthor)
        {
            if (original.OriginInstanceId != caller.InstanceId || scope.AgreementId != original.AgreementId ||
                query.Author is not { Approval: { } originalApproval } author || author.Position != query.Position ||
                originalApproval.ApprovedIntentDigest != query.OriginalApprovalDigest)
                return new HostOutcome<RegisteredMetadataHostAnchor>.Forbidden();
            var submission = new SubmitRegisteredNativeEdit(query.Access, author);
            var admitted = ReadRegisteredNativeEditAdmission(submission, caller);
            if (admitted is not HostOutcome<HostNativeEditAdmission>.Success { Value: { Journal: { } journal } })
                return admitted is HostOutcome<HostNativeEditAdmission>.Success ? ChangedMetadataSettlement<RegisteredMetadataHostAnchor>() :
                    admitted.PropagateFailure<RegisteredMetadataHostAnchor>();
            if (journal.Approval.Intent.Key != original ||
                RegisteredNativeEditConflict.FromJournal(journal, query.Position, query.OriginalApprovalDigest) is not { } conflict)
                return ChangedMetadataSettlement<RegisteredMetadataHostAnchor>();
            stable = conflict.StableEntityId;
            kind = conflict.EntityKind;
            sourceProof = RegisteredNativeMetadataSettlementProtocol.Digest(conflict);
            conflictId = conflict.ConflictId;
            ownerDigest = conflict.OwningApprovalDigest;
            held = conflict.ObservedNative;
            initial = RegisteredHostPriorMetadataEdition(journal.Approval.Intent, author.BeforeAlbumContextId);
        }
        else if (query.Location == RegisteredNativeMetadataConflictLocation.DesktopRecipient)
        {
            if (query.Author is not null || original.OriginInstanceId == caller.InstanceId || query.Position <= query.Access.StartingCheckpoint)
                return new HostOutcome<RegisteredMetadataHostAnchor>.Forbidden();
            var row = database.GetCollection<BsonDocument>("revision_changes").FindById(FeedId(original.LibraryId, query.Position));
            var publication = row is null ? null : ReadRegisteredNativeEditPublication(row, original.LibraryId, query.Position);
            var successor = row is null ? null : ReadRegisteredMetadataSettlementFeed(row, original.LibraryId, query.Position);
            if (publication is not null && (publication.HostApproval.Intent.Key with { AgreementId = scope.AgreementId }) == original &&
                publication.Receipt.OriginalApprovalDigest == query.OriginalApprovalDigest)
            {
                stable = publication.HostApproval.Intent.StableEntityId;
                kind = publication.HostApproval.Intent.TargetKind;
                sourceProof = RegisteredNativeMetadataSettlementProtocol.Digest(publication);
                initial = RegisteredHostMetadataEdition(publication);
            }
            else if (successor is not null && new NativeReplicaOperationKey(successor.LibraryId, scope.AgreementId,
                         successor.OriginInstanceId, successor.OperationId) == original && successor.RequestDigest == query.OriginalApprovalDigest)
            {
                stable = successor.StableEntityId;
                kind = successor.Kind;
                sourceProof = RegisteredNativeMetadataSettlementProtocol.Digest(successor);
                initial = successor.Accepted;
            }
            else
            {
                return ChangedMetadataSettlement<RegisteredMetadataHostAnchor>();
            }
            var linked = ReadRegisteredMetadataLineage(original.LibraryId, query.Position, stable, kind, sourceProof, initial, token);
            if (linked is not HostOutcome<RegisteredMetadataHostLineage>.Success { Value: var verified })
                return linked.PropagateFailure<RegisteredMetadataHostAnchor>();
            current = verified.Current;
            lineage = verified.Lineage;
        }
        else
        {
            return new HostOutcome<RegisteredMetadataHostAnchor>.Rejected("registered-native-metadata-review-invalid");
        }
        var previous = current ?? FindLatestRegisteredMetadataEdition(original.LibraryId, stable, kind, token);
        var owner = ReadRegisteredHostNativeMapping(original.LibraryId, kind, stable);
        var albums = new Dictionary<long, RegisteredMetadataMapping>();
        foreach (var album in database.GetCollection<BsonDocument>(NativeRatingKeyCollection).Find(Query.And(Query.EQ("LibraryId", original.LibraryId),
                     Query.EQ("EntityKind", nameof(NativeEntityKind.Album)))))
        {
            token.ThrowIfCancellationRequested();
            if (!album["StableEntityId"].IsGuid || ReadRegisteredHostNativeMapping(original.LibraryId, NativeEntityKind.Album,
                    album["StableEntityId"].AsGuid) is not { } mapped ||
                !albums.TryAdd(mapped.NativeKey, new(album["StableEntityId"].AsGuid, mapped.NativeKey, mapped.IdentityDigest, mapped.Revision)))
                return new HostOutcome<RegisteredMetadataHostAnchor>.Unavailable("registered-native-metadata-album-mapping-unavailable");
        }
        return new HostOutcome<RegisteredMetadataHostAnchor>.Success(new(query, stable, kind, sourceProof, previous ?? initial,
            previous is not null || query.Location == RegisteredNativeMetadataConflictLocation.DesktopRecipient,
            owner is null ? null : new(stable, owner.NativeKey, owner.IdentityDigest, owner.Revision), albums, conflictId, ownerDigest, held,
            current, lineage));
    }

    /// <summary>Reopens one exact committed reply or prepared original worker approval after process or transport interruption.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation authenticates every replay without reapplying or reallocating an original position.</remarks>
    private HostOutcome<PreparedRegisteredMetadataHostSettlement?> ReadRegisteredMetadataSettlement(ResolveRegisteredNativeMetadataSettlement request,
        AuthenticatedHostInstance caller, CancellationToken token)
    {
        if (!RegisteredNativeMetadataSettlementProtocol.IsRequest(request) || request.Review.RecipientInstanceId != caller.InstanceId ||
            request.Review.Original.LibraryId != caller.LibraryId)
            return new HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Forbidden();
        var scope = CheckRegisteredNativeEditAccess(request.Review.Access, caller);
        if (scope is not HostOutcome<bool>.Success)
            return scope.PropagateFailure<PreparedRegisteredMetadataHostSettlement?>();
        var row = MetadataSettlementReceipts().FindById(MetadataSettlementId(caller.InstanceId, request.ResolutionOperationId));
        if (row is null)
            return new HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success(null);
        if (!MetadataSettlementRowMatches(row, request))
            return ChangedMetadataSettlement<PreparedRegisteredMetadataHostSettlement?>();
        var proof = row["Receipt"].AsDocument;
        if (Text(proof, "State") == "Completed")
        {
            var receipt = Text(proof, "Result") is { } result ?
                ReadRegisteredNativeEditJson(result, RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeMetadataSettlementReceipt) : null;
            return RegisteredNativeMetadataSettlementProtocol.IsReceipt(request, receipt)
                ? new HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success(new(null!, null, receipt)) :
                new HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Unavailable("registered-native-metadata-settlement-receipt-unavailable");
        }
        if (Text(proof, "State") != "Prepared")
            return new HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Unavailable("registered-native-metadata-settlement-receipt-unavailable");
        var selected = ReadRegisteredMetadataAnchor(HostRegisteredNativeMetadataSettlements.Query(request), caller, token);
        if (selected is not HostOutcome<RegisteredMetadataHostAnchor>.Success { Value: var current })
            return selected.PropagateFailure<PreparedRegisteredMetadataHostSettlement?>();
        if (!MetadataSettlementAnchorMatches(request, current) || !MetadataSettlementOwnerMatches(request.Review.Host, current.Owner))
            return ChangedMetadataSettlement<PreparedRegisteredMetadataHostSettlement?>();
        if (proof["NativeApprovalDigest"].IsNull)
            return new HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success(new(current, null, null));
        var ownerKey = new NativeReplicaOperationKey(caller.LibraryId, request.Review.Access.Enrollment.AgreementId,
            caller.InstanceId, request.ResolutionOperationId);
        var journal = new NativeApplyJournalStorage(database, isHost: true).Read(ownerKey);
        return journal is { Failure: NativeJournalFailure.None, Value: { State: NativeApplyState.Prepared, Approval: var pinned } } &&
            pinned.ApprovedIntentDigest == Text(proof, "NativeApprovalDigest")
            ? new HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success(new(current, pinned, null)) :
            new HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Unavailable("registered-native-metadata-settlement-worker-approval-unavailable");
    }

    /// <summary>Pins exact source, latest mapped owner and the separate settlement operation before invoking stock beets.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories retains exact written intent and does not mutate the original held journal.</remarks>
    private HostOutcome<PreparedRegisteredMetadataHostSettlement> PrepareRegisteredMetadataSettlement(ResolveRegisteredNativeMetadataSettlement request,
        AuthenticatedHostInstance caller, RegisteredNativeMetadataEdition observed, NativeApprovedOperation? approval, CancellationToken token)
    {
        var before = ReadRegisteredMetadataSettlement(request, caller, token);
        if (before is not HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success { Value: var known })
            return before.PropagateFailure<PreparedRegisteredMetadataHostSettlement>();
        if (known is not null)
            return new HostOutcome<PreparedRegisteredMetadataHostSettlement>.Success(known);
        var selected = ReadRegisteredMetadataAnchor(HostRegisteredNativeMetadataSettlements.Query(request), caller, token);
        if (selected is not HostOutcome<RegisteredMetadataHostAnchor>.Success { Value: var anchor })
            return selected.PropagateFailure<PreparedRegisteredMetadataHostSettlement>();
        if (!MetadataSettlementAnchorMatches(request, anchor) || !request.Review.Host.Matches(observed) ||
            !MetadataSettlementOwnerMatches(observed, anchor.Owner))
            return ChangedMetadataSettlement<PreparedRegisteredMetadataHostSettlement>();
        var shouldWrite = request.Choice == RegisteredNativeAppConflictChoice.KeepLocal && !observed.SameValue(request.Review.Desktop);
        if (shouldWrite != (approval is not null))
            return ChangedMetadataSettlement<PreparedRegisteredMetadataHostSettlement>();
        if (approval is not null)
        {
            var wanted = request.Review.Desktop;
            var album = wanted.StableAlbumId is { } stable ? anchor.Albums.Values.SingleOrDefault(item => item.Stable == stable) : null;
            var key = new NativeReplicaOperationKey(caller.LibraryId, request.Review.Access.Enrollment.AgreementId, caller.InstanceId,
                request.ResolutionOperationId);
            var exact = RegisteredNativeMetadataSettlementProtocol.MakeIntent(key, caller.LibraryId, anchor.StableEntityId, anchor.Kind,
                observed, wanted, album?.NativeKey);
            if (exact is null || NativeApprovalDigest.Compute(exact) != approval.ApprovedIntentDigest ||
                !NativeApplyJournalStorage.ValidApproval(approval))
                return ChangedMetadataSettlement<PreparedRegisteredMetadataHostSettlement>();
            var reserved = new NativeApplyJournalStorage(database, isHost: true).Prepare(approval, MatchesRegisteredSettlementHostMapping);
            if (reserved is not { Failure: NativeJournalFailure.None, Value.State: NativeApplyState.Prepared })
                return reserved.Failure == NativeJournalFailure.None ? ChangedMetadataSettlement<PreparedRegisteredMetadataHostSettlement>() :
                    NativeJournalOutcome(reserved).PropagateFailure<PreparedRegisteredMetadataHostSettlement>();
        }
        MetadataSettlementReceipts().Insert(WriteRegisteredMetadataSettlementRow(request, approval?.ApprovedIntentDigest));
        return new HostOutcome<PreparedRegisteredMetadataHostSettlement>.Success(new(anchor, approval, null));
    }

    /// <summary>Atomically completes exact owning proof, optional global publication and original author disposition.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation avoids fabricating an original apply receipt or skipping an unrelated global event.</remarks>
    private HostOutcome<RegisteredNativeMetadataSettlementReceipt> CommitRegisteredMetadataSettlement(ResolveRegisteredNativeMetadataSettlement request,
        AuthenticatedHostInstance caller, RegisteredNativeMetadataEdition observed, NativeApplyVerification? verified, CancellationToken token)
    {
        var loaded = ReadRegisteredMetadataSettlement(request, caller, token);
        if (loaded is not HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success { Value: { } prepared })
            return loaded is HostOutcome<PreparedRegisteredMetadataHostSettlement?>.Success ? ChangedMetadataSettlement<RegisteredNativeMetadataSettlementReceipt>() :
                loaded.PropagateFailure<RegisteredNativeMetadataSettlementReceipt>();
        if (prepared.Receipt is { } replay)
            return new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Success(replay);
        if (!request.Review.Host.Matches(observed) || (prepared.Apply is null) != (verified is null))
            return ChangedMetadataSettlement<RegisteredNativeMetadataSettlementReceipt>();
        var anchor = prepared.Anchor;
        var publish = verified is not null || !anchor.HasPublishedPrevious || !anchor.Previous.Matches(observed);
        var head = ReadFeedHead(database, caller.LibraryId);
        var current = head["CurrentRevision"].AsInt64;
        if (current < 0 || publish && current == long.MaxValue)
            return new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Unavailable("registered-native-metadata-settlement-feed-unavailable");
        var position = publish ? current + 1L : (long?)null;
        var accepted = observed;
        var kind = RegisteredNativeMetadataSettlementProof.Observed;
        if (prepared.Apply is { } approval && verified is { } actual)
        {
            if (position is null || NativeApplyJournalStorage.NativeEffectFailure(approval, actual) is { })
                return ChangedMetadataSettlement<RegisteredNativeMetadataSettlementReceipt>();
            var exact = actual.Mutation;
            accepted = new(observed.NativeRevision + 1, exact.NativeKey, exact.Record?.IdentityDigest ?? observed.NativeIdentity,
                exact.Record is null ? null : request.Review.Desktop.StableAlbumId, exact.Record);
            if (!RegisteredNativeMetadataSettlementProtocol.IsEdition(accepted, anchor.Kind) || !accepted.SameValue(request.Review.Desktop))
                return ChangedMetadataSettlement<RegisteredNativeMetadataSettlementReceipt>();
            var checkpoint = new NativeApplyCheckpoint(NativeApplyRoute.HostPublication, caller.InstanceId, null, current, position.Value);
            var durable = new NativeApplyJournalStorage(database, isHost: true).Commit(actual, checkpoint,
                (intent, _) => StoreRegisteredSettlementHostMapping(intent, actual.Mutation) ? null : "registered-native-metadata-owner-mapping-changed");
            if (durable.Failure != NativeJournalFailure.None)
                return NativeJournalOutcome(durable).PropagateFailure<RegisteredNativeMetadataSettlementReceipt>();
            kind = RegisteredNativeMetadataSettlementProof.Applied;
        }
        var digest = RegisteredNativeMetadataSettlementProtocol.Digest(request);
        var receipt = new RegisteredNativeMetadataSettlementReceipt(request.ResolutionOperationId, digest, request.Review.Original,
            request.Review.ConflictId, request.Choice, kind, accepted, request.Review.AuthorPosition, request.Review.HostPosition, position);
        if (!RegisteredNativeMetadataSettlementProtocol.IsReceipt(request, receipt))
            return ChangedMetadataSettlement<RegisteredNativeMetadataSettlementReceipt>();
        if (position is { } place)
        {
            var publication = new RegisteredNativeMetadataSettlementPublication(caller.LibraryId, caller.InstanceId, request.ResolutionOperationId,
                anchor.StableEntityId, anchor.Kind, place, anchor.Previous, accepted, digest, kind, prepared.Apply, verified?.Mutation);
            if (!RegisteredNativeMetadataSettlementProtocol.IsPublication(publication, caller.LibraryId, place))
                return ChangedMetadataSettlement<RegisteredNativeMetadataSettlementReceipt>();
            var json = JsonSerializer.Serialize(publication, RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeMetadataSettlementPublication);
            AppendFeed(database, head, place, new(caller.InstanceId, request.ResolutionOperationId), new BsonArray(FeedUpsert(
                RegisteredMetadataSettlementFeedKind, new BsonDocument { ["LibraryId"] = caller.LibraryId, ["Publication"] = json })),
                recipient => HasRegisteredNativeNotificationBaseline(caller.LibraryId, recipient));
        }
        var receipts = MetadataSettlementReceipts();
        var saved = receipts.FindById(MetadataSettlementId(caller.InstanceId, request.ResolutionOperationId));
        if (saved is null || !MetadataSettlementRowMatches(saved, request))
            return ChangedMetadataSettlement<RegisteredNativeMetadataSettlementReceipt>();
        var proof = saved["Receipt"].AsDocument;
        proof["State"] = "Completed";
        proof["Result"] = JsonSerializer.Serialize(receipt, RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeMetadataSettlementReceipt);
        if (!receipts.Update(saved))
            return new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Unavailable("registered-native-metadata-settlement-receipt-unavailable");
        if (request.Review.AuthorPosition is not null)
        {
            var journals = database.GetCollection<BsonDocument>("native_apply_journal");
            var held = journals.FindById(RegisteredNativeEditJournalKey(request.Review.Original));
            if (held is null || !held[RegisteredMetadataSettledAuthor].IsNull)
                return ChangedMetadataSettlement<RegisteredNativeMetadataSettlementReceipt>();
            held[RegisteredMetadataSettledAuthor] = request.ResolutionOperationId;
            if (!journals.Update(held))
                return new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Unavailable("registered-native-metadata-settlement-author-unavailable");
        }
        return new HostOutcome<RegisteredNativeMetadataSettlementReceipt>.Success(receipt);
    }

    private bool MatchesRegisteredSettlementHostMapping(NativeApplyIntent intent)
    {
        if (intent.Restoration is not { } restore)
            return MatchesHostNativeApplyOwner(intent);
        var reserved = ReadRegisteredHostNativeMapping(intent.Key.LibraryId, NativeEntityKind.Item, intent.StableEntityId);
        return restore.Matches(intent) && reserved is { } owner && owner.NativeKey == restore.RetiredNativeKey &&
            owner.Revision == restore.RetiredNativeRevision && owner.IdentityDigest == restore.RetiredIdentityDigest;
    }

    private bool StoreRegisteredSettlementHostMapping(NativeApplyIntent intent, NativeMutationReadback proof)
    {
        if (!MatchesRegisteredSettlementHostMapping(intent))
            return false;
        var observed = proof.WasRemoved ? intent.Before! : proof.Record!;
        var table = database.GetCollection<BsonDocument>(NativeRatingKeyCollection);
        var row = WriteHostNativeApplyMapping(intent, observed);
        if (intent.Before is not null)
            return table.Update(row);
        if (table.Find(Query.EQ("NativeKey", observed.NativeKey)).Any(item => GuidMatches(item["LibraryId"], intent.Key.LibraryId) &&
            Text(item, "EntityKind") == intent.TargetKind.ToString() && !GuidMatches(item["StableEntityId"], intent.StableEntityId)))
            return false;
        if (intent.Restoration is not null)
            return table.Update(row);
        table.Insert(row);
        return true;
    }

    private RegisteredNativeMetadataEdition? FindLatestRegisteredMetadataEdition(Guid library, Guid stable, NativeEntityKind kind, CancellationToken token)
    {
        var rows = database.GetCollection<BsonDocument>("revision_changes").Find(Query.EQ("LibraryId", library))
            .Where(row => row["Revision"].IsInt64 && row["Changes"].IsArray)
            .OrderByDescending(row => row["Revision"].AsInt64);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var position = row["Revision"].AsInt64;
            if (ReadRegisteredMetadataSettlementFeed(row, library, position) is { } newer && newer.StableEntityId == stable && newer.Kind == kind)
                return newer.Accepted;
            if (ReadRegisteredNativeEditPublication(row, library, position) is { } earlier && earlier.HostApproval.Intent.StableEntityId == stable &&
                earlier.HostApproval.Intent.TargetKind == kind)
                return RegisteredHostMetadataEdition(earlier);
        }
        return null;
    }

    private static RegisteredNativeMetadataEdition RegisteredHostMetadataEdition(RegisteredNativeEditPublication publication)
    {
        var proof = publication.HostReadback;
        return new(publication.Receipt.HostNativeRevision, proof.NativeKey, proof.Record?.IdentityDigest ?? publication.HostApproval.Intent.Before?.IdentityDigest,
            proof.Record is null ? null : publication.Author.AcceptedAlbumContextId, proof.Record);
    }

    private static RegisteredNativeMetadataEdition RegisteredHostPriorMetadataEdition(NativeApplyIntent original, Guid? album) =>
        new(original.ExpectedNativeRevision ?? 0L, original.Before?.NativeKey, original.Before?.IdentityDigest,
            original.Before is null ? null : album, original.Before);

    private static bool MetadataSettlementAnchorMatches(ResolveRegisteredNativeMetadataSettlement request, RegisteredMetadataHostAnchor anchor) =>
        anchor.StableEntityId == request.Review.StableEntityId && anchor.Kind == request.Review.Kind &&
        anchor.SourceProof == request.HostSourceProofDigest && RegisteredNativeMetadataSettlementProtocol.SameLineage(anchor.Lineage, request.Review.Lineage) &&
        (request.Review.Location != RegisteredNativeMetadataConflictLocation.HostAuthor ||
            anchor.HostConflictId == request.Review.ConflictId && anchor.HostOwningApprovalDigest == request.Review.OwningApprovalDigest &&
            anchor.SourceProof == request.Review.HeldEvidenceDigest);

    private static bool MetadataSettlementOwnerMatches(RegisteredNativeMetadataEdition edition, RegisteredMetadataMapping? current) =>
        edition.NativeRevision == (current?.Revision ?? 0) && edition.NativeKey == current?.NativeKey && edition.NativeIdentity == current?.Identity;

    private ILiteCollection<BsonDocument> MetadataSettlementReceipts() => database.GetCollection<BsonDocument>("operation_receipts");
    private static string MetadataSettlementId(Guid actor, Guid operation) => OperationId(new HostOperationKey(actor, operation));

    private static BsonDocument WriteRegisteredMetadataSettlementRow(ResolveRegisteredNativeMetadataSettlement request, string? nativeApproval) => new()
    {
        ["_id"] = MetadataSettlementId(request.Review.RecipientInstanceId, request.ResolutionOperationId), ["LibraryId"] = request.Review.Original.LibraryId,
        ["AgreementId"] = request.Review.Access.Enrollment.AgreementId, ["OriginInstanceId"] = request.Review.RecipientInstanceId,
        ["OperationId"] = request.ResolutionOperationId, ["IntentFingerprint"] = RegisteredNativeMetadataSettlementProtocol.Digest(request),
        ["Receipt"] = new BsonDocument
        {
            ["Type"] = RegisteredMetadataSettlementType, ["Version"] = 1, ["State"] = "Prepared",
            ["NativeApprovalDigest"] = nativeApproval is null ? BsonValue.Null : new BsonValue(nativeApproval)
        }
    };

    private static bool MetadataSettlementRowMatches(BsonDocument row, ResolveRegisteredNativeMetadataSettlement request) =>
        GuidMatches(row["LibraryId"], request.Review.Original.LibraryId) && GuidMatches(row["AgreementId"], request.Review.Access.Enrollment.AgreementId) &&
        GuidMatches(row["OriginInstanceId"], request.Review.RecipientInstanceId) && GuidMatches(row["OperationId"], request.ResolutionOperationId) &&
        Text(row, "IntentFingerprint") == RegisteredNativeMetadataSettlementProtocol.Digest(request) &&
        row["Receipt"].IsDocument && Text(row["Receipt"].AsDocument, "Type") == RegisteredMetadataSettlementType &&
        row["Receipt"]["Version"].IsInt32 && row["Receipt"]["Version"].AsInt32 == 1;

    /// <summary>Exposes an exact typed authoritative settlement to current approved Registered readers.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate preserves the original Host position and checks actual later proof.</remarks>
    private static RegisteredNativeMetadataSettlementPublication? ReadRegisteredMetadataSettlementFeed(BsonDocument row, Guid library, long position)
    {
        if (!row["Changes"].IsArray || row["Changes"].AsArray is not { Count: 1 } changes || !changes[0].IsDocument)
            return null;
        var effect = changes[0].AsDocument;
        if (Text(effect, "Kind") != RegisteredMetadataSettlementFeedKind || Text(effect, "Operation") != "Upsert" ||
            !effect["Version"].IsInt32 || effect["Version"].AsInt32 != 1 || !effect["Payload"].IsDocument ||
            !GuidMatches(effect["Payload"]["LibraryId"], library) || Text(effect["Payload"].AsDocument, "Publication") is not { } json)
            return null;
        var value = ReadRegisteredNativeEditJson(json, RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeMetadataSettlementPublication);
        return RegisteredNativeMetadataSettlementProtocol.IsPublication(value, library, position) &&
            GuidMatches(row["OperationId"], value!.OperationId) && GuidMatches(row["OriginInstanceId"], value.OriginInstanceId) ? value : null;
    }

    /// <summary>Authenticates an original author slot settled by distinct reviewed proof without inventing a normal apply result.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation lets the author deliver its next slot only after exact terminal evidence.</remarks>
    private bool HasSettledRegisteredMetadataAuthorRow(BsonDocument row, Guid library, Guid agreement, Guid actor, long position)
    {
        if (!row[RegisteredMetadataSettledAuthor].IsGuid || !row["OperationId"].IsGuid)
            return false;
        var resolution = row[RegisteredMetadataSettledAuthor].AsGuid;
        var receipt = MetadataSettlementReceipts().FindById(MetadataSettlementId(actor, resolution));
        if (receipt is null || !GuidMatches(receipt["LibraryId"], library) || !GuidMatches(receipt["AgreementId"], agreement) ||
            !GuidMatches(receipt["OriginInstanceId"], actor) || !receipt["Receipt"].IsDocument ||
            Text(receipt["Receipt"].AsDocument, "Type") != RegisteredMetadataSettlementType || Text(receipt["Receipt"].AsDocument, "State") != "Completed" ||
            Text(receipt["Receipt"].AsDocument, "Result") is not { } outcome)
            return false;
        var proof = ReadRegisteredNativeEditJson(outcome, RegisteredNativeMetadataSettlementJson.Default.RegisteredNativeMetadataSettlementReceipt);
        return proof is not null && proof.SettledAuthorPosition == position && proof.SettledHostPosition is null &&
            proof.RequestDigest == Text(receipt, "IntentFingerprint") && proof.ResolutionOperationId == resolution &&
            proof.Original == new NativeReplicaOperationKey(library, agreement, actor, row["OperationId"].AsGuid);
    }

    private static HostOutcome<T> ChangedMetadataSettlement<T>() =>
        new HostOutcome<T>.Rejected("registered-native-metadata-settlement-version-changed", Conflict: true);
}
