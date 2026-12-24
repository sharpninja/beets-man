using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeIntake;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeImportBatchHoldScenario;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the deferred import receipt contract against independent mock outcomes before changing production.</summary>
/// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind and FR-LIBRARY-002#ac-batch-commit enforce held private results.</remarks>
public sealed class NativeImportBatchHoldMockTests
{
    [Theory]
    [InlineData("Complete")]
    [InlineData("HistoricalFailed")]
    [InlineData("TerminalChild")]
    [InlineData("PendingReceipt")]
    [InlineData("PendingOwner")]
    [InlineData("MissingSource")]
    [InlineData("SourceOrder")]
    [InlineData("MemberOrder")]
    [InlineData("MemberIdentity")]
    [InlineData("MemberDigest")]
    [InlineData("MissingMember")]
    [InlineData("UnauthorizedSkip")]
    public void DeferredReceiptOnlyReleasesApprovedFinalEffects(string kind)
    {
        var test = Create(kind);
        Verify(test, new TestPublisher().Inspect(test.Received, test.Intent));
    }

    [Theory]
    [InlineData("TerminalChild")]
    [InlineData("PendingReceipt")]
    [InlineData("MissingMember")]
    public void RejectsTheFormerEnvelopeOnlyBatchRelease(string kind)
    {
        var test = Create(kind);
        Assert.IsType<Outcome<NativeImportReceipt>.Success>(test.Received);
        Assert.Contains(StatusGuard, Assert.Throws<TrueException>(() => Verify(test, new Outcome<bool>.Success(true))).Message);
    }

    private sealed class TestPublisher
    {
        public Outcome<bool> Inspect(Outcome<NativeImportReceipt> response, NativeApprovedImportIntent approval)
        {
            if (response is Outcome<NativeImportReceipt>.DependencyFailure dependency)
                return new Outcome<bool>.DependencyFailure(dependency.Code, dependency.Retryable);
            var receipt = Assert.IsType<Outcome<NativeImportReceipt>.Success>(response).Value;
            var expected = approval.Sources.Select(row => row.Source).ToArray();
            var reported = receipt.Sources.Where(row => expected.Any(input => input.Id == row.Source.Id)).ToArray();
            if (!expected.SequenceEqual(reported.Select(row => row.Source)))
                return new Outcome<bool>.DependencyFailure(ReceiptMismatch, false);
            foreach (var (source, result) in approval.Sources.Zip(reported))
            {
                if (result.Disposition is NativeImportDisposition.Pending or NativeImportDisposition.Failed)
                    return new Outcome<bool>.DependencyFailure(result.Diagnostic!, false);
                var matches = result.Disposition switch
                {
                    NativeImportDisposition.Skipped => source.Source.Name is "Explicit skip" && result.Files.IsEmpty,
                    NativeImportDisposition.Duplicate => source.Source.Name is "Known duplicate" && result.Files.IsEmpty,
                    NativeImportDisposition.Imported => result.Files.SequenceEqual(source.Members.Select((member, index) => new NativeImportPublishedFile(
                        member.MemberId, source.Plan!.Members[index].Proposed.RelativeAudioPath!, member.MediaSha256, member.MediaSize))),
                    _ => false
                };
                if (!matches)
                    return new Outcome<bool>.DependencyFailure(ReceiptMismatch, false);
            }
            return new Outcome<bool>.Success(true);
        }
    }
}
