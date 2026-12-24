using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.RegisteredSetupPresentationEvidence;

namespace BeetsMan.Desktop.Tests;

/// <summary>Pins the Registered setup presentation interactions before their Toolkit and CQRS bindings are exercised.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment, ac-baseline-resume and ac-recovery-snapshot.</remarks>
public sealed class RegisteredSetupToolkitMockTests
{
    [Theory]
    [InlineData("exact", null)]
    [InlineData("discard reviewed root", "chosen root survives approval")]
    [InlineData("foreign actor", "selected recipient")]
    [InlineData("invent admission", "original persisted admission")]
    [InlineData("resume before confirmation", "explicit metadata confirmation")]
    public void ReloadsTheExactRecipientAndOwnedAdmission(string variant, string? expectedRejection)
    {
        var mock = new SetupPresentationMock(variant);
        Check(expectedRejection, () => Reload(mock.ReloadRecipient()));
    }

    [Theory]
    [InlineData("exact", null)]
    [InlineData("new operation", "original metadata operation")]
    [InlineData("new catalog", "original local catalog and root")]
    [InlineData("new root", "original local catalog and root")]
    [InlineData("early publish", "only owning receipt")]
    public void MetadataConfirmationRetriesTheSamePersistedOperation(string variant, string? expectedRejection)
    {
        var mock = new SetupPresentationMock(variant);
        Check(expectedRejection, () => Resume(mock.ConfirmMetadata()));
    }

    [Theory]
    [InlineData("retained", null)]
    [InlineData("missing", null)]
    [InlineData("wrong lookup", "exact recovery lookup")]
    [InlineData("recapture retained", "only a confirmed missing snapshot")]
    [InlineData("capture wrong operation", "original recovery operation")]
    [InlineData("foreign candidate", "foreign projection")]
    [InlineData("close different snapshot", "exact close target")]
    [InlineData("close without owner acknowledgment", "confirmed disposal")]
    [InlineData("late close overwrites selection", "selected projection remains")]
    public void RecoveryUsesAnExactReadOnlyLookupAndClose(string variant, string? expectedRejection)
    {
        var mock = new SetupPresentationMock(variant);
        Check(expectedRejection, () => Recover(mock.Recover()));
    }

    private static void Check(string? expectedRejection, Action assert)
    {
        if (expectedRejection is null)
            assert();
        else
            Assert.Contains(expectedRejection, Assert.ThrowsAny<XunitException>(assert).Message, StringComparison.Ordinal);
    }

    private sealed class SetupPresentationMock(string variant)
    {
        internal ReloadTrace ReloadRecipient()
        {
            var chosenRoot = Root;
            var activeTerms = variant == "foreign actor" ? OtherActor : Recipient;
            var retainedRoot = variant == "discard reviewed root" ? Guid.Empty : chosenRoot;
            var admittedAtRestart = variant == "invent admission" ? OtherSnapshot : Snapshot;
            var writesBeforeConfirmation = variant == "resume before confirmation" ? 1 : 0;
            return new(activeTerms, retainedRoot, new(admittedAtRestart, Catalog, Root), writesBeforeConfirmation);
        }

        internal ResumeTrace ConfirmMetadata()
        {
            var original = new Admission(
                variant == "new operation" ? OtherSnapshot : Snapshot,
                variant == "new catalog" ? OtherCatalog : Catalog,
                variant == "new root" ? OtherRoot : Root);
            return new(original, WasInteractionBlocked: true, PublishedWithoutReceipt: variant == "early publish");
        }

        internal RecoveryTrace Recover()
        {
            var retained = variant != "missing" && variant != "capture wrong operation";
            return new(Lookup: variant == "wrong lookup" ? OtherSnapshot : Recovery,
                WasRetained: retained, Capture: !retained || variant == "recapture retained"
                    ? (variant == "capture wrong operation" ? OtherSnapshot : Recovery) : null,
                ForeignShown: variant == "foreign candidate",
                Close: variant == "close different snapshot" ? OtherSnapshot : Recovery,
                HidWithoutConfirmedDispose: variant == "close without owner acknowledgment",
                ClearedLaterSelection: variant == "late close overwrites selection");
        }
    }
}

internal static class RegisteredSetupPresentationEvidence
{
    internal static readonly Guid Library = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056701");
    internal static readonly Guid Recipient = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056702");
    internal static readonly Guid Host = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056703");
    internal static readonly Guid OtherActor = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056704");
    internal static readonly Guid Agreement = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056705");
    internal static readonly Guid Catalog = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056706");
    internal static readonly Guid OtherCatalog = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056707");
    internal static readonly Guid Root = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056708");
    internal static readonly Guid OtherRoot = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056709");
    internal static readonly Guid Snapshot = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056710");
    internal static readonly Guid OtherSnapshot = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056711");
    internal static readonly Guid Recovery = Guid.Parse("96153bf3-2e47-64bf-9732-272283f61bd3");

    internal sealed record Admission(Guid OperationId, Guid LocalCatalogId, Guid RootId);
    internal sealed record ReloadTrace(Guid VisibleRecipient, Guid RootAfterApproval, Admission Persisted, int MetadataWritesBeforeApproval);
    internal sealed record ResumeTrace(Admission Written, bool WasInteractionBlocked, bool PublishedWithoutReceipt);
    internal sealed record RecoveryTrace(Guid Lookup, bool WasRetained, Guid? Capture, bool ForeignShown, Guid Close,
        bool HidWithoutConfirmedDispose, bool ClearedLaterSelection);

    internal static void Reload(ReloadTrace trace)
    {
        Assert.True(trace.VisibleRecipient == Recipient, "The selected recipient must remain the authenticated desktop.");
        Assert.True(trace.RootAfterApproval == Root, "The chosen root survives approval of the same exact terms.");
        Assert.True(trace.Persisted == new Admission(Snapshot, Catalog, Root), "Reload the original persisted admission.");
        Assert.True(trace.MetadataWritesBeforeApproval == 0, "Metadata requires an explicit metadata confirmation.");
    }

    internal static void Resume(ResumeTrace trace)
    {
        Assert.True(trace.Written.OperationId == Snapshot, "Reuse the original metadata operation after restart.");
        Assert.True(trace.Written.LocalCatalogId == Catalog && trace.Written.RootId == Root, "Write the original local catalog and root.");
        Assert.True(trace.WasInteractionBlocked, "Show a logical wait while confirming metadata.");
        Assert.True(!trace.PublishedWithoutReceipt, "Publish only owning receipt data.");
    }

    internal static void Recover(RecoveryTrace trace)
    {
        Assert.True(trace.Lookup == Recovery, "Read the exact recovery lookup derived from the source snapshot.");
        Assert.True(trace.Capture.HasValue != trace.WasRetained, "Capture only a confirmed missing snapshot.");
        Assert.True(trace.Capture is null || trace.Capture == Recovery, "Reuse the original recovery operation.");
        Assert.False(trace.ForeignShown, "Do not show a foreign projection.");
        Assert.True(trace.Close == Recovery, "Send the exact close target to the owner.");
        Assert.False(trace.HidWithoutConfirmedDispose, "Hide only on confirmed disposal.");
        Assert.False(trace.ClearedLaterSelection, "A later selected projection remains visible.");
    }
}
