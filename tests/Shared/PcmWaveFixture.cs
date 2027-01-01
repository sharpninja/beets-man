namespace BeetsMan.Testing;

/// <summary>Creates deterministic uncompressed audio for native playback tests.</summary>
/// <remarks>2027-01-01: Share the original seek fixture with the recipient playback binding for TEST-RECORDS-002#ac-recipient-playlist-preference-playback.</remarks>
internal static class PcmWaveFixture
{
    /// <summary>Writes a 48 kHz mono PCM file with a known tone and duration.</summary>
    /// <param name="path">The test-owned output file.</param>
    /// <param name="frequency">The tone frequency in hertz.</param>
    /// <param name="amplitude">The peak sample amplitude.</param>
    /// <param name="seconds">The exact file duration.</param>
    internal static void Write(string path, int frequency, int amplitude, int seconds)
    {
        const int sampleRate = 48000;
        const int bytesPerSample = 2;
        var sampleCount = checked(seconds * sampleRate);
        var dataBytes = checked(sampleCount * bytesPerSample);
        using var output = new BinaryWriter(File.Create(path));
        output.Write("RIFF"u8);
        output.Write(36 + dataBytes);
        output.Write("WAVE"u8);
        output.Write("fmt "u8);
        output.Write(16);
        output.Write((short)1);
        output.Write((short)1);
        output.Write(sampleRate);
        output.Write(sampleRate * bytesPerSample);
        output.Write((short)bytesPerSample);
        output.Write((short)16);
        output.Write("data"u8);
        output.Write(dataBytes);
        for (var sample = 0; sample < sampleCount; sample++)
            output.Write((short)(amplitude * Math.Sin(2 * Math.PI * frequency * sample / sampleRate)));
    }
}
