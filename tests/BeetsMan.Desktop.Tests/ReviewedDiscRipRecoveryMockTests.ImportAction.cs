using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.ReviewedDiscRipAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipRecoveryMockTests
{
    /// <summary>Verifies that a completed disc projection creates the import action even under a held write.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind protect immediate native intake review.</remarks>
    [Fact]
    public void ImportActionRemainsPresentWhileThePublicationWriteIsHeld() => ObserveImportAction("");

    [Theory]
    [InlineData("omit-held-action", "The eligible import action must remain present while its owning write is held.")]
    [InlineData("ignore-write-lease", "The import action must honor the owning command's disabled state.")]
    public void ImportActionRejectsWrongWriteOwnerProjection(string fault, string rejection)
    {
        var failure = Assert.ThrowsAny<XunitException>(() => ObserveImportAction(fault));
        Assert.Contains(rejection, failure.Message, StringComparison.Ordinal);
    }

    private static void ObserveImportAction(string fault)
    {
        var view = new TestImportProjection(fault);
        view.ProjectJob(published: false, hasImportTarget: true);
        VerifyImportActionState(false, false, view.ActionVisible, view.ActionEnabled);
        view.SetWriteHeld(true);
        view.ProjectJob(published: true, hasImportTarget: true);
        VerifyImportActionState(true, false, view.ActionVisible, view.ActionEnabled);
        view.SetWriteHeld(false);
        VerifyImportActionState(true, true, view.ActionVisible, view.ActionEnabled);
        view.ProjectJob(published: true, hasImportTarget: false);
        VerifyImportActionState(false, false, view.ActionVisible, view.ActionEnabled);
        view.ProjectJob(published: true, hasImportTarget: false, hasPreparedDraft: true);
        VerifyImportActionState(true, false, view.ActionVisible, view.ActionEnabled);
    }

    private sealed class TestImportProjection(string fault)
    {
        private bool offersImport;
        private bool writeHeld;

        internal bool ActionVisible { get; private set; }
        internal bool ActionEnabled { get; private set; }

        internal void ProjectJob(bool published, bool hasImportTarget, bool hasPreparedDraft = false)
        {
            offersImport = published && hasImportTarget;
            ActionVisible = hasPreparedDraft || offersImport && (fault != "omit-held-action" || !writeHeld);
            UpdateCommand();
        }

        internal void SetWriteHeld(bool held)
        {
            writeHeld = held;
            UpdateCommand();
        }

        private void UpdateCommand() =>
            ActionEnabled = ActionVisible && offersImport && (!writeHeld || fault == "ignore-write-lease");
    }
}
