using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : INativeImportDefaultStore
{
    /// <inheritdoc />
    Task<Outcome<StoredNativeImportDefault>> INativeImportDefaultStore.ReadNativeImportDefaultAsync(NativeLibraryBinding owner, CancellationToken token) =>
        OnLaneAsync(() => ReadNativeImportDefault(owner), token);

    /// <inheritdoc />
    Task<Outcome<StoredNativeImportDefault>> INativeImportDefaultStore.SaveNativeImportDefaultAsync(NativeLibraryBinding owner, long expectedRevision,
        NativeImportFileOperation proposed, CancellationToken token) => OnLaneAsync(() => Transact<StoredNativeImportDefault>(() =>
    {
        if (expectedRevision < 0 || !Enum.IsDefined(proposed))
            return new Outcome<StoredNativeImportDefault>.Invalid([new("invalid-native-import-default-value")]);

        var read = ReadNativeImportDefault(owner);
        if (read is not Outcome<StoredNativeImportDefault>.Success { Value: var current })
            return read;
        if (current.Revision != expectedRevision || current.Revision == long.MaxValue)
            return new Outcome<StoredNativeImportDefault>.Conflict("native-import-default-revision-changed", current.Revision);
        if (current.Override == proposed)
            return read;

        var revision = current.Revision + 1;
        SaveOverride(database.GetCollection<BsonDocument>(PreferenceOverrides), NativeImportDefaultKey(owner), revision, new(proposed.ToString()));
        var verified = ReadNativeImportDefault(owner);
        return verified is Outcome<StoredNativeImportDefault>.Success { Value: var stored } &&
            stored == new StoredNativeImportDefault(revision, proposed)
            ? verified : new Outcome<StoredNativeImportDefault>.DependencyFailure("native-import-default-readback-unavailable", true);
    }, token), token);

    private Outcome<StoredNativeImportDefault> ReadNativeImportDefault(NativeLibraryBinding owner)
    {
        if (owner.ProfileId == Guid.Empty || owner.LibraryId == Guid.Empty || owner.LocalCatalogId == Guid.Empty ||
            database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(owner.ProfileId) is not { } binding ||
            ReadNativeBinding(binding) != owner)
            return new Outcome<StoredNativeImportDefault>.Conflict("native-import-default-owner-changed", null);

        var row = database.GetCollection<BsonDocument>(PreferenceOverrides).FindById(NativeImportDefaultKey(owner));
        if (row is null)
            return new Outcome<StoredNativeImportDefault>.Success(new(0, null));
        if (!row["RegistryVersion"].IsInt32 || !HasValidOverrideRevision(row) || !row["Value"].IsString)
            return new Outcome<StoredNativeImportDefault>.DependencyFailure("native-import-default-invalid", false);
        var mode = row["Value"].AsString switch
        {
            nameof(NativeImportFileOperation.Copy) => NativeImportFileOperation.Copy,
            nameof(NativeImportFileOperation.InPlace) => NativeImportFileOperation.InPlace,
            _ => (NativeImportFileOperation?)null
        };
        return mode is { } scope
            ? new Outcome<StoredNativeImportDefault>.Success(new(row["LocalRevision"].AsInt64, scope))
            : new Outcome<StoredNativeImportDefault>.DependencyFailure("native-import-default-invalid", false);
    }

    private static string NativeImportDefaultKey(NativeLibraryBinding owner) =>
        $"native.import-file-mode/{owner.ProfileId:N}/{owner.LibraryId:N}/{owner.LocalCatalogId:N}";
}
