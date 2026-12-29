using System.Text.Json;

// 2026-11-25: Exercise the host's actual message reader with independent replies for TEST-PLUGINS-002.
// 2026-11-28: Keep TEST-PLUGINS-002 wire tokens ordinal and avoid capturing a context in the console fixture.
var mode = (await File.ReadAllTextAsync("mode.txt").ConfigureAwait(false)).Trim();
var raw = await Console.In.ReadLineAsync().ConfigureAwait(false) ?? throw new InvalidDataException("Missing greeting.");
using var greeting = JsonDocument.Parse(raw);
var hello = greeting.RootElement;
if (hello.GetProperty("protocol").GetInt32() != 1 || hello.GetProperty("kind").GetString() is not "hello" ||
    hello.GetProperty("pluginId").GetString() is not "example.visualizer" || hello.GetProperty("version").GetString() is not "1.0.0")
    return 11;
if (mode is "exit")
    return 17;
if (mode is "timeout")
    await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
if (mode is "report-pid")
    await File.WriteAllTextAsync("worker.pid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);

switch (mode)
{
    case "malformed":
        Console.WriteLine("{broken");
        break;
    case "oversized":
        Console.WriteLine(new string('x', 70_000));
        break;
    default:
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            protocol = 1, kind = "ready",
            requestId = mode is "wrong-id" ? Guid.NewGuid() : hello.GetProperty("requestId").GetGuid(),
            pluginId = "example.visualizer", version = mode is "wrong-version" ? "2.0.0" : "1.0.0",
            contributions = mode switch
            {
                "actions" => new[] { new { contributionId = "pause", kind = "action" }, new { contributionId = "note", kind = "action" } },
                "panel" => new[] { new { contributionId = "listening-notes", kind = "panel" }, new { contributionId = "save-note", kind = "action" } },
                "panel-no-action" => new[] { new { contributionId = "listening-notes", kind = "panel" } },
                "visualization" => new object[] { new { contributionId = "levels", kind = "visualization", telemetryProtocol = 1 } },
                "video" or "video-retired" or "video-invalid-id" or "video-workflow" or "video-offline" or "video-no-matches" =>
                    new[] { new { contributionId = "music-video", kind = "video" } },
                _ => new[] { new { contributionId = mode is "undeclared" ? "unknown" : "levels", kind = "visualization" } }
            }
        }));
        break;
}
if (mode is "exit-after-ready")
    await Task.Delay(TimeSpan.FromMilliseconds(600)).ConfigureAwait(false);
else if (mode is "actions")
{
    while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } actionLine)
    {
        using var document = JsonDocument.Parse(actionLine);
        var call = document.RootElement;
        var name = call.GetProperty("contributionId").GetString();
        if (call.GetProperty("kind").GetString() is not "invoke" || call.GetProperty("operationId").GetGuid() == Guid.Empty)
            return 21;
        var input = call.GetProperty("arguments").GetProperty("input").GetString();
        if (input is "timeout")
            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            protocol = 1, kind = "result", requestId = call.GetProperty("requestId").GetGuid(),
            pluginId = "example.visualizer", version = "1.0.0", contributionId = name,
            message = input is "literal note ; $(example)" ? "Paused by approved action" : "Worker result",
            hostAction = input is "unauthorized" ? "settings.write" : "playback.pause"
        }));
    }
}
else if (mode is "panel")
{
    // 2026-11-25: Capture the actual worker input for FR-PLUGINS-001#ac-visualize.
    while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } actionLine)
    {
        using var document = JsonDocument.Parse(actionLine);
        var call = document.RootElement;
        if (call.GetProperty("kind").GetString() is not "invoke" || call.GetProperty("operationId").GetGuid() == Guid.Empty ||
            call.GetProperty("contributionId").GetString() is not "save-note")
            return 22;
        await File.WriteAllTextAsync("panel-arguments.json", call.GetProperty("arguments").GetRawText()).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            protocol = 1, kind = "result", requestId = call.GetProperty("requestId").GetGuid(),
            pluginId = "example.visualizer", version = "1.0.0", contributionId = "save-note",
            message = "Listening note saved"
        }));
    }
}
else if (mode is "visualization")
{
    // 2026-11-25: Validate real messages and reply with current, stale, and timed-out frames for TEST-PLUGINS-002.
    var count = 0;
    while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } frameLine)
    {
        using var document = JsonDocument.Parse(frameLine);
        var call = document.RootElement;
        var sequence = call.GetProperty("sequence").GetInt64();
        var waveform = call.GetProperty("waveform");
        var spectrum = call.GetProperty("spectrum");
        if (call.GetProperty("kind").GetString() is not "visualize" || call.GetProperty("protocol").GetInt32() != 1 ||
            call.GetProperty("contributionId").GetString() is not "levels" || call.GetProperty("pluginId").GetString() is not "example.visualizer" ||
            call.GetProperty("version").GetString() is not "1.0.0" || call.GetProperty("sampleRate").GetInt32() != 48000 ||
            waveform.GetArrayLength() != 64 || waveform[0].GetSingle() != -0.25f ||
            spectrum.GetArrayLength() != 32 || spectrum[0].GetSingle() != 0.375f)
            return 23;
        count++;
        await File.WriteAllTextAsync($"visualization-{count}.json", frameLine).ConfigureAwait(false);
        if (count == 3)
            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            protocol = 1, kind = "frame", requestId = call.GetProperty("requestId").GetGuid(),
            pluginId = "example.visualizer", version = "1.0.0", contributionId = "levels",
            sessionId = call.GetProperty("sessionId").GetGuid(),
            sequence = count == 2 ? sequence - 1 : sequence,
            levels = count == 2 ? new[] { 0.98f } : new[] { 0.125f, 0.5f, 0.875f }
        }));
    }
}
else if (mode is "video" or "video-retired" or "video-invalid-id" or "video-workflow" or "video-offline" or "video-no-matches")
{
    // 2026-12-29: Return independently scripted video replies for TR-MUSICVIDEO-ARCH-001#ac-contract.
    // 2026-12-29: Return a usable second lookup after an offline or empty first lookup for TEST-MUSICVIDEO-001#ac-mock-then-bind.
    var expectedTitle = mode is "video-workflow" or "video-offline" or "video-no-matches" ? "Night Drive" : "Test recording";
    var firstLookup = true;
    while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } line)
    {
        using var message = JsonDocument.Parse(line);
        var call = message.RootElement;
        if (call.GetProperty("kind").GetString() is not "lookup-video" || call.GetProperty("contributionId").GetString() is not "music-video" ||
            !string.Equals(call.GetProperty("title").GetString(), expectedTitle, StringComparison.Ordinal))
            return 24;
        var status = firstLookup && (mode is "video-offline" or "video-no-matches") ? mode["video-".Length..] : "matches";
        firstLookup = false;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            protocol = 1, kind = "video-candidates", requestId = call.GetProperty("requestId").GetGuid(),
            pluginId = "example.visualizer", version = "1.0.0", contributionId = "music-video",
            activationId = mode is "video-retired" ? Guid.NewGuid() : call.GetProperty("activationId").GetGuid(),
            sessionId = call.GetProperty("sessionId").GetGuid(), entryId = call.GetProperty("entryId"),
            libraryId = call.GetProperty("libraryId").GetGuid(), catalogId = call.GetProperty("catalogId").GetGuid(),
            recordingId = call.GetProperty("recordingId").GetGuid(), status,
            candidates = status == "matches" ? new[]
            {
                new { videoId = mode is "video-invalid-id" ? "http://host" : "fixture_001", title = "First fixture" },
                new { videoId = "fixture_002", title = "Second fixture" }
            } : []
        }));
    }
}
else
    await Console.In.ReadLineAsync().ConfigureAwait(false);
return 0;

namespace BeetsMan.Plugin.WorkerFixture
{
    /// <summary>Locates the real test executable and its .NET hosting metadata.</summary>
    public sealed class WorkerFixtureAssembly;
}
