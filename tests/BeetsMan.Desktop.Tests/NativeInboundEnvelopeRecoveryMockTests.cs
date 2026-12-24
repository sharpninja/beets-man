using System.Security.Cryptography;
using JsonSerializer = System.Text.Json.JsonSerializer;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the durable original metadata delivery independently of the approved recipient intent and its native outcome.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation, TR-LIBRARYREPLICA-ARCH-001#ac-contract and TEST-LIBRARYREPLICA-001#ac-mock-then-bind require recovery without a sender resend.</remarks>
public sealed class NativeInboundEnvelopeRecoveryMockTests
{
    public enum Scenario { BeforeApply, PreviouslyApplied, SameValueForeign, Revoked, OtherRecipient, OtherCatalog, OtherSnapshot, ChangedCursor,
        ChangedSource, Unsupported, LegacyHashOnly }

    private static readonly Scope Original = new(new(Guid.Parse("077dffcf-6e3a-455d-b6e2-90db5298b674"),
        Guid.Parse("e6a8e6f0-d102-48b8-945f-99f2b9c382da"), Guid.Parse("e4a05375-819e-4d3c-bb57-b443b1084d18"),
        Guid.Parse("14415ecd-732b-47bd-8ac2-ec5b1e080641")),
        Guid.Parse("20dcaeae-02ee-48bd-a491-026bacf079f9"), Guid.Parse("94d0544a-5a0a-43b6-8755-6e0469e549ba"),
        Guid.Parse("72c324e6-a73c-4eae-90e8-14a176691a28"), 8);
    private static readonly Manifest Source = new(Original, "Before", "After", "author-approved-digest");

    public static TheoryData<string, Scenario> Scenarios
    {
        get
        {
            var result = new TheoryData<string, Scenario>();
            foreach (var scenario in Enum.GetValues<Scenario>())
            {
                result.Add("direct", scenario);
                result.Add("registered", scenario);
            }
            return result;
        }
    }

    /// <summary>Reopens the exact prepared delivery and classifies the native owner before publishing any resulting acceptance.</summary>
    /// <remarks>2026-12-05: The accepted cases advance one exact ordered position; unsupported, stale, and legacy rows do not call the native owner.</remarks>
    [Theory]
    [MemberData(nameof(Scenarios))]
    public void PreparedNativeInboundRecoversFromOwningStateWithoutSenderResend(string route, Scenario scenario)
    {
        var directory = Directory.CreateTempSubdirectory("beets-inbound-envelope-mock-");
        try
        {
            var path = Path.Combine(directory.FullName, "approval.db");
            var expectedBytes = JsonSerializer.SerializeToUtf8Bytes(Source);
            var savedBytes = scenario == Scenario.ChangedSource ? JsonSerializer.SerializeToUtf8Bytes(Source with { Accepted = "Other" }) : expectedBytes;
            using (var initial = new LiteDatabase(path))
            {
                var published = new BsonDocument
                {
                    ["_id"] = Source.Scope.Key.Operation,
                    ["RecipientApprovalDigest"] = Digest("recipient approval and before state"u8),
                    ["SourceFingerprint"] = Digest(expectedBytes),
                    ["State"] = "Prepared",
                    ["Transport"] = route
                };
                if (scenario != Scenario.LegacyHashOnly)
                    published["Original"] = new BsonDocument { ["Version"] = scenario == Scenario.Unsupported ? 91 : 1, ["Body"] = savedBytes };
                initial.GetCollection<BsonDocument>("prepared_metadata").Insert(published);
            }

            var current = Current(scenario);
            var file = new NativeOwner(scenario switch
            {
                Scenario.PreviouslyApplied => new("After", Original.Key.Operation),
                Scenario.SameValueForeign => new("After", Guid.NewGuid()),
                _ => new("Before", null)
            });
            var before = file.Readback;
            var first = Resume(path, route, current, file);
            var second = Resume(path, route, current with { Cursor = first.Cursor }, file);

            var accepted = scenario is Scenario.BeforeApply or Scenario.PreviouslyApplied;
            var due = scenario == Scenario.BeforeApply ? 1 : 0;
            Assert.Equal(accepted ? "accepted" : Expected(scenario), first.Result);
            Assert.Equal(accepted ? "already-accepted" : Expected(scenario), second.Result);
            Assert.Equal(accepted ? Original.Position : current.Cursor, second.Cursor);
            Assert.Equal(due, file.Effects);
            Assert.Equal(accepted ? new Readback("After", Original.Key.Operation) : before, file.Readback);
            Assert.Equal(scenario is Scenario.BeforeApply or Scenario.PreviouslyApplied or Scenario.SameValueForeign ? 1 : 0, file.Reads);
            Assert.Equal(0, first.ResendRequests + second.ResendRequests);
            Assert.Equal(accepted, first.DurableAcknowledgment);
            Assert.False(second.DurableAcknowledgment);
            Assert.Equal(scenario is Scenario.BeforeApply or Scenario.PreviouslyApplied or Scenario.SameValueForeign ? 1 : 0, first.DecodedEnvelopes);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static CurrentAuthority Current(Scenario scenario) => scenario switch
    {
        Scenario.Revoked => new(Original, false, 7),
        Scenario.OtherRecipient => new(Original with { Recipient = Guid.NewGuid() }, true, 7),
        Scenario.OtherCatalog => new(Original with { Catalog = Guid.NewGuid() }, true, 7),
        Scenario.OtherSnapshot => new(Original with { Snapshot = Guid.NewGuid() }, true, 7),
        Scenario.ChangedCursor => new(Original, true, 9),
        _ => new(Original, true, 7)
    };

    private static string Expected(Scenario scenario) => scenario switch
    {
        Scenario.SameValueForeign => "held-conflict",
        Scenario.Revoked or Scenario.OtherRecipient or Scenario.OtherCatalog or Scenario.OtherSnapshot or Scenario.ChangedCursor => "authority-changed",
        Scenario.ChangedSource => "source-proof-changed",
        Scenario.Unsupported => "unsupported-envelope",
        Scenario.LegacyHashOnly => "awaiting-original",
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    private static RecoveryResult Resume(string path, string route, CurrentAuthority authority, NativeOwner worker)
    {
        using var reopened = new LiteDatabase(path);
        var journal = reopened.GetCollection<BsonDocument>("prepared_metadata");
        var persisted = journal.FindById(Original.Key.Operation);
        RecoveryResult Stop(string code, int decoded = 0) => new(code, authority.Cursor, false, 0, decoded);
        if (persisted["State"].AsString == "Accepted") return Stop("already-accepted");
        if (persisted["State"].AsString == "Conflict") return Stop("held-conflict");
        if (!authority.Active || authority.Scope != Original || authority.Cursor != Original.Position - 1 ||
            !string.Equals(persisted["Transport"].AsString, route, StringComparison.Ordinal)) return Stop("authority-changed");
        if (persisted["Original"].IsNull) return Stop("awaiting-original");
        var original = persisted["Original"].AsDocument;
        if (!original["Version"].IsInt32 || original["Version"].AsInt32 != 1)
            return Stop("unsupported-envelope");
        var body = original["Body"].AsBinary;
        if (!string.Equals(persisted["SourceFingerprint"].AsString, Digest(body), StringComparison.Ordinal) ||
            !string.Equals(persisted["RecipientApprovalDigest"].AsString, Digest("recipient approval and before state"u8), StringComparison.Ordinal))
            return Stop("source-proof-changed");
        if (JsonSerializer.Deserialize<Manifest>(body) is not { } envelope || envelope.Scope != authority.Scope)
            return Stop("source-proof-changed", 1);
        var proof = worker.Inspect();
        if ((string.Equals(proof.Value, envelope.Accepted, StringComparison.Ordinal) && proof.Operation != envelope.Scope.Key.Operation) ||
            (!string.Equals(proof.Value, envelope.Before, StringComparison.Ordinal) && !string.Equals(proof.Value, envelope.Accepted, StringComparison.Ordinal)))
        {
            persisted["State"] = "Conflict";
            journal.Update(persisted);
            return Stop("held-conflict", 1);
        }
        if (string.Equals(proof.Value, envelope.Before, StringComparison.Ordinal))
            worker.Apply(envelope.Accepted, envelope.Scope.Key.Operation);
        persisted["State"] = "Accepted";
        persisted["Cursor"] = authority.Scope.Position;
        Assert.True(journal.Update(persisted));
        return new("accepted", authority.Scope.Position, true, 0, 1);
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private sealed record Scope(ScopedRecoveryKey Key, Guid Recipient, Guid Catalog, Guid Snapshot, long Position);
    private sealed record Manifest(Scope Scope, string Before, string Accepted, string Approval);
    private sealed record CurrentAuthority(Scope Scope, bool Active, long Cursor);
    private sealed record Readback(string Value, Guid? Operation);
    private sealed record RecoveryResult(string Result, long Cursor, bool DurableAcknowledgment, int ResendRequests, int DecodedEnvelopes);
    private sealed class NativeOwner(Readback first)
    {
        internal Readback Readback { get; private set; } = first;
        internal int Effects { get; private set; }
        internal int Reads { get; private set; }

        internal Readback Inspect()
        {
            Reads++;
            return Readback;
        }

        internal void Apply(string value, Guid key)
        {
            Readback = new(value, key);
            Effects++;
        }
    }
}
