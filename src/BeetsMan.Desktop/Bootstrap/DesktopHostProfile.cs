using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.LocalCredentials;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Describes a provisioned host endpoint and registered desktop identity.</summary>
/// <remarks>2026-11-26: Open the configured desktop against the existing authenticated host for FR-RECORDS-001#ac-register and FR-FILESYNC-001#ac-playlist-drop.</remarks>
internal sealed record DesktopHostProfile(Uri Endpoint, Guid LibraryId, Guid InstanceId, string CredentialReference,
    ImmutableArray<string> SharedRoots = default)
{
    internal const string FileName = "host-connection.json";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>Reads the optional connection descriptor beside the per-user settings file.</summary>
    /// <exception cref="InvalidDataException">The descriptor is present and its registration fields or paths are invalid.</exception>
    /// <remarks>2026-11-26: Keep credential values in the OS store and keep profile readback independent of appsettings repair.</remarks>
    internal static DesktopHostProfile? Read(string settingsPath)
    {
        var path = Path.Combine(Path.GetDirectoryName(settingsPath)!, FileName);
        try
        {
            using var file = File.OpenRead(path);
            var profile = JsonSerializer.Deserialize<DesktopHostProfile>(file, Options);
            if (profile is not { Endpoint.IsAbsoluteUri: true } || profile.Endpoint.Scheme != Uri.UriSchemeHttps ||
                profile.Endpoint.Host.Length == 0 || profile.Endpoint.UserInfo.Length != 0 ||
                profile.Endpoint.Query.Length != 0 || profile.Endpoint.Fragment.Length != 0 ||
                profile.LibraryId == Guid.Empty || profile.InstanceId == Guid.Empty ||
                !OperatingSystemCredentialLookup.IsReference(profile.CredentialReference) ||
                (!profile.SharedRoots.IsDefault && profile.SharedRoots.Any(root => string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root))))
                throw new InvalidDataException("The desktop host profile is invalid.");
            return profile.SharedRoots.IsDefault ? profile with { SharedRoots = [] } : profile;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException exception) { throw new InvalidDataException("The desktop host profile is invalid.", exception); }
    }
}
