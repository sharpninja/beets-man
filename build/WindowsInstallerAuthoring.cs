using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using BeetsMan.MediaSetup;

namespace BeetsMan.BuildAutomation;

/// <summary>Creates deterministic WiX file/component authoring from the exact staged input files.</summary>
internal static class WindowsInstallerAuthoring
{
    private static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs";
    private const string InstallerRegistryKey = @"Software\SharpNinja\BeetsMan\Installer";

    internal sealed record Input(string Path, string Source, string Sha256);

    internal static Input[] Generate(string desktop, string setup, string output)
    {
        if (!File.Exists(Path.Combine(desktop, "BeetsMan.Desktop.exe")))
            throw new FileNotFoundException("The Windows desktop publish directory is missing BeetsMan.Desktop.exe.", desktop);
        if (Directory.EnumerateFileSystemEntries(desktop).Select(Path.GetFileName).Any(name =>
            string.Equals(name, "tools", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, FfmpegInstallLayout.SetupDirectoryName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The published desktop must not include the installer's setup or managed tools directories.");

        var dirs = new XElement(Wix + "DirectoryRef", new XAttribute("Id", "INSTALLFOLDER"));
        var components = new XElement(Wix + "ComponentGroup", new XAttribute("Id", "InstalledFiles"));
        var inputs = new List<Input>();
        AddFolderComponent(dirs, components, "INSTALLFOLDER", "");
        AddDirectory(new DirectoryInfo(desktop), "", dirs, components, inputs);

        var setupDirectory = new XElement(Wix + "Directory", new XAttribute("Id", "BeetsManSetupDirectory"),
            new XAttribute("Name", FfmpegInstallLayout.SetupDirectoryName));
        dirs.Add(setupDirectory);
        AddFolderComponent(setupDirectory, components, "BeetsManSetupDirectory", FfmpegInstallLayout.SetupDirectoryName + "/");
        AddDirectory(new DirectoryInfo(setup), FfmpegInstallLayout.SetupDirectoryName + "/",
            setupDirectory, components, inputs);
        if (!inputs.Any(input => string.Equals(input.Path, $"{FfmpegInstallLayout.SetupDirectoryName}/{FfmpegInstallLayout.SetupExecutableName}", StringComparison.Ordinal)) ||
            !inputs.Any(input => string.Equals(input.Path, $"{FfmpegInstallLayout.SetupDirectoryName}/{FfmpegProvisioningManifest.FileName}", StringComparison.Ordinal)))
            throw new InvalidDataException("The setup executable and verified manifest are required installer inputs.");

        new XDocument(new XElement(Wix + "Wix", new XElement(Wix + "Fragment", dirs, components))).Save(output);
        return [.. inputs.OrderBy(input => input.Path, StringComparer.Ordinal)];
    }

    internal static void VerifyInputs(IEnumerable<Input> inputs)
    {
        foreach (var input in inputs)
        {
            if (!string.Equals(ReadFileDigest(input.Source), input.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"The package input {input.Path} changed while WiX was building.");
        }
    }

    private static void AddDirectory(DirectoryInfo source, string prefix, XElement authoring, XElement group,
        List<Input> inputs)
    {
        RejectRedirect(source);
        var entries = source.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
        if (entries.Select(entry => entry.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            throw new InvalidDataException("Windows package inputs have colliding names.");

        foreach (var entry in entries)
        {
            RejectRedirect(entry);
            var path = prefix + entry.Name;
            if (entry is DirectoryInfo directory)
            {
                var childId = Id("Directory", path);
                var child = new XElement(Wix + "Directory", new XAttribute("Id", childId), new XAttribute("Name", directory.Name));
                authoring.Add(child);
                AddFolderComponent(child, group, childId, path + "/");
                AddDirectory(directory, path + "/", child, group, inputs);
            }
            else
            {
                inputs.Add(new(path, entry.FullName, ReadFileDigest(entry.FullName)));
                var executable = $"{FfmpegInstallLayout.SetupDirectoryName}/{FfmpegInstallLayout.SetupExecutableName}";
                var fileId = string.Equals(executable, path, StringComparison.Ordinal) ? "BeetsManFfmpegSetup" : Id("File", path);
                AddComponent(authoring, group, path, new XElement(Wix + "File", new XAttribute("Id", fileId),
                    new XAttribute("Source", entry.FullName)));
            }
        }
    }

    private static void AddFolderComponent(XElement authoring, XElement group, string directory, string relative) =>
        AddComponent(authoring, group, relative, new XElement(Wix + "CreateFolder"),
            new XElement(Wix + "RemoveFolder", new XAttribute("Id", "Remove_" + directory), new XAttribute("On", "uninstall")));

    private static void AddComponent(XElement authoring, XElement group, string relative, params XElement[] resources)
    {
        var id = Id("Component", relative);
        var component = new XElement(Wix + "Component", new XAttribute("Id", id),
            new XAttribute("Guid", new Guid(HashIdentity(relative).AsSpan(0, 16)).ToString("B")),
            resources,
            new XElement(Wix + "RegistryValue", new XAttribute("Root", "HKCU"), new XAttribute("Key", InstallerRegistryKey),
                new XAttribute("Name", id), new XAttribute("Type", "integer"), new XAttribute("Value", 1), new XAttribute("KeyPath", "yes")));
        authoring.Add(component);
        group.Add(new XElement(Wix + "ComponentRef", new XAttribute("Id", id)));
    }

    private static string Id(string kind, string path) => kind + "_" + Convert.ToHexString(HashIdentity(path).AsSpan(0, 16));

    private static byte[] HashIdentity(string path) => SHA256.HashData(Encoding.UTF8.GetBytes("BeetsMan.User.X64/" + path.ToUpperInvariant()));

    private static string ReadFileDigest(string path)
    {
        RejectRedirect(new FileInfo(path));
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void RejectRedirect(FileSystemInfo entry)
    {
        if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"The installer input {entry.Name} is redirected.");
    }
}
