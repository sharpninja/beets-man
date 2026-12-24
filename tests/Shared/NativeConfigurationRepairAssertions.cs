using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks native configuration repair against snapshots of the owning binding and existing files.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience, ac-inspection and ac-native-readonly-open preserve the existing owner before and after a file-choice review.</remarks>
internal static class NativeConfigurationRepairAssertions
{
    internal sealed record Owner(Guid Profile, Guid Library, Guid Catalog, string Configuration, string Database, string Music,
        Guid? Migration, long Revision);
    internal sealed record State(Owner Owner, string CatalogDigest, string[] Media, int NativeWrites, int BindingWrites, bool Open);

    internal static void KeepsOwner(State before, State after)
    {
        Assert.Equal(before.Owner, after.Owner);
        Assert.Equal(before.BindingWrites, after.BindingWrites);
        PreservesNative(before, after);
    }

    internal static void Repaired(State before, State after, string expectedConfiguration)
    {
        Assert.Equal(before.Owner with { Configuration = expectedConfiguration, Revision = before.Owner.Revision + 1 }, after.Owner);
        Assert.Equal(before.BindingWrites + 1, after.BindingWrites);
        Assert.True(after.Open);
        PreservesNative(before, after);
    }

    private static void PreservesNative(State before, State after)
    {
        Assert.Equal(before.CatalogDigest, after.CatalogDigest);
        Assert.Equal(before.Media, after.Media);
        Assert.Equal(before.NativeWrites, after.NativeWrites);
    }
}
