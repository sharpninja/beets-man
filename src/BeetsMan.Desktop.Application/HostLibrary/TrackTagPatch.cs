using System.Collections.Immutable;
using System.Globalization;

namespace BeetsMan.Desktop.Application.HostLibrary;

/// <summary>Validates tag patches and applies their ordered values to a review snapshot.</summary>
/// <remarks>2026-11-30: Use the same edit rules in host and direct catalogs for FR-BEETS-001#ac-edit and FR-PEERSYNC-001#ac-committed-records.</remarks>
public static class TrackTagPatch
{
    /// <summary>Returns the canonical patch, including explicit clears, or null for invalid input.</summary>
    public static ImmutableSortedDictionary<string, string?>? Normalize(ImmutableDictionary<string, string?> request)
    {
        if (request is not { Count: > 0 })
            return null;
        var canonical = ImmutableSortedDictionary.CreateBuilder<string, string?>(StringComparer.Ordinal);
        foreach (var (field, source) in request)
        {
            var key = field.ToLowerInvariant();
            if (key is not ("title" or "artist" or "albumartist" or "album" or "year" or "disc" or "track" or "genre") ||
                canonical.ContainsKey(key) || source is { Length: > 4096 } || source?.Any(char.IsControl) == true)
                return null;
            var value = source;
            if (source is not null && key is ("year" or "disc" or "track"))
            {
                if (!int.TryParse(source, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0 ||
                    (key == "year" && number > 9999))
                    return null;
                value = number.ToString(CultureInfo.InvariantCulture);
            }
            canonical.Add(key, value);
        }
        return canonical.ToImmutable();
    }

    /// <summary>Applies patches in review order, removing fields explicitly cleared.</summary>
    public static ImmutableDictionary<string, string> Apply(IEnumerable<KeyValuePair<string, string>> baseline,
        IEnumerable<KeyValuePair<string, string?>> edits)
    {
        var tags = baseline.ToImmutableDictionary(StringComparer.Ordinal).ToBuilder();
        foreach (var (field, value) in edits)
        {
            if (string.IsNullOrEmpty(value))
                tags.Remove(field);
            else
                tags[field] = value;
        }
        return tags.ToImmutable();
    }
}
