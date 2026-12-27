using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Owns one desktop LiteDB file and the atomic draft and pending-operation repositories.</summary>
/// <remarks>2026-11-24: Bind TR-RECORDS-ARCH-001#ac-litedb-repositories and ac-litedb-c4-entities to the desktop collection names.</remarks>
/// <remarks>2026-11-26: Validate the StoreSchema identity defined by TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IPlaylistDraftReader, IWriteUnitOfWork<IPlaylistDraftWriteRepositories>, IDisposable
{
    private readonly LiteDatabase database;
    private readonly SemaphoreSlim lane = new(1, 1);
    private readonly bool standalone;
    private bool disposed;

    private LiteDbDesktopPlaylistStore(LiteDatabase database, Guid storeId, bool standalone)
    {
        this.database = database;
        this.standalone = standalone;
        StoreId = storeId;
    }

    /// <summary>Gets the stable identity recorded in the desktop schema document.</summary>
    public Guid StoreId { get; }

    /// <summary>Indicates which catalog owns writes when reading a database with existing replica checkpoints.</summary>
    /// <remarks>2026-11-30: Select the standalone feed for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal bool IsStandalone => standalone;

    /// <summary>Opens an already validated absolute local path, optionally creating the new desktop store.</summary>
    /// <param name="databasePath">The absolute desktop database path.</param>
    /// <param name="allowCreate">Whether the desktop can initialize a missing database.</param>
    /// <param name="standalone">Whether the local catalog owns authoritative listener records.</param>
    /// <returns>The opened store.</returns>
    /// <remarks>2026-11-26: Reject malformed or unsupported schema identities for FR-CONFIG-001#ac-repair before opening repositories.</remarks>
    /// <remarks>2026-11-30: Select local publication for FR-PEERSYNC-001#ac-committed-records in standalone startup.</remarks>
    public static LiteDbDesktopPlaylistStore Open(string databasePath, bool allowCreate, bool standalone = false)
    {
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("The desktop database path must be absolute.", nameof(databasePath));
        var path = Path.GetFullPath(databasePath);
        var exists = File.Exists(path);
        if (!exists && !allowCreate)
            throw new FileNotFoundException("The desktop database does not exist.", path);
        if (!exists)
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var database = new LiteDatabase(new ConnectionString { Filename = path, Connection = ConnectionType.Direct });
        try
        {
            var schemas = database.GetCollection<BsonDocument>("store_schema");
            var schema = schemas.FindById("store");
            if (schema is null)
            {
                if (exists || database.GetCollectionNames().Any())
                    throw new InvalidDataException("The existing database does not contain a Beets Man store schema.");
                schema = new BsonDocument { ["_id"] = "store", ["StoreId"] = Guid.NewGuid(), ["StoreRole"] = "Desktop", ["SchemaVersion"] = 1 };
                schemas.Insert(schema);
            }
            if (!schema["StoreRole"].IsString || schema["StoreRole"].AsString != "Desktop" ||
                !schema["SchemaVersion"].IsInt32 || schema["SchemaVersion"].AsInt32 != 1 ||
                !schema["StoreId"].IsGuid || schema["StoreId"].AsGuid == Guid.Empty)
                throw new InvalidDataException("The database role or schema version is not supported by this desktop.");

            LiteDbCatalogReader.EnsureIndexes(database);
            database.GetCollection<BsonDocument>("pending_operations").EnsureIndex("QueueSessionId");
            // 2026-11-25: Scan pending rows for FR-RECORDS-001#ac-offline without reading retained receipts.
            database.GetCollection<BsonDocument>("pending_operations").EnsureIndex("State");
            // 2026-11-25: Read the local listener outbox by its owner and record for FR-RECORDS-001#ac-offline.
            database.GetCollection<BsonDocument>("pending_operations").EnsureIndex("ListenerScope");
            database.GetCollection<BsonDocument>("pending_operations").EnsureIndex("ListenerRecordKey");
            database.GetCollection<BsonDocument>("listening_records").EnsureIndex("LibraryId");
            // 2026-11-24: Support complete ordered batch review for FR-LIBRARY-002#ac-batch-review.
            database.GetCollection<BsonDocument>(BatchEntries).EnsureIndex("BatchKey");
            // 2026-11-24: Locate orphaned private import claims by scope for FR-LIBRARY-002#ac-batch-revert.
            database.GetCollection<BsonDocument>(BatchImportCopies).EnsureIndex("ScopeKey");
            // 2026-11-24: Discard private recovery rows by owner for FR-RECORDS-001#ac-replicate.
            database.GetCollection<BsonDocument>(CatalogSnapshotStageRows).EnsureIndex("Owner");
            EnsureDirectRecordIndexes(database);
            // 2026-12-05: Index scoped native owner lookups for TR-RECORDS-ARCH-001#ac-litedb-repositories.
            EnsureNativeLibraryIndexes(database);
            EnsureNativeEditOutboxIndex(database);
            // 2026-12-27: Preserve stable genre profiles across desktop restarts for FR-PLAYBACKPROFILE-001#ac-genre-eq.
            EnsureBuiltInPlaybackProfiles(database);
            return new LiteDbDesktopPlaylistStore(database, schema["StoreId"].AsGuid, standalone);
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public Task<Outcome<PlaylistDraft?>> ReadDraftAsync(Guid draftId, CancellationToken cancellationToken) =>
        OnLaneAsync<PlaylistDraft?>(() => new Outcome<PlaylistDraft?>.Success(new Drafts(database).Find(draftId)), cancellationToken);

    /// <summary>Lists pending named saves for one origin without reading queue or listener payloads.</summary>
    /// <remarks>2026-11-25: Recover existing rows through the repository for FR-RECORDS-001#ac-offline.</remarks>
    public Task<Outcome<ImmutableArray<PendingPlaylistSave>>> ReadPendingDraftSavesAsync(Guid originInstanceId, CancellationToken cancellationToken) =>
        OnLaneAsync(() => new Outcome<ImmutableArray<PendingPlaylistSave>>.Success(ReadNamedDraftSaves(originInstanceId, null)), cancellationToken);

    /// <summary>Reads only pending named saves for the requested origin and agreement namespace.</summary>
    /// <remarks>2026-11-30: Keep shared playlist drafts and pending saves private for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private ImmutableArray<PendingPlaylistSave> ReadNamedDraftSaves(Guid origin, Guid? agreement, RegisteredNativePlaylistScope? registered = null) =>
        [.. PendingRecords().Find(Query.EQ("State", nameof(PendingPlaylistSaveStatus.Pending)))
            .Where(row => row["OriginInstanceId"].IsGuid && row["OriginInstanceId"].AsGuid == origin &&
                row["CommandType"].AsString == nameof(SavePlaylist) && row["DraftId"].IsGuid && row["QueueSessionId"].IsNull &&
                IsPlaylistAgreement(row, agreement, registered))
            .Select(ReadOperation).OrderBy(save => save.DraftId).ThenBy(save => save.DraftRevision).ThenBy(save => save.Key.OperationId)];

    private static bool IsPlaylistAgreement(BsonDocument row, Guid? agreement, RegisteredNativePlaylistScope? registered = null) =>
        (registered is { } scope ? ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) == scope : row["RegisteredPlaylistScope"].IsNull) &&
        (agreement is null ? row["DirectAgreementId"].IsNull : row["DirectAgreementId"].IsGuid && row["DirectAgreementId"].AsGuid == agreement);

    /// <summary>Runs a projection read on the same store lane as writes.</summary>
    /// <remarks>2026-11-24: Read one consistent catalog revision for FR-LIBRARY-001#ac-browse and ac-offline.</remarks>
    internal Task<Outcome<TResult>> ReadAsync<TResult>(Func<ILiteDatabase, Outcome<TResult>> read, CancellationToken token) =>
        OnLaneAsync(() => read(database), token);

    /// <inheritdoc />
    public Task<Outcome<TResult>> ExecuteAsync<TResult>(Func<IPlaylistDraftWriteRepositories, Outcome<TResult>> write,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        return OnLaneAsync(() => Transact(write, cancellationToken), cancellationToken);
    }

    /// <summary>Closes the store after its current operation ends.</summary>
    public void Dispose()
    {
        lane.Wait();
        try
        {
            if (!disposed)
            {
                disposed = true;
                database.Dispose();
            }
        }
        finally { lane.Release(); }
    }

    private async Task<Outcome<TResult>> OnLaneAsync<TResult>(Func<Outcome<TResult>> work, CancellationToken token)
    {
        try
        {
            await lane.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return await Task.Run(work, token).ConfigureAwait(false);
            }
            finally { lane.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<TResult>.Cancelled();
        }
        catch (LiteException)
        {
            return new Outcome<TResult>.DependencyFailure("desktop-store-error", false);
        }
        catch (IOException)
        {
            return new Outcome<TResult>.DependencyFailure("desktop-store-unavailable", true);
        }
    }

    private Outcome<TResult> Transact<TResult>(Func<IPlaylistDraftWriteRepositories, Outcome<TResult>> write, CancellationToken token) =>
        Transact(() => WithPlaylistRepositories(null, write), token);

    /// <summary>Shares the active transaction with the playlist repositories for one catalog.</summary>
    /// <remarks>2026-11-30: Commit the scoped operation and draft with the direct catalog effect for FR-PEERSYNC-001#ac-committed-records.</remarks>
    private TResult WithPlaylistRepositories<TResult>(Guid? agreement, Func<IPlaylistDraftWriteRepositories, TResult> write,
        PlaylistDraftCatalogScope? nativeOwner = null, RegisteredNativePlaylistScope? registered = null)
    {
        var repositories = new RepositorySet(database, agreement, nativeOwner, registered);
        try { return write(repositories); }
        finally { repositories.Close(); }
    }

    private Outcome<TResult> Transact<TResult>(Func<Outcome<TResult>> write, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!database.BeginTrans())
            throw new InvalidOperationException("The desktop write lane already has a transaction.");
        try
        {
            var result = write();
            if (result is not Outcome<TResult>.Success)
            {
                database.Rollback();
                return result;
            }
            token.ThrowIfCancellationRequested();
            if (!database.Commit())
                throw new InvalidOperationException("LiteDB did not commit the desktop write transaction.");
            return result;
        }
        catch
        {
            database.Rollback();
            throw;
        }
    }

    private sealed class RepositorySet : IPlaylistDraftWriteRepositories
    {
        private readonly Drafts drafts;
        private readonly Operations operations;
        private readonly int transactionThread = Environment.CurrentManagedThreadId;
        private bool active = true;

        public RepositorySet(ILiteDatabase database, Guid? directAgreement = null, PlaylistDraftCatalogScope? nativeOwner = null,
            RegisteredNativePlaylistScope? registered = null)
        {
            drafts = new(database, Check, directAgreement, nativeOwner, registered);
            operations = new(database, Check, directAgreement, registered);
        }

        public IPlaylistDraftRepository Drafts => drafts;
        public IPendingPlaylistSaveRepository Operations => operations;
        public void Close() => active = false;

        private void Check()
        {
            if (!active || Environment.CurrentManagedThreadId != transactionThread)
                throw new InvalidOperationException("Repositories are scoped to the active transaction thread.");
        }
    }

    private sealed class Drafts(ILiteDatabase database, Action? check = null, Guid? directAgreement = null,
        PlaylistDraftCatalogScope? nativeOwner = null, RegisteredNativePlaylistScope? registered = null) : IPlaylistDraftRepository
    {
        private readonly ILiteCollection<BsonDocument> collection = database.GetCollection<BsonDocument>("playlist_drafts");

        public PlaylistDraft? Find(Guid draftId)
        {
            check?.Invoke();
            if (collection.FindById(PlaylistDraftKey(draftId, directAgreement, registered)) is not { } row ||
                registered is { } scope && ReadRegisteredPlaylistScope(row["RegisteredPlaylistScope"]) != scope)
                return null;
            var draft = ReadDraft(row, draftId) with { RegisteredCatalog = registered };
            return draft.ScopeState == PlaylistDraftScopeState.Unresolved
                ? draft : ResolveDraftCatalog(database, draft, DraftOwner());
        }

        public void Add(PlaylistDraft draft)
        {
            check?.Invoke();
            var owner = DraftOwner();
            if (draft.CatalogScope is not null && draft.CatalogScope != owner)
                throw new IOException("A draft must be created in its active native catalog.");
            collection.Insert(WriteDraft(draft with { CatalogScope = owner }, directAgreement, registered));
        }

        private PlaylistDraftCatalogScope? DraftOwner() => nativeOwner ?? ActiveDraftCatalog(database, directAgreement);

        public bool TryReplace(PlaylistDraft draft, long expectedRevision)
        {
            if (Find(draft.DraftId) is not { CanModify: true } existing || existing.Revision != expectedRevision ||
                existing.CatalogScope != draft.CatalogScope)
                return false;
            if (!ResolveDraftCatalog(database, draft, DraftOwner()).CanModify)
                return false;
            return collection.Update(WriteDraft(draft, directAgreement, registered));
        }
    }

    private sealed class Operations(ILiteDatabase database, Action check, Guid? directAgreement = null, RegisteredNativePlaylistScope? registered = null) : IPendingPlaylistSaveRepository
    {
        private readonly ILiteCollection<BsonDocument> collection = database.GetCollection<BsonDocument>("pending_operations");

        public PendingPlaylistSave? Find(OperationKey key)
        {
            check();
            return collection.FindById(PlaylistOperationKey(key, directAgreement, registered)) is { } row &&
                row["CommandType"].AsString == nameof(SavePlaylist) && IsPlaylistAgreement(row, directAgreement, registered) ? ReadOperation(row) : null;
        }

        public void Add(PendingPlaylistSave operation)
        {
            check();
            collection.Insert(WriteOperation(operation, directAgreement, registered));
        }

        public bool TryReplace(PendingPlaylistSave operation, PendingPlaylistSaveStatus expected)
        {
            if (Find(operation.Key)?.Status != expected)
                return false;
            return collection.Update(WriteOperation(operation, directAgreement, registered));
        }
    }

    /// <summary>Maps a draft to its persisted local or direct agreement scope.</summary>
    /// <remarks>2026-11-30: Isolate matching draft IDs for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    /// <summary>Records the exact native catalog pair for new or reviewed legacy drafts.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps private and Direct draft identities separate and preserves legacy absence.</remarks>
    private static BsonDocument WriteDraft(PlaylistDraft draft, Guid? directAgreement, RegisteredNativePlaylistScope? registered = null)
    {
        var row = new BsonDocument
        {
            ["_id"] = PlaylistDraftKey(draft.DraftId, directAgreement, registered),
            ["PlaylistId"] = draft.BasePlaylist is { } saved ? saved.PlaylistId : BsonValue.Null,
            ["ExpectedHostRevision"] = draft.BasePlaylist is { } version ? version.Revision : BsonValue.Null,
            ["DraftRevision"] = draft.Revision, ["ProposedName"] = draft.Name, ["Entries"] = WriteEntries(draft.Entries)
        };
        if (draft.CatalogScope is { } owner)
        {
            row["LibraryId"] = owner.LibraryId;
            row["LocalCatalogId"] = owner.LocalCatalogId;
        }
        if (registered is { } scope)
            row["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(scope);
        return row;
    }

    private static PlaylistDraft ReadDraft(BsonDocument row, Guid draftId)
    {
        var draft = new PlaylistDraft(draftId, row["DraftRevision"].AsInt64, row["ProposedName"].AsString,
            ReadEntries(row["Entries"].AsArray), ReadBacking(row, "PlaylistId", "ExpectedHostRevision"));
        if (row["LibraryId"].IsGuid && row["LibraryId"].AsGuid != Guid.Empty &&
            row["LocalCatalogId"].IsGuid && row["LocalCatalogId"].AsGuid != Guid.Empty)
            return draft with { CatalogScope = new(row["LibraryId"].AsGuid, row["LocalCatalogId"].AsGuid) };
        return row["LibraryId"].IsNull && row["LocalCatalogId"].IsNull
            ? draft : draft with { ScopeState = PlaylistDraftScopeState.Unresolved };
    }

    private static string OperationId(OperationKey key) => $"{key.OriginInstanceId:N}/{key.OperationId:N}";

    /// <summary>Retains the original draft key for private data and assigns shared drafts to their agreement.</summary>
    /// <remarks>2026-11-30: Scope draft reads and edits for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    private static BsonValue PlaylistDraftKey(Guid draft, Guid? agreement, RegisteredNativePlaylistScope? registered = null) =>
        registered is { } scope ? new BsonValue($"{RegisteredPlaylistNamespace(scope)}/{draft:N}") : agreement is { } direct
        ? new BsonValue($"direct/{direct:N}/{draft:N}") : new BsonValue(draft);

    /// <summary>Includes the agreement only for direct playlist operation receipts.</summary>
    /// <remarks>2026-11-30: Keep primary outbox operations addressable after adding FR-PEERSYNC-001#ac-committed-records.</remarks>
    private static string PlaylistOperationKey(OperationKey key, Guid? agreement, RegisteredNativePlaylistScope? registered = null) =>
        registered is { } scope ? $"{RegisteredPlaylistNamespace(scope)}/{OperationId(key)}" : agreement is { } direct
        ? $"direct/{direct:N}/{OperationId(key)}" : OperationId(key);

    /// <summary>Stores the operation and its optional linked host catalog revision.</summary>
    /// <remarks>2026-11-27: Retain the save receipt's visibility boundary for FR-LIBRARY-001#ac-browse and FR-PLAYER-001#ac-queue-autosave.</remarks>
    /// <remarks>2026-11-27: Retain a reviewed conflict decision and library scope for FR-RECORDS-001#ac-offline.</remarks>
    private static BsonDocument WriteOperation(PendingPlaylistSave operation, Guid? directAgreement = null, RegisteredNativePlaylistScope? registered = null)
    {
        var row = new BsonDocument
        {
            ["_id"] = PlaylistOperationKey(operation.Key, directAgreement, registered), ["OriginInstanceId"] = operation.Key.OriginInstanceId, ["OperationId"] = operation.Key.OperationId,
            ["DirectAgreementId"] = directAgreement is { } agreement ? new BsonValue(agreement) : BsonValue.Null,
            ["CommandType"] = nameof(SavePlaylist), ["State"] = operation.Status.ToString(),
            ["LibraryId"] = operation.ResolutionLibraryId is { } library ? new BsonValue(library) : BsonValue.Null,
            ["ResolutionIntent"] = operation.ResolutionIntent is { } intent ? new BsonValue(JsonSerializer.Serialize(intent)) : BsonValue.Null,
            ["ResolutionOperationId"] = operation.ResolutionOperationId is { } resolution ? new BsonValue(resolution) : BsonValue.Null,
            ["DraftId"] = operation.DraftId != Guid.Empty ? operation.DraftId : BsonValue.Null,
            ["QueueSessionId"] = operation.QueueSource is { } origin ? origin.SessionId : BsonValue.Null,
            ["ExpectedRevision"] = operation.BasePlaylist is { } version ? version.Revision : BsonValue.Null,
            ["Payload"] = new BsonDocument
            {
                ["Version"] = 1, ["DraftRevision"] = operation.DraftRevision,
                ["PlaylistId"] = operation.BasePlaylist is { } saved ? saved.PlaylistId : BsonValue.Null,
                ["Name"] = operation.Name, ["Entries"] = WriteEntries(operation.Entries),
                ["CommittedPlaylistId"] = operation.Receipt is { } receipt ? receipt.PlaylistId : BsonValue.Null,
                ["CommittedRevision"] = operation.Receipt is { } committed ? committed.Revision : BsonValue.Null,
                ["CommittedDraftRevision"] = operation.Receipt?.DraftRevision is { } draftRevision ? draftRevision : BsonValue.Null,
                ["CommittedFeedRevision"] = operation.Receipt?.FeedRevision is { } feedRevision ? feedRevision : BsonValue.Null,
                ["QueueSource"] = operation.QueueSource is { } source ? new BsonDocument
                {
                    ["QueueRevision"] = source.QueueRevision, ["IntentHash"] = source.IntentHash,
                    ["Predecessor"] = WriteOperationKey(source.Predecessor), ["ExpectedRevisionPinned"] = source.ExpectedRevisionPinned
                } : BsonValue.Null,
                ["ConflictCode"] = operation.ConflictCode is { } conflict ? conflict : BsonValue.Null,
                ["ActualHostRevision"] = operation.ActualHostRevision is { } actual ? actual : BsonValue.Null,
                ["Issues"] = new BsonArray(operation.Issues.IsDefault ? [] : operation.Issues.Select(issue =>
                    (BsonValue)new BsonDocument { ["Code"] = issue.Code, ["Field"] = issue.Field is { } field ? field : BsonValue.Null }))
            }
        };
        if (registered is { } scope)
            row["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(scope);
        return row;
    }

    /// <summary>Restores the operation and accepts older receipts without a catalog revision.</summary>
    /// <remarks>2026-11-27: Keep old operations readable for FR-RECORDS-001#ac-offline.</remarks>
    private static PendingPlaylistSave ReadOperation(BsonDocument row)
    {
        var payload = row["Payload"].AsDocument;
        if (row["CommandType"].AsString != nameof(SavePlaylist) || payload["Version"].AsInt32 != 1)
            throw new InvalidDataException("The pending playlist operation has an unsupported payload.");
        var draftId = row["DraftId"].IsGuid ? row["DraftId"].AsGuid : Guid.Empty;
        var source = row["QueueSessionId"].IsGuid && payload["QueueSource"].IsDocument
            ? ReadQueueSource(row["QueueSessionId"].AsGuid, payload["QueueSource"].AsDocument) : null;
        var backing = payload["PlaylistId"].IsNull ? null : new PlaylistVersion(payload["PlaylistId"].AsGuid, row["ExpectedRevision"].AsInt64);
        var receipt = payload["CommittedPlaylistId"].IsNull ? null : new PlaylistSavedReceipt(draftId,
            payload["CommittedPlaylistId"].AsGuid, payload["CommittedRevision"].AsInt64, ReadRevision(payload, "CommittedDraftRevision"), source?.SessionId)
            { FeedRevision = ReadRevision(payload, "CommittedFeedRevision") };
        var issues = payload["Issues"].IsArray ? payload["Issues"].AsArray.Select(issue =>
            new ValidationIssue(issue.AsDocument["Code"].AsString, ReadString(issue.AsDocument, "Field"))).ToImmutableArray() : [];
        return new(new(row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid), draftId, payload["DraftRevision"].AsInt64,
            backing, payload["Name"].AsString, ReadEntries(payload["Entries"].AsArray),
            Enum.Parse<PendingPlaylistSaveStatus>(row["State"].AsString), receipt, ReadString(payload, "ConflictCode"),
            ReadRevision(payload, "ActualHostRevision"), issues, source)
        {
            ResolutionLibraryId = row["LibraryId"].IsGuid ? row["LibraryId"].AsGuid : null,
            ResolutionIntent = row["ResolutionIntent"].IsString ? JsonSerializer.Deserialize<ResolveReplicaConflict>(row["ResolutionIntent"].AsString) : null,
            ResolutionOperationId = row["ResolutionOperationId"].IsGuid ? row["ResolutionOperationId"].AsGuid : null
        };
    }

    private static QueuePlaylistSaveSource ReadQueueSource(Guid sessionId, BsonDocument source) => new(sessionId, source["QueueRevision"].AsInt64,
        source["IntentHash"].AsString, ReadOperationKey(source["Predecessor"]), source["ExpectedRevisionPinned"].AsBoolean);

    private static BsonValue WriteOperationKey(OperationKey? key) => key is { } identity
        ? new BsonDocument { ["OriginInstanceId"] = identity.OriginInstanceId, ["OperationId"] = identity.OperationId }
        : BsonValue.Null;

    private static OperationKey? ReadOperationKey(BsonValue key) => key.IsDocument
        ? new(key.AsDocument["OriginInstanceId"].AsGuid, key.AsDocument["OperationId"].AsGuid) : null;

    private static PlaylistVersion? ReadBacking(BsonDocument row, string id, string revision) =>
        row[id].IsNull ? null : new(row[id].AsGuid, row[revision].AsInt64);

    private static long? ReadRevision(BsonDocument row, string name) => row[name].IsNull ? null : row[name].AsInt64;
    private static string? ReadString(BsonDocument row, string name) => row[name].IsNull ? null : row[name].AsString;

    private static BsonArray WriteEntries(ImmutableArray<PlaylistEntry> entries) => new(entries.Select(entry =>
        (BsonValue)WritePlaylistOccurrence(entry.EntryId, entry.TrackId, entry.AlbumContextId)));

    private static ImmutableArray<PlaylistEntry> ReadEntries(BsonArray entries) =>
        [.. entries.Select(ReadPlaylistOccurrence)];

    /// <summary>Writes one typed occurrence, preserving a legacy absent context and the exact selected Album when present.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities shares the ordered occurrence representation with saved playlists and pending operations.</remarks>
    private static BsonDocument WritePlaylistOccurrence(Guid entryId, Guid trackId, Guid? albumContextId)
    {
        var occurrence = new BsonDocument { ["EntryId"] = entryId, ["TrackId"] = trackId };
        if (albumContextId is { } album)
            occurrence["AlbumContextId"] = album;
        return occurrence;
    }

    /// <summary>Reads a draft or saved occurrence and refuses a malformed explicit Album identity.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities does not derive occurrence context from an Item or media file.</remarks>
    internal static PlaylistEntry ReadPlaylistOccurrence(BsonValue payload)
    {
        if (!payload.IsDocument)
            throw new IOException("A playlist occurrence must be a document.");
        var row = payload.AsDocument;
        var context = row["AlbumContextId"];
        if (!row["EntryId"].IsGuid || !row["TrackId"].IsGuid ||
            !(context.IsNull || context.IsGuid && context.AsGuid != Guid.Empty))
            throw new IOException("A playlist occurrence contains an invalid identity.");
        return new(row["EntryId"].AsGuid, row["TrackId"].AsGuid, context.IsGuid ? context.AsGuid : null);
    }

    /// <summary>Checks the independently mapped Item and Album of every explicitly contextual occurrence.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories uses the exact owning library and local catalog for native playlist publications.</remarks>
    private bool DesktopPlaylistOccurrencesResolve(Guid libraryId, Guid? expectedCatalog, ImmutableArray<PlaylistEntry> entries)
    {
        if (entries.All(entry => entry.AlbumContextId is null))
            return true;

        var bindings = database.GetCollection<BsonDocument>(NativeLibraryBindings);
        var row = expectedCatalog is { } catalog ? bindings.FindOne(Query.EQ("LocalCatalogId", catalog)) : bindings.FindById(StoreId);
        if (row is null || ReadNativeBinding(row) is not { } binding || binding.LibraryId != libraryId)
            return false;
        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        return entries.All(entry => entry.AlbumContextId is not { } album ||
            HasScopedKey(NativeEntityKind.Item, entry.TrackId) && HasScopedKey(NativeEntityKind.Album, album));

        bool HasScopedKey(NativeEntityKind kind, Guid stable)
        {
            var key = keys.FindById(NativeEntityKeyId(libraryId, kind, stable));
            return key is not null && ReadNativeKey(key)?.LocalCatalogId == binding.LocalCatalogId;
        }
    }
}
