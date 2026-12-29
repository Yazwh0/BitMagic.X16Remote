using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace BitMagic.X16Remote;

/// <summary>A BRK location: the bank only matters for $a000-$bfff.</summary>
public readonly record struct BreakpointLocation(ushort Address, byte Bank)
{
    public override string ToString() => Address is >= 0xa000 and < 0xc000 ? $"{Bank:X2}:{Address:X4}" : $"{Address:X4}";
}

/// <summary>From HELLO: the stub's version, its bank, and where it keeps $0100 onwards while stopped.</summary>
/// <param name="HandlerStart">Where the stub's handler is in fixed RAM: the loader puts it where the ROM leaves room.</param>
/// <param name="Is65816">The X16 has a 65816. False too for a stub from before it said.</param>
/// <param name="ExitBrk">The BRK at the end of the handler, that a program the debugger runs returns to.</param>
public sealed record StubInfo(int Version, byte Bank, int MaxBreakpoints, ushort SavedStack, int StackSize,
    ushort HandlerStart = StubInfo.OldHandlerStart, ushort ExitBrk = StubInfo.OldExitBrk, bool Is65816 = false)
{
    /// <summary>Where the first stub's 40 byte handler always was, for a stub whose HELLO doesn't say.</summary>
    public const ushort OldHandlerStart = 0x0342;
    public const ushort OldExitBrk = 0x0369;
}

/// <summary>What the debugger needs from the X16, so it can be tested without one.</summary>
public interface IX16Target
{
    Task<byte[]> ReadAsync(byte bank, ushort address, int length, CancellationToken cancellationToken = default);
    Task WriteAsync(byte bank, ushort address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
    Task SetBreakpointsAsync(IReadOnlyList<BreakpointLocation> breakpoints, CancellationToken cancellationToken = default);
    /// <summary>Resumes. <paramref name="frameSp"/> moves the frame the stub returns through.</summary>
    Task ContinueAsync(byte? frameSp = null, CancellationToken cancellationToken = default);
    Task PauseAsync(CancellationToken cancellationToken = default);
    Task<StopInfo> WaitForStopAsync(CancellationToken cancellationToken = default);
    /// <summary>VRAM, $00000-$1FFFF. The stub puts VERA's port registers back afterwards.</summary>
    Task<byte[]> ReadVramAsync(int address, int length, CancellationToken cancellationToken = default);
    Task WriteVramAsync(int address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
    /// <summary>
    /// Puts the vectors back and resumes through <paramref name="frameSp"/> with the debugger gone. With
    /// <paramref name="say"/> (only when nothing is part way through) the X16 prints that it's unloaded.
    /// </summary>
    Task UnloadAsync(bool say, byte frameSp, CancellationToken cancellationToken = default);
}

/// <summary>
/// The connection to the stub over TCP (the X16 dials in through ZiModem). Requests are one at a
/// time: the stub only talks while stopped, apart from STOPPED itself.
/// </summary>
public sealed class X16Link : IX16Target, IKernalFiles, IAsyncDisposable
{
    public const int ReadChunk = 200;
    public const int WriteChunk = 200;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

    private readonly Stream _stream;
    private readonly IDisposable? _owner;
    private readonly Channel<Packet> _packets = Channel.CreateUnbounded<Packet>();
    private readonly PacketDecoder _decoder = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;

    public event Action<string>? Log;

    public X16Link(Stream stream, IDisposable? owner = null)
    {
        _stream = stream;
        _owner = owner;
        _reader = Task.Run(ReadLoop);
    }

    /// <summary>Waits for the X16 to dial in.</summary>
    public static async Task<X16Link> ListenAsync(int port, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        log?.Invoke($"Waiting for the X16 on port {port}");
        try
        {
            var client = await listener.AcceptTcpClientAsync(cancellationToken);
            client.NoDelay = true;
            log?.Invoke($"X16 connected from {client.Client.RemoteEndPoint}");
            var link = new X16Link(client.GetStream(), client) { Remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address };
            if (log != null)
                link.Log += log;
            return link;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Connects through the VS Code extension, which waits for the X16 while VS Code is open (so it can dial in
    /// before a session starts) and passes its connection through to a local port. The extension sends one line
    /// first, "X16RELAY address", with the X16's address, then the X16's bytes, from when it connected.
    /// </summary>
    public static async Task<X16Link> ConnectRelayAsync(int port, CancellationToken cancellationToken = default)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            var stream = client.GetStream();
            var header = await ReadHeaderAsync(stream, cancellationToken);
            const string prefix = "X16RELAY ";
            if (!header.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException($"The extension's relay didn't start with {prefix.Trim()}: '{header}'.");
            IPAddress.TryParse(header[prefix.Length..].Trim(), out var remote);
            return new X16Link(stream, client) { Remote = remote };
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // the relay's header line, a byte at a time so nothing after it is read
    private static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (line.Count < 128)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
                throw new IOException("The extension's relay closed before the X16 connected.");
            if (one[0] == '\n')
                return System.Text.Encoding.ASCII.GetString(line.ToArray());
            line.Add(one[0]);
        }
        throw new InvalidDataException("The extension's relay header is too long.");
    }

    public bool Connected => !_reader.IsCompleted;

    /// <summary>The X16's network address (its WiFi card's), when it dialled in over TCP.</summary>
    public IPAddress? Remote { get; init; }

    /// <summary>
    /// Which X16 this is, for telling machines apart: its name as the network knows it (a reverse DNS lookup of its
    /// address, eg what the router calls the WiFi card) and its address, or just the address if there's no name.
    /// </summary>
    public async Task<string> DescribeRemoteAsync(TimeSpan? timeout = null)
    {
        if (Remote == null)
            return "the X16";
        var address = Remote.IsIPv4MappedToIPv6 ? Remote.MapToIPv4() : Remote;
        try
        {
            var entry = await Dns.GetHostEntryAsync(address).WaitAsync(timeout ?? TimeSpan.FromSeconds(2));
            var name = entry.HostName;
            if (!string.IsNullOrWhiteSpace(name) && name != address.ToString())
                return $"{name} ({address})";
        }
        catch (Exception)
        {
            // no name, or the lookup was slow: the address will do
        }
        return address.ToString();
    }

    private async Task ReadLoop()
    {
        var buffer = new byte[1024];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var read = await _stream.ReadAsync(buffer, _stop.Token);
                if (read == 0)
                    break;
                var skipped = _decoder.SkippedBytes;
                foreach (var packet in _decoder.Feed(buffer.AsSpan(0, read)))
                    await _packets.Writer.WriteAsync(packet, _stop.Token);
                if (_decoder.SkippedBytes != skipped)
                    Log?.Invoke($"Skipped {_decoder.SkippedBytes - skipped} bytes that weren't packets");
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            _packets.Writer.TryComplete();
        }
    }

    private async Task SendAsync(Command command, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var data = PacketCodec.Encode(command, payload.Span);
        // a pause can come from another thread while a request is going out: keep packets whole
        await _sending.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(data, cancellationToken);
            await _stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _sending.Release();
        }
    }

    private readonly SemaphoreSlim _sending = new(1, 1);

    private async Task<Packet> ReceiveAsync(TimeSpan? timeout, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != null)
            linked.CancelAfter(timeout.Value);
        try
        {
            return await _packets.Reader.ReadAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The X16 didn't reply.");
        }
        catch (ChannelClosedException)
        {
            throw new IOException("The X16 disconnected.");
        }
    }

    private async Task<Packet> RequestAsync(Command command, ReadOnlyMemory<byte> payload, Command expected, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await SendAsync(command, payload, cancellationToken);
            var reply = await ReceiveAsync(ReplyTimeout, cancellationToken);
            if (reply.Command == expected)
                return reply;
            if (reply.Command == Command.Nak)
            {
                Log?.Invoke($"{command} was NAKed, sending it again");
                continue;
            }
            throw new InvalidDataException($"Expected {expected} in reply to {command}, got {reply.Command}.");
        }
        throw new IOException($"{command} was NAKed three times.");
    }

    public async Task<StubInfo> HelloAsync(CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(Command.Hello, ReadOnlyMemory<byte>.Empty, Command.HelloReply, cancellationToken);
        var p = reply.Payload;
        if (p.Length < 6)
            throw new InvalidDataException($"HELLO is {p.Length} bytes, expected 6: an older stub?");
        // a newer stub's HELLO also says where its handler is (the first one's was always at $0342-$0369)
        return p.Length >= 10
            ? new StubInfo(p[0], p[1], p[2], (ushort)(p[3] | (p[4] << 8)), p[5], (ushort)(p[6] | (p[7] << 8)), (ushort)(p[8] | (p[9] << 8)),
                Is65816: p.Length > 10 && p[10] == 1)
            : new StubInfo(p[0], p[1], p[2], (ushort)(p[3] | (p[4] << 8)), p[5]);
    }

    public async Task<StopInfo> GetStateAsync(CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(Command.State, ReadOnlyMemory<byte>.Empty, Command.Stopped, cancellationToken);
        return StopInfo.Parse(reply.Payload);
    }

    public async Task<byte[]> ReadAsync(byte bank, ushort address, int length, CancellationToken cancellationToken = default)
    {
        var result = new byte[length];
        for (var done = 0; done < length;)
        {
            var count = Math.Min(ReadChunk, length - done);
            var at = (ushort)(address + done);
            var reply = await RequestAsync(Command.Read, new byte[] { bank, (byte)at, (byte)(at >> 8), (byte)count }, Command.Data, cancellationToken);
            if (reply.Payload.Length != count)
                throw new InvalidDataException($"Asked for {count} bytes at ${at:X4}, got {reply.Payload.Length}.");
            reply.Payload.CopyTo(result, done);
            done += count;
        }
        return result;
    }

    public async Task WriteAsync(byte bank, ushort address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        for (var done = 0; done < data.Length;)
        {
            var count = Math.Min(WriteChunk, data.Length - done);
            var at = (ushort)(address + done);
            var payload = new byte[count + 3];
            payload[0] = bank;
            payload[1] = (byte)at;
            payload[2] = (byte)(at >> 8);
            data.Slice(done, count).CopyTo(payload.AsMemory(3));
            await RequestAsync(Command.Write, payload, Command.Ack, cancellationToken);
            done += count;
        }
    }

    public const int VramSize = 0x20000;

    public async Task<byte[]> ReadVramAsync(int address, int length, CancellationToken cancellationToken = default)
    {
        CheckVram(address, length);
        var result = new byte[length];
        for (var done = 0; done < length;)
        {
            var count = Math.Min(ReadChunk, length - done);
            var at = address + done;
            var reply = await RequestAsync(Command.ReadVram, new byte[] { (byte)at, (byte)(at >> 8), (byte)(at >> 16), (byte)count }, Command.Data, cancellationToken);
            if (reply.Payload.Length != count)
                throw new InvalidDataException($"Asked for {count} bytes of VRAM at ${at:X5}, got {reply.Payload.Length}.");
            reply.Payload.CopyTo(result, done);
            done += count;
        }
        return result;
    }

    public async Task WriteVramAsync(int address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        CheckVram(address, data.Length);
        for (var done = 0; done < data.Length;)
        {
            var count = Math.Min(WriteChunk, data.Length - done);
            var at = address + done;
            var payload = new byte[count + 3];
            payload[0] = (byte)at;
            payload[1] = (byte)(at >> 8);
            payload[2] = (byte)(at >> 16);
            data.Slice(done, count).CopyTo(payload.AsMemory(3));
            await RequestAsync(Command.WriteVram, payload, Command.Ack, cancellationToken);
            done += count;
        }
    }

    private static void CheckVram(int address, int length)
    {
        if (address < 0 || length < 0 || address + length > VramSize)
            throw new ArgumentException($"VRAM is $00000-$1FFFF; ${address:X5} + {length} is outside it.");
    }

    public async Task SetBreakpointsAsync(IReadOnlyList<BreakpointLocation> breakpoints, CancellationToken cancellationToken = default)
    {
        if (breakpoints.Count > 64)
            throw new ArgumentException("The stub takes at most 64 breakpoints.", nameof(breakpoints));
        var payload = new byte[1 + breakpoints.Count * 3];
        payload[0] = (byte)breakpoints.Count;
        for (var i = 0; i < breakpoints.Count; i++)
        {
            payload[1 + i * 3] = (byte)breakpoints[i].Address;
            payload[2 + i * 3] = (byte)(breakpoints[i].Address >> 8);
            payload[3 + i * 3] = breakpoints[i].Bank;
        }
        await RequestAsync(Command.SetBreakpoints, payload, Command.Ack, cancellationToken);
    }

    public async Task<KernalResult> FileOpenAsync(byte logicalFile, byte device, byte secondary, ReadOnlyMemory<byte> name, CancellationToken cancellationToken = default)
    {
        if (name.Length > KernalFiles.MaxName)
            throw new ArgumentException($"A file name is at most {KernalFiles.MaxName} bytes.", nameof(name));
        var payload = new byte[3 + name.Length];
        payload[0] = logicalFile;
        payload[1] = device;
        payload[2] = secondary;
        name.CopyTo(payload.AsMemory(3));
        var reply = await RequestAsync(Command.FileOpen, payload, Command.FileReply, cancellationToken);
        return KernalResult.Parse(reply.Payload);
    }

    public async Task<KernalResult> FileReadAsync(byte logicalFile, int count, CancellationToken cancellationToken = default)
    {
        if (count is < 0 or > KernalFiles.MaxRead)
            throw new ArgumentOutOfRangeException(nameof(count));
        var reply = await RequestAsync(Command.FileRead, new byte[] { logicalFile, (byte)count }, Command.FileReply, cancellationToken);
        return KernalResult.Parse(reply.Payload);
    }

    public async Task<KernalResult> FileWriteAsync(byte logicalFile, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.Length > KernalFiles.MaxWrite)
            throw new ArgumentException($"At most {KernalFiles.MaxWrite} bytes at a time.", nameof(data));
        var payload = new byte[1 + data.Length];
        payload[0] = logicalFile;
        data.CopyTo(payload.AsMemory(1));
        var reply = await RequestAsync(Command.FileWrite, payload, Command.FileReply, cancellationToken);
        return KernalResult.Parse(reply.Payload);
    }

    public async Task<KernalResult> FileCloseAsync(byte logicalFile, CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(Command.FileClose, new byte[] { logicalFile }, Command.FileReply, cancellationToken);
        return KernalResult.Parse(reply.Payload);
    }

    public async Task<KernalResult> FileReadStreamAsync(byte logicalFile, Stream destination, long most = KernalFiles.MaxStream, CancellationToken cancellationToken = default)
    {
        most = Math.Clamp(most, 0, KernalFiles.MaxStream);
        await SendAsync(Command.FileReadStream, new[] { logicalFile, (byte)most, (byte)(most >> 8), (byte)(most >> 16) }, cancellationToken);
        long received = 0;
        while (true)
        {
            var packet = await ReceiveAsync(ReplyTimeout, cancellationToken);
            switch (packet.Command)
            {
                case Command.FileData:
                    await destination.WriteAsync(packet.Payload, cancellationToken);
                    received += packet.Payload.Length;
                    continue;
                case Command.FileReply:
                {
                    var result = KernalResult.Parse(packet.Payload);
                    // the stub says how much of "most" it didn't send; a packet lost on the way shows up here
                    if (!result.Failed && result.Data.Length >= 3)
                    {
                        var sent = most - (result.Data[0] | result.Data[1] << 8 | result.Data[2] << 16);
                        if (sent != received)
                            throw new IOException($"The X16 sent {sent} bytes of the file, but {received} arrived intact.");
                    }
                    return result;
                }
                case Command.Nak:
                    throw new IOException("The X16 didn't take the read request (a bad checksum on the way).");
                default:
                    throw new InvalidDataException($"Expected file data, got {packet.Command}.");
            }
        }
    }

    public async Task<KernalResult> FileWriteStreamAsync(byte logicalFile, ReadOnlyMemory<byte> data, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        if (data.Length > KernalFiles.MaxStream)
            throw new ArgumentException($"At most {KernalFiles.MaxStream} bytes in one stream.", nameof(data));
        var length = data.Length;
        var go = KernalResult.Parse((await RequestAsync(Command.FileWriteStream,
            new[] { logicalFile, (byte)length, (byte)(length >> 8), (byte)(length >> 16) }, Command.FileReply, cancellationToken)).Payload);
        if (go.Failed)
            return go;

        // the bytes as they are, no packets: the stub counts them in. Flow control paces them.
        const int chunk = 4096;
        for (var done = 0; done < length;)
        {
            var count = Math.Min(chunk, length - done);
            await SendRawAsync(data.Slice(done, count), cancellationToken);
            done += count;
            progress?.Report(done);
        }

        // what's still buffered on the way (the OS, the WiFi card) can take a while to drain
        var reply = await ReceiveAsync(TimeSpan.FromSeconds(30 + length / 1024.0), cancellationToken);
        if (reply.Command != Command.FileReply)
            throw new InvalidDataException($"Expected the end of the write, got {reply.Command}.");
        var result = KernalResult.Parse(reply.Payload);
        if (result.Data.Length < 5)
            throw new InvalidDataException("The end of the write was too short.");
        var missing = result.Data[0] | result.Data[1] << 8 | result.Data[2] << 16;
        var sum = (ushort)(result.Data[3] | result.Data[4] << 8);
        if (result.Error == 0xff || missing != 0)
            throw new IOException($"The X16 only got {length - missing} of {length} bytes: the data stopped coming.");
        ushort expected = 0;
        foreach (var b in data.Span)
            expected += b;
        if (sum != expected)
            throw new IOException("The data reached the X16 damaged (its checksum didn't match).");
        return result;
    }

    /// <summary>Bytes straight onto the connection, for a stream the stub is expecting.</summary>
    private async Task SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(data, cancellationToken);
            await _stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _sending.Release();
        }
    }

    public async Task UnloadAsync(bool say, byte frameSp, CancellationToken cancellationToken = default) =>
        await RequestAsync(Command.Unload, new byte[] { (byte)(say ? 1 : 0), frameSp }, Command.Ack, cancellationToken);

    public Task ContinueAsync(byte? frameSp = null, CancellationToken cancellationToken = default) =>
        SendAsync(Command.Continue, frameSp is { } sp ? new[] { sp } : ReadOnlyMemory<byte>.Empty, cancellationToken);

    public Task PauseAsync(CancellationToken cancellationToken = default) =>
        SendAsync(Command.Pause, ReadOnlyMemory<byte>.Empty, cancellationToken);

    public async Task<StopInfo> WaitForStopAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var packet = await ReceiveAsync(null, cancellationToken);
            if (packet.Command == Command.Stopped)
                return StopInfo.Parse(packet.Payload);
            Log?.Invoke($"Ignored {packet.Command} while waiting for a stop");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _reader; } catch { }
        await _stream.DisposeAsync();
        _owner?.Dispose();
    }
}
