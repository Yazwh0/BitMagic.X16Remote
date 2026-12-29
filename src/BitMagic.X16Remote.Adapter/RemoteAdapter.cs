using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using BitMagic.X16Remote.Build;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json.Linq;

namespace BitMagic.X16Remote.Adapter;

/// <summary>
/// The debug adapter VS Code talks to. On launch it builds the project, waits for the X16 to dial in
/// over the WiFi card, uploads the program and runs it. Breakpoints are by source line, mapped to
/// addresses with the build's source map.
/// </summary>
internal sealed partial class RemoteAdapter : DebugAdapterBase
{
    private const int ThreadId = 1;
    private const int CpuReference = 1;
    private const int FlagsReference = 2;
    private const int KernalReference = 3;
    private const int KernalRegistersReference = 4;
    private const int LocalsReference = 5;
    private const int GlobalsReference = 6;
    private const int IoReference = 7;
    private const int FirstDynamicReference = 100;

    // the address of each stack frame, for its Locals
    private readonly Dictionary<int, ushort> _frameAddresses = [];
    private ushort _localsFrame;

    private BuildResult? _build;
    private string _program = "";
    private int _port = 6464;
    private bool _stopOnEntry;
    private IoAccess _io = IoAccess.None;
    private string? _x16Name;
    // a local port where the extension passes through the X16's connection, when it's waiting for it in the background
    private int? _relayPort;

    private X16Link? _link;
    private RemoteDebugger? _debugger;
    private readonly SemaphoreSlim _configured = new(0, 1);
    private readonly CancellationTokenSource _closing = new();
    private Task? _running;
    private bool _exited;

    // what VS Code asked for, by file, and by address for instruction breakpoints
    private readonly Dictionary<string, List<ushort>> _sourceBreakpoints = new(StringComparer.Ordinal);
    private readonly HashSet<ushort> _instructionBreakpoints = [];
    private readonly object _lock = new();

    public RemoteAdapter(Stream input, Stream output)
    {
        InitializeProtocolClient(input, output);
        RegisterFileRequests();
        RegisterUnloadRequest();
    }

    public void Run() => Protocol.Run();

    /// <summary>
    /// Waits for async work from a request handler. Run on the thread pool so its continuations never
    /// need the protocol thread, which is the one waiting.
    /// </summary>
    private static T Wait<T>(Func<Task<T>> work) => Task.Run(work).GetAwaiter().GetResult();
    private static void Wait(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();

    private void Log(string text) => Protocol.SendEvent(new OutputEvent(text) { Category = OutputEvent.CategoryValue.Console });

    #region Start up

    protected override InitializeResponse HandleInitializeRequest(InitializeArguments arguments)
    {
        _supportsProgress = arguments.SupportsProgressReporting == true;
        return Capabilities();
    }

    private static InitializeResponse Capabilities() => new()
    {
        SupportsConfigurationDoneRequest = true,
        SupportsReadMemoryRequest = true,
        SupportsWriteMemoryRequest = true,
        SupportsDisassembleRequest = true,
        SupportsInstructionBreakpoints = true,
        SupportsSetVariable = true,
        SupportsEvaluateForHovers = true,
        SupportsTerminateRequest = true,
    };

    protected override LaunchResponse HandleLaunchRequest(LaunchArguments arguments)
    {
        var properties = arguments.ConfigurationProperties;
        _port = properties.GetValueOrDefault("port")?.Value<int?>() ?? 6464;
        _relayPort = properties.GetValueOrDefault("relay")?.Value<int?>();
        _unloadOnConnect = properties.GetValueOrDefault("unload")?.Value<bool?>() ?? false;
        _sdCardOnly = _unloadOnConnect || (properties.GetValueOrDefault("sdCard")?.Value<bool?>() ?? false);
        if (_sdCardOnly)
        {
            // just the SD card: connect and wait, nothing built or run
            Protocol.SendEvent(new InitializedEvent());
            _ = Task.Run(ConnectAndStartAsync);
            return new LaunchResponse();
        }
        _program = properties.GetValueOrDefault("program")?.Value<string>() ?? throw new ProtocolException("Set \"program\" to the project.json or .bmasm file to debug.");
        _stopOnEntry = properties.GetValueOrDefault("stopOnEntry")?.Value<bool?>() ?? false;
        try
        {
            _io = IoAccess.Parse(properties.GetValueOrDefault("ioAccess") is JArray ranges ? ranges.Select(r => r.Value<string>() ?? "") : null);
        }
        catch (ArgumentException e)
        {
            throw new ProtocolException($"\"ioAccess\": {e.Message}");
        }

        try
        {
            // a build that never finishes is reported, rather than leaving VS Code waiting
            _build = Wait(() => ProjectBuilder.BuildAsync(_program, new ActionLogger(Log), TemplateFolder(_program)).WaitAsync(TimeSpan.FromMinutes(2)));
        }
        catch (TimeoutException)
        {
            throw new ProtocolException("The build took more than two minutes, so it was given up on. Try again, and if it keeps happening, build the project in BitMagic to check it.");
        }
        catch (Exception e)
        {
            throw new ProtocolException($"The build failed: {e.Message}");
        }

        foreach (var warning in _build.Warnings)
            Log($"Warning: {warning}\n");
        var (load, data, entry) = Prg.Parse(_build.Prg);
        Log($"Built {_build.MainFile}: ${load:X4}-${load + data.Length - 1:X4}, starting at ${entry:X4}\n");
        if (_io.Ranges.Count > 0)
            Log($"The debugger may read and write I/O at {_io}. It reads whatever is shown there: the memory view, variables and watches.\n");

        // ready for breakpoints now there's a source map
        Protocol.SendEvent(new InitializedEvent());
        _ = Task.Run(ConnectAndStartAsync);
        return new LaunchResponse();
    }

    /// <summary>
    /// Compiled templates go in a folder of our own per project, not the project's bin, so we never fight
    /// BitMagic's debugger (or another session) over the same files.
    /// </summary>
    private static string TemplateFolder(string program)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(SourceMap.Key(program))))[..16];
        return Path.Combine(Path.GetTempPath(), "BitMagic.X16Remote", hash, "bin");
    }

    protected override ConfigurationDoneResponse HandleConfigurationDoneRequest(ConfigurationDoneArguments arguments)
    {
        _configured.Release();
        return new ConfigurationDoneResponse();
    }

    private async Task ConnectAndStartAsync()
    {
        using var waiting = new CancellationTokenSource();
        try
        {
            StartProgress("Waiting for the X16", $"Run DEBUG.PRG on the X16. It dials this PC ({Addresses()}) on port {_port}.");
            Log($"Waiting for the X16 on port {_port}. On the X16: LOAD \"DEBUG.PRG\" and RUN. This PC is {Addresses()}.\n");
            _ = RemindWhileWaitingAsync(waiting.Token);

            try
            {
                // the extension may be waiting for the X16 already, and pass its connection through
                _link = _relayPort is { } relay
                    ? await X16Link.ConnectRelayAsync(relay, _closing.Token)
                    : await X16Link.ListenAsync(_port, null, _closing.Token);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                throw new UserActionException($"Port {_port} is already in use, probably by another VS Code window or the x16remote tool. Run \"X16 Remote: Disconnect from the X16\" in that window, or stop the tool, then press F5 again.");
            }
            waiting.Cancel();
            UpdateProgress("The X16 has dialled in. Connecting...");
            _link.Log += message => Log(message + "\n");
            var initial = await _link.WaitForStopAsync(_closing.Token).WaitAsync(TimeSpan.FromSeconds(20), _closing.Token);
            var hello = await _link.HelloAsync(_closing.Token);
            // which X16, for telling machines apart: its name on the network, or its address
            _x16Name = await _link.DescribeRemoteAsync();
            Log($"X16 connected: {_x16Name}, stub v{hello.Version} in bank {hello.Bank}.\n");
            if (hello.Version < StubVersion)
                Tell($"DEBUG.PRG on the X16's SD card is from an older version of the extension (stub v{hello.Version}, this one's is v{StubVersion}). It still works, but write it again with \"X16 Remote: Write the Debugger to an SD Card\" to get the newer one.");
            else if (hello.Version > StubVersion)
                Tell($"DEBUG.PRG on the X16's SD card is from a newer version of the extension (stub v{hello.Version}, this one's is v{StubVersion}). Update the extension, or write the debugger to the card again with this one.");
            EndProgress();

            await _configured.WaitAsync(_closing.Token);

            _debugger = new RemoteDebugger(_link, initial, hello) { Io = _io };
            if (_unloadOnConnect)
            {
                await UnloadAsync();
                return;
            }
            if (_sdCardOnly)
            {
                var why = WhyNoFiles();
                Log(why == null
                    ? "Connected. The X16's SD card is in the Explorer, under X16 SD Card. Stop the session (Shift+F5) when you're done.\n"
                    : $"Connected, but the SD card can't be used yet: {why}\n");
                if (why != null)
                    Tell(why);
                SendFilesState();
                return;
            }
            ApplyBreakpoints();

            var entry = Prg.Parse(_build!.Prg).Entry;
            var entryLocation = _debugger.LocationFor(entry);
            var addedEntry = _stopOnEntry && RemoteDebugger.CanPlace(entry) && _debugger.AddBreakpoint(entryLocation);

            Log($"Uploading and running {_build.MainFile}...\n");
            var running = BeginRunning();
            StopEvent stop;
            try
            {
                stop = await _debugger.RunAsync(_build.Prg);
            }
            finally
            {
                EndRunning(running);
            }

            if (addedEntry)
                _debugger.RemoveBreakpoint(entryLocation);
            Report(stop, addedEntry && stop.Address == entry ? StoppedEvent.ReasonValue.Entry : null);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (UserActionException e)
        {
            Tell(e.Message);
            Protocol.SendEvent(new TerminatedEvent());
        }
        catch (TimeoutException)
        {
            Tell("Something answered on the port but it isn't talking like the X16 debugger. Is the address in DEBUG.PRG (or DEBUGHOST.TXT) this PC's?");
            Protocol.SendEvent(new TerminatedEvent());
        }
        catch (Exception e)
        {
            Tell($"Couldn't start on the X16: {e.Message}");
            Protocol.SendEvent(new TerminatedEvent());
        }
        finally
        {
            waiting.Cancel();
            EndProgress();
        }
    }

    /// <summary>
    /// The stub version this adapter is built with: PROTOCOL_VERSION in debug.bmasm, and they have to change
    /// together. A stub whose HELLO doesn't say where its handler is (the first one, at $0342) still works.
    /// </summary>
    internal const int StubVersion = 1;

    /// <summary>A problem the person has to do something about, said in a way that tells them what.</summary>
    private sealed class UserActionException(string message) : Exception(message);

    /// <summary>
    /// If the X16 hasn't dialled in after a while, says what to check. By then it's usually the address, the
    /// network or the firewall, and the X16's own screen says which side is stuck.
    /// </summary>
    private async Task RemindWhileWaitingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            UpdateProgress($"Still waiting. Check the X16's screen, and that it dials {Addresses()}:{_port}.");
            Tell($"Still waiting for the X16. Check that:\n" +
                 $"- DEBUG.PRG is running on it (LOAD \"DEBUG.PRG\" then RUN). Its screen says what it's dialling and why it can't connect.\n" +
                 $"- It dials this PC: {Addresses()} on port {_port}. Change it with \"X16 Remote: Change the PC Address on an SD Card\", or edit DEBUGHOST.TXT on the card.\n" +
                 $"- The X16's WiFi card is on the same network, and Windows Firewall lets dotnet accept connections on port {_port}.");
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>This PC's IPv4 addresses on the network, for telling the person what the X16 should dial.</summary>
    private static string Addresses()
    {
        try
        {
            var found = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && !System.Text.RegularExpressions.Regex.IsMatch(n.Description + n.Name, "virtual|hyper-v|vethernet|wsl|vpn|docker", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToList();
            return found.Count == 0 ? Environment.MachineName : string.Join(" or ", found);
        }
        catch (Exception)
        {
            return Environment.MachineName;
        }
    }

    /// <summary>Something the person needs to see or act on: a notification in VS Code, and in the debug console.</summary>
    private void Tell(string text)
    {
        Log(text + "\n");
        Protocol.SendEvent(new OutputEvent(text + "\n") { Category = OutputEvent.CategoryValue.Important });
    }

    private bool _supportsProgress;
    private string? _progressId;

    private void StartProgress(string title, string message)
    {
        if (!_supportsProgress)
            return;
        EndProgress();
        _progressId = Guid.NewGuid().ToString("N");
        Protocol.SendEvent(new ProgressStartEvent(_progressId, title) { Message = message });
    }

    private void UpdateProgress(string message)
    {
        if (_progressId is { } id)
            Protocol.SendEvent(new ProgressUpdateEvent(id) { Message = message });
    }

    private void EndProgress()
    {
        if (Interlocked.Exchange(ref _progressId, null) is { } id)
            Protocol.SendEvent(new ProgressEndEvent(id));
    }

    #endregion

    #region Running

    /// <summary>Runs an X16 operation that ends in a stop, reporting the stop when it comes.</summary>
    private void Resume(Func<RemoteDebugger, Task<StopEvent>> operation)
    {
        var debugger = Stopped();
        ForgetVariables();
        var running = BeginRunning();
        _ = Task.Run(async () =>
        {
            try
            {
                var stop = await operation(debugger);
                EndRunning(running);
                Report(stop);
            }
            catch (Exception e)
            {
                EndRunning(running);
                Tell($"Lost the X16 ({e.Message}). It redials by itself when it can, so press F5 to pick it up again. If it doesn't come back, reset the X16 and run DEBUG.PRG again.");
                Protocol.SendEvent(new TerminatedEvent());
            }
        });
    }

    // _running is set before the X16 starts (so a Pause straight away is sent) and cleared before the stop is
    // reported (so VS Code's requests for the stack and variables, which follow at once, see it stopped)
    private TaskCompletionSource BeginRunning()
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running = running.Task;
        return running;
    }

    private void EndRunning(TaskCompletionSource running)
    {
        _running = null;
        running.TrySetResult();
    }

    private RemoteDebugger Stopped()
    {
        if (_sdCardOnly)
            throw new ProtocolException("This session is just for the X16's SD card, so there's no program to run or step.");
        if (_debugger == null)
            throw new ProtocolException("The X16 hasn't connected yet.");
        if (_running != null)
            throw new ProtocolException("The X16 is running.");
        if (_exited)
            throw new ProtocolException("The program has finished.");
        return _debugger;
    }

    private void Report(StopEvent stop, StoppedEvent.ReasonValue? reason = null)
    {
        foreach (var lost in stop.LostBreakpoints)
            Log($"The program wrote over the breakpoint at {lost}, so it's gone.\n");

        if (stop.Kind == StopKind.Exited)
        {
            _exited = true;
            Log($"The program returned, A={stop.State.AText} X={stop.State.XText} Y={stop.State.YText}. The X16 is waiting: press F5 to run it again.\n");
            Protocol.SendEvent(new ExitedEvent(stop.State.A));
            Protocol.SendEvent(new TerminatedEvent());
            return;
        }

        var (value, description, text) = stop.Kind switch
        {
            StopKind.Breakpoint => (StoppedEvent.ReasonValue.Breakpoint, "Breakpoint", (string?)null),
            StopKind.Step => (StoppedEvent.ReasonValue.Step, "Step", null),
            StopKind.Pause => (StoppedEvent.ReasonValue.Pause, "Paused", null),
            StopKind.Nmi => (StoppedEvent.ReasonValue.Pause, "NMI button", "Stopped by the NMI button"),
            StopKind.BrkInstruction => (StoppedEvent.ReasonValue.Exception, "BRK", $"A BRK the debugger didn't put there, at ${stop.Address:X4}"),
            _ => (StoppedEvent.ReasonValue.Pause, stop.Kind.ToString(), null),
        };

        Protocol.SendEvent(new StoppedEvent(reason ?? value)
        {
            Description = description,
            Text = text,
            ThreadId = ThreadId,
            AllThreadsStopped = true,
        });
    }

    protected override ContinueResponse HandleContinueRequest(ContinueArguments arguments)
    {
        Resume(d => d.ContinueAsync());
        return new ContinueResponse { AllThreadsContinued = true };
    }

    protected override NextResponse HandleNextRequest(NextArguments arguments)
    {
        Resume(d => d.StepAsync(StepKind.Over));
        return new NextResponse();
    }

    protected override StepInResponse HandleStepInRequest(StepInArguments arguments)
    {
        Resume(d => d.StepAsync(StepKind.Into));
        return new StepInResponse();
    }

    protected override StepOutResponse HandleStepOutRequest(StepOutArguments arguments)
    {
        Resume(d => d.StepAsync(StepKind.Out));
        return new StepOutResponse();
    }

    protected override PauseResponse HandlePauseRequest(PauseArguments arguments)
    {
        if (_running is { } running && _debugger != null)
        {
            Wait(() => _debugger.PauseAsync());
            _ = PauseUnansweredAsync(running);
        }
        return new PauseResponse();
    }

    /// <summary>
    /// Pause needs the X16's IRQ, so it can't stop a program that has interrupts off or its own IRQ handler.
    /// The NMI button always can.
    /// </summary>
    private async Task PauseUnansweredAsync(Task running)
    {
        if (await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(3))) == running)
            return;
        Tell("The X16 didn't stop. Its interrupts may be off (SEI), or the program has replaced the IRQ handler. Press the X16's NMI button to stop it.");
    }

    protected override DisconnectResponse HandleDisconnectRequest(DisconnectArguments arguments)
    {
        // Stop ends the program (VS Code asks for that unless told to leave it), so the X16 is left with
        // nothing part way through and its SD card can be used
        if (arguments.TerminateDebuggee != false)
            EndProgramOnStop();
        else if (_debugger != null && !_exited && !_sdCardOnly && !_unloaded)
            Log("The X16 keeps the program stopped where it is. Its SD card can't be used until the program ends, or the X16 is reset.\n");
        Close();
        return new DisconnectResponse();
    }

    protected override TerminateResponse HandleTerminateRequest(TerminateArguments arguments)
    {
        EndProgramOnStop();
        Close();
        Protocol.SendEvent(new TerminatedEvent());
        return new TerminateResponse();
    }

    /// <summary>
    /// Ends a program part way through when debugging stops, pausing it first if it's running. Only this session
    /// can: it knows how things were before the program started. Otherwise the X16 would be left mid program,
    /// with its KERNAL (and so its SD card) unusable until it's reset.
    /// </summary>
    private void EndProgramOnStop()
    {
        var debugger = _debugger;
        if (debugger == null || _exited || _sdCardOnly || _unloaded || _link is not { Connected: true })
            return;
        try
        {
            if (_running is { } running)
            {
                Wait(() => debugger.PauseAsync());
                if (!running.Wait(TimeSpan.FromSeconds(3)))
                {
                    Log("The X16 didn't stop, so the program carries on: its interrupts may be off. Press its NMI button to stop it, or reset it.\n");
                    return;
                }
            }
            if (!debugger.CanEndProgram)
                return;
            Wait(() => debugger.EndProgramAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Log("Ended the program on the X16. It's waiting for the next session (press F5), and its SD card can be used.\n");
        }
        catch (Exception e)
        {
            Log($"Couldn't end the program on the X16 ({e.Message}). Reset it and run DEBUG.PRG again to use its SD card.\n");
        }
    }

    /// <summary>Drops the link. The X16 keeps the program stopped and redials, ready for the next session.</summary>
    private void Close()
    {
        _closing.Cancel();
        try
        {
            _link?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception) { }
    }

    #endregion

    #region Breakpoints

    protected override SetBreakpointsResponse HandleSetBreakpointsRequest(SetBreakpointsArguments arguments)
    {
        var response = new SetBreakpointsResponse();
        var path = arguments.Source.Path ?? "";
        var addresses = new List<ushort>();

        foreach (var requested in arguments.Breakpoints ?? [])
        {
            var found = _build?.Map.NearestCode(path, requested.Line, lookAhead: 5);
            if (found == null)
            {
                response.Breakpoints.Add(new Breakpoint(false) { Line = requested.Line, Message = "No code on or just after this line." });
                continue;
            }

            var placeable = found.Value.Addresses.Where(RemoteDebugger.CanPlace).ToList();
            addresses.AddRange(placeable);
            response.Breakpoints.Add(new Breakpoint(placeable.Count != 0)
            {
                Line = found.Value.Line,
                Source = arguments.Source,
                InstructionReference = $"0x{found.Value.Addresses[0]:X4}",
                Message = placeable.Count == 0 ? "That's ROM or I/O, which can't hold a breakpoint." : null,
            });
        }

        lock (_lock)
            _sourceBreakpoints[SourceMap.Key(path)] = addresses;
        ApplyBreakpoints();
        return response;
    }

    protected override SetInstructionBreakpointsResponse HandleSetInstructionBreakpointsRequest(SetInstructionBreakpointsArguments arguments)
    {
        var response = new SetInstructionBreakpointsResponse();
        lock (_lock)
        {
            _instructionBreakpoints.Clear();
            foreach (var requested in arguments.Breakpoints)
            {
                if (!TryParseAddress(requested.InstructionReference, out var address))
                {
                    response.Breakpoints.Add(new Breakpoint(false) { Message = $"'{requested.InstructionReference}' isn't an address." });
                    continue;
                }
                var at = (ushort)(address + (requested.Offset ?? 0));
                var ok = RemoteDebugger.CanPlace(at);
                if (ok)
                    _instructionBreakpoints.Add(at);
                response.Breakpoints.Add(new Breakpoint(ok) { InstructionReference = $"0x{at:X4}", Message = ok ? null : "That's ROM or I/O." });
            }
        }
        ApplyBreakpoints();
        return response;
    }

    /// <summary>Gives the debugger the union of everything asked for. It plants them on the next resume.</summary>
    private void ApplyBreakpoints()
    {
        var debugger = _debugger;
        if (debugger == null)
            return;

        lock (_lock)
        {
            var wanted = _sourceBreakpoints.Values.SelectMany(a => a).Concat(_instructionBreakpoints)
                .Where(a => a < debugger.HandlerStart || a > debugger.ExitBrk)
                .Select(debugger.LocationFor).ToHashSet();
            foreach (var existing in debugger.Breakpoints.ToList())
                if (!wanted.Contains(existing))
                    debugger.RemoveBreakpoint(existing);
            foreach (var location in wanted.Take(48)) // leave room in the stub's 64 for steps
                debugger.AddBreakpoint(location);
        }
    }

    #endregion

    #region State

    protected override ThreadsResponse HandleThreadsRequest(ThreadsArguments arguments) =>
        new([new Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages.Thread(ThreadId, _x16Name == null ? "X16" : $"X16 {_x16Name}")]);

    protected override StackTraceResponse HandleStackTraceRequest(StackTraceArguments arguments)
    {
        var response = new StackTraceResponse();
        if (_debugger == null)
            return response;

        var pc = _debugger.State.Pc;
        _frameAddresses.Clear();
        response.StackFrames.Add(Frame(0, pc));

        // the callers: return addresses on the stack that follow a JSR in the program
        try
        {
            var sp = _debugger.State.Sp;
            var count = (sp < 0x200 ? 0x1ff : sp + 0xff) - sp;
            if (count > 1)
            {
                var stack = Wait(() => _debugger.ReadAsync((ushort)(sp + 1), count));
                for (var i = 0; i + 1 < stack.Length && response.StackFrames.Count < 16; i++)
                {
                    var returnTo = (ushort)((stack[i] | (stack[i + 1] << 8)) + 1);
                    var (jsr, size) = CallBefore(returnTo);
                    if (size == 0)
                        continue;
                    response.StackFrames.Add(Frame(response.StackFrames.Count, jsr));
                    i += size - 1;
                }
            }
        }
        catch (Exception) { }

        response.TotalFrames = response.StackFrames.Count;
        return response;
    }

    // the call a return address belongs to, and how many bytes it pushed: none if it isn't one
    private (ushort Address, int Size) CallBefore(ushort returnTo)
    {
        byte Opcode(ushort address) => _build?.Map.Find(address) == null ? (byte)0 : Wait(() => _debugger!.ReadAsync(address, 1))[0];

        var jsr = (ushort)(returnTo - 3);
        var opcode = Opcode(jsr);
        var is816 = _debugger!.Decoder == Decoder.C816;
        if (opcode == 0x20 || (is816 && opcode == 0xfc)) // JSR, and the 65816's JSR (abs,X)
            return (jsr, 2);
        var jsl = (ushort)(returnTo - 4);
        return is816 && Opcode(jsl) == 0x22 ? (jsl, 3) : default;
    }

    private StackFrame Frame(int id, ushort address)
    {
        _frameAddresses[id] = address;
        var source = _build?.Map.Find(address);
        var name = _build?.Map.ProcedureAt(address) ?? $"${address:X4}";
        return new StackFrame(id, $"{name} (${address:X4})", source?.Line ?? 0, 0)
        {
            Source = source == null ? null : new Source { Path = source.Path, Name = Path.GetFileName(source.Path) },
            InstructionPointerReference = $"0x{address:X4}",
        };
    }

    // The same layout as BitMagic's debugger where the X16 can give it: CPU (with Flags inside it), Kernal, Locals
    // and Globals. Anything that needs the emulator's insides (VERA, VIA and so on) isn't here, as reading I/O
    // registers on a real X16 has side effects.

    protected override ScopesResponse HandleScopesRequest(ScopesArguments arguments)
    {
        _localsFrame = _frameAddresses.TryGetValue(arguments.FrameId, out var address) ? address : _debugger?.State.Pc ?? 0;
        var scopes = new List<Scope>
        {
            new("CPU", CpuReference, false),
            new("Kernal", KernalReference, false),
            new("Locals", LocalsReference, false) { PresentationHint = Scope.PresentationHintValue.Locals },
            new("Globals", GlobalsReference, false),
        };
        // the named registers in ioAccess. Expensive, so VS Code leaves it closed and nothing is read until it's opened.
        if (_io.Ranges.Count > 0)
            scopes.Add(new Scope("I/O", IoReference, true) { PresentationHint = Scope.PresentationHintValue.Registers });
        return new(scopes);
    }

    /// <summary>
    /// Every name for an address in ioAccess (eg .const and .constvar registers, and BitMagic's own such as ADDRx_L),
    /// one byte each, in address order. Names for the same address share a line, and it's read once.
    /// </summary>
    private IEnumerable<Variable> IoVariables()
    {
        if (_build == null)
            yield break;
        var byAddress = _build.Symbols
            .Where(s => IoAccess.IsIo(s.Value) && _io.Allows(s.Value))
            .GroupBy(s => s.Value)
            .OrderBy(g => g.Key);
        foreach (var group in byAddress)
        {
            var address = group.Key;
            var name = string.Join(" / ", group.Select(s => s.Key[(s.Key.LastIndexOf(':') + 1)..]).Distinct(StringComparer.OrdinalIgnoreCase).Order());
            _setters[(IoReference, name)] = text =>
            {
                if (!TryParseNumber(text, out var value))
                    throw new ProtocolException($"'{text}' isn't a number. Use $FF, 0xFF or 255.");
                Wait(() => _debugger!.WriteAsync((ushort)address, [(byte)value]));
                return ReadOrNull(address, 1) is { } after ? $"0x{after[0]:X2}" : "(unreadable)";
            };
            yield return new Variable(name, ReadOrNull(address, 1) is { } bytes ? $"0x{bytes[0]:X2}" : "(unreadable)", 0)
            {
                Type = $"byte (${address:X4})",
                MemoryReference = $"0x{address:X4}",
            };
        }
    }

    protected override VariablesResponse HandleVariablesRequest(VariablesArguments arguments)
    {
        var response = new VariablesResponse();
        if (_debugger == null || _running != null)
            return response;

        try
        {
            response.Variables.AddRange(arguments.VariablesReference switch
            {
                CpuReference => CpuVariables(),
                FlagsReference => FlagVariables(),
                KernalReference => [Children("Registers", "R0-R15", KernalRegistersReference)],
                KernalRegistersReference => KernalRegisters(),
                LocalsReference => _build == null ? [] : ShowVariables(LocalsReference, _build.Variables.LocalsAt(_localsFrame)),
                GlobalsReference => GlobalVariables(),
                IoReference => IoVariables().ToList(),
                var other => _children.TryGetValue(other, out var children) ? children() : [],
            });
        }
        catch (Exception e) when (e is not ProtocolException)
        {
            response.Variables.Add(new Variable("Error", e.Message, 0));
        }
        return response;
    }

    private IEnumerable<Variable> CpuVariables()
    {
        var s = _debugger!.State;
        Variable Register(string name, ushort value, bool wide) => Value(name, wide ? "ushort" : "byte", wide ? $"0x{value:X4}" : $"0x{value:X2}");
        return
        [
            new Variable("Flags", FlagsText(s.P, s.Native), FlagsReference),
            Register("A", s.A, s.Widths.WideA),
            Register("X", s.X, s.Widths.WideX),
            Register("Y", s.Y, s.Widths.WideX),
            Value("PC", "ushort", $"0x{s.Pc:X4}", memoryReference: $"0x{s.Pc:X4}"),
            Value("SP", s.Native ? "ushort" : "byte", $"0x{s.Sp:X3}", readOnly: true),
            Value("Ram Bank", "byte", $"0x{s.RamBank:X2}"),
            Value("Rom Bank", "byte", $"0x{s.RomBank:X2}"),
            .. s.Has816Registers ? new[]
            {
                // when A is 16 bit it already includes B
                Value("B", "byte", $"0x{s.B:X2}"),
                Value("D", "ushort", $"0x{s.D:X4}", memoryReference: $"0x{s.D:X4}"),
                Value("Data Bank", "byte", $"0x{s.DataBank:X2}"),
                Value("Mode", "string", ModeText(s), readOnly: true),
            } : [],
        ];
    }

    private static string ModeText(StopInfo s) => s.Native
        ? $"Native, {(s.Widths.WideA ? 16 : 8)} bit A, {(s.Widths.WideX ? 16 : 8)} bit X and Y"
        : "Emulation";

    private static readonly (string Name, int Bit)[] EmulationFlags =
        [("Negative", 7), ("Overflow", 6), ("Break", 4), ("Decimal", 3), ("Interrupt", 2), ("Zero", 1), ("Carry", 0)];
    private static readonly (string Name, int Bit)[] NativeFlags =
        [("Negative", 7), ("Overflow", 6), ("8 bit A", 5), ("8 bit X and Y", 4), ("Decimal", 3), ("Interrupt", 2), ("Zero", 1), ("Carry", 0)];
    private (string Name, int Bit)[] Flags => _debugger?.State.Native == true ? NativeFlags : EmulationFlags;

    // as BitMagic shows them, eg "[N   I C]"
    private static string FlagsText(byte p, bool native) => native
        ? $"[{F(p, 7, 'N')}{F(p, 6, 'V')}{F(p, 5, 'M')}{F(p, 4, 'X')}{F(p, 3, 'D')}{F(p, 2, 'I')}{F(p, 1, 'Z')}{F(p, 0, 'C')}]"
        : $"[{F(p, 7, 'N')}{F(p, 6, 'V')} {F(p, 4, 'B')}{F(p, 3, 'D')}{F(p, 2, 'I')}{F(p, 1, 'Z')}{F(p, 0, 'C')}]";

    private static char F(byte p, int bit, char name) => (p & (1 << bit)) != 0 ? name : ' ';

    private IEnumerable<Variable> FlagVariables()
    {
        var p = _debugger!.State.P;
        return Flags.Select(f => new Variable(f.Name, (p & (1 << f.Bit)) != 0 ? "True" : "False", 0)
        {
            Type = "bool",
            PresentationHint = new VariablePresentationHint { Attributes = VariablePresentationHint.AttributesValue.IsBoolean },
        });
    }

    private IEnumerable<Variable> KernalRegisters()
    {
        var bytes = Wait(() => _debugger!.ReadAsync(0x02, 32));
        return Enumerable.Range(0, 16).Select(i =>
            Value($"R{i}", "ushort", $"0x{bytes[i * 2] | (bytes[i * 2 + 1] << 8):X4}", memoryReference: $"0x{0x02 + i * 2:X4}"));
    }

    private IEnumerable<Variable> GlobalVariables()
    {
        // one node per file, as BitMagic does, with the compiler's scopes inside it
        if (_build == null || _build.Variables.Globals.Count == 0)
            return [];
        var file = Path.GetFileName(_build.MainFile);
        return [Children(file, "", Register(() => _build.Variables.Globals.Select(Group)))];
    }

    private Variable Group(VariableGroup group)
    {
        var reference = 0;
        reference = Register(() => ShowVariables(reference, group.Variables).Concat(group.Groups.Select(Group)));
        return Children(group.Name, "", reference);
    }

    private IEnumerable<Variable> ShowVariables(int reference, IEnumerable<ProgramVariable> variables)
    {
        foreach (var v in variables)
        {
            if (v.Array)
            {
                // an array opens to its elements
                var elements = 0;
                elements = Register(() => Enumerable.Range(0, v.Count).Select(i => Element(elements, v, i.ToString(), i)));
                yield return new Variable(v.Name, $"{v.TypeText}[{v.Count}]", elements) { Type = TypeWithAddress(v, v.Address), MemoryReference = $"0x{v.Address:X4}" };
            }
            else
            {
                yield return Element(reference, v, v.Name, 0);
            }
        }
    }

    private Variable Element(int reference, ProgramVariable v, string name, int index)
    {
        var address = v.ElementAddress(index);
        if (v.Writable)
            _setters[(reference, name)] = text => WriteVariable(v, index, text);
        return new Variable(name, v.Format(ReadOrNull, index), 0)
        {
            Type = TypeWithAddress(v, address),
            MemoryReference = $"0x{address:X4}",
            PresentationHint = v.Writable ? null : new VariablePresentationHint { Attributes = VariablePresentationHint.AttributesValue.ReadOnly },
        };
    }

    // as BitMagic shows it, eg "byte ($0822)"
    private static string TypeWithAddress(ProgramVariable v, int address) =>
        address < 256 ? $"{v.TypeText} (${address:X2})" : $"{v.TypeText} (${address:X4})";

    private string WriteVariable(ProgramVariable v, int index, string text)
    {
        var bytes = v.Encode(text) ?? throw new ProtocolException($"'{text}' isn't a number. Use $FF, 0xFF or 255.");
        var address = v.ElementAddress(index);
        Wait(() => _debugger!.WriteAsync((ushort)address, bytes));
        return v.Format(ReadOrNull, index);
    }

    /// <summary>Reads X16 memory for a variable, or null where it can't be read (I/O).</summary>
    private byte[]? ReadOrNull(int address, int count)
    {
        try
        {
            return Wait(() => _debugger!.ReadAsync((ushort)address, count));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static Variable Value(string name, string type, string value, bool readOnly = false, string? memoryReference = null) => new(name, value, 0)
    {
        Type = type,
        MemoryReference = memoryReference,
        PresentationHint = readOnly ? new VariablePresentationHint { Attributes = VariablePresentationHint.AttributesValue.ReadOnly } : null,
    };

    private static Variable Children(string name, string value, int reference) => new(name, value, reference);

    // Variables that open up (a scope in Globals, an array) get a reference while stopped. They're forgotten when
    // the X16 runs again, as DAP allows.
    private readonly Dictionary<int, Func<IEnumerable<Variable>>> _children = [];
    private readonly Dictionary<(int Reference, string Name), Func<string, string>> _setters = [];
    private int _nextReference = FirstDynamicReference;

    private int Register(Func<IEnumerable<Variable>> children)
    {
        var reference = _nextReference++;
        _children[reference] = children;
        return reference;
    }

    private void ForgetVariables()
    {
        _children.Clear();
        _setters.Clear();
        _nextReference = FirstDynamicReference;
    }

    protected override SetVariableResponse HandleSetVariableRequest(SetVariableArguments arguments)
    {
        var debugger = Stopped();

        if (arguments.VariablesReference == FlagsReference)
        {
            var bit = Flags.FirstOrDefault(f => f.Name == arguments.Name).Name != null
                ? Flags.First(f => f.Name == arguments.Name).Bit
                : throw new ProtocolException($"No flag '{arguments.Name}'.");
            var set = arguments.Value.Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw new ProtocolException("A flag is true or false."),
            };
            var p = set ? debugger.State.P | (1 << bit) : debugger.State.P & ~(1 << bit);
            Wait(() => debugger.SetRegisterAsync("P", (ushort)p));
            return new SetVariableResponse(set ? "True" : "False");
        }

        if (_setters.TryGetValue((arguments.VariablesReference, arguments.Name), out var setter))
            return new SetVariableResponse(setter(arguments.Value));

        if (!TryParseNumber(arguments.Value, out var value))
            throw new ProtocolException($"'{arguments.Value}' isn't a number. Use $FF, 0xFF or 255.");

        if (arguments.VariablesReference == KernalRegistersReference && arguments.Name.StartsWith('R')
            && int.TryParse(arguments.Name.AsSpan(1), out var r) && r is >= 0 and < 16)
        {
            Wait(() => debugger.WriteAsync((ushort)(0x02 + r * 2), [(byte)value, (byte)(value >> 8)]));
            return new SetVariableResponse($"0x{value & 0xffff:X4}");
        }

        if (arguments.VariablesReference != CpuReference)
            throw new ProtocolException($"'{arguments.Name}' can't be changed.");

        var register = arguments.Name switch
        {
            "Ram Bank" => "RAMBANK",
            "Rom Bank" => "ROMBANK",
            "Data Bank" => "DB",
            "Mode" => throw new ProtocolException("The mode can't be changed. The M and X flags can, under Flags."),
            "SP" => throw new ProtocolException("SP can't be changed: the stub returns through the frame on the stack."),
            var other => other,
        };
        Wait(() => debugger.SetRegisterAsync(register, (ushort)value));
        var widths = debugger.State.Widths;
        var word = register is "PC" or "D" || (register == "A" && widths.WideA) || (register is "X" or "Y" && widths.WideX);
        return new SetVariableResponse(word ? $"0x{value & 0xffff:X4}" : $"0x{value & 0xff:X2}");
    }

    protected override EvaluateResponse HandleEvaluateRequest(EvaluateArguments arguments)
    {
        var debugger = Stopped();
        var expression = arguments.Expression.Trim();
        var s = debugger.State;

        switch (expression.ToUpperInvariant())
        {
            case "A": return new EvaluateResponse(s.AText, 0);
            case "X": return new EvaluateResponse(s.XText, 0);
            case "Y": return new EvaluateResponse(s.YText, 0);
            case "PC": return new EvaluateResponse($"${s.Pc:X4}", 0) { MemoryReference = $"0x{s.Pc:X4}" };
            case "SP": return new EvaluateResponse(s.Native ? $"${s.Sp:X4}" : $"${(byte)s.Sp:X2}", 0);
            case "P": return new EvaluateResponse($"${s.P:X2} {s.FlagsText}", 0);
            case "B" when s.Has816Registers: return new EvaluateResponse($"${s.B:X2}", 0);
            case "D" when s.Has816Registers: return new EvaluateResponse($"${s.D:X4}", 0) { MemoryReference = $"0x{s.D:X4}" };
        }

        // a symbol or an address: show the address and the byte there
        int address;
        if (!TryParseNumber(expression, out address) && !TryFindSymbol(expression, out address))
            throw new ProtocolException($"Don't know '{expression}'. Try a register, a label or an address such as $0400.");

        if (address is < 0 or > 0xffff)
            return new EvaluateResponse($"{address} (${address:X})", 0);

        // I/O: one byte only (the next address is another register), and never for a hover, where just moving the
        // mouse over a register's name would read it
        if (IoAccess.IsIo(address))
        {
            if (arguments.Context == EvaluateArguments.ContextValue.Hover || !debugger.Io.Allows(address))
                return new EvaluateResponse($"${address:X4} (I/O{(debugger.Io.Allows(address) ? "" : ", not in ioAccess")})", 0);
            var value = Wait(() => debugger.ReadAsync((ushort)address, 1))[0];
            return new EvaluateResponse($"${address:X4}: ${value:X2}", 0) { MemoryReference = $"0x{address:X4}" };
        }

        try
        {
            var bytes = Wait(() => debugger.ReadAsync((ushort)address, 2));
            return new EvaluateResponse($"${address:X4}: ${bytes[0]:X2} (word ${bytes[0] | (bytes[1] << 8):X4})", 0) { MemoryReference = $"0x{address:X4}" };
        }
        catch (ArgumentException)
        {
            return new EvaluateResponse($"${address:X4}", 0);
        }
    }

    private bool TryFindSymbol(string name, out int value)
    {
        value = 0;
        if (_build == null)
            return false;
        if (_build.Symbols.TryGetValue(name, out value))
            return true;
        // a short name, eg "counter" for "App:Main:counter"
        var match = _build.Symbols.FirstOrDefault(s => s.Key.EndsWith(":" + name, StringComparison.OrdinalIgnoreCase));
        value = match.Value;
        return match.Key != null;
    }

    #endregion

    #region Memory

    protected override ReadMemoryResponse HandleReadMemoryRequest(ReadMemoryArguments arguments)
    {
        var debugger = Stopped();
        if (!TryParseAddress(arguments.MemoryReference, out var start))
            throw new ProtocolException($"'{arguments.MemoryReference}' isn't an address.");

        var from = start + (arguments.Offset ?? 0);
        var count = Math.Max(0, Math.Min(arguments.Count, 0x10000 - from));
        var data = new byte[count];

        // the I/O area isn't read (it has side effects) apart from the ranges in ioAccess. Runs of what can and
        // can't be read are done in turn; what can't comes back as zeros.
        var lastRead = -1;
        for (var done = 0; done < count;)
        {
            var at = from + done;
            var readable = debugger.Io.Allows(at);
            var run = 1;
            while (done + run < count && debugger.Io.Allows(at + run) == readable)
                run++;
            if (readable)
            {
                Wait(() => debugger.ReadAsync((ushort)at, run)).CopyTo(data, done);
                lastRead = done + run - 1;
            }
            done += run;
        }

        // DAP counts the unreadable bytes after the last one read
        return new ReadMemoryResponse
        {
            Address = $"0x{from:X4}",
            Data = Convert.ToBase64String(data.AsSpan(0, lastRead + 1)),
            UnreadableBytes = count - (lastRead + 1),
        };
    }

    protected override WriteMemoryResponse HandleWriteMemoryRequest(WriteMemoryArguments arguments)
    {
        var debugger = Stopped();
        if (!TryParseAddress(arguments.MemoryReference, out var start))
            throw new ProtocolException($"'{arguments.MemoryReference}' isn't an address.");
        var data = Convert.FromBase64String(arguments.Data);
        var at = (ushort)(start + (arguments.Offset ?? 0));
        try
        {
            Wait(() => debugger.WriteAsync(at, data));
        }
        catch (ArgumentException e)
        {
            throw new ProtocolException(e.Message);
        }
        Protocol.SendEvent(new MemoryEvent($"0x{at:X4}", 0, data.Length));
        return new WriteMemoryResponse { BytesWritten = data.Length };
    }

    protected override DisassembleResponse HandleDisassembleRequest(DisassembleArguments arguments)
    {
        var debugger = Stopped();
        if (!TryParseAddress(arguments.MemoryReference, out var target))
            throw new ProtocolException($"'{arguments.MemoryReference}' isn't an address.");
        target += arguments.Offset ?? 0;

        var before = Math.Max(0, -(arguments.InstructionOffset ?? 0));
        var after = arguments.InstructionCount - before;

        // decode forward from a little before, so the instructions line up with the target where they can
        var start = Math.Max(0, target - before * 3);
        var instructions = Decode(debugger, start, target + Math.Max(after, 0) * 3 + 3);
        var index = instructions.FindIndex(i => i.Address >= target);
        if (index < 0)
            index = instructions.Count;

        var first = Math.Max(0, index - before);
        var response = new DisassembleResponse();
        for (var i = 0; i < arguments.InstructionCount; i++)
        {
            var at = first + i;
            if (at < instructions.Count)
                response.Instructions.Add(instructions[at].Instruction);
            else
                response.Instructions.Add(new DisassembledInstruction { Address = $"0x{Math.Min(0xffff, target + i):X4}", Instruction = "??" });
        }
        return response;
    }

    private List<(int Address, DisassembledInstruction Instruction)> Decode(RemoteDebugger debugger, int start, int end)
    {
        var result = new List<(int, DisassembledInstruction)>();
        end = Math.Min(end, 0x10000);
        var bytes = new byte[Math.Max(0, end - start + Decoder.MaxLength)];
        // read around the I/O area
        for (var at = start; at < start + bytes.Length && at < 0x10000;)
        {
            if (at is >= 0x9f00 and < 0xa000) { at = 0xa000; continue; }
            var run = Math.Min(start + bytes.Length - at, at < 0x9f00 ? 0x9f00 - at : 0x10000 - at);
            Wait(() => debugger.ReadAsync((ushort)at, run)).CopyTo(bytes, at - start);
            at += run;
        }

        string? lastFile = null;
        for (var offset = 0; start + offset < end;)
        {
            var address = (ushort)(start + offset);
            var length = debugger.Decoder[bytes[offset]].LengthWith(debugger.State.Widths);
            if (offset + length > bytes.Length)
                break;
            var source = _build?.Map.Find(address);
            var instruction = new DisassembledInstruction
            {
                Address = $"0x{address:X4}",
                InstructionBytes = string.Join(" ", bytes.Skip(offset).Take(length).Select(b => b.ToString("X2"))),
                Instruction = debugger.Decoder.Disassemble(address, bytes.AsSpan(offset), debugger.State.Widths),
                Symbol = _build?.Map.ProcedureAt(address),
            };
            if (source != null)
            {
                instruction.Line = source.Line;
                if (source.Path != lastFile)
                    instruction.Location = new Source { Path = source.Path, Name = Path.GetFileName(source.Path) };
                lastFile = source.Path;
            }
            result.Add((address, instruction));
            offset += length;
        }
        return result;
    }

    #endregion

    private static bool TryParseAddress(string? text, out int address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return TryParseNumber(text.Trim(), out address);
    }

    private static bool TryParseNumber(string text, out int value)
    {
        text = text.Trim();
        if (text.StartsWith('$'))
            return int.TryParse(text[1..], NumberStyles.HexNumber, null, out value);
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(text[2..], NumberStyles.HexNumber, null, out value);
        return int.TryParse(text, out value);
    }
}
