using BeetsMan.Desktop.Application.Configuration;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class SettingsViewModel
{
    /// <summary>Projects the recorded native startup result only after resolving the same local owner.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience and ac-legacy-selection use the existing Library Settings recovery actions.</remarks>
    internal async Task<bool> BeginNativeStartupRecoveryAsync(NativeLibraryActivation? startup, string? failureCode, CancellationToken token)
    {
        await LoadNativeCatalogSetupAsync(token);
        if (token.IsCancellationRequested || !NativeSetupUsesLocalOwner || NativeSetupBinding is not { } owner)
            return false;
        if (startup is { RequiresMigration: true } && startup.Binding == owner)
        {
            NativeSetupActivation = startup;
            return true;
        }
        if (failureCode is null || (failureCode != "native-catalog-unavailable" && !NativeConfigurationRepairErrors.IsRepairable(failureCode)))
            return false;
        RecordNativeRepairAvailability(owner, failureCode);
        return true;
    }
}
