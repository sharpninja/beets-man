using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Native;

/// <summary>Reads typed album and item values through the installed stock beets Library API.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open and FR-LIBRARYREPLICA-001#ac-baseline-resume require owner-native IDs and metadata.</remarks>
internal sealed class NativeCatalogProjection(PythonRuntime python, string musicRoot)
{
    internal const string OperationFieldPrefix = "beetsman_operation_";
    internal const string BaselineEntityField = "beetsman_replica_entity_v1";
    private readonly nint none = python.Attr(python.Import("builtins"), "None");
    private readonly nint json = python.Import("json");
    private readonly nint operatingSystem = python.Import("os");

    /// <summary>Enumerates album or item records from one opened catalog.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open includes native albums and singleton items.</remarks>
    internal IEnumerable<NativeEntityRecord> Read(nint library, NativeEntityKind kind, CancellationToken token)
    {
        var models = python.Method(library, kind == NativeEntityKind.Album ? "albums" : "items");
        foreach (var model in python.Rows(models))
        {
            token.ThrowIfCancellationRequested();
            yield return Project(model, kind);
        }
    }

    /// <summary>Reads every model together with its directly owned stable baseline identity.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume verifies exact native ownership of every staged row.</remarks>
    internal IEnumerable<(NativeEntityRecord Record, string Identity)> ReadBaseline(nint library, NativeEntityKind kind, CancellationToken token)
    {
        var models = python.Method(library, kind == NativeEntityKind.Album ? "albums" : "items");
        foreach (var model in python.Rows(models))
        {
            token.ThrowIfCancellationRequested();
            var value = DirectValue(model, kind, BaselineEntityField);
            yield return (Project(model, kind), value == none ? string.Empty : python.Text(value));
        }
    }

    /// <summary>Uses beets' own flexible-field search to find only models that carry the scoped operation field.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves and independently checks operation evidence after later edits.</remarks>
    internal IEnumerable<(NativeEntityRecord Record, string Digest)> FindOperation(nint library, string field, CancellationToken token)
    {
        var queries = python.Import("beets.dbcore.query");
        var missing = python.Call(python.Attr(queries, "NoneQuery"), [python.Str(field), python.Bool(false)]);
        var present = python.Call(python.Attr(queries, "NotQuery"), [missing]);
        foreach (var kind in new[] { NativeEntityKind.Album, NativeEntityKind.Item })
        {
            var matching = python.Method(library, kind == NativeEntityKind.Album ? "albums" : "items", present);
            foreach (var model in python.Rows(matching))
            {
                token.ThrowIfCancellationRequested();
                var raw = DirectValue(model, kind, field);
                // Item queries may expose a flexible field inherited from an album. Ownership is always direct.
                if (raw != none) yield return (Project(model, kind), python.Text(raw));
            }
        }
    }

    /// <summary>Projects one stock model and keeps its creation identity separate from editable values.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps the mapping stable across titles, edits, and path changes.</remarks>
    internal NativeEntityRecord Project(nint model, NativeEntityKind kind)
    {
        var isItem = kind == NativeEntityKind.Item;
        var nativeKey = python.Number(python.Get(model, "id"));
        var added = Value(model, "added");
        var created = added == none ? "null" : python.Decimal(added).ToString("R", CultureInfo.InvariantCulture);
        var identity = FormattableString.Invariant($"beetsman-native-row-v1\n{(int)kind}\n{nativeKey}\n{created}");
        var identityDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var album = String(model, "album");
        var albumArtist = String(model, "albumartist");
        var association = isItem ? Value(model, "album_id") : none;
        var path = isItem ? Value(model, "path") : none;
        var length = isItem ? Value(model, "length") : none;
        var fields = Fields(model, isItem);
        return new NativeEntityRecord(kind, nativeKey, isItem ? String(model, "title") : album,
            isItem ? String(model, "artist") : albumArtist, album, albumArtist,
            association == none ? null : python.Number(association), path == none ? null : RelativePath(path),
            Genre(model), Integer(model, "year"), Integer(model, "track"), Integer(model, "disc"),
            length == none ? 0 : python.Decimal(length), identityDigest, fields);
    }

    /// <summary>Reads an optional text field from a native model.</summary>
    internal string String(nint model, string field)
    {
        var value = Value(model, field);
        return value == none ? string.Empty : python.Text(value);
    }

    /// <summary>Decodes a typed metadata field for a stock beets model assignment.</summary>
    internal nint ToPython(NativeField field)
    {
        return field.Kind switch
        {
            NativeFieldKind.Null when field.Value is null => none,
            NativeFieldKind.Text when field.Value is not null => python.Str(field.Value),
            NativeFieldKind.Integer when long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer) => python.Int(integer),
            NativeFieldKind.Decimal when double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) => python.Float(value),
            NativeFieldKind.Boolean when field.Value is "true" or "false" => python.Bool(field.Value == "true"),
            NativeFieldKind.Bytes when field.Value is not null => python.WriteBytes(Convert.FromBase64String(field.Value)),
            NativeFieldKind.Json when field.Value is not null => python.Method(json, "loads", python.Str(field.Value)),
            _ => throw new ArgumentException("The approved native metadata field is malformed.")
        };
    }

    /// <summary>Builds typed fields for creating or updating a beets model without touching the linked audio.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume uses the same model values for staged and incremental metadata.</remarks>
    internal Dictionary<string, nint> ModelFields(NativeEntityRecord record, Func<string, bool> include)
    {
        var fields = new Dictionary<string, nint>(StringComparer.Ordinal);
        foreach (var field in record.Fields.Where(field => include(field.Name)))
            fields.Add(field.Name, field.Name == "artpath" && field.Value is not null ? PathValue(field.Value) : ToPython(field));

        fields["album"] = python.Str(record.Album);
        fields["albumartist"] = python.Str(record.AlbumArtist);
        fields["genre"] = python.Str(record.Genre);
        fields["year"] = python.Int(record.Year);
        if (record.Kind == NativeEntityKind.Item)
        {
            fields["title"] = python.Str(record.Title);
            fields["artist"] = python.Str(record.Artist);
            fields["album_id"] = record.AlbumNativeKey is { } album ? python.Int(album) : none;
            fields["path"] = record.RelativeAudioPath is { } path ? PathValue(path) : python.WriteBytes([]);
            fields["track"] = python.Int(record.TrackNumber);
            fields["disc"] = python.Int(record.DiscNumber);
            fields["length"] = python.Float(record.DurationSeconds);
        }
        return fields;
    }

    /// <summary>Converts an approved relative path to the operating system's native file-name bytes.</summary>
    internal nint PathValue(string relative) => python.Method(operatingSystem, "fsencode", python.Str(ResolvePath(relative)));

    /// <summary>Resolves a portable relative path without permitting traversal or root substitution.</summary>
    internal string ResolvePath(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Any(part => string.IsNullOrEmpty(part) || part is "." or ".." || part.IndexOfAny(['\\', ':', '\0']) >= 0))
            throw new ArgumentException("The approved native path is malformed.");
        return Path.Combine(musicRoot, Path.Combine(parts));
    }

    private NativeField[] Fields(nint model, bool isItem)
    {
        var keys = python.Call(python.Attr(model, "keys"), [], isItem
            ? new Dictionary<string, nint>(StringComparer.Ordinal) { ["with_album"] = python.Bool(false) } : null);
        var result = new List<NativeField>();
        foreach (var key in python.Rows(keys))
        {
            var name = python.Text(key);
            if (name is "id" or "album_id" or "path" || IsReservedMetadataField(name)) continue;
            var value = python.Get(model, name);
            if (name == "artpath" && value != none)
            {
                var art = RelativePath(value);
                if (art is not null) result.Add(new NativeField(name, NativeFieldKind.Text, art));
                continue;
            }
            result.Add(Field(name, value));
        }
        return result.OrderBy(field => field.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Identifies reserved owner-only fields that may never be exported or submitted as metadata.</summary>
    internal static bool IsReservedMetadataField(string name) => name.StartsWith(OperationFieldPrefix, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "beetsman_operation", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, BaselineEntityField, StringComparison.OrdinalIgnoreCase);

    private NativeField Field(string name, nint value)
    {
        var type = python.Text(python.Attr(python.Attr(value, "__class__"), "__name__"));
        return type switch
        {
            "NoneType" => new NativeField(name, NativeFieldKind.Null, null),
            "str" => new NativeField(name, NativeFieldKind.Text, python.Text(value)),
            "int" => new NativeField(name, NativeFieldKind.Integer, python.Number(value).ToString(CultureInfo.InvariantCulture)),
            "float" => new NativeField(name, NativeFieldKind.Decimal, python.Decimal(value).ToString("R", CultureInfo.InvariantCulture)),
            "bool" => new NativeField(name, NativeFieldKind.Boolean, python.Truth(value) ? "true" : "false"),
            "bytes" => new NativeField(name, NativeFieldKind.Bytes, Convert.ToBase64String(python.ReadBytes(value))),
            _ => new NativeField(name, NativeFieldKind.Json, python.Text(python.Call(python.Attr(json, "dumps"), [value],
                new Dictionary<string, nint>(StringComparer.Ordinal) { ["sort_keys"] = python.Bool(true), ["allow_nan"] = python.Bool(false) })))
        };
    }

    private string? RelativePath(nint value)
    {
        // Unrepresentable file names still have browsable owner-native records.
        string path;
        try { path = python.Text(python.Method(operatingSystem, "fsdecode", value)); }
        catch (InvalidOperationException) { return null; }
        if (path.Length == 0) return null;
        var relative = Path.GetRelativePath(musicRoot, Path.IsPathFullyQualified(path) ? path : Path.Combine(musicRoot, path));
        if (Path.IsPathFullyQualified(relative) || relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private nint Value(nint model, string name) => python.Method(model, "get", python.Str(name), none);

    private nint DirectValue(nint model, NativeEntityKind kind, string name) => kind == NativeEntityKind.Item
        ? python.Method(model, "get", python.Str(name), none, python.Bool(false)) : Value(model, name);

    /// <summary>Reads stock multiple genres, with compatibility for catalogs that retained only the legacy value.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-bulk-review use the actual beets 2.14.1 owner field.</remarks>
    private string Genre(nint model)
    {
        var values = Value(model, "genres");
        var genre = values == none ? string.Empty : string.Join("; ", python.Rows(values).Select(python.Text));
        return string.IsNullOrEmpty(genre) ? String(model, "genre") : genre;
    }

    private int Integer(nint model, string name)
    {
        var value = Value(model, name);
        return value == none ? 0 : checked((int)python.Number(value));
    }

}
