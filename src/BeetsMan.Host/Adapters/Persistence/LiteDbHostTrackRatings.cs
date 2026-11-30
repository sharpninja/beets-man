using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

/// <summary>Updates only the scoped catalog rating and journals its complete publication.</summary>
/// <remarks>2026-11-27: Persist direct and approved ratings for FR-LIBRARY-003#ac-track-rating and ac-rating-batch and TEST-LIBRARY-005.</remarks>
public sealed partial class LiteDbHostPlaylistStore : IHostTrackRatingRepository
{
    private const string TrackRatingReceiptType = "TrackRatingSet";

    /// <inheritdoc />
    Task<HostOutcome<TrackRatingSnapshot>> IHostTrackRatingRepository.ReadRatingAsync(Guid library, Guid trackId, AuthenticatedHostInstance caller,
        CancellationToken token) => OnLaneAsync<TrackRatingSnapshot>(() =>
    {
        if (!IsImportCaller(library, caller))
            return new HostOutcome<TrackRatingSnapshot>.Forbidden();
        if (ReadTagTrack(library, trackId) is not { } track)
            return new HostOutcome<TrackRatingSnapshot>.Rejected("library-track-unavailable");
        return new HostOutcome<TrackRatingSnapshot>.Success(new(library, trackId, track["Revision"].AsInt64,
            track["Rating"].IsNumber ? track["Rating"].AsInt32 : null));
    }, token);

    /// <inheritdoc />
    Task<HostOutcome<SetTrackRatingReceipt>> IHostTrackRatingRepository.SetRatingAsync(Guid library, Guid trackId, AuthenticatedHostInstance caller,
        SetTrackRatingRequest request, CancellationToken token) => ExecuteAsync<SetTrackRatingReceipt>(_ =>
    {
        if (!IsImportCaller(library, caller) || request.OriginInstanceId != caller.InstanceId)
            return new HostOutcome<SetTrackRatingReceipt>.Forbidden();
        var operation = new HostOperationKey(caller.InstanceId, request.OperationId);
        var key = OperationId(operation);
        var fingerprint = HashKey($"track-rating/v1/{library:N}/{trackId:N}/" + JsonSerializer.Serialize(request));
        var receipts = database.GetCollection<BsonDocument>("operation_receipts");
        if (receipts.FindById(key) is { } prior)
        {
            var receipt = prior["Receipt"].AsDocument;
            return Text(prior, "IntentFingerprint") == fingerprint && Text(receipt, "Type") == TrackRatingReceiptType &&
                receipt["Version"].IsInt32 && receipt["Version"].AsInt32 == 1
                ? new HostOutcome<SetTrackRatingReceipt>.Success(ReadStored<SetTrackRatingReceipt>(receipt["Result"]))
                : new HostOutcome<SetTrackRatingReceipt>.Rejected("operation-intent-mismatch", Conflict: true);
        }
        if (ReadTagTrack(library, trackId) is not { } track)
            return new HostOutcome<SetTrackRatingReceipt>.Rejected("library-track-unavailable");
        var current = track["Revision"].AsInt64;
        if (request.ExpectedTrackRevision != current)
            return new HostOutcome<SetTrackRatingReceipt>.Rejected("stale-track-rating", current, Conflict: true);
        if (IsRatingTrackBusy(library, trackId))
            return new HostOutcome<SetTrackRatingReceipt>.Rejected("track-rating-publication-busy", current, Conflict: true);
        var head = ReadFeedHead(database, library);
        var revision = checked(head["CurrentRevision"].AsInt64 + 1);
        var updates = new BsonArray();
        ApplyRating(track, request.Rating);
        WriteCatalogChange(database.GetCollection<BsonDocument>("catalog_tracks"), track, "Track", revision, updates);
        AppendFeed(database, head, revision, operation, updates);
        var accepted = new SetTrackRatingReceipt(library, caller.InstanceId, request.OperationId, trackId, revision, request.Rating);
        receipts.Insert(new BsonDocument
        {
            ["_id"] = key, ["OriginInstanceId"] = caller.InstanceId, ["OperationId"] = request.OperationId,
            ["IntentFingerprint"] = fingerprint,
            ["Receipt"] = new BsonDocument { ["Type"] = TrackRatingReceiptType, ["Version"] = 1, ["Result"] = JsonSerializer.Serialize(accepted) }
        });
        return new HostOutcome<SetTrackRatingReceipt>.Success(accepted);
    }, token);

    /// <summary>Validates the ordered rating baseline and folds the changes per track for one batch revision.</summary>
    /// <remarks>2026-11-27: Check each reviewed before value for FR-LIBRARY-003#ac-rating-batch.</remarks>
    private HostOutcome<Dictionary<Guid, int?>> PrepareBatchRatings(Guid library, IEnumerable<ApprovedBatchEntry> entries, bool rejectRunning)
    {
        var ratings = new Dictionary<Guid, int?>();
        foreach (var edit in entries.Select(entry => entry.Change).OfType<ApprovedBatchChange.TrackRating>())
        {
            if (ReadTagTrack(library, edit.TrackId) is not { } track)
                return new HostOutcome<Dictionary<Guid, int?>>.Rejected("library-track-unavailable");
            var current = track["Revision"].AsInt64;
            var value = track["Rating"].IsNumber ? track["Rating"].AsInt32 : (int?)null;
            if (current != edit.ExpectedRevision || ratings.GetValueOrDefault(edit.TrackId, value) != edit.Before)
                return new HostOutcome<Dictionary<Guid, int?>>.Rejected("stale-track-rating", current, Conflict: true);
            if (rejectRunning && !ratings.ContainsKey(edit.TrackId) && IsRatingTrackBusy(library, edit.TrackId))
                return new HostOutcome<Dictionary<Guid, int?>>.Rejected("track-rating-publication-busy", current, Conflict: true);
            ratings[edit.TrackId] = edit.Rating;
        }
        return new HostOutcome<Dictionary<Guid, int?>>.Success(ratings);
    }

    private bool IsRatingTrackBusy(Guid library, Guid track)
    {
        var entries = database.GetCollection<BsonDocument>(ApprovedBatchEntries);
        var batches = BatchJournals(database).Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("Phase", nameof(BatchPublicationPhase.Running))));
        if (batches.Any(batch => entries.Find(Query.EQ("PublicationKey", batch["_id"]))
            .Any(row => AffectsTrack(ReadStored<ApprovedBatchChange>(row["Payload"])))))
            return true;
        var jobs = database.GetCollection<BsonDocument>(LibraryJobs);
        if (PendingTrackTagJobs(jobs, library, track).Any(WasNativeAttempted))
            return true;
        var plans = database.GetCollection<BsonDocument>(MaintenancePlans);
        return jobs.Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("NativeAttempted", true),
                Query.In("Status", new BsonArray(nameof(ImportJobPhase.Accepted), nameof(ImportJobPhase.Running), nameof(ImportJobPhase.Failed)))))
            .Any(job => job["MaintenancePlanId"].IsGuid && plans.FindById(job["MaintenancePlanId"]) is { } plan &&
                ReadStored<LibraryMaintenancePlan>(plan["Plan"]).TrackIds.Contains(track));

        bool AffectsTrack(ApprovedBatchChange change) => change switch
        {
            ApprovedBatchChange.TrackRating rating => rating.TrackId == track,
            ApprovedBatchChange.TrackTags tags => tags.TrackId == track,
            ApprovedBatchChange.Maintenance maintenance => maintenance.Plan.TrackIds.Contains(track),
            _ => false
        };
    }

    private static void ApplyRating(BsonDocument track, int? rating) => track["Rating"] = rating is { } stars ? new BsonValue(stars) : BsonValue.Null;
}
