using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies which display backend the normal desktop entry point chooses.</summary>
/// <remarks>2026-11-26: Preserve FR-CONFIG-001#ac-defaults on Omarchy Wayland and ordinary X11 starts.</remarks>
public sealed class DesktopBackendTests
{
    /// <summary>Scopes the initial Wayland framebuffer fallback to the affected graphics environment.</summary>
    /// <remarks>2026-11-26: Verify the Omarchy renderer decision for FR-CONFIG-001#ac-defaults.</remarks>
    [Theory]
    [InlineData("Hyprland", true, true)]
    [InlineData("Omarchy:Hyprland", true, true)]
    [InlineData("Hyprland", false, false)]
    [InlineData("GNOME", true, false)]
    [InlineData(null, true, false)]
    public void SoftwareFallbackIsScoped(string? desktop, bool nvidiaDriver, bool expected) =>
        Assert.Equal(expected, Program.UsesSoftwareWayland(desktop, nvidiaDriver));

    /// <summary>Requires a usable Wayland display on Linux and preserves the existing selection elsewhere.</summary>
    /// <remarks>2026-11-26: Reject native Wayland on Windows, X11 sessions and missing displays.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("linux only", "X11 session")]
    [InlineData("environment only", "non-Linux host")]
    [InlineData("missing display", "missing display socket name")]
    [InlineData("production", null)]
    public void StartupSelectsTheSessionDisplay(string fixture, string? rejected)
    {
        bool Select(bool linux, string? session, string? display) => fixture switch
        {
            "production" => Program.UsesWayland(linux, session, display),
            "linux only" => linux && !string.IsNullOrWhiteSpace(display),
            "environment only" => session == "wayland" && !string.IsNullOrWhiteSpace(display),
            "missing display" => linux && session == "wayland",
            _ => linux && session == "wayland" && !string.IsNullOrWhiteSpace(display)
        };

        void Verify()
        {
            Assert.True(Select(true, "wayland", "wayland-1"), "The Linux Wayland session uses its native display.");
            Assert.False(Select(true, "x11", "wayland-1"), "An explicit X11 session keeps its X display.");
            Assert.False(Select(false, "wayland", "wayland-1"), "A non-Linux host keeps its platform default.");
            Assert.False(Select(true, "wayland", null), "A missing display socket name keeps the platform default.");
            Assert.False(Select(true, "wayland", " "), "A blank display socket name keeps the platform default.");
        }

        if (rejected is null)
            Verify();
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }
}
