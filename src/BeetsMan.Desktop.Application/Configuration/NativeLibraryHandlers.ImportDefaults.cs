using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Configuration;

public sealed partial class NativeLibraryHandlers
{
    /// <inheritdoc />
    public async Task<Outcome<NativeLibraryEffectiveSettings>> HandleAsync(SetNativeImportDefaultOverride command, CommandContext context,
        CancellationToken token)
    {
        if (!CanEditLocalDefaults(context.Request) || context.OperationId == Guid.Empty || !Enum.IsDefined(command.Proposed))
            return new Outcome<NativeLibraryEffectiveSettings>.Invalid([new("invalid-native-import-default-scope")]);

        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var read = await HandleAsync(new GetNativeLibraryEffectiveSettings(), context.Request, token).ConfigureAwait(false);
            if (read is not Outcome<NativeLibraryEffectiveSettings>.Success { Value: var settings })
                return read;
            if (settings is not { Binding: { } binding, ProfileImportDefaults: { } current } || current.Stamp != command.Reviewed ||
                !OwnsCurrentNativeSettings(binding, context.Request) || importDefaults is null)
                return new Outcome<NativeLibraryEffectiveSettings>.Conflict("native-import-default-review-changed",
                    settings.ProfileImportDefaults?.Stamp.OverrideRevision);

            var accepted = await importDefaults.SaveNativeImportDefaultAsync(binding, current.Stamp.OverrideRevision, command.Proposed, token)
                .ConfigureAwait(false);
            return accepted is Outcome<StoredNativeImportDefault>.Success { Value: var local }
                ? new Outcome<NativeLibraryEffectiveSettings>.Success(WithImportDefaults(settings, binding, current.Inherited, local))
                : Forward<StoredNativeImportDefault, NativeLibraryEffectiveSettings>(accepted);
        }
        finally
        {
            lane.Release();
        }
    }

    private async Task<Outcome<NativeLibraryEffectiveSettings>> AddSelectedImportDefaultsAsync(NativeLibraryBinding binding,
        RequestContext context, NativeLibraryEffectiveSettings settings, CancellationToken token)
    {
        settings = settings with { Binding = binding };
        var inherited = settings.ImportMode switch
        {
            "copy" => NativeImportFileOperation.Copy,
            "inplace" => NativeImportFileOperation.InPlace,
            _ => (NativeImportFileOperation?)null
        };
        if (importDefaults is null || inherited is not { } mode || !OwnsCurrentNativeSettings(binding, context))
            return new Outcome<NativeLibraryEffectiveSettings>.Success(settings);

        var read = await importDefaults.ReadNativeImportDefaultAsync(binding, token).ConfigureAwait(false);
        return read is Outcome<StoredNativeImportDefault>.Success { Value: var local }
            ? new Outcome<NativeLibraryEffectiveSettings>.Success(WithImportDefaults(settings, binding, mode, local))
            : Forward<StoredNativeImportDefault, NativeLibraryEffectiveSettings>(read);
    }

    private bool CanEditLocalDefaults(RequestContext context) => desktopOrigin != Guid.Empty &&
        context.OriginInstanceId == desktopOrigin && context.CorrelationId != Guid.Empty && context.DirectCatalog is null;

    private bool OwnsCurrentNativeSettings(NativeLibraryBinding binding, RequestContext context) => CanEditLocalDefaults(context) &&
        binding.ProfileId != Guid.Empty && binding.LibraryId != Guid.Empty && binding.LocalCatalogId != Guid.Empty && binding.Revision > 0 &&
        selectedNativeCatalog?.Invoke() == binding.LocalCatalogId;

    private static NativeLibraryEffectiveSettings WithImportDefaults(NativeLibraryEffectiveSettings settings, NativeLibraryBinding binding,
        NativeImportFileOperation inherited, StoredNativeImportDefault stored) => settings with
    {
        ProfileImportDefaults = new(new(binding.ProfileId, binding.LibraryId, binding.LocalCatalogId, binding.Revision,
            EffectiveConfigurationDigest(settings, binding), stored.Revision), inherited, stored.Override)
    };

    private static string EffectiveConfigurationDigest(NativeLibraryEffectiveSettings settings, NativeLibraryBinding binding)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(digest, "beetsman-native-import-settings-v1");
        Append(digest, binding.ConfigPath);
        Append(digest, binding.CatalogPath);
        Append(digest, settings.MusicRoot);
        Append(digest, settings.Capabilities.CapabilityDigest);
        Append(digest, settings.ImportMode);
        Append(digest, settings.MetadataProvider);
        AppendLength(digest, settings.ConfigurationSources.Length);
        foreach (var path in settings.ConfigurationSources)
            Append(digest, path);
        AppendLength(digest, settings.PathRules.Length);
        foreach (var rule in settings.PathRules)
        {
            Append(digest, rule.Name);
            Append(digest, rule.Expression);
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    private static void Append(IncrementalHash digest, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        AppendLength(digest, bytes.Length);
        digest.AppendData(bytes);
    }

    private static void AppendLength(IncrementalHash digest, int length)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        digest.AppendData(bytes);
    }
}
