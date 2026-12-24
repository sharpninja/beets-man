using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeIntake;

/// <summary>Selects source roots through the intake window's owner without flattening them.</summary>
public interface INativeImportSourcePicker
{
    Task<ImmutableArray<string>> PickAsync(Guid intakeOwnerId, NativeImportPickerKind kind, CancellationToken token);
}

/// <summary>Contains only the catalog metadata and duration observed in the selected audio.</summary>
public sealed record NativeImportTags(string Title, string Artist, string Album, string AlbumArtist, string Genre,
    int Year, int TrackNumber, int DiscNumber, double DurationSeconds, ImmutableArray<NativeField> Fields);

/// <summary>Reads embedded audio metadata without changing local bytes or contacting a provider.</summary>
public interface INativeImportTagReader
{
    Task<Outcome<NativeImportTags>> ReadAsync(string path, CancellationToken token);
}

internal sealed record NativeImportInspectedMember(NativeImportMemberSource Source, NativeImportTags Tags, string Extension);
internal sealed record NativeImportInspectedSource(string OwnerPath, string? ArchiveSha256,
    ImmutableArray<NativeImportInspectedMember> Members);

internal enum NativeImportScratchKind { Verification = 1, Retirement }
internal sealed record NativeImportScratch(Guid MemberId, NativeImportScratchKind Kind, NativeImportAudioStamp Stamp);
internal sealed record NativeImportPublication(ImmutableArray<NativeImportPublishedFile> Files, ImmutableArray<NativeImportScratch> Scratch);

/// <summary>Reads and verifies the exact source roots and owns byte-preserving native import file effects.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag verifies media independently of the stock beets writer.</remarks>
public sealed class NativeImportFiles(INativeImportTagReader tags, INativeImportReplacementFileOwner? replacement = null)
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".aac", ".aif", ".aiff", ".alac", ".ape", ".flac", ".m4a", ".mp3", ".mp4", ".mpc",
        ".oga", ".ogg", ".opus", ".wav", ".wma", ".wv"
    };

    /// <summary>Accepts an existing local file, folder, or supported archive source without opening it.</summary>
    public static bool CanSelect(string path) => Path.IsPathFullyQualified(path) &&
        (Directory.Exists(path) || File.Exists(path) && (Audio(path) || Zip(path)));

    internal async Task<NativeImportInspectedSource> InspectAsync(string path, Guid sourceId, CancellationToken token,
        ImmutableArray<string>? selected = null)
    {
        SafePath(path);
        if (Zip(path) && !Directory.Exists(path))
        {
            var digest = await DigestAsync(path, token).ConfigureAwait(false);
            using var archive = ZipFile.OpenRead(path);
            var entries = ArchiveAudio(archive);
            if (selected is { } explicitNames)
            {
                var byName = entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
                if (explicitNames.Any(name => !byName.ContainsKey(name))) throw new NativeImportFileException("native-import-source-changed");
                entries = [.. explicitNames.Select(name => byName[name])];
            }
            var members = ImmutableArray.CreateBuilder<NativeImportInspectedMember>(entries.Length);
            using var workspace = SourceWorkspace.Create();
            foreach (var entry in entries)
            {
                var name = entry.FullName;
                var temporary = Path.Combine(workspace.Path, members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(name));
                await ExtractAsync(entry, temporary, token).ConfigureAwait(false);
                members.Add(await InspectFileAsync(temporary, name, sourceId, members.Count, token).ConfigureAwait(false));
            }
            if (digest != await DigestAsync(path, token).ConfigureAwait(false))
                throw new NativeImportFileException("native-import-archive-changed");
            return new(path, digest.Sha256, members.MoveToImmutable());
        }

        var isDirectory = Directory.Exists(path);
        var files = selected is { } names ? names.Select(name => RootedPath(path, name)).ToArray() :
            isDirectory ? Directory.EnumerateFiles(path, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }).Where(Audio).Order(PathComparer).ToArray() : [path];
        var inspected = ImmutableArray.CreateBuilder<NativeImportInspectedMember>(files.Length);
        foreach (var file in files)
        {
            var name = isDirectory ? Path.GetRelativePath(path, file).Replace(Path.DirectorySeparatorChar, '/') : Path.GetFileName(path);
            inspected.Add(await InspectFileAsync(file, name, sourceId, inspected.Count, token).ConfigureAwait(false));
        }
        return new(path, null, inspected.MoveToImmutable());
    }

    internal async Task<TResult> WithMemberFileAsync<TResult>(NativeImportSourceIntent source, NativeImportMemberSource member,
        Func<string, Task<TResult>> read, CancellationToken token)
    {
        if (source.ArchiveSha256 is null)
            return await read(MemberPath(source, member)).ConfigureAwait(false);
        using var archive = ZipFile.OpenRead(source.OwnerPath);
        var entry = ArchiveAudio(archive).SingleOrDefault(entry => entry.FullName == member.Name) ??
            throw new NativeImportFileException("native-import-archive-member-missing");
        using var workspace = SourceWorkspace.Create();
        var temporary = Path.Combine(workspace.Path, "metadata" + Path.GetExtension(member.Name));
        await ExtractAsync(entry, temporary, token).ConfigureAwait(false);
        if (await DigestAsync(temporary, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
            throw new NativeImportFileException("native-import-archive-changed");
        return await read(temporary).ConfigureAwait(false);
    }

    internal async Task VerifySourcesAsync(NativeImportSourceIntent source, CancellationToken token)
    {
        SafePath(source.OwnerPath);
        if (source.ArchiveSha256 is { } digest)
        {
            if ((await DigestAsync(source.OwnerPath, token).ConfigureAwait(false)).Sha256 != digest)
                throw new NativeImportFileException("native-import-archive-changed");
            return;
        }
        foreach (var member in source.Members)
        {
            var path = MemberPath(source, member);
            if (await DigestAsync(path, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
                throw new NativeImportFileException("native-import-source-changed");
        }
    }

    internal async Task<NativeImportPublication> PublishAsync(NativeImportSourceIntent source, NativeLibraryBinding binding,
        Guid operationId, bool recovering, CancellationToken token)
    {
        var root = binding.MusicRoot;
        var plan = source.Plan!;
        var verifiesOwnedSource = plan.Mode is NativeGuidedImportMode.InPlace or NativeGuidedImportMode.Retag;
        var published = ImmutableArray.CreateBuilder<NativeImportPublishedFile>(source.Members.Length);
        var scratch = ImmutableArray.CreateBuilder<NativeImportScratch>();
        using var archive = source.ArchiveSha256 is not null ? ZipFile.OpenRead(source.OwnerPath) : null;
        for (var index = 0; index < source.Members.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var member = source.Members[index];
            var relative = plan.Members[index].Proposed.RelativeAudioPath!;
            var destination = RootedPath(root, relative);
            if (plan.Collision?.Choice == NativeImportCollisionChoice.Replace)
                await PublishReplacementAsync(source, binding, plan.Members[index], member, archive, operationId, token).ConfigureAwait(false);
            else if (verifiesOwnedSource)
            {
                if (!PathComparer.Equals(MemberPath(source, member), destination))
                    throw new NativeImportFileException("native-import-inplace-owner-mismatch");
            }
            else
            {
                var staging = Neighbor(destination, operationId, member.MemberId, "verify");
                var ready = Neighbor(destination, operationId, member.MemberId, "publish");
                if (File.Exists(destination))
                {
                    if (!recovering || File.Exists(ready) || !File.Exists(staging) ||
                        await DigestAsync(staging, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
                        throw new NativeImportFileException("native-import-destination-occupied");
                }
                else
                {
                    if (!recovering && (File.Exists(staging) || File.Exists(ready)))
                        throw new NativeImportFileException("native-import-stage-conflict");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    SafePath(destination, allowMissing: true);
                    if (!File.Exists(staging))
                    {
                        var capture = ObserveScratch(root, staging);
                        NativeImportAudioStamp? observed;
                        if (archive is null)
                            observed = await CopyAsync(MemberPath(source, member), staging, token, capture).ConfigureAwait(false);
                        else if (archive.GetEntry(member.Name) is { } entry)
                            observed = await ExtractAsync(entry, staging, token, capture).ConfigureAwait(false);
                        else
                            throw new NativeImportFileException("native-import-archive-member-missing");
                        if (observed is { } file && file.Size == member.MediaSize && file.Sha256 == member.MediaSha256)
                            scratch.Add(new(member.MemberId, NativeImportScratchKind.Verification, file));
                    }
                    if (await DigestAsync(staging, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
                        throw new NativeImportFileException("native-import-staged-bytes-mismatch");
                    if (!File.Exists(ready)) await CopyAsync(staging, ready, token).ConfigureAwait(false);
                    if (await DigestAsync(ready, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
                        throw new NativeImportFileException("native-import-staged-bytes-mismatch");
                    File.Move(ready, destination, overwrite: false);
                }
            }
            if (await DigestAsync(destination, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
                throw new NativeImportFileException("native-import-published-bytes-mismatch");
            published.Add(new(member.MemberId, relative, member.MediaSha256, member.MediaSize));
        }
        return new(published.MoveToImmutable(), scratch.ToImmutable());
    }

    internal async Task VerifyDestinationAdmissionAsync(NativeImportSourceIntent source, NativeLibraryBinding binding, Guid operationId,
        bool recovering, CancellationToken token)
    {
        if (source.Plan is not { Mode: NativeGuidedImportMode.Copy or NativeGuidedImportMode.Move } plan) return;
        foreach (var member in plan.Members)
        {
            if (plan.Collision?.Choice == NativeImportCollisionChoice.Replace)
            {
                RequireReplacement(await RequiredReplacement.VerifyAsync(Replacement(binding, plan, member, operationId), recovering, token)
                    .ConfigureAwait(false));
                continue;
            }
            var destination = RootedPath(binding.MusicRoot, member.Proposed.RelativeAudioPath!);
            if (Directory.Exists(destination))
                throw new NativeImportFileException("native-import-destination-occupied");
            if (!File.Exists(destination)) continue;
            var receipt = Neighbor(destination, operationId, member.MemberId, "verify");
            var inFlight = Neighbor(destination, operationId, member.MemberId, "publish");
            if (!recovering || !File.Exists(receipt) || File.Exists(inFlight) ||
                await DigestAsync(receipt, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize) ||
                await DigestAsync(destination, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
                throw new NativeImportFileException("native-import-destination-occupied");
        }
    }

    internal static bool SameSourceAndTarget(NativeImportSourceIntent source, string root, string relative, int ordinal) =>
        source.ArchiveSha256 is null && PathComparer.Equals(MemberPath(source, source.Members[ordinal]), RootedPath(root, relative));

    internal async Task<NativeImportAudioStamp?> InspectIncumbentAsync(string root, string relative, CancellationToken token)
    {
        if (replacement is null || !File.Exists(RootedPath(root, relative))) return null;
        var result = await replacement.InspectAsync(root, relative, token).ConfigureAwait(false);
        return result is Outcome<NativeImportAudioStamp>.Success { Value: var stamp } ? stamp : null;
    }

    internal async Task VerifyReplacedAsync(NativeImportSourceIntent source, NativeLibraryBinding binding, Guid operation,
        CancellationToken token)
    {
        if (source.Plan is not { Collision.Choice: NativeImportCollisionChoice.Replace } plan) return;
        foreach (var member in plan.Members)
            RequireReplacement(await RequiredReplacement.VerifyPublishedAsync(Replacement(binding, plan, member, operation), token).ConfigureAwait(false));
    }

    internal async Task RestoreReplacementsAsync(NativeImportSourceIntent source, NativeLibraryBinding binding, Guid operation,
        CancellationToken token)
    {
        if (source.Plan is not { Collision.Choice: NativeImportCollisionChoice.Replace } plan) return;
        foreach (var member in plan.Members)
            RequireReplacement(await RequiredReplacement.RestoreAsync(Replacement(binding, plan, member, operation), token).ConfigureAwait(false));
    }

    internal async Task CompleteReplacementsAsync(NativeImportSourceIntent source, NativeLibraryBinding binding, Guid operation)
    {
        if (source.Plan is not { Collision.Choice: NativeImportCollisionChoice.Replace } plan) return;
        foreach (var member in plan.Members)
            RequireReplacement(await RequiredReplacement.CompleteAsync(Replacement(binding, plan, member, operation), CancellationToken.None)
                .ConfigureAwait(false));
    }

    private INativeImportReplacementFileOwner RequiredReplacement => replacement ??
        throw new NativeImportFileException("native-import-replace-file-owner-unavailable");

    private async Task PublishReplacementAsync(NativeImportSourceIntent source, NativeLibraryBinding binding,
        NativeImportGroupMember planned, NativeImportMemberSource member, ZipArchive? archive, Guid operation, CancellationToken token)
    {
        var replace = Replacement(binding, source.Plan!, planned, operation);
        if (SameSourceAndTarget(source, binding.MusicRoot, replace.Existing.RelativePath, planned.Ordinal))
            throw new NativeImportFileException("native-import-replace-source-is-target");
        var ready = RootedPath(binding.MusicRoot, replace.IncomingRelativePath);
        if (!File.Exists(ready))
        {
            if (archive is null) await CopyAsync(MemberPath(source, member), ready, token).ConfigureAwait(false);
            else if (archive.GetEntry(member.Name) is { } entry) await ExtractAsync(entry, ready, token).ConfigureAwait(false);
            else throw new NativeImportFileException("native-import-archive-member-missing");
        }
        if (await DigestAsync(ready, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
            throw new NativeImportFileException("native-import-staged-bytes-mismatch");
        RequireReplacement(await RequiredReplacement.PublishAsync(replace, token).ConfigureAwait(false));
    }

    private static NativeImportFileReplacement Replacement(NativeLibraryBinding binding, NativeImportGroupPlan plan,
        NativeImportGroupMember member, Guid operation)
    {
        var found = plan.Collision?.Targets.SingleOrDefault(target => target.MemberId == member.MemberId);
        if (found?.Audio is not { } prior)
            throw new NativeImportFileException("native-import-replace-review-absent");
        var ready = Neighbor(RootedPath(binding.MusicRoot, prior.RelativePath), operation, member.MemberId, "replace");
        var relative = RelativeToRoot(binding.MusicRoot, ready) ?? throw new NativeImportFileException("native-import-path-outside-owner");
        return new(binding.LibraryId, binding.LocalCatalogId, operation, member.MemberId, binding.MusicRoot, prior,
            relative, member.MediaSize, member.MediaSha256);
    }

    private static void RequireReplacement(Outcome<bool> result)
    {
        if (result is Outcome<bool>.Success { Value: true }) return;
        var code = result switch
        {
            Outcome<bool>.Conflict conflict => conflict.Code,
            Outcome<bool>.DependencyFailure failure => failure.Code,
            Outcome<bool>.Invalid invalid => invalid.Issues.FirstOrDefault()?.Code,
            _ => null
        };
        throw new NativeImportFileException(code ?? "native-import-replace-target-changed");
    }

    internal static async Task VerifyPublishedAsync(ImmutableArray<NativeImportPublishedFile> files, string root, CancellationToken token)
    {
        foreach (var file in files)
        {
            if (await DigestAsync(RootedPath(root, file.RelativePath), token).ConfigureAwait(false) != (file.Sha256, file.Size))
                throw new NativeImportFileException("native-import-published-bytes-mismatch");
        }
    }

    internal async Task<ImmutableArray<NativeImportScratch>> RetireMoveSourcesAsync(NativeImportSourceIntent source, Guid operationId, bool recovering,
        CancellationToken token)
    {
        if (source.Plan?.Mode != NativeGuidedImportMode.Move) return [];
        if (source.ArchiveSha256 is not null)
            throw new NativeImportFileException("native-import-archive-move-unsupported");
        var scratch = ImmutableArray.CreateBuilder<NativeImportScratch>();
        foreach (var member in source.Members)
        {
            var original = MemberPath(source, member, allowMissing: true);
            var reserved = Neighbor(original, operationId, member.MemberId, "retire");
            var receipt = Neighbor(original, operationId, member.MemberId, "retired");
            var expected = System.Text.Encoding.ASCII.GetBytes(member.MediaSha256);
            var originalExists = File.Exists(original);
            if (!File.Exists(reserved))
            {
                if (!originalExists)
                {
                    if (recovering && File.Exists(receipt) &&
                        await ReceiptMatchesAsync(receipt, expected, token).ConfigureAwait(false)) continue;
                    throw new NativeImportFileException("native-import-move-source-missing");
                }
                if (await DigestAsync(original, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
                    throw new NativeImportFileException("native-import-move-source-changed");
                File.Move(original, reserved, overwrite: false);
            }
            else if (originalExists)
                throw new NativeImportFileException("native-import-move-source-reoccupied");
            if (await DigestAsync(reserved, token).ConfigureAwait(false) != (member.MediaSha256, member.MediaSize))
            {
                if (!File.Exists(original)) File.Move(reserved, original, overwrite: false);
                throw new NativeImportFileException("native-import-move-source-changed");
            }
            if (!File.Exists(receipt))
            {
                using var proof = new MemoryStream(expected, writable: false);
                var capture = ObserveScratch(Path.GetDirectoryName(original)!, receipt);
                var observed = await WriteExactAsync(proof, receipt, expected.Length, token, capture).ConfigureAwait(false);
                if (observed is { } file && file.Size == expected.Length && file.Sha256 == Convert.ToHexString(SHA256.HashData(expected)))
                    scratch.Add(new(member.MemberId, NativeImportScratchKind.Retirement, file));
            }
            if (!await ReceiptMatchesAsync(receipt, expected, token).ConfigureAwait(false))
                throw new NativeImportFileException("native-import-move-proof-changed");
            File.Delete(reserved);
        }
        return scratch.ToImmutable();
    }

    /// <summary>Purges one independently pinned scratch generation at the derived path and root.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag preserves normal and legacy files without exact physical ownership.</remarks>
    internal async Task CompleteScratchAsync(NativeImportSourceIntent source, NativeLibraryBinding binding, Guid operationId,
        NativeImportScratch scratch)
    {
        if (source.Plan is not { Mode: NativeGuidedImportMode.Copy or NativeGuidedImportMode.Move } plan ||
            plan.Members.SingleOrDefault(member => member.MemberId == scratch.MemberId) is not { } target ||
            source.Members.SingleOrDefault(member => member.MemberId == scratch.MemberId) is not { } member)
            throw new NativeImportFileException("native-import-cleanup-owner-changed");

        string root;
        string path;
        long size;
        string sha;
        NativeEntityKind discriminator;
        if (scratch.Kind == NativeImportScratchKind.Verification && plan.Collision?.Choice != NativeImportCollisionChoice.Replace)
        {
            root = binding.MusicRoot;
            path = Neighbor(RootedPath(root, target.Proposed.RelativeAudioPath!), operationId, member.MemberId, "verify");
            size = member.MediaSize;
            sha = member.MediaSha256;
            discriminator = NativeEntityKind.Item;
        }
        else if (scratch.Kind == NativeImportScratchKind.Retirement && plan.Mode == NativeGuidedImportMode.Move && source.ArchiveSha256 is null)
        {
            var original = MemberPath(source, member, allowMissing: true);
            root = Path.GetDirectoryName(original)!;
            path = Neighbor(original, operationId, member.MemberId, "retired");
            var marker = System.Text.Encoding.ASCII.GetBytes(member.MediaSha256);
            size = marker.Length;
            sha = Convert.ToHexString(SHA256.HashData(marker));
            discriminator = NativeEntityKind.Album;
        }
        else
            throw new NativeImportFileException("native-import-cleanup-owner-changed");

        var stamp = scratch.Stamp;
        if (!PathComparer.Equals(RelativeToRoot(root, path), stamp.RelativePath) || stamp.Size != size || stamp.Sha256 != sha ||
            string.IsNullOrWhiteSpace(stamp.FileIdentity))
            throw new NativeImportFileException("native-import-cleanup-owner-changed");
        var memberScope = NativeGroupEffectIdentity.Operation(operationId, NativeEntityKind.Item, member.MemberId);
        var cleanupOperation = NativeGroupEffectIdentity.Operation(memberScope, discriminator, member.MemberId);
        var intent = new NativeLocalAudioFileIntent(binding.LibraryId, binding.LocalCatalogId, cleanupOperation, root,
            new(stamp.RelativePath, stamp.Size, stamp.Sha256, stamp.FileIdentity));
        RequireReplacement(await RequiredReplacement.CompleteScratchAsync(intent, CancellationToken.None).ConfigureAwait(false));
    }

    private static async Task<bool> ReceiptMatchesAsync(string path, byte[] expected, CancellationToken token)
    {
        SafePath(path);
        await using var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128, useAsync: true);
        if (read.Length != expected.Length) return false;
        var observed = new byte[expected.Length];
        await read.ReadExactlyAsync(observed, token).ConfigureAwait(false);
        return observed.AsSpan().SequenceEqual(expected);
    }

    internal static string RootedPath(string root, string relative)
    {
        if (!NativeReplicaMedia.IsSafeRelativePath(relative))
            throw new NativeImportFileException("native-import-path-outside-owner");
        var path = Path.GetFullPath(Path.Combine(root, Path.Combine(relative.Split('/'))));
        SafePath(path, allowMissing: true);
        return path;
    }

    internal static string? RelativeToRoot(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
        return NativeReplicaMedia.IsSafeRelativePath(relative) ? relative : null;
    }

    private async Task<NativeImportInspectedMember> InspectFileAsync(string path, string name, Guid source, int ordinal,
        CancellationToken token)
    {
        if (!Audio(name) || !NativeReplicaMedia.IsSafeRelativePath(name))
            throw new NativeImportFileException("native-import-unsupported-file");
        var before = await DigestAsync(path, token).ConfigureAwait(false);
        var read = await tags.ReadAsync(path, token).ConfigureAwait(false);
        if (read is not Outcome<NativeImportTags>.Success { Value: var facts })
            throw new NativeImportFileException(read is Outcome<NativeImportTags>.DependencyFailure failure
                ? failure.Code : "native-import-tags-unavailable");
        if (before != await DigestAsync(path, token).ConfigureAwait(false))
            throw new NativeImportFileException("native-import-source-changed");
        return new(new(MemberId(source, ordinal, name), ordinal, name, before.Sha256, before.Size), facts, Path.GetExtension(name));
    }

    internal static Guid MemberId(Guid source, int ordinal, string name)
    {
        var identity = FormattableString.Invariant($"{source:N}\n{ordinal}\n{name}");
        return new Guid(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
    }

    private static ZipArchiveEntry[] ArchiveAudio(ZipArchive archive)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var audio = new List<ZipArchiveEntry>();
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.TrimEnd('/');
            if (!NativeReplicaMedia.IsSafeRelativePath(name) || !names.Add(name) ||
                (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new NativeImportFileException("native-import-archive-entry-invalid");
            if (entry.Name.Length == 0 || !Audio(name)) continue;
            if (entry.Length <= 0 || entry.Length > 2L * 1024 * 1024 * 1024 || audio.Count >= 4096)
                throw new NativeImportFileException("native-import-archive-limit");
            audio.Add(entry);
        }
        return [.. audio];
    }

    private Func<FileStream, CancellationToken, Task<NativeImportAudioStamp?>>? ObserveScratch(string root, string path) =>
        replacement is not { } owner || RelativeToRoot(root, path) is not { } relative ? null :
        (stream, token) => owner.ObserveCreatedScratchAsync(relative, stream, token);

    private static async Task<NativeImportAudioStamp?> ExtractAsync(ZipArchiveEntry entry, string path, CancellationToken token,
        Func<FileStream, CancellationToken, Task<NativeImportAudioStamp?>>? capture = null)
    {
        await using var input = entry.Open();
        return await WriteExactAsync(input, path, entry.Length, token, capture).ConfigureAwait(false);
    }

    private static async Task<NativeImportAudioStamp?> CopyAsync(string from, string to, CancellationToken token,
        Func<FileStream, CancellationToken, Task<NativeImportAudioStamp?>>? capture = null)
    {
        SafePath(from);
        await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        return await WriteExactAsync(input, to, input.Length, token, capture).ConfigureAwait(false);
    }

    private static async Task<NativeImportAudioStamp?> WriteExactAsync(Stream input, string path, long length, CancellationToken token,
        Func<FileStream, CancellationToken, Task<NativeImportAudioStamp?>>? capture = null)
    {
        SafePath(path, allowMissing: true);
        var created = false;
        try
        {
            var access = capture is null ? FileAccess.Write : FileAccess.ReadWrite;
            await using var output = new FileStream(path, FileMode.CreateNew, access, FileShare.None, 65536, useAsync: true);
            created = true;
            var buffer = new byte[65536];
            while (length > 0)
            {
                var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)), token).ConfigureAwait(false);
                if (count == 0) throw new NativeImportFileException("native-import-input-length-changed");
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                length -= count;
            }
            if (await input.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new NativeImportFileException("native-import-input-length-changed");
            await output.FlushAsync(token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            return capture is null ? null : await capture(output, token).ConfigureAwait(false);
        }
        catch
        {
            if (created) File.Delete(path);
            throw;
        }
    }

    private static async Task<(string Sha256, long Size)> DigestAsync(string path, CancellationToken token)
    {
        SafePath(path);
        await using var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        return (Convert.ToHexString(await SHA256.HashDataAsync(read, token).ConfigureAwait(false)), read.Length);
    }

    private static string MemberPath(NativeImportSourceIntent source, NativeImportMemberSource member, bool allowMissing = false)
    {
        var path = Directory.Exists(source.OwnerPath) ? RootedPath(source.OwnerPath, member.Name) : source.OwnerPath;
        SafePath(path, allowMissing);
        return path;
    }

    private static string Neighbor(string path, Guid operationId, Guid memberId, string phase) =>
        Path.Combine(Path.GetDirectoryName(path)!, FormattableString.Invariant($".beetsman-{operationId:N}-{memberId:N}-{phase}.tmp"));

    private static void SafePath(string path, bool allowMissing = false)
    {
        if (!Path.IsPathFullyQualified(path)) throw new NativeImportFileException("native-import-path-unqualified");
        string? current = path;
        do
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new NativeImportFileException("native-import-linked-path");
            }
            catch (FileNotFoundException) when (allowMissing) { }
            catch (DirectoryNotFoundException) when (allowMissing) { }
            current = Path.GetDirectoryName(current);
        }
        while (!string.IsNullOrEmpty(current));
    }

    private static bool Audio(string path) => AudioExtensions.Contains(Path.GetExtension(path));
    private static bool Zip(string path) => string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase);

    private sealed class SourceWorkspace(DirectoryInfo directory) : IDisposable
    {
        public string Path => directory.FullName;
        public static SourceWorkspace Create() => new(Directory.CreateTempSubdirectory("beetsman-native-source-"));
        public void Dispose() => directory.Delete(recursive: true);
    }
}

internal sealed class NativeImportFileException(string code) : IOException(code)
{
    public string Code { get; } = code;
}
