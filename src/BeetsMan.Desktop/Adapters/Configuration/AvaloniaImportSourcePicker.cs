using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.HostLibrary;

namespace BeetsMan.Desktop.Adapters.Configuration;

/// <summary>Acquires approved local audio paths from the desktop window or an explicit drop.</summary>
/// <remarks>2026-11-26: Bind the native SCR36 file picker and folder drop for FR-BEETS-001#ac-import.</remarks>
internal sealed class AvaloniaImportSourcePicker(Func<Window?> owner) : IImportSourcePicker
{
    /// <inheritdoc />
    public Task<ImmutableArray<string>> PickFilesAsync(Guid ownerId, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync<ImmutableArray<string>>(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (owner() is not { IsVisible: true } window || !window.StorageProvider.CanOpen)
                return [];
            var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose audio files",
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("Audio files") { Patterns = StandaloneMusicIndex.AudioFilePatterns }]
            });
            try
            {
                token.ThrowIfCancellationRequested();
                return ResolveFiles(files.Select(file => file.TryGetLocalPath()).OfType<string>(), token);
            }
            finally
            {
                foreach (var file in files)
                    file.Dispose();
            }
        }, DispatcherPriority.Normal);

    /// <inheritdoc />
    public Task<ImmutableArray<string>> ResolveDropAsync(ImmutableArray<string> paths, CancellationToken token) =>
        Task.Run(() => ResolveFiles(paths, token), token);

    /// <summary>Preserves explicit file order and enumerates each dropped folder in deterministic order.</summary>
    private static ImmutableArray<string> ResolveFiles(IEnumerable<string> paths, CancellationToken token)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparison);
        var files = ImmutableArray.CreateBuilder<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(path))
                continue;
            if (Directory.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    foreach (var file in Directory.EnumerateFiles(path, "*", options).Order(comparison))
                        Add(file);
            }
            else if (File.Exists(path))
                Add(path);
        }
        return files.ToImmutable();

        void Add(string path)
        {
            token.ThrowIfCancellationRequested();
            if (StandaloneMusicIndex.IsAudioPath(path) && seen.Add(Path.GetFullPath(path)))
                files.Add(Path.GetFullPath(path));
        }
    }
}
