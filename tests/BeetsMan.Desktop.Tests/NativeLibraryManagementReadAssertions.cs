using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks scoped native query, selection, and inspection observations across test providers.</summary>
/// <remarks>2026-12-12: Covers FR-NATIVELIBRARY-001#ac-native-query and ac-inspection, TR-NATIVELIBRARY-ARCH-001#ac-contract, and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
internal static class NativeLibraryManagementReadAssertions
{
    internal enum EntityKind { Item, Album }
    internal enum DiagnosticAction { ReviewConfiguration, ReviewNativeOperation }

    internal sealed record Owner(Guid Library, Guid Catalog, long Revision);
    internal sealed record Query(Owner Owner, EntityKind Kind, string[] Terms);
    internal sealed record QueryCase(Query Request, int[] Results, int[] SelectedItems);
    internal sealed record QueryObservation(Query Sent, int[] Results, Owner SelectionOwner, int[] SelectedItems);
    internal sealed record Statistics(int Items, int Albums, int Singletons, int DurationSeconds);
    internal sealed record Field(EntityKind Kind, string Name, bool Writable);
    internal sealed record Diagnostic(string Code, DiagnosticAction Action, string Detail, RecoveryTarget Target);
    internal sealed record Inspection(Owner Owner, Statistics? Statistics, Field[] Fields, Diagnostic? Diagnostic);
    internal sealed record NativeReadLocations(string Catalog, string Configuration, string[] IncludedConfigurations, string MusicRoot);
    internal sealed record FileObservation(string Path, long Length, string Digest);
    internal sealed record NativeReadSnapshot(FileObservation[] Catalog, FileObservation[] Configuration, FileObservation[] Media);
    internal sealed record RecoveryTarget(Owner Owner, string Catalog, string Configuration, string MusicRoot, string Subject, NativeWorkerOperation Operation);
    internal sealed record RecoveryInput(RecoveryTarget Target, string? SelectedConfiguration);
    internal sealed record RecoveryObservation(RecoveryTarget Target, string? SelectedConfiguration, FileObservation CheckedResource, Inspection? VerifiedInspection);
    internal sealed record RecoveryDispatch(Owner Owner, NativeWorkerRequest Request, string Adapter);
    internal sealed record RecoveryReadback(RecoveryDispatch Dispatched, NativeWorkerStatus Status, Inspection? Inspection);
    internal sealed record RecoveryProbe(string Adapter, Func<RecoveryReadback[]> ReadOwner);

    /// <summary>Supplies observable query, inspection and read-only recovery interactions for either test or native owners.</summary>
    internal interface INativeLibraryReadPort
    {
        Task<QueryObservation> ReadAsync(Query request);
        Task<Inspection> InspectAsync(Owner owner);
        Task<RecoveryObservation> PreviewRecoveryAsync(RecoveryInput input);
    }

    internal const string CatalogUnchanged = "preserve native data at the exact catalog and sidecar paths";
    internal const string ConfigurationUnchanged = "preserve native data at the exact configuration and include paths";
    internal const string MediaUnchanged = "preserve native data and every file under the exact media root";
    internal const string ExplainAction = "explain the next available action";
    internal const string ExactRecoveryTarget = "recovery must target the exact selected library, location and native operation";
    internal const string ExactRecoveryRequest = "the recovery preview must observe the exact manually chosen resource and retry scope";
    internal const string PositiveRecoveryProof = "the recovery preview must independently verify its selected resource and known native library";
    internal const string RecoveryResourceUnchanged = "read-only recovery must preserve the independently selected resource";
    internal const string RequiredRecoveryDispatch = "dispatch one fresh Inspect against the native owner during recovery";
    internal const string RecoveryDispatchScope = "dispatch Inspect with the exact library, catalog revision, configuration, media root and adapter";
    internal const string RecoveryOwnerUnavailable = "a still-unavailable native owner must not produce a ready inspection";
    internal const string FreshRecoveryReadback = "use the fresh native owner reply for the shown statistics and field capabilities";

    /// <summary>Captures the physical catalog, root configuration and includes, and all media around the ordinary scoped read.</summary>
    internal static async Task VerifyQueryAsync(QueryCase expected, INativeLibraryReadPort port, NativeReadLocations locations)
    {
        var before = ObserveNativeFiles(locations);
        var actual = await port.ReadAsync(expected.Request);
        var after = ObserveNativeFiles(locations);
        VerifyQuery(expected, actual);
        VerifyNativeFiles(before, after);
    }

    /// <summary>Checks read-only file ownership across the initial inspection and any selected manual recovery preview.</summary>
    internal static async Task VerifyInspectionAsync(Inspection expected, INativeLibraryReadPort port, NativeReadLocations locations,
        string? repairedConfiguration, Inspection recovered, RecoveryProbe worker, NativeWorkerStatus recoveryStatus = NativeWorkerStatus.Success)
    {
        var before = ObserveNativeFiles(locations);
        var actual = await port.InspectAsync(expected.Owner);
        var after = ObserveNativeFiles(locations);
        VerifyInspection(expected, actual);
        VerifyNativeFiles(before, after);
        if (expected.Diagnostic is not { } intended || actual.Diagnostic is not { } offered)
            return;

        var selectedPath = repairedConfiguration ?? intended.Target.Subject;
        var independentlyReadResource = ObserveFile(selectedPath);
        Assert.True(independentlyReadResource.Length > 0, "the recovery fixture supplies an independently observable resource");
        var previousCalls = worker.ReadOwner();
        var proof = await port.PreviewRecoveryAsync(new(offered.Target, repairedConfiguration));
        Assert.True(proof.Target == intended.Target && string.Equals(proof.SelectedConfiguration, repairedConfiguration, StringComparison.Ordinal),
            ExactRecoveryRequest);
        Assert.True(proof.CheckedResource == independentlyReadResource, PositiveRecoveryProof);
        var allCalls = worker.ReadOwner();
        Assert.True(allCalls.Take(previousCalls.Length).SequenceEqual(previousCalls) && allCalls.Length == previousCalls.Length + 1,
            RequiredRecoveryDispatch);
        var chosen = intended.Target;
        var locationsUsed = new NativeLibraryLocations(repairedConfiguration ?? chosen.Configuration, chosen.Catalog, chosen.MusicRoot);
        var dispatched = new RecoveryDispatch(chosen.Owner,
            new(NativeWorkerOperation.Inspect, locationsUsed, VerifyConfigurationRepair: repairedConfiguration is not null), worker.Adapter);
        VerifyRecoveryOwner(dispatched, allCalls[^1], proof.VerifiedInspection, recovered, recoveryStatus);
        VerifyNativeFiles(before, ObserveNativeFiles(locations));
        Assert.True(File.Exists(selectedPath) && ObserveFile(selectedPath) == independentlyReadResource, RecoveryResourceUnchanged);
    }

    private static void VerifyRecoveryOwner(RecoveryDispatch wanted, RecoveryReadback actual, Inspection? displayed,
        Inspection expected, NativeWorkerStatus recoveryStatus)
    {
        Assert.True(actual.Dispatched == wanted, RecoveryDispatchScope);
        if (actual.Status == NativeWorkerStatus.Unavailable)
            Assert.True(actual.Inspection is null && displayed is null, RecoveryOwnerUnavailable);
        Assert.Equal(recoveryStatus, actual.Status);
        if (recoveryStatus == NativeWorkerStatus.Unavailable) return;

        Assert.True(actual.Inspection is { } verified && EvidenceMatches(expected, verified), FreshRecoveryReadback);
        Assert.True(displayed is { } shown && shown.Owner == expected.Owner && shown.Diagnostic is null, PositiveRecoveryProof);
        Assert.True(EvidenceMatches(actual.Inspection!, displayed!), FreshRecoveryReadback);
    }

    private static bool EvidenceMatches(Inspection expected, Inspection actual) =>
        actual.Owner == expected.Owner && actual.Statistics == expected.Statistics && actual.Diagnostic == expected.Diagnostic &&
        actual.Fields.SequenceEqual(expected.Fields);

    /// <summary>Checks native ordering and every selected target, including full membership behind an album result.</summary>
    internal static void VerifyQuery(QueryCase expected, QueryObservation actual)
    {
        Assert.True(expected.Request.Owner == actual.Sent.Owner && expected.Request.Owner == actual.SelectionOwner, "The query and selection must bind the exact scoped library, catalog, and revision.");
        Assert.True(expected.Request.Kind == actual.Sent.Kind && expected.Request.Terms.SequenceEqual(actual.Sent.Terms, StringComparer.Ordinal), "The native entity kind and every query term must reach the provider.");
        Assert.True(expected.Results.SequenceEqual(actual.Results), "The native result identities and order must match the query.");
        Assert.True(expected.SelectedItems.SequenceEqual(actual.SelectedItems), "Selection must retain all intended native items in order.");
    }

    /// <summary>Checks native statistics and capabilities on success, and distinct actionable diagnostics on failure.</summary>
    internal static void VerifyInspection(Inspection expected, Inspection actual)
    {
        Assert.True(expected.Owner == actual.Owner, "Inspection must identify the selected native catalog.");
        Assert.True(expected.Statistics == actual.Statistics && expected.Fields.SequenceEqual(actual.Fields), "Statistics and field capabilities must match the native owner.");
        Assert.True(expected.Diagnostic?.Code == actual.Diagnostic?.Code && expected.Diagnostic?.Action == actual.Diagnostic?.Action,
            "The native configuration and operation failures must have distinct recovery actions.");
        if (expected.Diagnostic is not { } intended || actual.Diagnostic is not { } observed)
            return;
        Assert.True(intended.Target == observed.Target, ExactRecoveryTarget);
        var actionWords = intended.Action == DiagnosticAction.ReviewConfiguration
            ? new[] { "choose", "valid configuration" } : new[] { "retry", "inspect", "beets" };
        Assert.True(actionWords.All(word => observed.Detail?.Contains(word, StringComparison.OrdinalIgnoreCase) is true), ExplainAction);
    }

    private static NativeReadSnapshot ObserveNativeFiles(NativeReadLocations locations)
    {
        var catalog = new[] { locations.Catalog, locations.Catalog + "-wal", locations.Catalog + "-shm", locations.Catalog + "-journal" };
        var configuration = locations.IncludedConfigurations.Prepend(locations.Configuration);
        var media = Directory.EnumerateFiles(locations.MusicRoot, "*", SearchOption.AllDirectories);
        return new(ReadFiles(catalog), ReadFiles(configuration), ReadFiles(media));
    }

    private static FileObservation[] ReadFiles(IEnumerable<string> paths) =>
        [.. paths.Where(File.Exists).Order(StringComparer.Ordinal).Select(ObserveFile)];

    internal static FileObservation ObserveFile(string path)
    {
        using var stream = File.OpenRead(path);
        return new(path, stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    private static void VerifyNativeFiles(NativeReadSnapshot before, NativeReadSnapshot after)
    {
        Assert.True(before.Catalog.Length > 0 && before.Configuration.Length > 0 && before.Media.Length > 0,
            "the fixture independently observes all three native owners before the read");
        Assert.True(before.Catalog.SequenceEqual(after.Catalog), CatalogUnchanged);
        Assert.True(before.Configuration.SequenceEqual(after.Configuration), ConfigurationUnchanged);
        Assert.True(before.Media.SequenceEqual(after.Media), MediaUnchanged);
    }
}
