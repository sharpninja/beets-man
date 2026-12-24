using System.Collections.Immutable;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Supplies the same native field capability to inspection and tag proposals.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection and ac-native-update-write expose supported stock Item/Album fields even when no row has a populated value.</remarks>
public static class NativeFieldCapabilities
{
    private static readonly ImmutableArray<NativeFieldCapability> Fields =
    [
        ReadOnly(NativeEntityKind.Item, "id", NativeFieldKind.Integer),
        ReadOnly(NativeEntityKind.Item, "album_id", NativeFieldKind.Integer),
        ReadOnly(NativeEntityKind.Item, "path", NativeFieldKind.Bytes),
        Editable(NativeEntityKind.Item, "title", NativeFieldKind.Text),
        Editable(NativeEntityKind.Item, "artist", NativeFieldKind.Text),
        Editable(NativeEntityKind.Item, "album", NativeFieldKind.Text),
        Editable(NativeEntityKind.Item, "albumartist", NativeFieldKind.Text),
        Editable(NativeEntityKind.Item, "genre", NativeFieldKind.Text),
        Editable(NativeEntityKind.Item, "year", NativeFieldKind.Integer),
        Editable(NativeEntityKind.Item, "track", NativeFieldKind.Integer),
        Editable(NativeEntityKind.Item, "disc", NativeFieldKind.Integer),
        ReadOnly(NativeEntityKind.Item, "length", NativeFieldKind.Decimal),
        ReadOnly(NativeEntityKind.Album, "id", NativeFieldKind.Integer),
        ReadOnly(NativeEntityKind.Album, "artpath", NativeFieldKind.Bytes),
        Editable(NativeEntityKind.Album, "album", NativeFieldKind.Text),
        Editable(NativeEntityKind.Album, "albumartist", NativeFieldKind.Text),
        Editable(NativeEntityKind.Album, "genre", NativeFieldKind.Text),
        Editable(NativeEntityKind.Album, "year", NativeFieldKind.Integer)
    ];

    /// <summary>Returns the supported stock field definitions gated by the verified native runtime's write compatibility.</summary>
    public static ImmutableArray<NativeFieldCapability> Describe(NativeAdapterCapabilities capabilities) =>
        capabilities.CreateMetadataOnly ? Fields :
            [.. Fields.Select(field => field with { Disposition = NativeFieldDisposition.ReadOnly })];

    /// <summary>Classifies an exact field proposal in its verified native model.</summary>
    public static NativeFieldDisposition GetDisposition(NativeAdapterCapabilities capabilities, NativeEntityKind kind, string name) =>
        Describe(capabilities).FirstOrDefault(field => field.Kind == kind &&
            string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase))?.Disposition ?? NativeFieldDisposition.Unsupported;

    /// <summary>Gets the supported field in the selected stock model before asking the writer to validate runtime compatibility.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write shares the inspection field policy with approved tag effects.</remarks>
    public static NativeFieldCapability? GetSupported(NativeEntityKind kind, string name) =>
        Fields.FirstOrDefault(field => field.Kind == kind && string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase));

    private static NativeFieldCapability ReadOnly(NativeEntityKind kind, string name, NativeFieldKind type) =>
        new(kind, name, type, NativeFieldDisposition.ReadOnly);

    private static NativeFieldCapability Editable(NativeEntityKind kind, string name, NativeFieldKind type) =>
        new(kind, name, type, NativeFieldDisposition.Editable);
}
