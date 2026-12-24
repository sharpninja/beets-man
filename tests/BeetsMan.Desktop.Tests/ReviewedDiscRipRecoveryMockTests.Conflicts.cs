using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using IOPath = System.IO.Path;
using static BeetsMan.Testing.ReviewedDiscRipAssertions;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipRecoveryMockTests
{
    /// <summary>Checks the reopened file against the reviewed job, approval and exact bytes at each handoff.</summary>
    [Theory]
    [InlineData("PublishedReplay", "Job")]
    [InlineData("PublishedReplay", "Approval")]
    [InlineData("PublishedReplay", "Bytes")]
    [InlineData("PublishedHandoff", "Job")]
    [InlineData("PublishedHandoff", "Approval")]
    [InlineData("PublishedHandoff", "Bytes")]
    [InlineData("NativeImport", "Job")]
    [InlineData("NativeImport", "Approval")]
    [InlineData("NativeImport", "Bytes")]
    public void InterruptedRipRejectsConflictingPublishedOrNativeOutput(string destination, string conflict)
    {
        var target = Enum.Parse<Destination>(destination);
        var kind = Enum.Parse<Conflict>(conflict);
        VerifyCollision(ExerciseCollision(target, kind, ""), target, kind, First, Digest(Pcm));
    }

    [Theory]
    [InlineData("PublishedReplay", "Bytes", "trust-published-bytes", "must not acknowledge publication")]
    [InlineData("PublishedHandoff", "Approval", "ignore-published-handoff", "Preserve the reviewed staged output")]
    [InlineData("NativeImport", "Job", "reuse-conflicting-native", "must not acknowledge publication")]
    [InlineData("NativeImport", "Bytes", "overwrite-conflicting-native", "Preserve the reviewed staged output")]
    public void InterruptedRipRejectsConflictingPublishedOrNativeOutputRejectsWrongRecovery(
        string destination, string conflict, string fault, string reason)
    {
        var target = Enum.Parse<Destination>(destination);
        var kind = Enum.Parse<Conflict>(conflict);
        var observed = ExerciseCollision(target, kind, fault);
        Assert.Contains(reason, Assert.ThrowsAny<XunitException>(() =>
            VerifyCollision(observed, target, kind, First, Digest(Pcm))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InterruptedRipReopensAndReusesPublishedOutputRejectsNativeEffectAtCancel()
    {
        var observed = ExerciseRestart(cancel: true, "cancel-imports-output");
        Assert.Contains("Cancel must leave zero native files before a separate import review",
            Assert.ThrowsAny<XunitException>(() => VerifyRestart(observed, First, cancels: true)).Message, StringComparison.Ordinal);
    }

    private static Collision ExerciseCollision(Destination target, Conflict conflict, string fault)
    {
        var root = Directory.CreateTempSubdirectory("beets-task4-optical-collision-");
        try
        {
            var events = new List<string>();
            var interrupted = new OwnedJob(root.FullName, events, "");
            interrupted.Capture("interrupt");
            var reviewed = new OwnedJob(root.FullName, events, "");
            _ = reviewed.Publish(loseAck: target == Destination.PublishedReplay);
            if (target != Destination.PublishedReplay) reviewed.ReviewImport();

            var occupying = PreExistingFile(reviewed.State, conflict);
            var path = IOPath.Combine(root.FullName, target == Destination.NativeImport ? "imported" : "published", FileName(First));
            File.WriteAllBytes(path, occupying);
            var observer = new OwnedJob(root.FullName, [], "");
            var before = observer.State;
            var beforeFiles = observer.ObservePlacement();
            var operation = new OwnedJob(root.FullName, [], fault);
            var returned = false;
            if (target == Destination.PublishedReplay) returned = operation.Publish(loseAck: false) is not null;
            else operation.Import(loseAck: false);
            var readback = new OwnedJob(root.FullName, [], "");
            return new(before, readback.State, beforeFiles, readback.ObservePlacement(), returned, operation.Transcript);
        }
        finally { root.Delete(recursive: true); }
    }

    private static byte[] PreExistingFile(Job scopedJob, Conflict conflict)
    {
        var existing = new Packet(
            conflict == Conflict.Job ? Guid.Parse("c83c958f-6e22-4ef3-bf7c-fd41d403367e") : scopedJob.Id,
            conflict == Conflict.Approval ? Guid.Parse("9fcf18ce-50d0-49b8-a542-d37ca1df67fb") : scopedJob.Review,
            First, Pcm.ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(existing);
        return conflict == Conflict.Bytes ? [.. bytes, (byte)'\n'] : bytes;
    }
}
