using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Applies authenticated Desktop metadata edits to the owning registered Host and publishes verified results.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reopens a prepared approval after interruption and retains conflicting effects.</remarks>
internal sealed class HostRegisteredNativeEdits(Guid library, NativeLibraryLocations? locations, INativeLibraryWorker worker,
    IHostRegisteredNativeEditStore store)
{
    private readonly SemaphoreSlim mutationLane = new(1, 1);
    private readonly NativeLibraryLocations? physicalOwner = NormalizePhysicalOwner(locations);

    /// <summary>Reconciles one full baseline-scoped author effect and returns its original committed publication.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment rechecks current authority immediately before a physical native write.</remarks>
    internal Task<HostOutcome<RegisteredNativeEditReceipt>> SubmitAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeEdit submission, CancellationToken token) =>
        ReconcileAsync(requestedLibrary, caller, submission, requirePreparedAuthority: false, token);

    /// <summary>Reopens Hosted Registered edits using only the retained authorized source and native owner.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation recovers a prepared edit without sender contact.</remarks>
    internal async Task<HostOutcome<RegisteredNativeRecoveryPass>> RecoverPreparedAsync(CancellationToken token)
    {
        var pending = await store.ReadPreparedNativeEditSourcesAsync(library, token).ConfigureAwait(false);
        if (pending is not HostOutcome<IReadOnlyList<SubmitRegisteredNativeEdit>>.Success { Value: var sources })
            return pending.PropagateFailure<RegisteredNativeRecoveryPass>();

        var completed = 0;
        var held = 0;
        var retry = 0;
        foreach (var submission in sources)
        {
            token.ThrowIfCancellationRequested();
            var author = new AuthenticatedHostInstance(library, submission.Edit.Approval.Intent.Key.OriginInstanceId);
            var result = await ReconcileAsync(library, author, submission, requirePreparedAuthority: true, token).ConfigureAwait(false);
            switch (result)
            {
                case HostOutcome<RegisteredNativeEditReceipt>.Success: completed++; break;
                case HostOutcome<RegisteredNativeEditReceipt>.Unavailable: retry++; break;
                case HostOutcome<RegisteredNativeEditReceipt>.Cancelled: return new HostOutcome<RegisteredNativeRecoveryPass>.Cancelled();
                default: held++; break;
            }
        }
        return new HostOutcome<RegisteredNativeRecoveryPass>.Success(new(completed, held, retry));
    }

    private async Task<HostOutcome<RegisteredNativeEditReceipt>> ReconcileAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeEdit submission, bool requirePreparedAuthority, CancellationToken token)
    {
        if (requestedLibrary != library || caller.LibraryId != library)
            return new HostOutcome<RegisteredNativeEditReceipt>.Forbidden();
        if (physicalOwner is not { } selected)
            return new HostOutcome<RegisteredNativeEditReceipt>.Unavailable("registered-native-edit-owner-unconfigured");
        try { await mutationLane.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new HostOutcome<RegisteredNativeEditReceipt>.Cancelled(); }
        try
        {
            var read = await store.ReadNativeEditAdmissionAsync(submission, caller, token, requirePreparedAuthority).ConfigureAwait(false);
            if (read is not HostOutcome<HostNativeEditAdmission>.Success { Value: var admission })
                return read.PropagateFailure<RegisteredNativeEditReceipt>();
            if (admission.Receipt is { } prior)
                return new HostOutcome<RegisteredNativeEditReceipt>.Success(prior);
            if (admission.Journal is { State: NativeApplyState.Conflict })
                return Held();
            if (admission.Journal is not null && !admission.MatchesPhysicalOwner(selected))
                return PhysicalOwnerChanged();

            var approval = admission.Journal?.Approval;
            if (approval is null)
            {
                if (requirePreparedAuthority)
                    return new HostOutcome<RegisteredNativeEditReceipt>.Unavailable("registered-native-edit-recovery-source-unavailable");
                var pinned = await PrepareAsync(submission, caller, admission, selected, token).ConfigureAwait(false);
                if (pinned is not HostOutcome<NativeApplyRecord>.Success { Value: var journal })
                    return pinned.PropagateFailure<RegisteredNativeEditReceipt>();
                if (journal.State != NativeApplyState.Prepared)
                    return Held();
                approval = journal.Approval;
            }

            var observed = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, selected, approval), token).ConfigureAwait(false);
            using var authority = await store.EnterNativeEffectAsync(token).ConfigureAwait(false);
            if (observed.Status == NativeWorkerStatus.Pending)
            {
                var fenced = await store.ReadNativeEditAdmissionAsync(submission, caller, token, requirePreparedAuthority).ConfigureAwait(false);
                if (fenced is not HostOutcome<HostNativeEditAdmission>.Success { Value: var current })
                    return fenced.PropagateFailure<RegisteredNativeEditReceipt>();
                if (current.Receipt is { } accepted)
                    return new HostOutcome<RegisteredNativeEditReceipt>.Success(accepted);
                if (current.Journal is not { State: NativeApplyState.Prepared } pending || pending.Approval.ApprovedIntentDigest != approval.ApprovedIntentDigest)
                    return Held();
                if (!current.MatchesPhysicalOwner(selected))
                    return PhysicalOwnerChanged();
                if (!StillOwns(approval.Intent, current))
                    return await HoldAsync(submission, caller, approval, current, selected, token, requirePreparedAuthority).ConfigureAwait(false);
                admission = current;
                observed = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, selected, approval), token).ConfigureAwait(false);
            }
            if (observed.Status is NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict)
                return await HoldAsync(submission, caller, approval, admission, selected, token, requirePreparedAuthority).ConfigureAwait(false);
            if (observed is not { Status: NativeWorkerStatus.Success, Mutation: { } readback })
                return new HostOutcome<RegisteredNativeEditReceipt>.Unavailable(
                    observed.Code == RegisteredNativePathTransfer.MediaUnavailable ? RegisteredNativePathTransfer.MediaUnavailable :
                    "registered-native-edit-owner-readback-unavailable");

            var verified = new NativeApplyVerification(approval.Intent.Key, approval.ApprovedIntentDigest, readback);
            var committed = await store.CommitNativeEditAsync(submission, verified, caller, CancellationToken.None, requirePreparedAuthority).ConfigureAwait(false);
            return committed is HostOutcome<RegisteredNativeEditReceipt>.Rejected { Code: "native-apply-owner-revision-changed" or "native-apply-owner-key-conflict" }
                ? await HoldAsync(submission, caller, approval, admission, selected, CancellationToken.None, requirePreparedAuthority).ConfigureAwait(false) : committed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new HostOutcome<RegisteredNativeEditReceipt>.Cancelled(); }
        finally { mutationLane.Release(); }
    }

    /// <summary>Reads one authenticated position in the same ordering as retained Host record publications.</summary>
    /// <remarks>2026-12-05: FR-RECORDS-001#ac-replicate routes authorized reads through the exact current baseline enrollment.</remarks>
    internal Task<HostOutcome<RegisteredNativeEditPage>> ReadAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        ReadRegisteredNativeEdit query, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library ? store.ReadNativeEditAsync(query, caller, token) :
            Task.FromResult<HostOutcome<RegisteredNativeEditPage>>(new HostOutcome<RegisteredNativeEditPage>.Forbidden());

    /// <summary>Accepts a sidecar rating through the same exact authenticated Registered Host baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating verifies the actual mapped Host Item without a native beets write.</remarks>
    internal Task<HostOutcome<RegisteredNativeRatingReceipt>> SubmitRatingAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeRating request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library ? store.SubmitRegisteredNativeRatingAsync(library, caller, request, token) :
            Task.FromResult<HostOutcome<RegisteredNativeRatingReceipt>>(new HostOutcome<RegisteredNativeRatingReceipt>.Forbidden());

    internal Task<HostOutcome<RegisteredNativeRatingCompetition>> ReadRatingConflictAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        ReadRegisteredNativeRatingConflict query, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library && store is IHostRegisteredNativeRatingConflicts conflicts
            ? conflicts.ReadRatingConflictAsync(library, caller, query, token) :
                Task.FromResult<HostOutcome<RegisteredNativeRatingCompetition>>(new HostOutcome<RegisteredNativeRatingCompetition>.Forbidden());

    internal Task<HostOutcome<RegisteredNativeRatingSettlement>> ResolveRatingConflictAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        ResolveRegisteredNativeRatingCompetition request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library && store is IHostRegisteredNativeRatingConflicts conflicts
            ? conflicts.ResolveRatingConflictAsync(library, caller, request, token) :
                Task.FromResult<HostOutcome<RegisteredNativeRatingSettlement>>(new HostOutcome<RegisteredNativeRatingSettlement>.Forbidden());

    /// <summary>Routes app-owned favorites and plays through the same exact native baseline authorization.</summary>
    internal Task<HostOutcome<RegisteredNativeListenerReceipt>> SubmitListenerAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeListener request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library ? store.SubmitRegisteredNativeListenerAsync(library, caller, request, token) :
            Task.FromResult<HostOutcome<RegisteredNativeListenerReceipt>>(new HostOutcome<RegisteredNativeListenerReceipt>.Forbidden());

    /// <summary>Routes exact approved favorite conflict review to the owning Registered store.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps the original operation and app-owned decision scoped.</remarks>
    internal Task<HostOutcome<RegisteredNativeFavoriteResolutionReceipt>> ResolveFavoriteAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeFavoriteResolution request, CancellationToken token) =>
        HostRegisteredNativeFavoriteResolutions.ResolveFavoriteAsync(library, store, requestedLibrary, caller, request, token);

    /// <summary>Returns independently verified Host conflict evidence for an exact current registered author's operation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reports held evidence without retrying or altering the physical write.</remarks>
    internal Task<HostOutcome<RegisteredNativeEditConflictReadback>> ReadConflictAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        ReadRegisteredNativeEditConflict query, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library ? store.ReadNativeEditConflictAsync(query, caller, token) :
            Task.FromResult<HostOutcome<RegisteredNativeEditConflictReadback>>(new HostOutcome<RegisteredNativeEditConflictReadback>.Forbidden());

    /// <summary>Reviews the current exact Host edition under the same active Registered authorization.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves immutable original position and verification.</remarks>
    internal Task<HostOutcome<RegisteredNativeMetadataHostReview>> ReadMetadataSettlementAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        ReadRegisteredNativeMetadataSettlement query, CancellationToken token) =>
        RunMetadataSettlementAsync(requestedLibrary, caller, (owner, ct) => owner.ReviewAsync(caller, query, ct), token);

    /// <summary>Executes the exact approved Registered metadata decision on the same serialized native mutation boundary.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation validates current owner and explicit review before writing stock beets.</remarks>
    internal Task<HostOutcome<RegisteredNativeMetadataSettlementReceipt>> ResolveMetadataSettlementAsync(Guid requestedLibrary,
        AuthenticatedHostInstance caller, ResolveRegisteredNativeMetadataSettlement request, CancellationToken token) =>
        RunMetadataSettlementAsync(requestedLibrary, caller, async (owner, ct) =>
        {
            using var authority = await store.EnterNativeEffectAsync(ct).ConfigureAwait(false);
            return await owner.ResolveAsync(caller, request, ct).ConfigureAwait(false);
        }, token);

    private async Task<HostOutcome<T>> RunMetadataSettlementAsync<T>(Guid requestedLibrary, AuthenticatedHostInstance caller,
        Func<HostRegisteredNativeMetadataSettlements, CancellationToken, Task<HostOutcome<T>>> execute, CancellationToken token)
    {
        if (requestedLibrary != library || caller.LibraryId != library)
            return new HostOutcome<T>.Forbidden();
        if (physicalOwner is not { } selected || store is not IHostRegisteredNativeMetadataSettlementStore settlement)
            return new HostOutcome<T>.Unavailable("registered-native-metadata-settlement-owner-unavailable");
        try { await mutationLane.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new HostOutcome<T>.Cancelled(); }
        try { return await execute(new(library, selected, worker, settlement), token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new HostOutcome<T>.Cancelled(); }
        finally { mutationLane.Release(); }
    }

    /// <summary>Translates only mapped local entity and Album identity and native-owned clock fields.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract compares the complete original approved metadata on the actual Host library.</remarks>
    private async Task<HostOutcome<NativeApplyRecord>> PrepareAsync(SubmitRegisteredNativeEdit submission, AuthenticatedHostInstance caller,
        HostNativeEditAdmission admission, NativeLibraryLocations selected, CancellationToken token)
    {
        var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, selected), token).ConfigureAwait(false);
        if (inspected is not { Status: NativeWorkerStatus.Success, Inspection: { } catalog })
            return new HostOutcome<NativeApplyRecord>.Unavailable("registered-native-edit-owner-inspection-unavailable");
        if (!MatchesPhysicalAlbum(catalog, admission.BeforeAlbum) || !MatchesPhysicalAlbum(catalog, admission.AcceptedAlbum))
            return new HostOutcome<NativeApplyRecord>.Rejected("registered-native-edit-owner-album-changed", Conflict: true);
        var original = submission.Edit.Approval.Intent;
        var item = admission.Target;
        var local = item is null ? null : FindRegisteredHostNativeRecord(catalog, original.TargetKind, item.NativeKey);
        var before = original.Before is { } old ? NativeMetadataReplicaValues.Translate(old, item?.NativeKey, item?.IdentityDigest,
            admission.BeforeAlbum?.NativeKey, local) : null;
        var accepted = submission.Edit.Readback.Record is { } verified ? NativeMetadataReplicaValues.Translate(verified,
            item?.NativeKey, item?.IdentityDigest, admission.AcceptedAlbum?.NativeKey, local) : null;
        var key = original.Key with { AgreementId = submission.Access.Enrollment.AgreementId };
        var intention = new NativeApplyIntent(original.Version, key, library, original.TargetKind, original.StableEntityId,
            before, accepted, FileEffect: null, ExpectedNativeRevision: item?.Revision,
            RegisteredSourceApprovalDigest: RegisteredNativePathTransfer.DigestForReceiver(submission.Edit.Approval));
        return await store.PrepareNativeEditAsync(submission, new(intention, NativeApprovalDigest.Compute(intention)), selected, caller, token).ConfigureAwait(false);
    }

    /// <summary>Retains independently observed competing native state without advancing publication.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation records independently observed effects for explicit resolution.</remarks>
    private async Task<HostOutcome<RegisteredNativeEditReceipt>> HoldAsync(SubmitRegisteredNativeEdit submission, AuthenticatedHostInstance caller,
        NativeApprovedOperation approval, HostNativeEditAdmission admission, NativeLibraryLocations selected, CancellationToken token,
        bool requirePreparedAuthority)
    {
        var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, selected), token).ConfigureAwait(false);
        if (inspected is not { Status: NativeWorkerStatus.Success, Inspection: { } catalog })
            return new HostOutcome<RegisteredNativeEditReceipt>.Unavailable("registered-native-edit-conflict-readback-unavailable");
        var intent = approval.Intent;
        var observed = intent.Before is { } old ? FindRegisteredHostNativeRecord(catalog, intent.TargetKind, old.NativeKey) :
            FindRegisteredHostCompetingNewRecord(catalog, intent.Accepted!);
        if (observed is null && intent.Before is null)
            return new HostOutcome<RegisteredNativeEditReceipt>.Rejected("registered-native-edit-conflict-readback-unavailable", Conflict: true);
        var readback = new NativeMutationReadback(observed?.NativeKey ?? intent.Before!.NativeKey, intent.TargetKind, observed, observed is null);
        var hold = await store.HoldNativeEditConflictAsync(submission, new NativeApplyConflict(intent.Key, Guid.NewGuid(),
            approval.ApprovedIntentDigest, null, readback, null, intent.ExpectedNativeRevision, admission.Target?.Revision), caller, token,
            requirePreparedAuthority).ConfigureAwait(false);
        return hold is HostOutcome<NativeApplyRecord>.Success ? Held() : hold.PropagateFailure<RegisteredNativeEditReceipt>();
    }

    private static HostOutcome<RegisteredNativeEditReceipt> Held() =>
        new HostOutcome<RegisteredNativeEditReceipt>.Rejected("registered-native-edit-conflict-held", Conflict: true);

    private static HostOutcome<RegisteredNativeEditReceipt> PhysicalOwnerChanged() =>
        new HostOutcome<RegisteredNativeEditReceipt>.Rejected("registered-native-edit-owner-binding-changed", Conflict: true);

    /// <summary>Pins the fully qualified selection passed to the native worker, including its effective music root.</summary>
    /// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-durable-reconciliation compares restart locations to the original prepared Host selection.</remarks>
    private static NativeLibraryLocations? NormalizePhysicalOwner(NativeLibraryLocations? input)
    {
        if (input is null || !Path.IsPathFullyQualified(input.ConfigurationPath) || !Path.IsPathFullyQualified(input.CatalogPath) ||
            !Path.IsPathFullyQualified(input.MusicRoot))
            return null;
        try
        {
            return new(Path.GetFullPath(input.ConfigurationPath), Path.GetFullPath(input.CatalogPath),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.MusicRoot)));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>Rechecks the exact admitted target and Album mappings before crossing the physical native boundary.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps local revision and stable identity fenced through replay.</remarks>
    private static bool StillOwns(NativeApplyIntent intent, HostNativeEditAdmission current) =>
        intent.Before?.NativeKey == current.Target?.NativeKey && intent.ExpectedNativeRevision == current.Target?.Revision &&
        string.Equals(intent.Before?.IdentityDigest, current.Target?.IdentityDigest, StringComparison.OrdinalIgnoreCase) &&
        intent.Before?.AlbumNativeKey == current.BeforeAlbum?.NativeKey && intent.Accepted?.AlbumNativeKey == current.AcceptedAlbum?.NativeKey;

    private static bool MatchesPhysicalAlbum(NativeCatalogInspection catalog, HostNativeEditMapping? mapping) => mapping is null ||
        string.Equals(FindRegisteredHostNativeRecord(catalog, NativeEntityKind.Album, mapping.NativeKey)?.IdentityDigest, mapping.IdentityDigest, StringComparison.OrdinalIgnoreCase);

    private static NativeEntityRecord? FindRegisteredHostNativeRecord(NativeCatalogInspection catalog, NativeEntityKind kind, long key) =>
        (kind == NativeEntityKind.Album ? catalog.Albums : catalog.Items).SingleOrDefault(record => record.NativeKey == key);

    /// <summary>Identifies a uniquely observed conflicting creation without inferring its attribution.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation does not record an arbitrary same-kind Item or Album.</remarks>
    private static NativeEntityRecord? FindRegisteredHostCompetingNewRecord(NativeCatalogInspection catalog, NativeEntityRecord desired)
    {
        var records = desired.Kind == NativeEntityKind.Album ? catalog.Albums : catalog.Items;
        var matches = records.Where(record => desired.Kind == NativeEntityKind.Album
            ? record.Album == desired.Album && record.AlbumArtist == desired.AlbumArtist
            : desired.RelativeAudioPath is not null && string.Equals(record.RelativeAudioPath, desired.RelativeAudioPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    /// <summary>Routes exact app-owned playlist groups to the owning catalog and current Registered approval.</summary>
    internal Task<HostOutcome<RegisteredNativePlaylistReceipt>> SubmitPlaylistAsync(Guid requestedLibrary, AuthenticatedHostInstance caller,
        SubmitRegisteredNativePlaylist request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library ? store.SubmitRegisteredNativePlaylistAsync(library, caller, request, token) :
            Task.FromResult<HostOutcome<RegisteredNativePlaylistReceipt>>(new HostOutcome<RegisteredNativePlaylistReceipt>.Forbidden());

    /// <summary>Reads the exact current competing editions for the authenticated author.</summary>
    internal Task<HostOutcome<RegisteredNativePlaylistCompetition>> ReadPlaylistCompetitionAsync(Guid requestedLibrary,
        AuthenticatedHostInstance caller, ReadRegisteredNativePlaylistConflict request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library ? store.ReadRegisteredPlaylistCompetitionAsync(library, caller, request, token) :
            Task.FromResult<HostOutcome<RegisteredNativePlaylistCompetition>>(new HostOutcome<RegisteredNativePlaylistCompetition>.Forbidden());

    /// <summary>Settles the approved complete group under the exact current author grant.</summary>
    internal Task<HostOutcome<RegisteredNativePlaylistSettlement>> ResolvePlaylistCompetitionAsync(Guid requestedLibrary,
        AuthenticatedHostInstance caller, ResolveRegisteredNativePlaylistCompetition request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library ? store.SettleRegisteredPlaylistCompetitionAsync(library, caller, request, token) :
            Task.FromResult<HostOutcome<RegisteredNativePlaylistSettlement>>(new HostOutcome<RegisteredNativePlaylistSettlement>.Forbidden());

    internal Task<HostOutcome<RegisteredNativePlaylistRecipientReview>> ReadPlaylistRecipientCompetitionAsync(Guid requestedLibrary,
        AuthenticatedHostInstance caller, ReadRegisteredNativePlaylistRecipientConflict request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library && store is IHostRegisteredNativePlaylistRecipientConflicts conflicts
            ? conflicts.ReadPlaylistRecipientConflictAsync(library, caller, request, token)
            : Task.FromResult<HostOutcome<RegisteredNativePlaylistRecipientReview>>(new HostOutcome<RegisteredNativePlaylistRecipientReview>.Forbidden());

    internal Task<HostOutcome<RegisteredNativePlaylistRecipientReceipt>> ResolvePlaylistRecipientCompetitionAsync(Guid requestedLibrary,
        AuthenticatedHostInstance caller, ResolveRegisteredNativePlaylistRecipientConflict request, CancellationToken token) =>
        requestedLibrary == library && caller.LibraryId == library && store is IHostRegisteredNativePlaylistRecipientConflicts conflicts
            ? conflicts.ResolvePlaylistRecipientConflictAsync(library, caller, request, token)
            : Task.FromResult<HostOutcome<RegisteredNativePlaylistRecipientReceipt>>(new HostOutcome<RegisteredNativePlaylistRecipientReceipt>.Forbidden());
}
