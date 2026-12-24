using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipRecoveryMockTests
{
    private static readonly byte[] UnsupportedPrimitiveExpected = [48, 203, 99, 7];
    private static readonly OpticalFileReceipt UnsupportedPrivate =
        new("captured.flac", Digest(UnsupportedPrimitiveExpected));

    /// <summary>Proves the unavailable primitive is an actionable outcome with the capture still private.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableOpticalPrimitivePreservesPrivateCaptureAndRejectsImport(bool unavailableAtCommit) =>
        VerifyUnsupportedOpticalPublication(StartupWithUnsupportedPrimitive(unavailableAtCommit, ""), UnsupportedPrivate);

    /// <summary>Rejects an incorrect retry outcome, lost capture, or falsely exposed draft after primitive failure.</summary>
    [Theory]
    [InlineData(false, "wrong-code", UnsupportedOpticalOutcomeGuard)]
    [InlineData(true, "drops-private", UnsupportedOpticalPrivateGuard)]
    [InlineData(true, "returns-draft", UnsupportedOpticalEffectsGuard)]
    public void UnavailableOpticalPrimitiveRejectsUnsafeRecovery(bool unavailableAtCommit, string fault, string expectedGuard)
    {
        var actual = StartupWithUnsupportedPrimitive(unavailableAtCommit, fault);
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyUnsupportedOpticalPublication(actual, UnsupportedPrivate));
        Assert.Contains(expectedGuard, rejection.Message, StringComparison.Ordinal);
    }

    private static UnsupportedOpticalPublication StartupWithUnsupportedPrimitive(bool unavailableAtCommit, string fault)
    {
        var root = Directory.CreateTempSubdirectory("beets-r3-optical-unsupported-mock-");
        try
        {
            var privateStage = Path.Combine(root.CreateSubdirectory("private").FullName, "captured.flac");
            var destination = root.CreateSubdirectory("output").FullName;
            var draft = Path.Combine(root.FullName, "import-draft.json");
            File.WriteAllBytes(privateStage, UnsupportedPrimitiveExpected);
            var diagnostic = "";
            try
            {
                using var candidate = OpenProtectedOwner(unavailableAtCommit);
                using var captured = File.OpenRead(privateStage);
                captured.CopyTo(candidate);
                RequestNativeCommit();
            }
            catch (PlatformNotSupportedException)
            {
                diagnostic = fault == "wrong-code" ? "media-publication-collision" : UnsupportedOpticalCode;
                if (fault == "drops-private")
                    File.Delete(privateStage);
                if (fault == "returns-draft")
                    File.WriteAllText(draft, "{\"import\":true}");
            }

            return new(diagnostic, diagnostic == UnsupportedOpticalCode,
                File.Exists(privateStage) ? new(Path.GetFileName(privateStage), Digest(File.ReadAllBytes(privateStage))) : null,
                Directory.GetFileSystemEntries(destination).Length, 0, File.Exists(draft));
        }
        finally { root.Delete(recursive: true); }
    }

    private static MemoryStream OpenProtectedOwner(bool available) =>
        available ? new MemoryStream() : throw new PlatformNotSupportedException("The fixture target cannot create an owned candidate.");

    private static void RequestNativeCommit() =>
        throw new PlatformNotSupportedException("The fixture target cannot commit the owned candidate.");
}
