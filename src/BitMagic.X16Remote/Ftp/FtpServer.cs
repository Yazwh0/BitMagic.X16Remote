using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace BitMagic.X16Remote.Ftp;

/// <summary>
/// A small FTP server in front of the X16's SD card. Meant for localhost: any user name and
/// password are accepted and nothing is encrypted. Transfers are always binary.
/// </summary>
public sealed class FtpServer : IAsyncDisposable
{
    public const int DefaultPort = 2121;

    private readonly Func<IRemoteFileSystem?> _fileSystem;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _sessions = [];
    private Task? _accepting;
    // log lines go through a queue, so a slow (or paused) console can never hold up a transfer
    private readonly Channel<string> _log = Channel.CreateUnbounded<string>();
    private Task? _logging;

    public event Action<string>? Log;

    /// <param name="fileSystem">The X16's files, or null while no X16 is connected.</param>
    public FtpServer(IPEndPoint endPoint, Func<IRemoteFileSystem?> fileSystem)
    {
        _fileSystem = fileSystem;
        _listener = new TcpListener(endPoint);
    }

    public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public void Start()
    {
        _listener.Start();
        _logging = Task.Run(async () =>
        {
            await foreach (var line in _log.Reader.ReadAllAsync())
            {
                try { Log?.Invoke(line); } catch { }
            }
        });
        _accepting = AcceptLoop();
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var session = new FtpSession(client, _fileSystem, message => _log.Writer.TryWrite(message));
                lock (_sessions)
                {
                    _sessions.RemoveAll(s => s.IsCompleted);
                    _sessions.Add(session.RunAsync(_stop.Token));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        Task[] sessions;
        lock (_sessions)
            sessions = [.. _sessions];
        try { await Task.WhenAll(sessions.Append(_accepting ?? Task.CompletedTask)); } catch { }
        _log.Writer.TryComplete();
        try { await (_logging ?? Task.CompletedTask); } catch { }
    }
}

internal sealed class FtpSession(TcpClient client, Func<IRemoteFileSystem?> fileSystems, Action<string> log)
{
    private static readonly TimeSpan DataTimeout = TimeSpan.FromSeconds(30);

    private readonly IPEndPoint _remote = (IPEndPoint)client.Client.RemoteEndPoint!;
    private readonly IPEndPoint _local = (IPEndPoint)client.Client.LocalEndPoint!;
    private StreamWriter _writer = null!;
    private string _current = "/";
    private string? _renameFrom;
    private TcpListener? _passive;
    private IPEndPoint? _active;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var _ = client;
        log($"FTP: {_remote} connected");
        try
        {
            var stream = client.GetStream();
            var reader = new StreamReader(stream, new UTF8Encoding(false));
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };

            await ReplyAsync(220, fileSystems() == null
                ? "BitMagic X16 Remote FTP. No X16 is connected yet."
                : "BitMagic X16 Remote FTP, serving the X16's SD card.");

            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line == null)
                    break;
                var space = line.IndexOf(' ');
                var verb = (space < 0 ? line : line[..space]).ToUpperInvariant();
                var argument = space < 0 ? "" : line[(space + 1)..];
                log(verb == "PASS" ? "FTP: PASS ****" : $"FTP: {line}");
                if (verb == "QUIT")
                {
                    await ReplyAsync(221, "Bye.");
                    break;
                }
                try
                {
                    await HandleAsync(verb, argument, cancellationToken);
                }
                catch (RemoteFileException e)
                {
                    await ReplyAsync(e.Code, e.Message);
                }
                catch (Exception e) when (e is IOException or TimeoutException or InvalidDataException or InvalidOperationException)
                {
                    await ReplyAsync(451, $"The X16 couldn't do that: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            _passive?.Stop();
            log($"FTP: {_remote} disconnected");
        }
    }

    private Task ReplyAsync(int code, string message)
    {
        if (code >= 400)
            log($"FTP: -> {code} {message}");
        return _writer.WriteLineAsync($"{code} {message}");
    }

    private IRemoteFileSystem Files => fileSystems()
        ?? throw new RemoteFileException(RemoteFileException.Unavailable, "No X16 is connected. Run DEBUG.PRG on it.");

    private string PathOf(string argument) => RemotePath.Combine(_current, argument.Trim());

    private async Task HandleAsync(string verb, string argument, CancellationToken cancellationToken)
    {
        switch (verb)
        {
            case "USER":
                await ReplyAsync(331, "Any password will do.");
                break;
            case "PASS":
                await ReplyAsync(230, "Logged in.");
                break;
            case "ACCT" or "ALLO":
                await ReplyAsync(202, "Not needed.");
                break;
            case "SYST":
                await ReplyAsync(215, "UNIX Type: L8");
                break;
            case "FEAT":
                await _writer.WriteLineAsync("211-Features:");
                foreach (var feature in new[] { "EPRT", "EPSV", "MDTM", "MLST type*;size*;modify*;", "PASV", "SIZE", "UTF8", "TVFS" })
                    await _writer.WriteLineAsync($" {feature}");
                await ReplyAsync(211, "End");
                break;
            case "OPTS":
                await (argument.Trim().Equals("UTF8 ON", StringComparison.OrdinalIgnoreCase)
                    ? ReplyAsync(200, "Always UTF-8.")
                    : ReplyAsync(501, "Option not recognised."));
                break;
            case "NOOP":
                await ReplyAsync(200, "OK.");
                break;
            case "HELP":
                await ReplyAsync(214, "USER PASS SYST FEAT PWD CWD CDUP LIST NLST MLSD MLST SIZE MDTM RETR STOR APPE DELE RNFR RNTO MKD RMD PASV EPSV PORT EPRT TYPE QUIT");
                break;
            case "STAT":
                await ReplyAsync(211, fileSystems() == null ? "No X16 connected." : "An X16 is connected.");
                break;
            case "TYPE":
                // A and I alike: X16 files are bytes, with no line endings to convert
                await ReplyAsync(200, "Type set (always binary).");
                break;
            case "MODE":
                await (argument.Trim().Equals("S", StringComparison.OrdinalIgnoreCase) ? ReplyAsync(200, "Stream.") : ReplyAsync(504, "Only stream mode."));
                break;
            case "STRU":
                await (argument.Trim().Equals("F", StringComparison.OrdinalIgnoreCase) ? ReplyAsync(200, "File.") : ReplyAsync(504, "Only file structure."));
                break;
            case "REST":
                await (argument.Trim() == "0" ? ReplyAsync(350, "Starting from the beginning.") : ReplyAsync(502, "Resuming isn't supported."));
                break;

            case "PWD" or "XPWD":
                await ReplyAsync(257, $"\"{_current.Replace("\"", "\"\"")}\" is the current folder.");
                break;
            case "CWD" or "XCWD":
                await ChangeFolderAsync(PathOf(argument), cancellationToken);
                break;
            case "CDUP" or "XCUP":
                await ChangeFolderAsync(RemotePath.Parent(_current), cancellationToken);
                break;

            case "PASV":
                await OpenPassiveAsync(extended: false);
                break;
            case "EPSV":
                await OpenPassiveAsync(extended: true);
                break;
            case "PORT":
                await SetActiveAsync(ParsePort(argument));
                break;
            case "EPRT":
                await SetActiveAsync(ParseEprt(argument));
                break;

            case "LIST" or "NLST" or "MLSD":
                await ListAsync(verb, argument, cancellationToken);
                break;
            case "MLST":
            {
                var path = PathOf(argument);
                var entry = await GetAsync(path, cancellationToken) ?? throw NotFound(path);
                await _writer.WriteLineAsync("250-Listing");
                await _writer.WriteLineAsync($" {Facts(entry)} {path}");
                await ReplyAsync(250, "End");
                break;
            }
            case "SIZE":
            {
                var path = PathOf(argument);
                var entry = await GetAsync(path, cancellationToken);
                if (entry == null || entry.IsDirectory)
                    throw NotFound(path);
                await ReplyAsync(213, entry.Size.ToString(CultureInfo.InvariantCulture));
                break;
            }
            case "MDTM":
            {
                var path = PathOf(argument);
                var entry = await GetAsync(path, cancellationToken);
                if (entry?.Modified == null)
                    throw NotFound(path);
                await ReplyAsync(213, entry.Modified.Value.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture));
                break;
            }

            case "RETR":
            {
                var path = PathOf(argument);
                await TransferAsync($"Sending {path}", stream => Files.ReadAsync(path, stream, cancellationToken), cancellationToken);
                break;
            }
            case "STOR" or "APPE":
            {
                var path = PathOf(argument);
                await TransferAsync($"Receiving {path}", stream => Files.WriteAsync(path, stream, verb == "APPE", cancellationToken), cancellationToken);
                break;
            }
            case "DELE":
                await Files.DeleteAsync(PathOf(argument), cancellationToken);
                await ReplyAsync(250, "Deleted.");
                break;
            case "MKD" or "XMKD":
            {
                var path = PathOf(argument);
                await Files.MakeDirectoryAsync(path, cancellationToken);
                await ReplyAsync(257, $"\"{path.Replace("\"", "\"\"")}\" created.");
                break;
            }
            case "RMD" or "XRMD":
                await Files.RemoveDirectoryAsync(PathOf(argument), cancellationToken);
                await ReplyAsync(250, "Removed.");
                break;
            case "RNFR":
            {
                var path = PathOf(argument);
                _ = await GetAsync(path, cancellationToken) ?? throw NotFound(path);
                _renameFrom = path;
                await ReplyAsync(350, "Ready for RNTO.");
                break;
            }
            case "RNTO":
            {
                if (_renameFrom == null)
                {
                    await ReplyAsync(503, "RNFR first.");
                    break;
                }
                var from = _renameFrom;
                _renameFrom = null;
                await Files.RenameAsync(from, PathOf(argument), cancellationToken);
                await ReplyAsync(250, "Renamed.");
                break;
            }
            case "ABOR":
                await ReplyAsync(226, "Nothing to abort.");
                break;
            default:
                await ReplyAsync(502, $"{verb} isn't supported.");
                break;
        }
    }

    private static RemoteFileException NotFound(string path) => new(RemoteFileException.NotFound, $"{path}: not found.");

    private async Task<RemoteEntry?> GetAsync(string path, CancellationToken cancellationToken) =>
        path == "/" ? new RemoteEntry("/", true, 0, null) : await Files.GetAsync(path, cancellationToken);

    private async Task ChangeFolderAsync(string path, CancellationToken cancellationToken)
    {
        var entry = await GetAsync(path, cancellationToken);
        if (entry is not { IsDirectory: true })
            throw new RemoteFileException(RemoteFileException.NotFound, $"{path}: no such folder.");
        _current = path;
        await ReplyAsync(250, $"Now in {path}.");
    }

    private async Task ListAsync(string verb, string argument, CancellationToken cancellationToken)
    {
        // LIST often comes with ls style options (-la), which are ignored
        var target = string.Join(' ', argument.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(a => !a.StartsWith('-')));
        var path = PathOf(target);
        var files = Files;
        IReadOnlyList<RemoteEntry> entries;
        var single = path == "/" ? null : await files.GetAsync(path, cancellationToken);
        if (path != "/" && single == null)
            throw NotFound(path);
        entries = single is { IsDirectory: false } ? [single] : await files.ListAsync(path, cancellationToken);

        var lines = entries.Select(e => verb switch
        {
            "NLST" => e.Name,
            "MLSD" => $"{Facts(e)} {e.Name}",
            _ => UnixLine(e),
        }).ToList();

        await TransferAsync($"Listing {path}", async stream =>
        {
            var text = Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\r\n")));
            await stream.WriteAsync(text, cancellationToken);
        }, cancellationToken);
    }

    private static string Facts(RemoteEntry entry)
    {
        var facts = $"type={(entry.IsDirectory ? "dir" : "file")};";
        if (!entry.IsDirectory)
            facts += $"size={entry.Size};";
        if (entry.Modified != null)
            facts += $"modify={entry.Modified.Value:yyyyMMddHHmmss};";
        return facts;
    }

    private static string UnixLine(RemoteEntry entry)
    {
        var when = entry.Modified ?? new DateTime(1980, 1, 1);
        var date = when > DateTime.Now.AddMonths(-6) && when <= DateTime.Now.AddDays(1)
            ? when.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture)
            : when.ToString("MMM dd  yyyy", CultureInfo.InvariantCulture);
        var mode = entry.IsDirectory ? "drwxr-xr-x" : "-rw-r--r--";
        return $"{mode} 1 x16 x16 {entry.Size,10} {date} {entry.Name}";
    }

    private async Task OpenPassiveAsync(bool extended)
    {
        _passive?.Stop();
        _active = null;
        _passive = new TcpListener(_local.Address, 0);
        _passive.Start(1);
        var port = ((IPEndPoint)_passive.LocalEndpoint).Port;
        if (extended)
        {
            await ReplyAsync(229, $"Entering extended passive mode (|||{port}|).");
            return;
        }
        var address = _local.Address.IsIPv4MappedToIPv6 ? _local.Address.MapToIPv4() : _local.Address;
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            await ReplyAsync(522, "Use EPSV over IPv6.");
            return;
        }
        var b = address.GetAddressBytes();
        await ReplyAsync(227, $"Entering passive mode ({b[0]},{b[1]},{b[2]},{b[3]},{port >> 8},{port & 0xff}).");
    }

    private async Task SetActiveAsync(IPEndPoint? endPoint)
    {
        if (endPoint == null)
        {
            await ReplyAsync(501, "Couldn't read that address.");
            return;
        }
        // only back to whoever is on the control connection, so this can't be used to reach elsewhere
        var remote = _remote.Address.IsIPv4MappedToIPv6 ? _remote.Address.MapToIPv4() : _remote.Address;
        var wanted = endPoint.Address.IsIPv4MappedToIPv6 ? endPoint.Address.MapToIPv4() : endPoint.Address;
        if (!wanted.Equals(remote))
        {
            await ReplyAsync(504, "Data connections only go back to your own address.");
            return;
        }
        _passive?.Stop();
        _passive = null;
        _active = endPoint;
        await ReplyAsync(200, "OK.");
    }

    internal static IPEndPoint? ParsePort(string argument)
    {
        var parts = argument.Trim().Split(',');
        if (parts.Length != 6 || !parts.All(p => byte.TryParse(p, out _)))
            return null;
        var b = parts.Select(byte.Parse).ToArray();
        return new IPEndPoint(new IPAddress(b[..4]), b[4] << 8 | b[5]);
    }

    internal static IPEndPoint? ParseEprt(string argument)
    {
        var text = argument.Trim();
        if (text.Length < 4)
            return null;
        var parts = text.Split(text[0]);
        if (parts.Length < 4 || !IPAddress.TryParse(parts[2], out var address) || !int.TryParse(parts[3], out var port) || port is < 1 or > 65535)
            return null;
        return new IPEndPoint(address, port);
    }

    private async Task<Stream?> OpenDataAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DataTimeout);
        try
        {
            if (_passive != null)
            {
                var listener = _passive;
                _passive = null;
                try
                {
                    var data = await listener.AcceptTcpClientAsync(timeout.Token);
                    return data.GetStream();
                }
                finally
                {
                    listener.Stop();
                }
            }
            if (_active != null)
            {
                var data = new TcpClient(_active.AddressFamily);
                await data.ConnectAsync(_active, timeout.Token);
                _active = null;
                return data.GetStream();
            }
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
        }
        return null;
    }

    /// <summary>Opens the data connection, runs <paramref name="transfer"/> over it, and replies.</summary>
    private async Task TransferAsync(string what, Func<Stream, Task> transfer, CancellationToken cancellationToken)
    {
        if (_passive == null && _active == null)
        {
            await ReplyAsync(425, "Send PASV, EPSV, PORT or EPRT first.");
            return;
        }
        await ReplyAsync(150, $"{what}.");
        await using var data = await OpenDataAsync(cancellationToken);
        if (data == null)
        {
            await ReplyAsync(425, "Couldn't open the data connection.");
            return;
        }
        var counted = new CountingStream(data);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await transfer(counted);
            await data.FlushAsync(cancellationToken);
        }
        catch (RemoteFileException e)
        {
            await ReplyAsync(e.Code, e.Message);
            return;
        }
        catch (IOException) when (!client.Connected)
        {
            throw;
        }
        catch (IOException e) when (e.InnerException is SocketException)
        {
            await ReplyAsync(426, "The data connection closed part way.");
            return;
        }
        data.Close();
        var seconds = timer.Elapsed.TotalSeconds;
        log($"FTP: {what}: {counted.Count} bytes in {seconds:F1}s ({counted.Count / Math.Max(seconds, 0.001) / 1024:F1} KB/s)");
        await ReplyAsync(226, "Done.");
    }
}

/// <summary>Passes everything through, counting the bytes either way.</summary>
internal sealed class CountingStream(Stream inner) : Stream
{
    public long Count { get; private set; }

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Count += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        Count += read;
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        Count += count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken);
        Count += buffer.Length;
    }
}
