using System.Collections.Immutable;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Stores desktop-local media job snapshots and their compare-and-set revisions.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc retain exact publication proof across a restart.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IMediaJobRepository
{
    private const string MediaJobs = "media_jobs";
    private const int MediaJobSchemaVersion = 1;

    /// <inheritdoc />
    Task<Outcome<MediaJob?>> IMediaJobRepository.ReadAsync(Guid jobId, CancellationToken cancellationToken) =>
        OnLaneAsync<MediaJob?>(() => new Outcome<MediaJob?>.Success(
            ReadMediaJob(database.GetCollection<BsonDocument>(MediaJobs).FindById(jobId))), cancellationToken);

    /// <inheritdoc />
    Task<Outcome<ImmutableArray<MediaJob>>> IMediaJobRepository.ListAsync(CancellationToken cancellationToken) =>
        OnLaneAsync<ImmutableArray<MediaJob>>(() => new Outcome<ImmutableArray<MediaJob>>.Success(
            [.. database.GetCollection<BsonDocument>(MediaJobs).FindAll().Select(row => ReadMediaJob(row)!).OrderBy(job => job.JobId)]),
            cancellationToken);

    /// <inheritdoc />
    Task<Outcome<bool>> IMediaJobRepository.AddAsync(MediaJob job, CancellationToken cancellationToken) =>
        OnLaneAsync(() => Transact<bool>(() =>
        {
            var jobs = database.GetCollection<BsonDocument>(MediaJobs);
            if (job.JobId == Guid.Empty || job.Revision != 1 || jobs.Exists(Query.EQ("_id", job.JobId)))
                return new Outcome<bool>.Success(false);
            jobs.Insert(WriteMediaJob(job));
            return new Outcome<bool>.Success(true);
        }, cancellationToken), cancellationToken);

    /// <inheritdoc />
    Task<Outcome<bool>> IMediaJobRepository.AdvanceAsync(MediaJob job, long expectedRevision, CancellationToken cancellationToken) =>
        OnLaneAsync(() => Transact<bool>(() =>
        {
            if (expectedRevision < 1 || expectedRevision == long.MaxValue || job.Revision != expectedRevision + 1)
                return new Outcome<bool>.Success(false);

            var jobs = database.GetCollection<BsonDocument>(MediaJobs);
            var previous = ReadMediaJob(jobs.FindById(job.JobId));
            return new Outcome<bool>.Success(previous?.Revision == expectedRevision && jobs.Update(WriteMediaJob(job)));
        }, cancellationToken), cancellationToken);

    /// <summary>Decodes one independently addressable local job and verifies the record's key and revision.</summary>
    private static MediaJob? ReadMediaJob(BsonDocument? row)
    {
        if (row is null)
            return null;

        if (row["SchemaVersion"].AsInt32 != MediaJobSchemaVersion || !row["Snapshot"].IsString)
            throw new InvalidDataException("The stored media job has an unsupported schema.");

        var job = JsonSerializer.Deserialize(row["Snapshot"].AsString, MediaJobJsonContext.Default.MediaJob);
        if (job is null || job.JobId != row["_id"].AsGuid || job.Revision != row["Revision"].AsInt64)
            throw new InvalidDataException("The stored media job has inconsistent identity or revision.");
        return job;
    }

    /// <summary>Encodes the exact reviewed state using the source-generated media schema.</summary>
    private static BsonDocument WriteMediaJob(MediaJob job) => new()
    {
        ["_id"] = job.JobId,
        ["SchemaVersion"] = MediaJobSchemaVersion,
        ["Revision"] = job.Revision,
        ["Snapshot"] = JsonSerializer.Serialize(job, MediaJobJsonContext.Default.MediaJob)
    };
}

/// <summary>Serializes version one of the durable local media job snapshot.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract keeps the desktop repository usable in trimmed publication.</remarks>
[JsonSerializable(typeof(MediaJob))]
internal sealed partial class MediaJobJsonContext : JsonSerializerContext;
