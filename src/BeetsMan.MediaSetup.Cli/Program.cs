using BeetsMan.MediaSetup;

return await RunAsync(args).ConfigureAwait(false);

static async Task<int> RunAsync(string[] args)
{
    if (!OperatingSystem.IsWindows())
        return ReportFailure("windows-setup-required", "run-the-beets-man-installer-on-windows");

    var setupDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    if (!string.Equals(Path.GetFileName(setupDirectory), FfmpegInstallLayout.SetupDirectoryName, StringComparison.OrdinalIgnoreCase) ||
        Directory.GetParent(setupDirectory) is not { } application)
        return ReportFailure("setup-location-invalid", "run-the-beets-man-installer");

    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
    using var handler = new SocketsHttpHandler { UseCookies = false, MaxAutomaticRedirections = 5 };
    using var client = new HttpClient(handler);
    var candidates = FfmpegInstallLayout.WindowsPathCandidates(Environment.GetEnvironmentVariable("PATH")).ToArray();
    var setup = new FfmpegSetupAction(new(new FfmpegProcessProbe()), new(new FfmpegProcessProbe()), new PackageDownload(client));
    try
    {
        var result = await setup.DispatchAsync(args, application.FullName, candidates, candidates, deadline.Token).ConfigureAwait(false);
        if (result.Runtime is null)
            return ReportFailure(result.ErrorCode!, result.Recovery!);
        return 0;
    }
    catch (OperationCanceledException)
    {
        return ReportFailure("ffmpeg-setup-timeout", "retry-setup-or-use-vetted-offline-bundle");
    }
}

static int ReportFailure(string code, string recovery)
{
    var line = $"{DateTimeOffset.UtcNow:o} Beets Man FFmpeg setup: {code}. Recovery: {recovery}.";
    Console.Error.WriteLine(line);
    var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    if (string.IsNullOrEmpty(localData))
        return 1;

    try
    {
        var log = Directory.CreateDirectory(Path.Combine(localData, "beets-man", "logs"));
        File.AppendAllLines(Path.Combine(log.FullName, "ffmpeg-setup.log"), [line]);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine("Beets Man could not write the setup log.");
    }

    return 1;
}

internal sealed class PackageDownload(HttpClient client) : IFfmpegArchiveDownload
{
    public async Task<Stream> OpenAsync(Uri uri, CancellationToken token)
    {
        try
        {
            return await client.GetStreamAsync(uri, token).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new FfmpegSetupFailure("download-unavailable", "select-vetted-offline-bundle");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FfmpegSetupFailure("download-unavailable", "select-vetted-offline-bundle");
        }
    }
}
