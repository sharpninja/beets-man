using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace BeetsMan.Desktop.Adapters.Playback;

/// <summary>Reads compatibility information before requesting WASAPI RAW.</summary>
/// <remarks>2027-01-01: Avoid the attached Realtek APO version observed crashing audiodg during RAW initialization for TEST-PLAYBACKPROFILE-001#ac-raw-endpoint-crash-isolation.</remarks>
internal static class WindowsRawEndpointCompatibility
{
    private const string RenderEndpointPrefix = "{0.0.0.00000000}.";
    private const string EffectPropertyPrefix = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},";
    private const string RealtekEffect = "RltkAPOU642.dll";
    private static readonly Version CrashingEffectVersion = new(11, 0, 6000, 954);

    /// <summary>Checks declared RAW support and the registered endpoint effects without activating audio.</summary>
    /// <param name="endpoint">The Core Audio identifier of the selected render endpoint.</param>
    /// <returns>Whether RAW can be requested on this endpoint.</returns>
    [SupportedOSPlatform("windows")]
    internal static bool SupportsRaw(string endpoint)
    {
        if (!endpoint.StartsWith(RenderEndpointPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(endpoint.AsSpan(RenderEndpointPrefix.Length), "B", out var id))
            return false;
        try
        {
            if (!WindowsCoreAudio.ReadDeclaredRawSupport(endpoint))
                return false;
            using var device = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{id:B}");
            if (device is null)
                return false;
            using var effects = device.OpenSubKey("FxProperties");
            return effects is null || !HasUnsafeEffect(effects);
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or SecurityException)
        {
            // Keep ordinary playback available if Windows cannot supply the metadata.
            return false;
        }
    }

    /// <summary>Checks the effect registrations attached to this endpoint without loading the DLLs.</summary>
    [SupportedOSPlatform("windows")]
    private static bool HasUnsafeEffect(RegistryKey effects)
    {
        foreach (var property in effects.GetValueNames())
        {
            if (!property.StartsWith(EffectPropertyPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var registrations = effects.GetValue(property) switch
            {
                string single => [single],
                string[] multiple => multiple,
                _ => Array.Empty<string>()
            };
            foreach (var registration in registrations)
            {
                if (!Guid.TryParse(registration, out var classId) || classId == Guid.Empty)
                    continue;
                using var server = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{classId:B}\InprocServer32");
                if (server?.GetValue(null) is not string module ||
                    !string.Equals(Path.GetFileName(module), RealtekEffect, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!Path.IsPathFullyQualified(module))
                    return true;
                var versionInfo = FileVersionInfo.GetVersionInfo(module);
                var version = new Version(versionInfo.FileMajorPart, versionInfo.FileMinorPart,
                    versionInfo.FileBuildPart, versionInfo.FilePrivatePart);
                if (IsUnsafeEffect(Path.GetFileName(module), version))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Matches the documented crash signature to an attached effect's file name and version.</summary>
    /// <param name="fileName">The effect DLL name.</param>
    /// <param name="version">Its installed file version.</param>
    /// <returns>Whether this effect must prevent a RAW request.</returns>
    internal static bool IsUnsafeEffect(string fileName, Version version) =>
        string.Equals(RealtekEffect, fileName, StringComparison.OrdinalIgnoreCase) && version.Equals(CrashingEffectVersion);
}
