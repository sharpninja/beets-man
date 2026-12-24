using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Native;

/// <summary>Reads exact Item or Album result order from stock beets on the same isolated snapshot used for inspection.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and TR-NATIVELIBRARY-ARCH-001#ac-contract pass the configured worker the original query terms and verify complete Album membership.</remarks>
internal static class NativeCatalogQueryReader
{
    internal static NativeWorkerReply Execute(PythonRuntime python, nint api, NativeCatalogProjection projection,
        NativeLibraryLocations locations, NativeCatalogQuery query, CancellationToken token)
    {
        if (!Enum.IsDefined(query.Kind) || query.Terms is null || query.Terms.Any(term => term is null || term.Contains('\0')))
            return NativeLibraryWorker.Reject(NativeWorkerStatus.Invalid, "native-query-terms-invalid");

        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = NativeLibraryWorker.Open(python, api, snapshot.Path, locations.MusicRoot);
        try
        {
            var method = query.Kind == NativeEntityKind.Item ? "items" : "albums";
            var terms = python.Tuple([.. query.Terms.Select(python.Str)]);
            var invalidQuery = python.Attr(python.Import("beets.dbcore"), "InvalidQueryError");
            if (!python.TryMethod(library, method, invalidQuery, out var rows, terms))
                return NativeLibraryWorker.Reject(NativeWorkerStatus.Invalid, "native-query-terms-invalid");

            var matches = new List<NativeCatalogQueryMatch>();
            foreach (var model in python.Rows(rows))
            {
                token.ThrowIfCancellationRequested();
                var entity = projection.Project(model, query.Kind);
                NativeQueryIdentity[] members = query.Kind == NativeEntityKind.Item ? [] :
                    [.. ReadAlbumMembers(python, projection, model, token)];
                matches.Add(new(entity, members));
            }
            return new(NativeWorkerStatus.Success, Query: new(query.Kind, [.. matches]));
        }
        finally { python.Method(library, "_close"); }
    }

    private static IEnumerable<NativeQueryIdentity> ReadAlbumMembers(PythonRuntime python, NativeCatalogProjection projection,
        nint album, CancellationToken token)
    {
        foreach (var item in python.Rows(python.Method(album, "items")))
        {
            token.ThrowIfCancellationRequested();
            var member = projection.Project(item, NativeEntityKind.Item);
            yield return new(member.NativeKey, member.IdentityDigest);
        }
    }
}
