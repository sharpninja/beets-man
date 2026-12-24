using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Supplies attributable receipt and sealed approval observations to the deferred import publisher.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-LIBRARY-002#ac-batch-commit distinguish held outcomes from admitted results.</remarks>
internal static class NativeImportBatchHoldScenario
{
    internal const string TerminalDiagnostic = "native-import-replace-native-revision-changed";
    internal const string PendingDiagnostic = "native-import-native-result-unverified";
    internal const string ReceiptMismatch = "native-import-batch-receipt-mismatch";
    internal const string StatusGuard = "Batch release must match the original child result.";

    internal sealed record Case(LibraryBatchScope Scope, LibraryBatchReview Review, NativeApprovedImportIntent Intent,
        Guid Operation, Outcome<NativeImportReceipt> Received, string? Code, bool Retryable);

    internal static Case Create(string scenario)
    {
        var origin = Guid.NewGuid();
        var library = Guid.NewGuid();
        var review = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var owner = new NativeImportOwner(new(Guid.NewGuid(), library, Guid.NewGuid(), "beets.yaml", "catalog.db", "Library",
            new string('C', 64), null, 1), Guid.NewGuid(), origin, null);
        var approval = new NativeImportApproval(review, 3, Guid.NewGuid(), new string('B', 64));
        var first = new NativeImportSelectedSource(Guid.NewGuid(), 0, "Two reviewed members");
        var skipped = new NativeImportSelectedSource(Guid.NewGuid(), 2, "Explicit skip");
        var duplicate = new NativeImportSelectedSource(Guid.NewGuid(), 3, "Known duplicate");
        var members = new[]
        {
            new NativeImportMemberSource(Guid.NewGuid(), 0, "One.flac", new string('A', 64), 16),
            new NativeImportMemberSource(Guid.NewGuid(), 1, "Two.flac", new string('D', 64), 32)
        };
        var items = new[] { Item(101, "One", "Published/One.flac"), Item(102, "Two", "Published/Two.flac") };
        var pinned = members.Select((member, index) => new NativeImportGroupMember(member.MemberId, member.Ordinal, member.MediaSha256,
            member.MediaSize, ".flac", items[index])).ToArray();
        var plan = new NativeImportGroupPlan(NativeGuidedImportMode.Copy, new string('C', 64), pinned, null);
        var existing = Item(99, "Existing", "Library/Existing.flac");
        var intent = new NativeApprovedImportIntent(owner, approval,
        [
            new(first, "Incoming", null, [.. members], new(first.Id, NativeGuidedImportMode.Copy, ImportChoiceKind.KeepTags), plan),
            new(skipped, "Skipped", null, [], new(skipped.Id, NativeGuidedImportMode.Copy, ImportChoiceKind.Skip), null),
            new(duplicate, "Existing", null, [], new(duplicate.Id, NativeGuidedImportMode.Copy, ImportChoiceKind.KeepTags),
                plan with { Duplicate = new(null, [existing]) })
        ]);
        var files = members.Select((member, index) =>
            new NativeImportPublishedFile(member.MemberId, items[index].RelativeAudioPath!, member.MediaSha256, member.MediaSize)).ToArray();
        var accepted = new NativeImportSourceResult(first, NativeImportDisposition.Imported, null, [.. items], [.. files]);
        var keptDuplicate = new NativeImportSourceResult(duplicate, NativeImportDisposition.Duplicate, null, [existing], []);
        var keptSkip = new NativeImportSourceResult(skipped, NativeImportDisposition.Skipped, null, [], []);
        var prior = new NativeImportSourceResult(new(Guid.NewGuid(), 1, "Previously failed outside new approval"), NativeImportDisposition.Failed,
            null, [], [], "previous-diagnostic");
        var sources = scenario switch
        {
            "TerminalChild" => new[] { accepted with { Disposition = NativeImportDisposition.Failed, Files = [], Items = [], Diagnostic = TerminalDiagnostic }, keptSkip, keptDuplicate },
            "PendingReceipt" => [accepted with { Disposition = NativeImportDisposition.Pending, Files = [], Items = [], Diagnostic = PendingDiagnostic }, keptSkip, keptDuplicate],
            "HistoricalFailed" => [accepted, prior, keptSkip, keptDuplicate],
            "MissingSource" => [keptSkip, keptDuplicate],
            "SourceOrder" => [keptSkip, accepted, keptDuplicate],
            "MemberOrder" => [accepted with { Files = [files[1], files[0]], Items = [items[1], items[0]] }, keptSkip, keptDuplicate],
            "MemberIdentity" => [accepted with { Files = [files[0], files[1] with { MemberId = Guid.NewGuid() }] }, keptSkip, keptDuplicate],
            "MemberDigest" => [accepted with { Files = [files[0], files[1] with { Sha256 = new string('F', 64) }] }, keptSkip, keptDuplicate],
            "MissingMember" => [accepted with { Files = [files[0]], Items = [items[0]] }, keptSkip, keptDuplicate],
            "UnauthorizedSkip" => [accepted with { Disposition = NativeImportDisposition.Skipped, Files = [], Items = [] }, keptSkip, keptDuplicate],
            _ => [accepted, keptSkip, keptDuplicate]
        };
        Outcome<NativeImportReceipt> response = scenario is "PendingOwner"
            ? new Outcome<NativeImportReceipt>.DependencyFailure(PendingDiagnostic, true)
            : new Outcome<NativeImportReceipt>.Success(new(operation, approval, [.. sources]));
        var code = scenario switch
        {
            "Complete" or "HistoricalFailed" => null,
            "TerminalChild" => TerminalDiagnostic,
            "PendingReceipt" or "PendingOwner" => PendingDiagnostic,
            _ => ReceiptMismatch
        };
        return new(new(library, origin), new(new(Guid.NewGuid(), 2), Guid.NewGuid(),
            [new(operation, 1, new LibraryBatchChange.NativeImport(intent))]), intent, operation, response, code, scenario is "PendingOwner");
    }

    internal static void Verify(Case expected, Outcome<bool> actual)
    {
        if (expected.Code is null)
            Assert.True(actual is Outcome<bool>.Success { Value: true }, StatusGuard);
        else
            Assert.True(actual is Outcome<bool>.DependencyFailure failure &&
                string.Equals(failure.Code, expected.Code, StringComparison.Ordinal) && failure.Retryable == expected.Retryable, StatusGuard);
    }

    private static NativeEntityRecord Item(long id, string title, string path) =>
        new(NativeEntityKind.Item, id, title, "Artist", "", "", null, path, "", 0, (int)(id - 100), 0, 0, new string('A', 64), []);
}
