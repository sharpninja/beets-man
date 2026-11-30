using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Persists registered local overrides separately from the shared cache.</summary>
/// <remarks>2026-11-25: Keep restart opt-in desktop-local and resolve fade precedence for FR-PLAYER-001#ac-resume-playback-after-restart and FR-SETTINGS-001.</remarks>
/// <remarks>2026-11-25: Expand typed setting layers and validate the reviewed revisions while committing an STB07 reset for FR-SETTINGS-001.</remarks>
/// <remarks>2026-11-25: Persist and validate the STB07 theme's text for FR-SETTINGS-001#ac-precedence.</remarks>
/// <remarks>2026-11-29: Store FR-PEERSYNC-001#ac-discovery behind its own opt-in command on the same local table.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IDesktopPreferenceStore, IDirectPeerDiscoveryPreferences
{
    private const string PreferenceOverrides = "preference_overrides";
    private const string DirectPeerDiscoveryKey = "direct-peer.discoveryEnabled";

    /// <inheritdoc />
    Task<Outcome<StoredPreferences>> IDesktopPreferenceStore.ReadPreferencesAsync(Guid library, string category, CancellationToken token) =>
        OnLaneAsync(() => ReadPreferences(library, category), token);

    /// <inheritdoc />
    Task<Outcome<StoredPreferences>> IDesktopPreferenceStore.WritePreferencesAsync(Guid library, string category, long expectedRevision,
        ImmutableDictionary<string, PreferenceValue?> values, CancellationToken token, long? expectedSharedRevision) => OnLaneAsync(() => Transact(() =>
    {
        if (values.Any(change => PreferenceRegistry.Find(change.Key) is not { } definition ||
                definition.Category != category || !definition.Accepts(change.Value)))
            return new Outcome<StoredPreferences>.Invalid([new("invalid-playback-preferences")]);
        var read = ReadPreferences(library, category);
        if (read is not Outcome<StoredPreferences>.Success { Value: var current })
            return read;
        if (current.Revision != expectedRevision)
            return new Outcome<StoredPreferences>.Conflict("stale-local-preferences", current.Revision);
        if (expectedSharedRevision is { } expectedShared && current.SharedRevision != expectedShared)
            return new Outcome<StoredPreferences>.Conflict("stale-shared-preferences", current.SharedRevision);
        if (values.IsEmpty)
            return read;
        var overrides = database.GetCollection<BsonDocument>(PreferenceOverrides);
        var revision = checked(current.Revision + 1);
        foreach (var change in values)
        {
            var value = change.Value switch
            {
                PreferenceValue.Flag flag => new BsonValue(flag.Value),
                PreferenceValue.Duration duration => new BsonValue(duration.Value.Ticks),
                PreferenceValue.Text text => new BsonValue(text.Value),
                _ => BsonValue.Null
            };
            var existing = overrides.FindById(change.Key);
            if ((existing?["Value"] ?? BsonValue.Null) == value)
                continue;
            SaveOverride(overrides, change.Key, revision, value);
        }
        return ReadPreferences(library, category);
    }, token), token);

    /// <inheritdoc />
    Task<Outcome<DirectPeerDiscoveryPreference>> IDirectPeerDiscoveryPreferences.ReadDiscoveryAsync(CancellationToken token) =>
        OnLaneAsync(() => ReadDiscovery(database.GetCollection<BsonDocument>(PreferenceOverrides)), token);

    /// <inheritdoc />
    Task<Outcome<DirectPeerDiscoveryPreference>> IDirectPeerDiscoveryPreferences.WriteDiscoveryAsync(bool enabled, long expectedRevision,
        CancellationToken token) => OnLaneAsync(() => Transact(() =>
    {
        var overrides = database.GetCollection<BsonDocument>(PreferenceOverrides);
        var read = ReadDiscovery(overrides);
        if (read is not Outcome<DirectPeerDiscoveryPreference>.Success current)
            return read;
        if (current.Value.Revision != expectedRevision)
            return new Outcome<DirectPeerDiscoveryPreference>.Conflict("direct-peer-discovery-preference-changed", current.Value.Revision);
        if (current.Value.Enabled == enabled)
            return read;
        var next = new DirectPeerDiscoveryPreference(enabled, checked(current.Value.Revision + 1));
        SaveOverride(overrides, DirectPeerDiscoveryKey, next.Revision, new BsonValue(enabled));
        return new Outcome<DirectPeerDiscoveryPreference>.Success(next);
    }, token), token);

    private static Outcome<DirectPeerDiscoveryPreference> ReadDiscovery(ILiteCollection<BsonDocument> overrides)
    {
        var stored = overrides.FindById(DirectPeerDiscoveryKey);
        if (stored is null)
            return new Outcome<DirectPeerDiscoveryPreference>.Success(new(false, 0));
        if (!stored["RegistryVersion"].IsInt32 || !HasValidOverrideRevision(stored) || !stored["Value"].IsBoolean)
            return new Outcome<DirectPeerDiscoveryPreference>.DependencyFailure("direct-peer-discovery-preference-invalid", false);
        return new Outcome<DirectPeerDiscoveryPreference>.Success(new(stored["Value"].AsBoolean, stored["LocalRevision"].AsInt64));
    }

    private static void SaveOverride(ILiteCollection<BsonDocument> overrides, string key, long revision, BsonValue value) =>
        overrides.Upsert(new BsonDocument { ["_id"] = key, ["RegistryVersion"] = SharedLibraryDefaults.RegistryVersion,
            ["LocalRevision"] = revision, ["Value"] = value });

    private static bool HasValidOverrideRevision(BsonDocument row) => row["RegistryVersion"].AsInt32 == SharedLibraryDefaults.RegistryVersion &&
        row["LocalRevision"].IsInt64 && row["LocalRevision"].AsInt64 > 0;

    /// <inheritdoc />
    Task<Outcome<StoredPreferences>> IDesktopPreferenceStore.CacheSharedPreferenceAsync(Guid library, long revision, ReplicaSharedDefault value,
        CancellationToken token) => OnLaneAsync(() => Transact(() =>
    {
        var change = new CatalogFeedChange(CatalogEntityKind.SharedDefault, CatalogEntityOperation.Upsert,
            LibraryRecordIdentity.SharedDefault(library, value.Key), value);
        if (library == Guid.Empty || revision <= 0 || PreferenceRegistry.Find(value.Key) is not { Shareable: true } definition ||
            !value.IsValidUpsert())
            return new Outcome<StoredPreferences>.Invalid([new("invalid-shared-playback-preference")]);
        return ApplyCatalogChange(library, revision, change) ? ReadPreferences(library, definition.Category) :
            new Outcome<StoredPreferences>.Conflict("shared-playback-preference-scope-conflict", null);
    }, token), token);

    /// <summary>Reads both layers in one store view, retaining the revision of a cleared value.</summary>
    /// <remarks>2026-11-27: Retain the revision of unsupported stored whitespace while using Normal for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
    private Outcome<StoredPreferences> ReadPreferences(Guid library, string category)
    {
        var definitions = PreferenceRegistry.Category(category);
        if (definitions.IsEmpty)
            return new Outcome<StoredPreferences>.Invalid([new("unknown-preference-category")]);
        var overrides = database.GetCollection<BsonDocument>(PreferenceOverrides);
        var preferences = ImmutableArray.CreateBuilder<StoredPreference>(definitions.Length);
        var localRevision = 0L;
        var sharedRevision = 0L;
        foreach (var definition in definitions)
        {
            var localRow = overrides.FindById(definition.Key);
            var localValue = localRow?["Value"] ?? BsonValue.Null;
            var local = DecodePreference(localValue);
            if (localRow is not null && !HasValidOverrideRevision(localRow))
                return Unavailable();
            localRevision = Math.Max(localRevision, localRow?["LocalRevision"].AsInt64 ?? 0);
            if (!localValue.IsNull && (local is null || !definition.Accepts(local)))
            {
                if (definition.Key != AppearancePreferences.Whitespace)
                    return Unavailable();
                local = null;
            }

            PreferenceValue? shared = null;
            if (library != Guid.Empty && definition.Shareable && CatalogProjectionTable(CatalogEntityKind.SharedDefault)
                    .FindById(LibraryRecordIdentity.SharedDefault(library, definition.Key)) is { } sharedRow)
            {
                if (!sharedRow["LibraryId"].IsGuid || sharedRow["LibraryId"].AsGuid != library ||
                    sharedRow["Kind"].AsString != nameof(CatalogEntityKind.SharedDefault) ||
                    !sharedRow["SourceRevision"].IsInt64 || sharedRow["SourceRevision"].AsInt64 <= 0)
                    return Unavailable();
                sharedRevision = Math.Max(sharedRevision, sharedRow["SourceRevision"].AsInt64);
                if (!RecordFlag(sharedRow, "Deleted"))
                {
                    if (sharedRow["PreferenceKey"].AsString != definition.Key ||
                        sharedRow["RegistryVersion"].AsInt32 != SharedLibraryDefaults.RegistryVersion)
                        return Unavailable();
                    var value = (sharedRow["DurationTicks"], sharedRow["Flag"], sharedRow["Text"]) switch
                    {
                        ({ IsInt64: true } duration, { IsNull: true }, { IsNull: true }) => duration,
                        ({ IsNull: true }, { IsBoolean: true } flag, { IsNull: true }) => flag,
                        ({ IsNull: true }, { IsNull: true }, { IsString: true } text) => text,
                        _ => BsonValue.Null
                    };
                    shared = DecodePreference(value);
                    if (shared is null || !definition.Accepts(shared))
                        return Unavailable();
                }
            }
            preferences.Add(new(definition, local, shared));
        }
        return new Outcome<StoredPreferences>.Success(new(category, localRevision, sharedRevision, preferences.MoveToImmutable()));

        static Outcome<StoredPreferences> Unavailable() => new Outcome<StoredPreferences>.DependencyFailure("playback-preferences-unavailable", false);
    }

    private static PreferenceValue? DecodePreference(BsonValue value) => value switch
    {
        { IsBoolean: true } => new PreferenceValue.Flag(value.AsBoolean),
        { IsInt64: true } => new PreferenceValue.Duration(TimeSpan.FromTicks(value.AsInt64)),
        { IsString: true } => new PreferenceValue.Text(value.AsString),
        _ => null
    };
}
