using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies the ownership proof retained by a successful native tag publication.</summary>
/// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001
/// keep the exact new file verifiable across publication and independent reopen.</remarks>
internal static class NativeTagPublicationAssertions
{
    /// <summary>Requires the prepared, reopened and returned proofs to identify the same new file.</summary>
    /// <param name="original">The verified original file at the approved destination.</param>
    /// <param name="prepared">The new file whose full proof was persisted before publication.</param>
    /// <param name="reopened">An independent observation after publishing and closing the candidate.</param>
    /// <param name="returned">The result returned to the caller as accepted.</param>
    internal static void Verify(
        NativeMaintenanceMedia original,
        NativeMaintenanceMedia prepared,
        NativeMaintenanceMedia reopened,
        NativeMaintenanceMedia returned)
    {
        Assert.Equal(original.RelativePath, prepared.RelativePath);
        Assert.NotEqual(original.OwnerIdentity, prepared.OwnerIdentity);
        Assert.NotEqual(original.Sha256, prepared.Sha256);
        Assert.Equal(prepared, reopened);
        Assert.Equal(prepared, returned);
    }

    /// <summary>Checks recovery of a Windows proof persisted before creation-time continuity was enforced.</summary>
    /// <param name="original">The verified original retained in the operation's quarantine.</param>
    /// <param name="earlierProof">The prepared file proof recorded by the earlier implementation.</param>
    /// <param name="reopened">An independent observation of the already published replacement.</param>
    /// <param name="returned">The accepted recovered proof returned by the owner.</param>
    internal static void VerifyWindowsRecovery(
        NativeMaintenanceMedia original,
        NativeMaintenanceMedia earlierProof,
        NativeMaintenanceMedia reopened,
        NativeMaintenanceMedia returned)
    {
        var originalFields = original.OwnerIdentity.Split(':');
        var preparedFields = earlierProof.OwnerIdentity.Split(':');
        var reopenedFields = reopened.OwnerIdentity.Split(':');

        Assert.Equal(4, originalFields.Length);
        Assert.Equal(4, preparedFields.Length);
        Assert.Equal(4, reopenedFields.Length);
        Assert.Equal("win", originalFields[0]);
        Assert.Equal(originalFields[1], preparedFields[1]);
        Assert.Equal(preparedFields[..3], reopenedFields[..3]);
        Assert.Equal(originalFields[3], reopenedFields[3]);
        Assert.NotEqual(preparedFields[3], reopenedFields[3]);
        Assert.Equal(earlierProof with { OwnerIdentity = reopened.OwnerIdentity }, reopened);
        Verify(original, reopened, reopened, returned);
    }}
