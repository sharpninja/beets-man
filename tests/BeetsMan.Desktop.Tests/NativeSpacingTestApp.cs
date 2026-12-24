using Avalonia;
using Avalonia.Headless;
using BeetsMan.Desktop.Views;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(BeetsMan.Desktop.Tests.NativeSpacingTestApp))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace BeetsMan.Desktop.Tests;

/// <summary>Mounts the production spacing resources for the typed preference workflow.</summary>
/// <remarks>2026-12-05: Exercise TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout and TEST-SETTINGS-002#ac-ui-whitespace-desktop in the headless test host.</remarks>
public sealed class NativeSpacingTestApp : Avalonia.Application
{
    public const string CollectionName = "Native Library spacing resources";

    /// <summary>Registers the actual application spacing resource dictionary before mounting controls.</summary>
    public override void Initialize() => DesktopSpacing.Initialize(this);

    /// <summary>Creates the isolated Avalonia test dispatcher without a platform display or physical input.</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<NativeSpacingTestApp>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true });
}

/// <summary>Serializes changes to the process-wide Avalonia resource locator.</summary>
[CollectionDefinition(NativeSpacingTestApp.CollectionName, DisableParallelization = true)]
public sealed class NativeSpacingTestCollection
{
}
