using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Encodes and reads the bounded DNS-SD records exchanged by Beets Man desktops on the local link.</summary>
/// <remarks>2026-11-29: Limit FR-PEERSYNC-001#ac-discovery to untrusted, session-scoped endpoint advertisements.</remarks>
internal static class DirectPeerDnsSdPacket
{
    internal const int MaximumLength = 1232;
    internal const uint AnnouncementTtl = 30;
    private const int HeaderSize = 12;
    private const int MaximumLabelBytes = 96;
    private const string ServiceName = "_beetsman._tcp.local";
    private const ushort InternetClass = 1;
    private const ushort UniqueInternetClass = 0x8001;
    private const ushort AddressRecord = 1;
    private const ushort PointerRecord = 12;
    private const ushort TextRecord = 16;
    private const ushort ServiceRecord = 33;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Contains the advertisement's temporary ID, display label, port and bounded cache lifetime.</summary>
    internal readonly record struct Announcement(Guid Id, string Label, ushort Port, uint Ttl);

    /// <summary>Creates a multicast PTR question for Beets Man peers.</summary>
    internal static byte[] WriteBrowse()
    {
        using var packet = new MemoryStream();
        packet.Write([0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        WriteName(packet, ServiceName);
        packet.Write([0, (byte)PointerRecord, 0, (byte)InternetClass]);
        return packet.ToArray();
    }

    /// <summary>Checks whether a multicast question asks for Beets Man peer advertisements.</summary>
    internal static bool IsBrowse(ReadOnlySpan<byte> packet)
    {
        if (!HasHeader(packet, flags: 0, questions: 1, answers: 0, additional: 0))
            return false;

        var offset = HeaderSize;
        return TryReadName(packet, ref offset, out var name) && NameEquals(name, ServiceName) &&
            packet.Length - offset == 4 && ReadUInt16(packet[offset..]) == PointerRecord &&
            ReadUInt16(packet[(offset + 2)..]) == InternetClass;
    }

    /// <summary>Writes an announcement or an identical goodbye with a zero TTL.</summary>
    internal static byte[] WriteAnnouncement(Guid id, string label, IPEndPoint endpoint, bool goodbye = false)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("An announcement needs a temporary instance ID.", nameof(id));
        if (endpoint.AddressFamily != AddressFamily.InterNetwork || endpoint.Port == 0)
            throw new ArgumentException("An announcement needs an IPv4 endpoint and port.", nameof(endpoint));
        if (!IsLabelValid(label))
            throw new ArgumentException("The discovery display label is invalid.", nameof(label));

        var instance = $"{id:N}.{ServiceName}";
        var host = $"peer-{id:N}.local";
        var ttl = goodbye ? 0 : AnnouncementTtl;
        using var packet = new MemoryStream();
        packet.Write([0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 3]);
        WriteRecord(packet, ServiceName, PointerRecord, InternetClass, ttl, EncodeName(instance));

        byte[] service = [0, 0, 0, 0, (byte)(endpoint.Port >> 8), (byte)endpoint.Port, .. EncodeName(host)];
        WriteRecord(packet, instance, ServiceRecord, UniqueInternetClass, ttl, service);

        var labelBytes = Utf8.GetBytes(label);
        byte[] text = [3, .. "v=1"u8, (byte)(6 + labelBytes.Length), .. "label="u8, .. labelBytes];
        WriteRecord(packet, instance, TextRecord, UniqueInternetClass, ttl, text);
        WriteRecord(packet, host, AddressRecord, UniqueInternetClass, ttl, endpoint.Address.GetAddressBytes());
        return packet.ToArray();
    }

    /// <summary>Reads a complete v1 PTR/SRV/TXT/A advertisement whose route matches the datagram source.</summary>
    internal static bool TryReadAnnouncement(ReadOnlySpan<byte> packet, IPAddress source, out Announcement announcement)
    {
        announcement = default;
        if (!HasHeader(packet, flags: 0x8400, questions: 0, answers: 1, additional: 3) ||
            source.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var offset = HeaderSize;
        if (!TryReadRecord(packet, ref offset, out var pointer) || pointer.Type != PointerRecord || pointer.Class != InternetClass ||
            !NameEquals(pointer.Name, ServiceName) || !TryReadRecordName(packet, pointer, 0, out var instance) ||
            instance.Length != 33 + ServiceName.Length || !NameEquals(instance[32..], $".{ServiceName}") ||
            !Guid.TryParseExact(instance.AsSpan(0, 32), "N", out var id) || id == Guid.Empty)
            return false;

        Record service = default;
        Record text = default;
        Record address = default;
        for (var index = 0; index < 3; index++)
        {
            if (!TryReadRecord(packet, ref offset, out var record) || (record.Class & 0x7fff) != InternetClass)
                return false;

            switch (record.Type)
            {
                case ServiceRecord when service.Type == 0: service = record; break;
                case TextRecord when text.Type == 0: text = record; break;
                case AddressRecord when address.Type == 0: address = record; break;
                default: return false;
            }
        }

        if (offset != packet.Length || !NameEquals(service.Name, instance) || !NameEquals(text.Name, instance) ||
            !NameEquals(address.Name, $"peer-{id:N}.local") || service.Length <= 6 || address.Length != 4 ||
            !TryReadRecordName(packet, service, 6, out var target) || !NameEquals(target, address.Name) ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[service.DataOffset..]) != 0 ||
            !packet.Slice(address.DataOffset, address.Length).SequenceEqual(source.GetAddressBytes()) ||
            !TryReadText(packet.Slice(text.DataOffset, text.Length), out var label))
            return false;

        var port = ReadUInt16(packet[(service.DataOffset + 4)..]);
        if (port == 0)
            return false;

        var ttl = Math.Min(AnnouncementTtl, Math.Min(Math.Min(pointer.Ttl, service.Ttl), Math.Min(text.Ttl, address.Ttl)));
        announcement = new(id, label, port, ttl);
        return true;
    }

    private static bool HasHeader(ReadOnlySpan<byte> packet, ushort flags, ushort questions, ushort answers, ushort additional) =>
        packet.Length is >= HeaderSize and <= MaximumLength && ReadUInt16(packet) == 0 &&
        ReadUInt16(packet[2..]) == flags && ReadUInt16(packet[4..]) == questions && ReadUInt16(packet[6..]) == answers &&
        ReadUInt16(packet[8..]) == 0 && ReadUInt16(packet[10..]) == additional;

    private static bool TryReadRecord(ReadOnlySpan<byte> packet, ref int offset, out Record record)
    {
        record = default;
        if (!TryReadName(packet, ref offset, out var name) || packet.Length - offset < 10)
            return false;

        var header = packet[offset..];
        var length = ReadUInt16(header[8..]);
        if (header.Length - 10 < length)
            return false;

        record = new(name, ReadUInt16(header), ReadUInt16(header[2..]), BinaryPrimitives.ReadUInt32BigEndian(header[4..]), offset + 10, length);
        offset += 10 + length;
        return true;
    }

    private static bool TryReadRecordName(ReadOnlySpan<byte> packet, Record record, int skip, out string name)
    {
        var offset = record.DataOffset + skip;
        return TryReadName(packet, ref offset, out name) && offset == record.DataOffset + record.Length;
    }

    private static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        name = string.Empty;
        var cursor = offset;
        var pointerCount = 0;
        var labels = new StringBuilder();
        while (cursor < packet.Length)
        {
            var length = packet[cursor++];
            if (length == 0)
            {
                if (pointerCount == 0)
                    offset = cursor;
                name = labels.ToString();
                return name.Length > 0;
            }

            if ((length & 0xc0) == 0xc0)
            {
                if (cursor == packet.Length || pointerCount == 16)
                    return false;
                var target = ((length & 0x3f) << 8) | packet[cursor++];
                if (target < HeaderSize || target >= cursor - 2)
                    return false;
                if (pointerCount++ == 0)
                    offset = cursor;
                cursor = target;
                continue;
            }

            if (length > 63 || packet.Length - cursor < length || labels.Length + length + 1 > 253)
                return false;
            if (labels.Length > 0)
                labels.Append('.');
            foreach (var value in packet.Slice(cursor, length))
            {
                if (!char.IsAsciiLetterOrDigit((char)value) && value is not (byte)'-' and not (byte)'_')
                    return false;
                labels.Append((char)value);
            }
            cursor += length;
        }
        return false;
    }

    private static bool TryReadText(ReadOnlySpan<byte> data, out string label)
    {
        label = string.Empty;
        var versionSeen = false;
        while (!data.IsEmpty)
        {
            var length = data[0];
            if (length == 0 || length >= data.Length)
                return false;
            var text = data.Slice(1, length);
            data = data[(length + 1)..];
            if (!versionSeen && text.SequenceEqual("v=1"u8))
            {
                versionSeen = true;
                continue;
            }
            if (label.Length != 0 || !text.StartsWith("label="u8) || text.Length is <= 6 or > 6 + MaximumLabelBytes)
                return false;

            try { label = Utf8.GetString(text[6..]); }
            catch (DecoderFallbackException) { return false; }
        }
        return versionSeen && IsLabelValid(label);
    }

    private static bool IsLabelValid(string label)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl))
            return false;

        try { return Utf8.GetByteCount(label) <= MaximumLabelBytes; }
        catch (EncoderFallbackException) { return false; }
    }

    private static void WriteRecord(Stream packet, string name, ushort type, ushort @class, uint ttl, ReadOnlySpan<byte> data)
    {
        WriteName(packet, name);
        Span<byte> header = stackalloc byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(header, type);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], @class);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(header[8..], checked((ushort)data.Length));
        packet.Write(header);
        packet.Write(data);
    }

    private static byte[] EncodeName(string name)
    {
        using var bytes = new MemoryStream();
        WriteName(bytes, name);
        return bytes.ToArray();
    }

    private static void WriteName(Stream packet, string name)
    {
        foreach (var label in name.Split('.'))
        {
            packet.WriteByte((byte)label.Length);
            packet.Write(Encoding.ASCII.GetBytes(label));
        }
        packet.WriteByte(0);
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static bool NameEquals(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private readonly record struct Record(string Name, ushort Type, ushort Class, uint Ttl, int DataOffset, int Length);
}
