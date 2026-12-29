using System.Globalization;
using System.Net;
using BitMagic.X16Remote;
using BitMagic.X16Remote.Ftp;

// x16remote [--port 6464] [--script file] [--io range]... [--ftp] [--ftp-port 2121] [--ftp-address 127.0.0.1]
//     wait for the X16, then take commands; optionally serve its SD card over FTP
// x16remote deploy [<from>] <to> [--bank 63] [--host name or address] [--port 6464] [--handler $07E9]
// x16remote hostfile <to> [--host name or address] [--port 6464]
// x16remote build <project.json or .bmasm> [<to>]

if (args.Length > 0 && args[0] == "deploy")
    return await RunDeploy(args[1..]);
if (args.Length > 0 && args[0] == "hostfile")
    return await RunHostFile(args[1..]);
if (args.Length > 0 && args[0] == "build")
    return await RunBuild(args[1..]);
if (args.Length > 0 && args[0] is "help" or "--help" or "-h")
{
    Console.WriteLine("""
        x16remote [--port 6464] [--script file] [--io $9F60-$9F7F]... [--ftp] [--ftp-port 2121] [--ftp-address 127.0.0.1]
            Wait for the X16 to dial in, then take debugger commands ('help' once connected).
            --io lets m and w read and write that part of the I/O area (never the WiFi card).
            --ftp serves the X16's SD card over FTP, on 127.0.0.1:2121 unless --ftp-port/--ftp-address say
            otherwise. Any user name and password work and nothing is encrypted, so keep it on localhost.
            Files can only be reached while no program is part way through on the X16.
        x16remote deploy [<from>] <to> [--bank 63] [--host name or address] [--port 6464] [--handler $07E9]
            Write the debugger (DEBUG.PRG, DBGSTUB.BIN, DBGTRAMP.BIN, DEBUGHOST.TXT) to an SD card or folder.
            <from> defaults to the copy that comes with this tool. Without --host the X16 dials this PC's
            name if the network's DNS knows it, else its address; with a name, the address is the fallback.
            --handler puts the debugger's 23 byte handler at that address in fixed RAM, for a program that
            needs the RAM it would otherwise take ($0342 on ROM R47 and later, $07E9 on R46 and earlier).
        x16remote hostfile <to> [--host name or address] [--port 6464]
            Write just DEBUGHOST.TXT, to point an SD card that already has the debugger at this PC (or the
            --host given). DEBUG.PRG reads it in place of the address it was written with.
        x16remote build <project.json or .bmasm> [<to>]
            Build a BitMagic project, writing every file it makes to <to> (or the project's outputFolder).
        """);
    return 0;
}

var port = 6464;
var ioRanges = new List<string>();
string? script = null;
int? ftpPort = null;
var ftpAddress = IPAddress.Loopback;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[++i]); break;
        case "--script": script = args[++i]; break;
        case "--io": ioRanges.Add(args[++i]); break;
        case "--ftp": ftpPort ??= FtpServer.DefaultPort; break;
        case "--ftp-port": ftpPort = int.Parse(args[++i]); break;
        case "--ftp-address": ftpAddress = IPAddress.Parse(args[++i]); ftpPort ??= FtpServer.DefaultPort; break;
        default: Console.Error.WriteLine($"Unknown option '{args[i]}'"); return 2;
    }
}

IoAccess io;
try
{
    io = IoAccess.Parse(ioRanges);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine($"--io: {e.Message}");
    return 2;
}

X16Link link = null!;
RemoteDebugger debugger = null!;
Task<StopEvent>? running = null;
var failed = false;
var connected = false;
// one conversation with the stub at a time, between these commands and FTP
var gate = new SemaphoreSlim(1, 1);

FtpServer? ftp = null;
if (ftpPort != null)
{
    ftp = new FtpServer(new IPEndPoint(ftpAddress, ftpPort.Value), CurrentFiles);
    ftp.Log += message => Console.WriteLine(message);
    ftp.Start();
    Console.WriteLine($"FTP on ftp://{ftp.EndPoint}/ (any user name and password)");
    if (!IPAddress.IsLoopback(ftpAddress))
        Console.WriteLine("Warning: the FTP server isn't only on this machine. It has no passwords or encryption, so anyone who can reach it can change the X16's SD card.");
}

await ConnectAsync([]);

var commands = script != null ? File.ReadLines(script) : ReadConsole();

foreach (var raw in commands)
{
    var line = raw.Trim();
    if (line.Length == 0 || line.StartsWith('#'))
        continue;
    if (script != null)
        Console.WriteLine($"> {line}");

    // "time <command>" reports how long the command took
    System.Diagnostics.Stopwatch? timer = null;
    if (line.StartsWith("time ", StringComparison.Ordinal))
    {
        line = line[5..].Trim();
        timer = System.Diagnostics.Stopwatch.StartNew();
    }
    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    await gate.WaitAsync();
    try
    {
        if (running != null && parts[0] is not ("pause" or "p" or "wait" or "sleep" or "drop" or "quit" or "q" or "unload"))
        {
            Console.WriteLine("Running: pause or wait first");
            continue;
        }

        switch (parts[0])
        {
            case "regs" or "r":
                Console.WriteLine(debugger.State);
                break;
            case "m":
            {
                var address = Number(parts[1]);
                var length = parts.Length > 2 ? Number(parts[2]) : 64;
                var data = await debugger.ReadAsync((ushort)address, length);
                for (var row = 0; row < data.Length; row += 16)
                    Console.WriteLine($"{address + row:X4}: {string.Join(' ', data.Skip(row).Take(16).Select(b => b.ToString("X2")))}");
                break;
            }
            case "w":
            {
                var address = Number(parts[1]);
                await debugger.WriteAsync((ushort)address, parts[2..].Select(p => (byte)Number(p)).ToArray());
                break;
            }
            case "vm":
            {
                var address = Number(parts[1]);
                var length = parts.Length > 2 ? Number(parts[2]) : 64;
                var data = await debugger.ReadVramAsync(address, length);
                for (var row = 0; row < data.Length; row += 16)
                    Console.WriteLine($"{address + row:X5}: {string.Join(' ', data.Skip(row).Take(16).Select(b => b.ToString("X2")))}");
                break;
            }
            case "vw":
            {
                var address = Number(parts[1]);
                await debugger.WriteVramAsync(address, parts[2..].Select(p => (byte)Number(p)).ToArray());
                break;
            }
            case "d":
            {
                var address = (ushort)(parts.Length > 1 ? Number(parts[1]) : debugger.State.Pc);
                var count = parts.Length > 2 ? Number(parts[2]) : 10;
                var data = await debugger.ReadAsync(address, count * 4);
                var offset = 0;
                for (var i = 0; i < count && offset < data.Length; i++)
                {
                    var pc = (ushort)(address + offset);
                    var length = debugger.Decoder[data[offset]].LengthWith(debugger.State.Widths);
                    if (offset + length > data.Length)
                        break;
                    var marker = pc == debugger.State.Pc ? ">" : debugger.Breakpoints.Contains(debugger.LocationFor(pc)) ? "*" : " ";
                    Console.WriteLine($"{marker}{pc:X4}  {string.Join(' ', data.Skip(offset).Take(length).Select(b => b.ToString("X2"))),-12} {debugger.Decoder.Disassemble(pc, data.AsSpan(offset), debugger.State.Widths)}");
                    offset += length;
                }
                break;
            }
            case "b":
                Console.WriteLine(debugger.AddBreakpoint(Location(parts)) ? "Added" : "Already set");
                break;
            case "bc":
                Console.WriteLine(debugger.RemoveBreakpoint(Location(parts)) ? "Removed" : "Not set");
                break;
            case "bl":
                foreach (var b in debugger.Breakpoints)
                    Console.WriteLine(b);
                break;

            // raw KERNAL file commands, for probing the DOS: fo lfn device sa name / fr lfn [max] / fw lfn text / fc lfn
            case "fo":
            {
                var name = line.Split(' ', 5, StringSplitOptions.RemoveEmptyEntries) is { Length: 5 } p ? p[4] : "";
                Console.WriteLine((await link.FileOpenAsync((byte)Number(parts[1]), (byte)Number(parts[2]), (byte)Number(parts[3]), System.Text.Encoding.Latin1.GetBytes(name))).Describe());
                break;
            }
            case "fr":
            {
                var all = new List<byte>();
                KernalResult result;
                do
                {
                    result = await link.FileReadAsync((byte)Number(parts[1]), KernalFiles.MaxRead);
                    all.AddRange(result.Data);
                } while (!result.EndOfFile && !result.Failed && result.Data.Length > 0 && (parts.Length < 3 || all.Count < Number(parts[2])));
                for (var row = 0; row < all.Count; row += 16)
                {
                    var bytes = all.Skip(row).Take(16).ToArray();
                    Console.WriteLine($"{row:X4}: {string.Join(' ', bytes.Select(b => b.ToString("X2"))),-47}  {new string(bytes.Select(b => b is >= 32 and < 127 ? (char)b : '.').ToArray())}");
                }
                Console.WriteLine($"{all.Count} bytes, {result.Describe()}");
                break;
            }
            case "fw":
            {
                var text = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries) is { Length: 3 } p ? p[2] : "";
                Console.WriteLine((await link.FileWriteAsync((byte)Number(parts[1]), System.Text.Encoding.Latin1.GetBytes(text))).Describe());
                break;
            }
            case "fc":
                Console.WriteLine((await link.FileCloseAsync((byte)Number(parts[1]))).Describe());
                break;

            // the SD card, as FTP sees it
            case "ls":
                foreach (var entry in await Files().ListAsync(RemotePath.Combine("/", parts.Length > 1 ? parts[1] : "/")))
                    Console.WriteLine($"{(entry.IsDirectory ? "<DIR>" : entry.Size.ToString(CultureInfo.InvariantCulture)),10} {entry.Modified:yyyy-MM-dd HH:mm:ss} {entry.Name}");
                break;
            case "get":
            {
                await using var file = File.Create(parts.Length > 2 ? parts[2] : RemotePath.Name(parts[1]));
                await Files().ReadAsync(RemotePath.Combine("/", parts[1]), file);
                Console.WriteLine($"Got {file.Length} bytes");
                break;
            }
            case "put":
            {
                await using var file = File.OpenRead(parts[1]);
                await Files().WriteAsync(RemotePath.Combine("/", parts.Length > 2 ? parts[2] : Path.GetFileName(parts[1])), file, append: false);
                Console.WriteLine($"Put {file.Length} bytes");
                break;
            }
            case "dos":
                Console.WriteLine(await Files().CommandAsync(line[4..].Trim()));
                break;

            case "set":
                await debugger.SetRegisterAsync(parts[1], (ushort)Number(parts[2]));
                Console.WriteLine(debugger.State);
                break;
            case "s":
                Report(await debugger.StepAsync(StepKind.Into));
                break;
            case "n":
                Report(await debugger.StepAsync(StepKind.Over));
                break;
            case "o":
                Report(await debugger.StepAsync(StepKind.Out));
                break;
            case "c":
                Report(await debugger.ContinueAsync());
                break;
            case "go":
                running = debugger.ContinueAsync();
                Console.WriteLine("Running");
                break;
            case "run":
            {
                var prg = File.ReadAllBytes(parts[1]);
                var background = parts.Length > 2 && parts[2] == "&";
                var task = debugger.RunAsync(prg);
                if (background)
                {
                    running = task;
                    Console.WriteLine("Running");
                }
                else
                    Report(await task);
                break;
            }
            case "pause" or "p":
                if (running == null)
                {
                    Console.WriteLine("Not running");
                    break;
                }
                await debugger.PauseAsync();
                Report(await running);
                running = null;
                break;
            case "wait":
                if (running != null)
                {
                    Report(await running);
                    running = null;
                }
                break;
            case "sleep":
                await Task.Delay(Number(parts[1]));
                break;
            case "expect":
            {
                // expect <register> <value>, expect $address <byte>, or expect v$vram_address <byte>
                var actual = parts[1].StartsWith("v$", StringComparison.OrdinalIgnoreCase) ? (await debugger.ReadVramAsync(Number(parts[1][1..]), 1))[0] : parts[1].StartsWith('$') ? (await debugger.ReadAsync((ushort)Number(parts[1]), 1))[0] : parts[1].ToUpperInvariant() switch
                {
                    "A" => debugger.State.A,
                    "X" => debugger.State.X,
                    "Y" => debugger.State.Y,
                    "PC" => debugger.State.Pc,
                    _ => throw new ArgumentException($"Can't expect '{parts[1]}'"),
                };
                var expected = Number(parts[2]);
                if (actual != expected)
                {
                    Console.WriteLine($"FAIL: {parts[1]} is ${actual:X}, expected ${expected:X}");
                    failed = true;
                }
                else
                    Console.WriteLine($"ok: {parts[1]} = ${actual:X}");
                break;
            }
            case "drop":
                // closes the connection, as if the network went; the X16 dials back in
                Console.WriteLine("Dropping the connection");
                await ReconnectAsync();
                break;
            case "unload":
                // takes the debugger off the X16; a running program is paused first, then carries on without it
                if (running != null)
                {
                    await debugger.PauseAsync();
                    Report(await running);
                    running = null;
                }
                var wasIdle = debugger.AtExit;
                await debugger.UnloadAsync();
                Console.WriteLine(wasIdle ? "Unloaded: the X16 is back at BASIC." : "Unloaded: the program carries on without the debugger.");
                await link.DisposeAsync();
                return failed ? 1 : 0;
            case "quit" or "q":
                return failed ? 1 : 0;
            case "help" or "?":
                Console.WriteLine("""
                    r                 registers
                    m addr [len]      memory          w addr bytes...   write memory
                    vm addr [len]     VRAM            vw addr bytes...  write VRAM
                    d [addr] [count]  disassemble     set reg value     A X Y P PC RAMBANK ROMBANK
                    b addr [bank]     breakpoint      bc addr [bank]    clear          bl  list
                    s / n / o         step into / over / out
                    c                 continue and wait            go   continue in the background
                    p                 pause                        wait wait for the stop
                    run file.prg [&]  load and start a PRG         q    quit
                    drop              close the connection; the X16 dials back in
                    unload            take the debugger off the X16 (back to BASIC, or the program carries on)
                    ls [folder]       list the SD card             dos command   a CMDR-DOS command
                    get file [local]  copy from the SD card        put local [file]  copy to it
                    """);
                break;
            default:
                Console.WriteLine($"Unknown command '{parts[0]}', try help");
                break;
        }
    }
    catch (IOException e) when (!link.Connected)
    {
        Console.WriteLine($"{e.Message} Waiting for it to dial back in.");
        await ReconnectAsync();
    }
    catch (RemoteFileException e)
    {
        Console.WriteLine($"Error: {e.Message}");
        failed = true;
    }
    catch (Exception e) when (e is ArgumentException or FormatException or IndexOutOfRangeException or InvalidOperationException
        or TimeoutException or InvalidDataException or IOException)
    {
        Console.WriteLine($"Error: {e.Message}");
        failed = true;
    }
    finally
    {
        gate.Release();
        if (timer != null)
            Console.WriteLine($"  took {timer.Elapsed.TotalMilliseconds:F0} ms");
    }
}

if (ftp != null)
    await ftp.DisposeAsync();
return failed ? 1 : 0;

async Task ConnectAsync(IReadOnlyCollection<BreakpointLocation> breakpoints)
{
    connected = false;
    link = await X16Link.ListenAsync(port, Console.WriteLine);
    var initial = await link.WaitForStopAsync();
    var hello = await link.HelloAsync();
    Console.WriteLine($"Stub v{hello.Version}, bank {hello.Bank}, {hello.MaxBreakpoints} breakpoints, $0100 kept at ${hello.SavedStack:X4}");

    debugger = new RemoteDebugger(link, initial, hello) { Io = io };
    foreach (var b in breakpoints)
        debugger.AddBreakpoint(b);
    Console.WriteLine($"Stopped: {initial}");
    connected = true;
}

// the X16 holds the program stopped and redials; carry on with the same breakpoints
async Task ReconnectAsync()
{
    var breakpoints = debugger.Breakpoints.ToList();
    running = null;
    connected = false;
    await link.DisposeAsync();
    await ConnectAsync(breakpoints);
}

// for FTP: a fresh view each time, so it follows reconnections
IRemoteFileSystem? CurrentFiles() => connected && link.Connected ? new X16FileSystem(link, gate, WhyNoFiles) : null;

// for the console's own file commands, which already hold the gate
X16FileSystem Files() => new X16FileSystem(link, new SemaphoreSlim(1, 1), WhyNoFiles);

string? WhyNoFiles()
{
    if (running != null)
        return "The X16 is running a program. Pause it, or let it finish, first.";
    // the KERNAL's state is the program's: only when nothing is part way through
    if (!debugger.AtExit)
        return "A program is part way through on the X16, so its KERNAL can't be used for files. Let it finish (or run DEBUG.PRG again).";
    if (debugger.State.FrameSp < KernalFiles.MinFrameSp)
        return "The X16's stack is too full to use the KERNAL for files.";
    return null;
}

void Report(StopEvent stop)
{
    Console.WriteLine(stop);
    foreach (var lost in stop.LostBreakpoints)
        Console.WriteLine($"  breakpoint at {lost} was overwritten by the program, removed");
    if (debugger.StackOverlapsStub)
        Console.WriteLine("  warning: the program's stack reaches $0100-$0117, where the stub keeps its own, so it may be corrupted");
    Console.WriteLine($"  {stop.State}");
}

BreakpointLocation Location(string[] parts)
{
    var address = (ushort)Number(parts[1]);
    return parts.Length > 2 ? new BreakpointLocation(address, (byte)Number(parts[2])) : debugger.LocationFor(address);
}

static int Number(string text)
{
    if (text.StartsWith('$'))
        return int.Parse(text[1..], NumberStyles.HexNumber);
    if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        return int.Parse(text[2..], NumberStyles.HexNumber);
    return int.Parse(text);
}

static IEnumerable<string> ReadConsole()
{
    while (true)
    {
        Console.Write("x16> ");
        var line = Console.ReadLine();
        if (line == null)
            yield break;
        yield return line;
    }
}

static async Task<int> RunDeploy(string[] args)
{
    byte bank = 63;
    string? host = null;
    var port = 6464;
    ushort? handler = null;
    var folders = new List<string>();
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--bank": bank = byte.Parse(args[++i]); break;
            case "--host": host = args[++i]; break;
            case "--port": port = int.Parse(args[++i]); break;
            case "--handler":
                try { handler = Deploy.ParseHandler(args[++i]); }
                catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
                break;
            case var option when option.StartsWith("--"): Console.Error.WriteLine($"Unknown option '{option}'"); return 2;
            default: folders.Add(args[i]); break;
        }
    }

    // one folder: the destination, from the stub that comes with the tool
    var bundled = Path.Combine(AppContext.BaseDirectory, "stub");
    var (from, to) = folders.Count switch
    {
        1 => (bundled, folders[0]),
        2 => (folders[0], folders[1]),
        _ => (null, null),
    };
    if (from == null || to == null)
    {
        Console.Error.WriteLine("deploy [<folder with the built files>] <destination, eg the SD card> [--bank 63] [--host name or address] [--port 6464] [--handler $07E9]");
        return 2;
    }
    if (!File.Exists(Path.Combine(from, Deploy.Files[0])))
    {
        Console.Error.WriteLine($"There's no {Deploy.Files[0]} in {from}.");
        return 1;
    }

    string? fallback = null;
    if (host == null)
    {
        var choice = await HostAddress.ChooseAsync();
        (host, fallback) = (choice.Primary, choice.Fallback);
        Console.WriteLine(choice.Reason);
    }
    Deploy.Write(from, to, bank, host, port, fallback, handler);
    Console.WriteLine($"Wrote {string.Join(", ", Deploy.AllFiles)} to {to}: bank {bank}, dialling {host}:{port}{(fallback != null ? $", else {fallback}:{port}" : "")}");
    return 0;
}

static async Task<int> RunHostFile(string[] args)
{
    string? host = null;
    var port = 6464;
    var folders = new List<string>();
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--host": host = args[++i]; break;
            case "--port": port = int.Parse(args[++i]); break;
            case var option when option.StartsWith("--"): Console.Error.WriteLine($"Unknown option '{option}'"); return 2;
            default: folders.Add(args[i]); break;
        }
    }
    if (folders.Count != 1)
    {
        Console.Error.WriteLine("hostfile <destination, eg the SD card> [--host name or address] [--port 6464]");
        return 2;
    }

    try
    {
        string? fallback = null;
        if (host == null)
        {
            var choice = await HostAddress.ChooseAsync();
            (host, fallback) = (choice.Primary, choice.Fallback);
            Console.WriteLine(choice.Reason);
        }
        Directory.CreateDirectory(folders[0]);
        var file = Path.Combine(folders[0], Deploy.HostFile);
        File.WriteAllText(file, Deploy.HostFileText(host, port, fallback), System.Text.Encoding.ASCII);
        Console.WriteLine($"Wrote {file}: dialling {host}:{port}{(fallback != null ? $", else {fallback}:{port}" : "")}");
        return 0;
    }
    catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
}

static async Task<int> RunBuild(string[] args)
{
    if (args.Length is < 1 or > 2)
    {
        Console.Error.WriteLine("build <project.json or .bmasm> [<destination folder>]");
        return 2;
    }
    try
    {
        var result = await BitMagic.X16Remote.Build.ProjectBuilder.BuildAsync(args[0], new BitMagic.X16Remote.Build.ActionLogger(Console.Write));
        var to = args.Length == 2 ? args[1] : result.OutputFolder ?? Path.GetDirectoryName(Path.GetFullPath(args[0]))!;
        Directory.CreateDirectory(to);
        foreach (var file in result.Files)
        {
            File.WriteAllBytes(Path.Combine(to, file.Name), file.Data);
            Console.WriteLine($"Wrote {Path.Combine(to, file.Name)} ({file.Data.Length} bytes)");
        }
        foreach (var warning in result.Warnings)
            Console.WriteLine($"Warning: {warning}");
        return 0;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"The build failed: {e.Message}");
        return 1;
    }
}
