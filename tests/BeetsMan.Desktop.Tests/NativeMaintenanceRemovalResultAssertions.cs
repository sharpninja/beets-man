using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the approved catalog-only removal result against its independently verified audio identity.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove and TEST-NATIVELIBRARY-001#ac-mock-then-bind, native-remove-result.svg.</remarks>
internal static class NativeMaintenanceRemovalResultAssertions
{
    internal const string Guard = "Only a verified catalog removal may show its positively verified retained audio path.";
    internal const string Retained = "File retained at original path";
    internal sealed record Result(string? RemovedRecord, string? AudioPath, string? AudioEffect);

    internal static void Verify(Result expected, Result actual) => Assert.True(expected == actual, Guard);
}
