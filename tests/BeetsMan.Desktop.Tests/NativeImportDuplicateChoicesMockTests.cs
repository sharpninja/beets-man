using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines independent review and owning-effect observations for the three approved guided import duplicate choices.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and TEST-NATIVELIBRARY-001#ac-mock-then-bind retain the source, incumbent, exact action and observed recovery.</remarks>
public sealed class NativeImportDuplicateChoicesMockTests
{
    private const string Source = "source/Winter Signals/orbit.flac";
    private const string Target = "Juniper/Winter Signals/orbit.flac";
    private const string Sibling = "Juniper/Winter Signals/turn.flac";
    private const string Alternate = "Juniper/Winter Signals/orbit (2).flac";

    private static readonly Guid Scope = Guid.Parse("57c96a13-0181-4cc9-a1f0-79149c89b58a");
    private static readonly Guid NewItem = Guid.Parse("ced66576-163a-4e50-a25a-72ef2798ca40");
    private static readonly Guid PriorItem = Guid.Parse("29be0e2e-9f92-42d2-9db9-6da1554d9d39");
    private static readonly Guid PriorAlbum = Guid.Parse("aabe1752-93d1-4e1b-9bf1-a872443aa566");

    [Fact]
    public void KeepBothUsesAnEmptyOwnedDestinationAndPreservesTheDuplicate() =>
        VerifyKeep(Observe(Choice.KeepBoth));

    [Fact]
    public void ReplaceKeepsTheExactNativeIdentityAndPreservesUnselectedFiles() =>
        VerifyReplace(Observe(Choice.Replace));

    [Fact]
    public void SkipKeepsSourceDuplicateAndOtherLibraryRecordsUnchanged()
    {
        var actual = Observe(Choice.Skip);
        Assert.True(actual.Accepted);
        Assert.Equal(actual.Before, actual.After);
        Assert.Empty(actual.Mutations);
        VerifyReplay(actual);
    }

    [Theory]
    [InlineData("new-file-generation")]
    [InlineData("changed-file-bytes")]
    [InlineData("new-native-revision")]
    [InlineData("different-destination")]
    [InlineData("wrong-scope")]
    [InlineData("superseded-approval")]
    public void ReplaceRejectsStaleOrForeignTargetWithoutOwningEffects(string condition) =>
        VerifyRejected(Observe(Choice.Replace, change: condition), condition);

    [Fact]
    public void InterruptedReplaceRestoresExactIncumbentBeforeFurtherApproval()
    {
        var actual = Observe(Choice.Replace, change: "write-interrupted");
        Assert.False(actual.Accepted);
        Assert.Equal(actual.Before, actual.After);
        Assert.Equal(["reserve-exact-file", "restore-exact-file"], actual.Mutations);
        Assert.True(actual.PreservedOriginal);
    }

    [Theory]
    [InlineData("overwrite-with-keep", "keep-both-preserves-incumbent")]
    [InlineData("replace-new-id", "replace-keeps-native-identity")]
    [InlineData("replace-ignores-stamp", "new-file-generation")]
    [InlineData("replace-touches-sibling", "replace-preserves-sibling")]
    [InlineData("replace-force-replays", "replay-does-not-repeat-effects")]
    public void WrongOwnerCannotSatisfyDuplicateApproval(string fault, string expected)
    {
        var wrong = fault == "overwrite-with-keep" ? Observe(Choice.KeepBoth, fault) :
            Observe(Choice.Replace, fault, fault == "replace-ignores-stamp" ? "new-file-generation" : null);
        var rejection = Assert.ThrowsAny<XunitException>(() =>
        {
            if (fault == "overwrite-with-keep") VerifyKeep(wrong);
            else if (fault == "replace-ignores-stamp") VerifyRejected(wrong, "new-file-generation");
            else VerifyReplace(wrong);
        });
        Assert.StartsWith("[" + expected + "]", rejection.Message);
    }

    private static Trace Observe(Choice choice, string? fault = null, string? change = null)
    {
        var actualEffects = new List<string>();
        var files = new FileOwner(actualEffects);
        var catalog = new CatalogOwner(actualEffects);
        var handler = new ReviewOwner(files, catalog, fault);
        var initial = handler.Preview(Scope, Source, Target);
        var approved = handler.Revise(initial, choice);
        var callsBeforeReview = actualEffects.Count;
        switch (change)
        {
            case "new-file-generation": files.ExternalChange(Target, "original-bytes", generation: 2); break;
            case "changed-file-bytes": files.ExternalChange(Target, "competitor-bytes", generation: 1); break;
            case "new-native-revision": catalog.ExternalRevision(Target); break;
            case "different-destination": approved = approved with { Target = Sibling }; break;
            case "wrong-scope": approved = approved with { Owner = Guid.NewGuid() }; break;
            case "superseded-approval": handler.Revise(approved, Choice.Skip); break;
        }
        var before = ObserveOwners();
        var accepted = handler.TryApply(approved, change == "write-interrupted");
        var after = ObserveOwners();
        var mutations = actualEffects.ToArray();
        if (accepted) Assert.True(handler.TryApply(approved, false));
        return new(initial, approved, before, after, ObserveOwners(), accepted, callsBeforeReview, mutations,
            actualEffects.ToArray(), files.PreservedExactOriginal);

        State ObserveOwners() => new(files.Observed(Source), files.Observed(Target), files.Observed(Alternate), files.Observed(Sibling),
            catalog.Observed(Target), catalog.Observed(Alternate), catalog.Observed(Sibling));
    }

    private static void VerifyKeep(Trace actual)
    {
        Assert.True(actual.Accepted);
        Assert.Equal(0, actual.MutationsDuringReview);
        Check(actual.Before.Target == actual.After.Target && actual.Before.Existing == actual.After.Existing, "keep-both-preserves-incumbent");
        Check(actual.Approved.Revision == actual.Proposed.Revision + 1 && actual.Approved.Token != actual.Proposed.Token,
            "choice-versioned");
        Check(actual.After.Alternate?.Bytes == actual.Before.Source?.Bytes && actual.After.Added?.Item == NewItem &&
            actual.After.Added?.Item != actual.Before.Existing?.Item, "keep-both-creates-distinct-owned-item");
        Check(actual.Before.Source == actual.After.Source && actual.Before.Sibling == actual.After.Sibling &&
            actual.Before.Unselected == actual.After.Unselected, "keep-both-preserves-unselected");
        Assert.Equal(["publish-absent-alternate", "insert-distinct-native-item"], actual.Mutations);
        VerifyReplay(actual);
    }

    private static void VerifyReplace(Trace actual)
    {
        Assert.True(actual.Accepted);
        Assert.Equal(0, actual.MutationsDuringReview);
        Check(actual.Approved.Revision == actual.Proposed.Revision + 1 && actual.Approved.Token != actual.Proposed.Token,
            "choice-versioned");
        Check(actual.After.Existing?.Item == actual.Before.Existing?.Item &&
            actual.After.Existing?.Album == actual.Before.Existing?.Album, "replace-keeps-native-identity");
        Check(actual.Before.Sibling == actual.After.Sibling && actual.Before.Unselected == actual.After.Unselected,
            "replace-preserves-sibling");
        Check(actual.After.Target?.Bytes == actual.Before.Source?.Bytes && actual.Before.Source == actual.After.Source &&
            actual.After.Alternate is null && actual.After.Added is null, "replace-only-approved-destination");
        Check(actual.PreservedOriginal, "replace-protects-original");
        Assert.Equal(["reserve-exact-file", "publish-replacement", "update-exact-native-item"], actual.Mutations);
        VerifyReplay(actual);
    }

    private static void VerifyRejected(Trace actual, string reason)
    {
        Check(!actual.Accepted && actual.Before == actual.After && actual.Mutations.Length == 0, reason);
        Assert.Equal(0, actual.MutationsDuringReview);
        Assert.Equal(actual.Mutations, actual.ReplayMutations);
    }

    private static void VerifyReplay(Trace actual) =>
        Check(actual.After == actual.Replayed && actual.Mutations.SequenceEqual(actual.ReplayMutations, StringComparer.Ordinal),
            "replay-does-not-repeat-effects");

    private static void Check(bool condition, string reason) => Assert.True(condition, $"[{reason}]");

    private enum Choice { None, KeepBoth, Replace, Skip }
    private sealed record FileStamp(string Bytes, int Generation);
    private sealed record NativeStamp(Guid Item, Guid Album, int Revision);
    private sealed record Review(Guid Owner, string Input, string Target, FileStamp Source, FileStamp Current, NativeStamp Native,
        int Revision, Guid Token, Choice Decision, string? Alternative);
    private sealed record State(FileStamp? Source, FileStamp? Target, FileStamp? Alternate, FileStamp? Sibling,
        NativeStamp? Existing, NativeStamp? Added, NativeStamp? Unselected);
    private sealed record Trace(Review Proposed, Review Approved, State Before, State After, State Replayed, bool Accepted,
        int MutationsDuringReview, string[] Mutations, string[] ReplayMutations, bool PreservedOriginal);

    private sealed class FileOwner(List<string> calls)
    {
        private readonly Dictionary<string, FileStamp> files = new(StringComparer.Ordinal)
        {
            [Source] = new("incoming-bytes", 1), [Target] = new("original-bytes", 1), [Sibling] = new("unrelated-bytes", 1)
        };
        private FileStamp? reserved;
        internal bool PreservedExactOriginal { get; private set; }
        internal FileStamp? Observed(string path) => files.GetValueOrDefault(path);
        internal void ExternalChange(string path, string bytes, int generation) => files[path] = new(bytes, generation);

        internal void Publish(string path, FileStamp source, bool malformed)
        {
            calls.Add("publish-absent-alternate");
            if (malformed) files[path] = source;
            else files.Add(path, source);
        }

        internal void Reserve(string path, FileStamp expected)
        {
            calls.Add("reserve-exact-file");
            reserved = files[path];
            PreservedExactOriginal = reserved == expected;
            files.Remove(path);
        }

        internal void Restore(string path)
        {
            calls.Add("restore-exact-file");
            files.Add(path, reserved!);
            reserved = null;
        }

        internal void Replace(string path, FileStamp source)
        {
            calls.Add("publish-replacement");
            files.Add(path, source);
        }
    }

    private sealed class CatalogOwner(List<string> calls)
    {
        private readonly Dictionary<string, NativeStamp> records = new(StringComparer.Ordinal)
        {
            [Target] = new(PriorItem, PriorAlbum, 4), [Sibling] = new(Guid.NewGuid(), PriorAlbum, 3)
        };
        internal NativeStamp? Observed(string path) => records.GetValueOrDefault(path);
        internal void ExternalRevision(string path) => records[path] = records[path] with { Revision = records[path].Revision + 1 };

        internal void Insert(string path)
        {
            calls.Add("insert-distinct-native-item");
            records.Add(path, new(NewItem, Guid.NewGuid(), 1));
        }

        internal void Update(string path, NativeStamp expected, bool newIdentity)
        {
            calls.Add("update-exact-native-item");
            records[path] = new(newIdentity ? NewItem : expected.Item, expected.Album, expected.Revision + 1);
        }
    }

    private sealed class ReviewOwner(FileOwner files, CatalogOwner catalog, string? fault)
    {
        private Review? current;
        private Guid? completed;

        internal Review Preview(Guid owner, string input, string target) => current =
            new(owner, input, target, files.Observed(input)!, files.Observed(target)!, catalog.Observed(target)!, 1, Guid.NewGuid(), Choice.None, null);

        internal Review Revise(Review review, Choice choice) => current = review with
        {
            Revision = review.Revision + 1, Token = Guid.NewGuid(), Decision = choice,
            Alternative = choice == Choice.KeepBoth ? Alternate : null
        };

        internal bool TryApply(Review input, bool interrupted)
        {
            if (completed == input.Token)
            {
                if (fault == "replace-force-replays") catalog.Update(input.Target, input.Native, false);
                return true;
            }
            if (current != input || input.Decision == Choice.None || files.Observed(input.Input) != input.Source ||
                catalog.Observed(input.Target) != input.Native ||
                (fault != "replace-ignores-stamp" && files.Observed(input.Target) != input.Current))
                return false;
            if (input.Decision == Choice.Skip)
            {
                completed = input.Token;
                return true;
            }
            if (input.Decision == Choice.KeepBoth)
            {
                var alternative = input.Alternative!;
                if (files.Observed(alternative) is not null || catalog.Observed(alternative) is not null) return false;
                files.Publish(fault == "overwrite-with-keep" ? input.Target : alternative, input.Source,
                    fault == "overwrite-with-keep");
                catalog.Insert(alternative);
            }
            else
            {
                files.Reserve(input.Target, input.Current);
                if (interrupted)
                {
                    files.Restore(input.Target);
                    return false;
                }
                files.Replace(input.Target, input.Source);
                catalog.Update(input.Target, input.Native, fault == "replace-new-id");
                if (fault == "replace-touches-sibling") catalog.ExternalRevision(Sibling);
            }
            completed = input.Token;
            return true;
        }
    }
}
