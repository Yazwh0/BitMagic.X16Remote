using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BitMagic.X16Remote.Ftp;

/// <summary>
/// The X16's SD card through the stub's KERNAL file commands and CMDR-DOS. Every path becomes a
/// CMDR-DOS absolute path ("//DIR/SUB/:NAME"), so the X16's own current folder doesn't matter.
/// One operation at a time, through <paramref name="gate"/>, which the debugger shares.
/// </summary>
/// <param name="whyNot">Null when file commands are safe, else why not (eg a program is part way through).</param>
public sealed partial class X16FileSystem(IKernalFiles files, SemaphoreSlim gate, Func<string?> whyNot, byte device = 8) : IRemoteFileSystem
{
    private IKernalFiles Kernal => files;
    private const byte DataFile = 2;
    private const byte CommandFile = 15;
    private const byte DataChannel = 2;
    private const byte DirectoryChannel = 0;

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken = default) =>
        await WithX16Async(() => ListUnlockedAsync(path, "*", cancellationToken), cancellationToken);

    public async Task<RemoteEntry?> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        if (path == "/")
            return new RemoteEntry("/", true, 0, null);
        var name = RemotePath.Name(path);
        Dos.CheckName(name);
        return await WithX16Async(async () =>
            (await ListUnlockedAsync(RemotePath.Parent(path), name, cancellationToken))
                .FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)), cancellationToken);
    }

    public Task ReadAsync(string path, Stream destination, CancellationToken cancellationToken = default) =>
        WithX16Async(async () =>
        {
            await using var file = await OpenAsync(Dos.FilePath(path), DataChannel, cancellationToken);
            // one stream request per 16MB, to the end of the file
            while (true)
            {
                var counting = new Counting(destination);
                var result = await files.FileReadStreamAsync(DataFile, counting, KernalFiles.MaxStream, cancellationToken);
                if (result.Failed)
                    throw new RemoteFileException(RemoteFileException.Failed, $"Reading {path} failed: {result.Describe()}.");
                if (result.EndOfFile || counting.Count < KernalFiles.MaxStream)
                    break;
            }
            await file.CloseAsync(cancellationToken);
        }, cancellationToken);

    public async Task WriteAsync(string path, Stream source, bool append, CancellationToken cancellationToken = default)
    {
        // all of it first, so the transfer to the X16 can be streamed at full speed (and the PC side of
        // the transfer isn't held to the X16's pace)
        var memory = new MemoryStream();
        await source.CopyToAsync(memory, cancellationToken);
        var data = memory.GetBuffer().AsMemory(0, (int)memory.Length);

        await WithX16Async(async () =>
        {
            await using var file = await OpenAsync(Dos.FilePath(path, append ? Dos.Mode.Append : Dos.Mode.Write), DataChannel, cancellationToken);
            for (var done = 0; done < data.Length;)
            {
                var count = (int)Math.Min(KernalFiles.MaxStream, data.Length - done);
                var result = await files.FileWriteStreamAsync(DataFile, data.Slice(done, count), null, cancellationToken);
                if (result.Failed)
                    throw new RemoteFileException(RemoteFileException.Failed,
                        $"Writing {path} failed: {result.Describe()}.");
                done += count;
            }
            await file.CloseAsync(cancellationToken);
        }, cancellationToken);
    }

    /// <summary>Counts what goes through to the destination.</summary>
    private sealed class Counting(Stream inner) : Stream
    {
        public long Count { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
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

    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        Dos.ThrowIfNoneRemoved(await CommandAsync(Dos.Scratch(path), cancellationToken), path, "no such file");

    public async Task RenameAsync(string from, string to, CancellationToken cancellationToken = default)
    {
        var command = Dos.Rename(from, to);
        try
        {
            await CommandAsync(command, cancellationToken);
        }
        catch (RemoteFileException e) when (e.Message.StartsWith(command + ": 33,", StringComparison.Ordinal))
        {
            // the name's already been checked, so a syntax error is the ROM: R46 and earlier can only rename to a
            // plain name in the DOS's current folder, and the folder has to be given (the current one isn't known)
            throw new RemoteFileException(RemoteFileException.BadName, OldRomRename);
        }
    }

    public const string OldRomRename =
        "This X16's ROM can't rename files here: R46 and earlier can only rename a file in the X16's current folder, " +
        "by its name alone. Rename it on the X16 instead (DOS\"CD:/FOLDER\" then DOS\"R:NEW.PRG=OLD.PRG\"), " +
        "or update the ROM to R47 or later.";

    public Task MakeDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        CommandAsync(Dos.MakeDirectory(path), cancellationToken);

    public async Task RemoveDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        Dos.ThrowIfNoneRemoved(await CommandAsync(Dos.RemoveDirectory(path), cancellationToken), path, "no such folder, or it isn't empty");

    /// <summary>Sends a DOS command on channel 15 and returns the status line ("00, OK,00,00").</summary>
    public async Task<string> CommandAsync(string command, CancellationToken cancellationToken = default) =>
        await WithX16Async(() => CommandUnlockedAsync(command, cancellationToken), cancellationToken);

    private async Task<string> CommandUnlockedAsync(string command, CancellationToken cancellationToken)
    {
        await CheckAsync(OpenCommandChannelAsync(Dos.Encode(command), cancellationToken), command);
        try
        {
            var status = await ReadStatusAsync(cancellationToken);
            Dos.ThrowIfError(status, command);
            return status;
        }
        finally
        {
            await files.FileCloseAsync(CommandFile, cancellationToken);
        }
    }

    /// <summary>
    /// Opens channel 15. If the last file was cut off (the connection went, or a reply didn't come) the X16 can still
    /// have both files open, and nothing else could be opened until they're closed.
    /// </summary>
    private async Task<KernalResult> OpenCommandChannelAsync(ReadOnlyMemory<byte> name, CancellationToken cancellationToken)
    {
        var result = await files.FileOpenAsync(CommandFile, device, 15, name, cancellationToken);
        if (result.Error != KernalFiles.AlreadyOpen)
            return result;
        await files.FileCloseAsync(DataFile, cancellationToken);
        await files.FileCloseAsync(CommandFile, cancellationToken);
        return await files.FileOpenAsync(CommandFile, device, 15, name, cancellationToken);
    }

    private async Task<string> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var line = new List<byte>();
        while (line.Count < 80)
        {
            var result = await files.FileReadAsync(CommandFile, 40, cancellationToken);
            line.AddRange(result.Data);
            if (result.EndOfFile || result.Failed || result.Data.Length == 0 || line.Contains(13))
                break;
        }
        return Encoding.Latin1.GetString([.. line]).TrimEnd('\r', '\n');
    }

    private async Task<IReadOnlyList<RemoteEntry>> ListUnlockedAsync(string path, string pattern, CancellationToken cancellationToken)
    {
        await using var file = await OpenAsync(Dos.Directory(path, pattern), DirectoryChannel, cancellationToken);
        var data = new List<byte>();
        while (true)
        {
            var result = await files.FileReadAsync(DataFile, KernalFiles.MaxRead, cancellationToken);
            data.AddRange(result.Data);
            if (result.Failed || result.EndOfFile || result.Data.Length == 0)
                break;
        }
        await file.CloseAsync(cancellationToken);
        return Dos.ParseDirectory([.. data]);
    }

    /// <summary>Opens the command channel and the data file, checking the DOS status, so a missing file is a 550.</summary>
    private async Task<OpenFile> OpenAsync(string name, byte secondary, CancellationToken cancellationToken)
    {
        await CheckAsync(OpenCommandChannelAsync(ReadOnlyMemory<byte>.Empty, cancellationToken), "the command channel");
        try
        {
            var open = await files.FileOpenAsync(DataFile, device, secondary, Dos.Encode(name), cancellationToken);
            var status = await ReadStatusAsync(cancellationToken);
            if (open.Failed)
                throw new RemoteFileException(RemoteFileException.Failed, $"Opening {name}: {open.Describe()}.");
            Dos.ThrowIfError(status, name);
            return new OpenFile(this, cancellationToken);
        }
        catch
        {
            await files.FileCloseAsync(DataFile, cancellationToken);
            await files.FileCloseAsync(CommandFile, cancellationToken);
            throw;
        }
    }

    /// <summary>Closes the data file, checks the status (eg the card filling up on a write), then the command channel.</summary>
    private sealed class OpenFile(X16FileSystem owner, CancellationToken cancellationToken) : IAsyncDisposable
    {
        private bool _closed;

        public async Task CloseAsync(CancellationToken token)
        {
            _closed = true;
            try
            {
                await owner.Kernal.FileCloseAsync(DataFile, token);
                var status = await owner.ReadStatusAsync(token);
                Dos.ThrowIfError(status, "closing the file");
            }
            finally
            {
                await owner.Kernal.FileCloseAsync(CommandFile, token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_closed)
                return;
            try
            {
                await owner.Kernal.FileCloseAsync(DataFile, cancellationToken);
                await owner.Kernal.FileCloseAsync(CommandFile, cancellationToken);
            }
            catch (Exception e) when (e is IOException or TimeoutException) { }
        }
    }

    private static async Task CheckAsync(Task<KernalResult> call, string what)
    {
        var result = await call;
        if (result.Failed)
            throw new RemoteFileException(RemoteFileException.Failed, $"Opening {what}: {result.Describe()}.");
    }

    private static async Task<int> ReadFullAsync(Stream source, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await source.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private async Task<T> WithX16Async<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (whyNot() is { } reason)
                throw new RemoteFileException(RemoteFileException.Unavailable, reason);
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }

    private Task WithX16Async(Func<Task> action, CancellationToken cancellationToken) =>
        WithX16Async(async () => { await action(); return true; }, cancellationToken);
}

/// <summary>CMDR-DOS names, commands and directory listings.</summary>
public static partial class Dos
{
    public enum Mode { Read, Write, Append }

    /// <summary>Characters CMDR-DOS gives a meaning to in names, so they're refused rather than escaped.</summary>
    private const string Special = ":,*?=\"/\\";

    public static void CheckName(string name)
    {
        if (name.Length == 0 || name.Any(c => Special.Contains(c) || c < ' ' || c > '~') || name.StartsWith('@') || name.StartsWith('$'))
            throw new RemoteFileException(RemoteFileException.BadName, $"'{name}' can't be a name on the X16: use printable ASCII without {Special}, not starting with @ or $.");
    }

    /// <summary>"/A/B" -> "//A/B/:", "/" -> "//:"</summary>
    public static string Folder(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
            CheckName(part);
        return parts.Length == 0 ? "//:" : $"//{string.Join('/', parts)}/:";
    }

    private static string Located(string path)
    {
        var name = RemotePath.Name(path);
        CheckName(name);
        return Folder(RemotePath.Parent(path)) + name;
    }

    public static string FilePath(string path, Mode mode = Mode.Read) => mode switch
    {
        Mode.Write => "@" + Located(path) + ",S,W",
        Mode.Append => Located(path) + ",S,A",
        _ => Located(path),
    };

    public static string Directory(string path, string pattern) => "$=L" + Folder(path) + pattern;
    public static string Scratch(string path) => "S" + Located(path);
    public static string MakeDirectory(string path) => "MD" + Located(path);
    public static string RemoveDirectory(string path) => "RD" + Located(path);

    public static string Rename(string from, string to)
    {
        if (RemotePath.Parent(from) != RemotePath.Parent(to))
            throw new RemoteFileException(RemoteFileException.BadName, "Renaming can't move a file to another folder on the X16.");
        var newName = RemotePath.Name(to);
        CheckName(newName);
        // both names need the folder: "R//DIR/:NEW=//DIR/:OLD"
        return "R" + Folder(RemotePath.Parent(from)) + newName + "=" + Located(from);
    }

    public static byte[] Encode(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>S and RD answer "01, FILES SCRATCHED,NN,00" with how many went: none is a failure.</summary>
    public static void ThrowIfNoneRemoved(string status, string path, string why)
    {
        var parts = status.Split(',');
        if (parts.Length >= 3 && parts[0].Trim() == "01" && int.TryParse(parts[2], out var count) && count == 0)
            throw new RemoteFileException(RemoteFileException.NotFound, $"{path}: {why}.");
    }

    /// <summary>Status lines are "NN, MESSAGE,TT,SS"; 20 and above are errors.</summary>
    public static void ThrowIfError(string status, string what)
    {
        if (status.Length < 2 || !int.TryParse(status.AsSpan(0, 2), out var code))
            throw new RemoteFileException(RemoteFileException.Failed, $"{what}: the X16 replied '{status}'.");
        if (code < 20)
            return;
        var reply = code switch
        {
            62 or 39 => RemoteFileException.NotFound,   // file not found, path not found
            63 => RemoteFileException.NotFound,         // file exists
            26 => RemoteFileException.NotFound,         // write protected
            72 => 452,                                  // disk full
            30 or 31 or 32 or 33 or 34 => RemoteFileException.BadName,
            _ => RemoteFileException.NotFound,
        };
        throw new RemoteFileException(reply, $"{what}: {status}");
    }

    /// <summary>
    /// A directory as CMDR-DOS sends it: a BASIC program, one line per entry, the line number the
    /// size in blocks. The first line is the header and the last "BLOCKS FREE.".
    /// </summary>
    public static IReadOnlyList<RemoteEntry> ParseDirectory(byte[] data)
    {
        var entries = new List<RemoteEntry>();
        var at = 2;                                     // load address
        var first = true;
        while (at + 4 <= data.Length)
        {
            var link = data[at] | data[at + 1] << 8;
            if (link == 0)
                break;
            var blocks = data[at + 2] | data[at + 3] << 8;
            at += 4;
            var end = Array.IndexOf(data, (byte)0, at);
            if (end < 0)
                end = data.Length;
            var text = Encoding.Latin1.GetString(data, at, end - at);
            at = end + 1;
            if (first)
            {
                first = false;
                continue;
            }
            if (ParseEntry(text, blocks) is { } entry && entry.Name is not ("." or ".."))
                entries.Add(entry);
        }
        return entries;
    }

    internal static RemoteEntry? ParseEntry(string text, int blocks)
    {
        var match = EntryLine().Match(text);
        if (!match.Success)
            return null;
        var name = match.Groups["name"].Value;
        var type = match.Groups["type"].Value;
        var rest = match.Groups["rest"].Value;
        var isDirectory = type.Equals("DIR", StringComparison.OrdinalIgnoreCase);
        DateTime? modified = null;
        if (DateLine().Match(rest) is { Success: true } date
            && DateTime.TryParseExact(date.Value, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
            modified = when;
        // the line number is the size in KB (rounded up), so only a guess without the long listing's bytes
        long size = blocks * 1024L;
        if (HexSize().Match(rest) is { Success: true } hex)
            size = long.Parse(hex.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new RemoteEntry(name, isDirectory, isDirectory ? 0 : size, modified);
    }

    // a $=L line: the line number is the size, then its unit ("KB"), the name in quotes, the type, the
    // date and time, the FAT attributes and the size in bytes, eg
    // KB   "DEBUG.PRG"        PRG  2026-12-01 16:38:22 20 000004C4
    [GeneratedRegex("^\\s*(?:[KMG]?B\\s+)?\"(?<name>[^\"]*)\"\\s*(?<type>[A-Z]{3})?[<*]?(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex EntryLine();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}(:\d{2})?")]
    private static partial Regex DateLine();

    [GeneratedRegex(@"\s[0-9A-F]{2}\s+([0-9A-F]{8})\s*$")]
    private static partial Regex HexSize();
}
