using System.Text.Json;
using BeetsMan.Desktop.Bootstrap;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the registered host and identity inputs used by a native desktop launch.</summary>
/// <remarks>2026-11-26: Preserve the provisioned identity and OS credential reference for FR-RECORDS-001#ac-register and FR-FILESYNC-001#ac-layouts.</remarks>
public sealed class HostProfileLaunchTests
{
    private static readonly Guid Library = Guid.Parse("4da00000-0000-0000-0000-000000000011");
    private static readonly Guid Instance = Guid.Parse("4da00000-0000-0000-0000-000000000012");
    private static readonly Uri Host = new("https://music.test:8443/");
    private const string Reference = "beets-test-desktop";

    /// <summary>Exercises the expected binding and a rejected substitution of the instance identity.</summary>
    /// <remarks>2026-11-26: Prove the native launch asserts the registered origin before binding its profile reader.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public void LaunchRetainsExactRegistrationMockGate(bool substituteIdentity)
    {
        var root = Path.Combine(Path.GetTempPath(), "beets-test-share");
        var observed = substituteIdentity ? Library : Instance;
        void Verify() => VerifyBinding(Host, Library, observed, Reference, [root], root);
        if (substituteIdentity)
        {
            var rejected = Assert.ThrowsAny<XunitException>(Verify);
            Assert.Contains("provisioned origin", rejected.Message, StringComparison.Ordinal);
        }
        else
            Verify();
    }

    /// <summary>Reads the provisioned descriptor and rejects invalid endpoint and storage scopes.</summary>
    /// <remarks>2026-11-26: Bind the same FR-RECORDS-001#ac-register checks to the production launcher configuration.</remarks>
    [Theory]
    [InlineData("https://music.test:8443/", false)]
    [InlineData("http://music.test:8443/", true)]
    [InlineData("https://wrong@music.test:8443/", true)]
    [InlineData("https://music.test:8443/?scope=unexpected", true)]
    [Trait("Category", "Integration")]
    public void HostProfileUsesProvisionedIdentityAndHttps(string endpoint, bool invalid)
    {
        var directory = Directory.CreateTempSubdirectory("beets-host-profile-");
        try
        {
            var settings = Path.Combine(directory.FullName, "appsettings.json");
            var roots = Path.Combine(directory.FullName, "share");
            Assert.Null(DesktopHostProfile.Read(settings));
            File.WriteAllText(Path.Combine(directory.FullName, DesktopHostProfile.FileName), JsonSerializer.Serialize(new
            {
                Endpoint = endpoint, LibraryId = Library, InstanceId = Instance, CredentialReference = Reference, SharedRoots = new[] { roots }
            }));
            if (invalid)
                Assert.Throws<InvalidDataException>(() => DesktopHostProfile.Read(settings));
            else
            {
                var profile = Assert.IsType<DesktopHostProfile>(DesktopHostProfile.Read(settings));
                VerifyBinding(profile.Endpoint, profile.LibraryId, profile.InstanceId, profile.CredentialReference, profile.SharedRoots, roots);
            }
            Assert.False(File.Exists(settings));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void VerifyBinding(Uri host, Guid library, Guid instance, string reference, IEnumerable<string> roots, string root)
    {
        Assert.Equal(Host, host);
        Assert.Equal(Library, library);
        Assert.True(instance == Instance, "The native launcher must keep the provisioned origin.");
        Assert.Equal(Reference, reference);
        Assert.Equal([root], roots);
    }
}
