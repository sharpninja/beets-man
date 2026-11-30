namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Identifies accepted startup milestones in the redacted diagnostics stream.</summary>
/// <remarks>2026-11-26: Share event codes between startup and SCR03 for FR-CONFIG-001#ac-overrides and ac-logs.</remarks>
internal static class DesktopDiagnosticEvents
{
    internal const int SettingsResolved = 1002;
    internal const int CatalogOpened = 1003;
    internal const int SettingsReloaded = 1004;
}
