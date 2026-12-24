using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Contains the two file-operation modes offered by the native profile settings review.</summary>
public enum NativeImportFileOperation { Copy = 1, InPlace = 2 }

/// <summary>Pins the exact owning profile, effective beets configuration and previous local preference revision.</summary>
public sealed record NativeImportDefaultsStamp(Guid ProfileId, Guid LibraryId, Guid LocalCatalogId, long BindingRevision,
    string EffectiveConfigurationDigest, long OverrideRevision);

/// <summary>Shows the inherited file operation and the independently persisted app-owned default, if any.</summary>
public sealed record NativeProfileImportDefaults(NativeImportDefaultsStamp Stamp, NativeImportFileOperation Inherited,
    NativeImportFileOperation? Override)
{
    public NativeImportFileOperation Effective => Override ?? Inherited;
}

/// <summary>Applies only the reviewed app-local file-operation preference for new native imports in the exact selected profile.</summary>
public sealed record SetNativeImportDefaultOverride(NativeImportDefaultsStamp Reviewed, NativeImportFileOperation Proposed)
    : ICommand<NativeLibraryEffectiveSettings>;

/// <summary>Represents the independently read app-owned default before merging it with beets configuration.</summary>
public sealed record StoredNativeImportDefault(long Revision, NativeImportFileOperation? Override);

/// <summary>Uses the app-owned preference store while the exact local native catalog binding is current.</summary>
public interface INativeImportDefaultStore
{
    Task<Outcome<StoredNativeImportDefault>> ReadNativeImportDefaultAsync(NativeLibraryBinding owner, CancellationToken token);

    Task<Outcome<StoredNativeImportDefault>> SaveNativeImportDefaultAsync(NativeLibraryBinding owner, long expectedRevision,
        NativeImportFileOperation proposed, CancellationToken token);
}
