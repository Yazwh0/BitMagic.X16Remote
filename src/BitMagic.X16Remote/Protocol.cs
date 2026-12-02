namespace BitMagic.X16Remote;

/// <summary>Commands and replies, matching the constants in x16/stub/debug.bmasm.</summary>
public enum Command : byte
{
    Hello = 0x01,
    State = 0x02,
    Read = 0x03,
    Write = 0x04,
    SetBreakpoints = 0x06,
    Continue = 0x07,
    ReadVram = 0x08,
    WriteVram = 0x09,
    Pause = 0x0a,
    FileOpen = 0x0b,
    FileRead = 0x0c,
    FileWrite = 0x0d,
    FileClose = 0x0e,
    Unload = 0x0f,
    FileWriteStream = 0x10,
    FileReadStream = 0x11,

    HelloReply = 0x81,
    Data = 0x83,
    Ack = 0x84,
    FileReply = 0x85,
    FileData = 0x86,
    Stopped = 0x90,
    Nak = 0xee,
}

public sealed record Packet(Command Command, byte[] Payload);

/// <summary>
/// Packets are SYNC, length, command, payload, checksum, where the checksum is the 8 bit sum of
/// the command and payload bytes.
/// </summary>
public static class PacketCodec
{
    public const byte Sync = 0xa5;
    public const int MaxPayload = 255;

    public static byte[] Encode(Command command, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
            throw new ArgumentException($"Payload is {payload.Length} bytes, the most is {MaxPayload}.", nameof(payload));

        var data = new byte[payload.Length + 4];
        data[0] = Sync;
        data[1] = (byte)payload.Length;
        data[2] = (byte)command;
        var sum = (byte)command;
        for (var i = 0; i < payload.Length; i++)
        {
            data[3 + i] = payload[i];
            sum += payload[i];
        }
        data[^1] = sum;
        return data;
    }
}

/// <summary>
/// Pulls packets out of a byte stream. Bytes before a SYNC (eg modem messages) and packets with a
/// bad checksum are skipped, and counted.
/// </summary>
public sealed class PacketDecoder
{
    private readonly List<byte> _buffer = [];

    public int SkippedBytes { get; private set; }
    public int BadPackets { get; private set; }

    public IEnumerable<Packet> Feed(ReadOnlySpan<byte> data)
    {
        _buffer.AddRange(data.ToArray());
        var packets = new List<Packet>();

        while (true)
        {
            var sync = _buffer.IndexOf(PacketCodec.Sync);
            if (sync < 0)
            {
                SkippedBytes += _buffer.Count;
                _buffer.Clear();
                break;
            }
            if (sync > 0)
            {
                SkippedBytes += sync;
                _buffer.RemoveRange(0, sync);
            }

            if (_buffer.Count < 4)
                break;

            var length = _buffer[1];
            if (_buffer.Count < length + 4)
                break;

            var sum = _buffer[2];
            for (var i = 0; i < length; i++)
                sum += _buffer[3 + i];

            if (sum != _buffer[length + 3])
            {
                // not a packet after all, look for the next SYNC
                BadPackets++;
                SkippedBytes++;
                _buffer.RemoveAt(0);
                continue;
            }

            packets.Add(new Packet((Command)_buffer[2], _buffer.GetRange(3, length).ToArray()));
            _buffer.RemoveRange(0, length + 4);
        }

        return packets;
    }
}
