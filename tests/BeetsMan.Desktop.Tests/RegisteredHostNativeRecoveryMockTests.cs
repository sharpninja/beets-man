using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using static BeetsMan.Testing.RegisteredHostNativeRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Specifies replay of Host-owned Registered proof without a resubmission by the Desktop.</summary>
/// <remarks>2026-12-05: Covers the versioned proof, distinct current approval, and exact original authority in the approved restart requirement.</remarks>
public sealed class RegisteredHostNativeRecoveryMockTests
{
    private static readonly Scope SourceScope = new(Id(1), Id(2), Id(3), Id(4), Id(5), Id(6), 7);
    private static readonly byte[] Canonical = Encode(SourceScope);
    private static readonly string Fingerprint = Hash(Canonical);
    private static readonly string HostApproval = new('B', 64);
    private const long StartingFeedHead = 41;

    /// <summary>Checks fresh and independently already applied owner states, including deliberate wrong fakes.</summary>
    /// <remarks>2026-12-05: The same observer separates author contact, native effect count, and durable publication.</remarks>
    [Theory]
    [InlineData(false, "", null)]
    [InlineData(true, "", null)]
    [InlineData(false, "sender resend", "without sender resend")]
    [InlineData(true, "repeat verified write", "before any new native write")]
    [InlineData(false, "skip commit", "exact verified owning transaction")]
    public void ReopensExactOwnerWithNoSenderResend(bool alreadyApplied, string defect, string? rejection)
    {
        var storage = ApprovedStorage();
        var reopened = new HostFake(storage, alreadyApplied);
        var actual = reopened.Resume(defect);
        AssertContract(rejection, () => ReplaysPreparedWithoutNewSource(actual, new(SourceScope, Fingerprint, HostApproval, StartingFeedHead, alreadyApplied)));
    }

    /// <summary>Rejects changed persisted source bytes and unauthorized current owners before calling the worker.</summary>
    /// <remarks>2026-12-05: Exercised faults separately cover author, agreement, snapshot, local catalog, position and schema.</remarks>
    [Theory]
    [InlineData("legacy", true, "", null)]
    [InlineData("future", true, "", null)]
    [InlineData("wrong version type", true, "", null)]
    [InlineData("malformed", false, "", null)]
    [InlineData("fingerprint", false, "", null)]
    [InlineData("library", false, "", null)]
    [InlineData("agreement", false, "", null)]
    [InlineData("actor", false, "", null)]
    [InlineData("operation", false, "", null)]
    [InlineData("catalog", false, "", null)]
    [InlineData("snapshot", false, "", null)]
    [InlineData("position", false, "", null)]
    [InlineData("revoked", false, "", null)]
    [InlineData("renewed", false, "", null)]
    [InlineData("missing baseline claim", false, "", null)]
    [InlineData("future", true, "decode unsupported", "before decoding")]
    [InlineData("actor", false, "invoke unverified worker", "must not touch the native owner")]
    [InlineData("missing baseline claim", false, "create claim", "cannot create a new baseline claim")]
    [InlineData("revoked", false, "publish without readback", "publication and acknowledgment unchanged")]
    public void LeavesUnavailableOrUnauthorizedEvidencePrepared(string damage, bool decodeForbidden, string defect, string? rejection)
    {
        var original = ApprovedStorage();
        var damaged = damage switch
        {
            "legacy" => original with { Format = null, Payload = null },
            "future" => original with { Format = 2 },
            "wrong version type" => original with { Format = "1" },
            "malformed" => original with { Payload = [(byte)'{'] },
            "fingerprint" => original with { Fingerprint = new('C', 64) },
            "library" => ReplaceSource(original, SourceScope with { Library = Id(11) }),
            "agreement" => ReplaceSource(original, SourceScope with { Agreement = Id(12) }),
            "actor" => ReplaceSource(original, SourceScope with { Author = Id(13) }),
            "operation" => ReplaceSource(original, SourceScope with { Operation = Id(14) }),
            "catalog" => ReplaceSource(original, SourceScope with { Catalog = Id(15) }),
            "snapshot" => ReplaceSource(original, SourceScope with { Snapshot = Id(16) }),
            "position" => ReplaceSource(original, SourceScope with { Position = 17 }),
            "revoked" => original with { Active = false },
            "renewed" => original with { CurrentScope = SourceScope with { Snapshot = Id(26) } },
            _ => original with { CurrentScope = null }
        };
        var result = new HostFake(damaged, false).Resume(defect);
        AssertContract(rejection, () => ProtectsHeldPreparation(result, StartingFeedHead, decodeForbidden));
    }

    private static void AssertContract(string? rejection, Action assertion)
    {
        if (rejection is null)
            assertion();
        else
            Assert.Contains(rejection, Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(Record.Exception(assertion)).Message,
                StringComparison.Ordinal);
    }

    private static Storage ApprovedStorage() => new(1, Canonical, Fingerprint, SourceScope, SourceScope, true);

    private static Storage ReplaceSource(Storage input, Scope replacement)
    {
        var payload = Encode(replacement);
        return input with { Payload = payload, Fingerprint = Hash(payload) };
    }

    private static byte[] Encode(Scope scope) => JsonSerializer.SerializeToUtf8Bytes(scope);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static Guid Id(int value) => new(value, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);

    private sealed record Storage(object? Format, byte[]? Payload, string Fingerprint, Scope PreparedOwner, Scope? CurrentScope, bool Active);

    private sealed class HostFake(Storage storage, bool alreadyApplied)
    {
        internal Observation Resume(string defect)
        {
            var scope = storage.PreparedOwner;
            var read = new WorkerCall("ReadOutcome", scope.Library, scope.Agreement, scope.Author, scope.Operation, HostApproval);
            Observation held = new(0, null, null, [], 0, StartingFeedHead, 0, null, false, 0);
            if (storage.Format is not 1 || storage.Payload is null)
                return defect == "decode unsupported" ? held with { DecodeCalls = 1 } : held;
            var loaded = held with { DecodeCalls = 1, ReadSourceFingerprint = Hash(storage.Payload) };
            Scope? source;
            try { source = JsonSerializer.Deserialize<Scope>(storage.Payload); }
            catch (JsonException) { return loaded; }
            loaded = loaded with { ClaimedSource = source };
            if (source != scope || loaded.ReadSourceFingerprint != storage.Fingerprint || !storage.Active || storage.CurrentScope != scope)
            {
                return defect switch
                {
                    "invoke unverified worker" => loaded with { WorkerCalls = [read] },
                    "create claim" => loaded with { AuthorizationClaimCreated = true },
                    "publish without readback" => loaded with { FeedHead = StartingFeedHead + 1, PublishedReceipts = 1, ReceiptScope = source },
                    _ => loaded
                };
            }
            var apply = !alreadyApplied || defect == "repeat verified write";
            return loaded with
            {
                WorkerCalls = apply ? [read, read with { Operation = "Apply" }] : [read],
                NativeEffects = apply ? 1 : 0,
                FeedHead = defect == "skip commit" ? StartingFeedHead : StartingFeedHead + 1,
                PublishedReceipts = defect == "skip commit" ? 0 : 1,
                ReceiptScope = defect == "skip commit" ? null : scope,
                RequestsToAuthor = defect == "sender resend" ? 1 : 0
            };
        }
    }
}
