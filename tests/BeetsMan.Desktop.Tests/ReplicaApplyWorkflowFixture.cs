using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BeetsMan.Desktop.Tests;

/// <summary>Observes the full approved inbound operation from admission through owning-store readback and acknowledgment.</summary>
/// <remarks>2026-12-05: Bind both directed transports to typed ports for TR-LIBRARYREPLICA-ARCH-001#ac-contract and FR-LIBRARYREPLICA-001#ac-durable-reconciliation.</remarks>
internal sealed class ReplicaApplyWorkflowFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-mock-apply-workflow-");
    private readonly List<Observation> calls = [];
    private readonly List<Operation> acknowledgments = [];
    private readonly Dictionary<(string Transport, string Library, string Catalog, string Agreement),
        IReplicaAgreementWorkflow> admissions = [];

    /// <summary>Identifies the full authorized scope and exact owning value of an inbound edit.</summary>
    internal sealed record Operation(string Transport, string Library, string Catalog, string Agreement,
        string Origin, string Id, string Kind, string StableId, int ExpectedRevision, string Value);
    internal sealed record Observation(string Operation, string Boundary, string Scope, string Detail);
    internal sealed record NativeIdentifier(string Library, string Catalog, string Kind, string StableId, int NativeId);
    internal sealed record OwnerValue(Operation Intent, int? NativeId, int ObservedRevision, string Value);
    internal sealed record DeliveryCheckpoint(string Library, string Catalog, string Agreement, string Origin, string Operation, int Revision);

    internal IReadOnlyList<Observation> Observed => calls;
    internal IReadOnlyList<Operation> Acknowledgments => acknowledgments;

    /// <summary>Registers the recorded enrollment admitted for one exact transport and catalog scope.</summary>
    /// <remarks>2026-12-05: Preserve persisted consent in TR-LIBRARYREPLICA-ARCH-001#ac-contract before owner lookup.</remarks>
    internal void Register(string transport, string library, string catalog, string agreement, IReplicaAgreementWorkflow enrollment) =>
        admissions.Add((transport, library, catalog, agreement), enrollment);

    /// <summary>Reads the immutable prepared journal for one scoped operation, or null when it does not exist.</summary>
    /// <remarks>2026-12-05: Distinguish colliding operation IDs for FR-LIBRARYREPLICA-001#ac-durable-reconciliation.</remarks>
    internal Operation? ReadPrepared(Operation operation)
    {
        var file = Artifact(operation, "intent");
        return File.Exists(file) ? JsonSerializer.Deserialize<Operation>(File.ReadAllText(file)) : null;
    }

    /// <summary>Seeds an independent revision observed at the actual target owner.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract cannot accept stale native or app owner state.</remarks>
    internal void SeedOwner(Operation operation, int revision, int? nativeId)
    {
        File.WriteAllText(OwnerArtifact(operation, OwnerKind(operation)), JsonSerializer.Serialize(new OwnerValue(operation, nativeId, revision, "Before")));
    }

    /// <summary>Reads the latest durable state for the scoped native or listener entity.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract reads the same owner from distinct operations.</remarks>
    /// <param name="operation">The scope and stable entity used to find its owner.</param>
    /// <returns>The persisted entity or null if it has not been created.</returns>
    internal OwnerValue? ReadOwner(Operation operation)
    {
        var file = OwnerArtifact(operation, OwnerKind(operation));
        return File.Exists(file) ? JsonSerializer.Deserialize<OwnerValue>(File.ReadAllText(file)) : null;
    }

    /// <summary>Reads the committed delivery checkpoint for one scoped operation.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract requires that a competing stale operation has no checkpoint.</remarks>
    /// <param name="operation">The scope and identity of the submitted operation.</param>
    /// <returns>The durable checkpoint, or null while the operation remains unacknowledged.</returns>
    internal DeliveryCheckpoint? ReadCheckpoint(Operation operation)
    {
        var file = Artifact(operation, "checkpoint");
        return File.Exists(file) ? JsonSerializer.Deserialize<DeliveryCheckpoint>(File.ReadAllText(file)) : null;
    }

    /// <summary>Applies an authorized scoped operation and acknowledges only its exact durable checkpoint.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract requires independently admitted scope, distinct owning-store readback, and no early acknowledgment.</remarks>
    internal void Apply(Operation inbound, string fault)
    {
        if (!Admit(inbound)) return;
        if (fault == "ack before readback") Acknowledge(inbound);
        var scope = Scope(inbound);
        var native = inbound.Kind is "Item" or "Album";
        var mapping = native ? Resolve(inbound, fault) : null;
        var intentPath = Artifact(inbound, "intent");
        var checkpoint = Artifact(inbound, "checkpoint");
        var committed = new DeliveryCheckpoint(inbound.Library, inbound.Catalog, inbound.Agreement, inbound.Origin, inbound.Id, inbound.ExpectedRevision + 1);
        if (File.Exists(intentPath) && ReadPrepared(inbound) != inbound)
        {
            Record(inbound, "journal:conflict", scope, inbound.Kind);
            return;
        }
        var retained = ReadOwner(inbound);
        if (retained is not null && retained.Intent == inbound && retained.NativeId == mapping?.NativeId &&
            retained.ObservedRevision == committed.Revision && retained.Value == inbound.Value &&
            File.Exists(checkpoint) && JsonSerializer.Deserialize<DeliveryCheckpoint>(File.ReadAllText(checkpoint)) == committed)
        {
            Acknowledge(inbound);
            return;
        }
        if ((retained?.ObservedRevision != inbound.ExpectedRevision && fault != "ignore newer entity state") ||
            retained?.NativeId != mapping?.NativeId)
        {
            Record(inbound, "owner:stale", scope, inbound.Kind);
            return;
        }
        File.WriteAllText(intentPath, JsonSerializer.Serialize(inbound));
        Record(inbound, "journal:prepared", scope, inbound.Kind);
        var chosenOwner = native || fault == "listener uses native" ? "native" : "listener";
        var owner = OwnerArtifact(inbound, chosenOwner);
        var ownerId = fault == "wrong owner id" && native ? 999 : mapping?.NativeId;
        File.WriteAllText(owner, JsonSerializer.Serialize(new OwnerValue(inbound, ownerId, committed.Revision, inbound.Value)));
        Record(inbound, chosenOwner + ":apply", scope, mapping?.NativeId.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? inbound.Value);
        var verified = JsonSerializer.Deserialize<OwnerValue>(File.ReadAllText(owner));
        var journaled = JsonSerializer.Deserialize<Operation>(File.ReadAllText(intentPath));
        if (verified?.Intent != inbound || journaled != inbound || verified.NativeId != mapping?.NativeId ||
            verified.ObservedRevision != committed.Revision || verified.Value != inbound.Value)
        {
            Record(inbound, chosenOwner + ":unverified", scope, inbound.Kind);
            return;
        }
        Record(inbound, chosenOwner + ":readback", scope, verified.Intent.Value);
        File.WriteAllText(checkpoint, JsonSerializer.Serialize(fault == "wrong checkpoint" ? committed with { Revision = inbound.ExpectedRevision } : committed));
        var readback = JsonSerializer.Deserialize<DeliveryCheckpoint>(File.ReadAllText(checkpoint));
        if (readback != committed)
        {
            Record(inbound, "checkpoint:unverified", scope, readback?.Operation ?? "");
            return;
        }
        Record(inbound, "checkpoint", scope, committed.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (fault != "ack before readback") Acknowledge(inbound);
    }

    public void Dispose() => directory.Delete(recursive: true);

    private bool Admit(Operation requested)
    {
        if (!admissions.TryGetValue((requested.Transport, requested.Library, requested.Catalog, requested.Agreement), out var signed) ||
            signed.ReadAccepted(requested.Agreement) is not { } terms ||
            terms.Source != requested.Origin || terms.Library != requested.Library || !signed.ReadOrTransfer(requested.Agreement))
        {
            Record(requested, "admission:denied", Scope(requested), requested.Transport);
            return false;
        }
        Record(requested, "admission", Scope(requested), requested.Transport);
        return true;
    }

    private NativeIdentifier Resolve(Operation request, string fault)
    {
        NativeIdentifier[] known =
        [
            new("shared-library", "replica-catalog", "Item", "native-track", 19),
            new("shared-library", "replica-catalog", "Album", "native-album", 41),
            new("foreign-library", "foreign-catalog", "Item", "native-track", 71),
            new("foreign-library", "foreign-catalog", "Album", "native-album", 82)
        ];
        var target = known.Single(row => row.StableId == request.StableId && row.Kind == request.Kind &&
            (fault == "foreign native mapping" ? row.Library != request.Library : row.Library == request.Library && row.Catalog == request.Catalog));
        Record(request, "resolve", $"{target.Library}/{target.Catalog}/{request.Agreement}", $"{target.Kind}:{target.NativeId}");
        return target;
    }

    private void Acknowledge(Operation inbound)
    {
        acknowledgments.Add(inbound);
        Record(inbound, "acknowledge", Scope(inbound), inbound.Origin);
    }

    private void Record(Operation operation, string boundary, string scope, string detail) =>
        calls.Add(new(operation.Id, boundary, scope, detail));

    private static string Scope(Operation request) => $"{request.Library}/{request.Catalog}/{request.Agreement}";

    /// <summary>Selects the independent native or listener store for the target kind.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves owning paths for entity state.</remarks>
    private static string OwnerKind(Operation operation) => operation.Kind is "Item" or "Album" ? "native" : "listener";

    /// <summary>Identifies a durable owner independently of inbound operation and delivery identity.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract checks competing operation IDs against the same entity.</remarks>
    private string OwnerArtifact(Operation operation, string owner)
    {
        var identity = JsonSerializer.Serialize(new { operation.Library, operation.Catalog, operation.Kind, operation.StableId });
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(directory.FullName, $"owner-{owner}-{digest}.json");
    }

    private string Artifact(Operation operation, string kind)
    {
        var identity = JsonSerializer.Serialize(new { operation.Library, operation.Catalog, operation.Agreement, operation.Origin, operation.Id });
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(directory.FullName, $"{kind}-{digest}.json");
    }
}
