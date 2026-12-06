using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json.Linq;

namespace BitMagic.X16Remote.Tests;

/// <summary>
/// Drives the debug adapter the way VS Code does, against a real stub. Needs the stub running in
/// the emulator (x16/stub/project.json, eg with x16m's launch_project) after this starts, so it only
/// runs with X16REMOTE_E2E=1.
/// </summary>
[TestClass]
[DoNotParallelize]
public class DapEndToEndTests
{
    private static string Repo(params string[] parts) =>
        Path.GetFullPath(Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", .. parts]));

    // the adapter built alongside these tests, in the same configuration (bin/<Debug or Release>/net10.0)
    private static string AdapterPath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
        return Repo("src", "BitMagic.X16Remote.Adapter", "bin", configuration, "net10.0", "X16RemoteAdapter.dll");
    }

    [TestMethod]
    [Timeout(240_000)]
    public void Sample_BreakpointsSteppingAndExit()
    {
        if (Environment.GetEnvironmentVariable("X16REMOTE_E2E") != "1")
            Assert.Inconclusive("Set X16REMOTE_E2E=1 and start the stub in the emulator.");

        var adapter = AdapterPath();
        var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{adapter}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();

        var stops = new BlockingCollection<StoppedEvent>();
        var output = new ConcurrentQueue<string>();
        var initialized = new ManualResetEventSlim();
        var exited = new TaskCompletionSource<int>();
        var host = new DebugProtocolHost(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, registerStandardHandlers: false);
        host.RegisterEventType<StoppedEvent>(e => stops.Add(e));
        host.RegisterEventType<OutputEvent>(e => output.Enqueue(e.Output ?? ""));
        host.RegisterEventType<InitializedEvent>(_ => initialized.Set());
        host.RegisterEventType<ExitedEvent>(e => exited.TrySetResult(e.ExitCode));
        host.RegisterEventType<TerminatedEvent>(_ => { });
        host.RegisterEventType<MemoryEvent>(_ => { });
        host.Run();

        string Log() => string.Concat(output);
        StoppedEvent NextStop(int seconds = 30) =>
            stops.TryTake(out var stop, TimeSpan.FromSeconds(seconds)) ? stop : throw new AssertFailedException($"No stop.\n{Log()}");

        try
        {
            var source = Repo("x16", "sample", "sample.bmasm");
            host.SendRequestSync(new InitializeRequest("tests"));
            host.SendRequest<LaunchArguments>(new LaunchRequest
            {
                ConfigurationProperties = new Dictionary<string, JToken?>
                {
                    ["program"] = Repo("x16", "sample", "project.json"),
                    ["port"] = EmulatorPort.Port,
                }
            }, _ => { }, (_, e) => throw e);
            Assert.IsTrue(initialized.Wait(TimeSpan.FromSeconds(60)), $"No initialized event.\n{Log()}");

            // line 19 is "inc counter" in add_one
            var set = host.SendRequestSync(new SetBreakpointsRequest(new Source { Path = source }) { Breakpoints = [new SourceBreakpoint(19)] });
            Assert.IsTrue(set.Breakpoints[0].Verified, set.Breakpoints[0].Message);
            host.SendRequestSync(new ConfigurationDoneRequest());

            // the X16 dials in, the program is uploaded and runs to the breakpoint
            var stop = NextStop(180);
            Assert.AreEqual(StoppedEvent.ReasonValue.Breakpoint, stop.Reason, Log());

            var frames = host.SendRequestSync(new StackTraceRequest(1)).StackFrames;
            Assert.AreEqual(19, frames[0].Line);
            Assert.AreEqual(source, frames[0].Source.Path, ignoreCase: true);
            Assert.AreEqual(10, frames[1].Line, "the caller is the JSR on line 10");

            // laid out as BitMagic's debugger does: CPU (with Flags in it), Kernal, Locals, Globals
            var scopes = host.SendRequestSync(new ScopesRequest(frames[0].Id)).Scopes;
            CollectionAssert.AreEqual(new[] { "CPU", "Kernal", "Locals", "Globals" }, scopes.Select(s => s.Name).ToArray());

            var cpu = host.SendRequestSync(new VariablesRequest(scopes[0].VariablesReference)).Variables;
            Assert.AreEqual("0x00", cpu.Single(v => v.Name == "X").Value);
            var flags = cpu.Single(v => v.Name == "Flags");
            StringAssert.Matches(flags.Value, new System.Text.RegularExpressions.Regex(@"^\[.. .....\]$"));
            var flagList = host.SendRequestSync(new VariablesRequest(flags.VariablesReference)).Variables;
            CollectionAssert.AreEqual(new[] { "Negative", "Overflow", "Break", "Decimal", "Interrupt", "Zero", "Carry" }, flagList.Select(f => f.Name).ToArray());

            var kernal = host.SendRequestSync(new VariablesRequest(scopes[1].VariablesReference)).Variables;
            Assert.HasCount(16, host.SendRequestSync(new VariablesRequest(kernal.Single(v => v.Name == "Registers").VariablesReference)).Variables);

            // Globals: the file, then the compiler's scopes, with counter in one of them
            var counterVariable = FindVariable(host, scopes[3].VariablesReference, "counter");
            Assert.IsNotNull(counterVariable, Log());
            Assert.AreEqual("0x00", counterVariable.Value, "before add_one's first inc");
            StringAssert.StartsWith(counterVariable.Type, "byte ($0826)");

            // Locals: add_one's own variable, and not in main's frame
            var locals = host.SendRequestSync(new VariablesRequest(scopes[2].VariablesReference)).Variables;
            Assert.AreEqual("calls", locals.Single().Name);
            StringAssert.StartsWith(locals.Single().Type, "byte ($0825)");
            var mainScopes = host.SendRequestSync(new ScopesRequest(frames[1].Id)).Scopes;
            Assert.IsEmpty(host.SendRequestSync(new VariablesRequest(mainScopes[2].VariablesReference)).Variables);

            host.SendRequestSync(new NextRequest(1));
            Assert.AreEqual(StoppedEvent.ReasonValue.Step, NextStop().Reason);
            Assert.AreEqual(20, host.SendRequestSync(new StackTraceRequest(1)).StackFrames[0].Line);

            StringAssert.StartsWith(host.SendRequestSync(new EvaluateRequest("counter")).Result, "$0826: $01");

            host.SendRequestSync(new StepOutRequest(1));
            NextStop();
            Assert.AreEqual(11, host.SendRequestSync(new StackTraceRequest(1)).StackFrames[0].Line, "back after the JSR");

            var memory = host.SendRequestSync(new ReadMemoryRequest("0x0826", 1));
            CollectionAssert.AreEqual(new byte[] { 1 }, Convert.FromBase64String(memory.Data));

            var disassembly = host.SendRequestSync(new DisassembleRequest("0x080D", 3) { InstructionOffset = 0 });
            Assert.AreEqual("STZ $0826", disassembly.Instructions[0].Instruction);

            // clear the breakpoint and run to the end: 5 calls, A = 5
            host.SendRequestSync(new SetBreakpointsRequest(new Source { Path = source }) { Breakpoints = [] });
            host.SendRequestSync(new ContinueRequest(1));
            Assert.IsTrue(exited.Task.Wait(TimeSpan.FromSeconds(30)), $"Didn't exit.\n{Log()}");
            Assert.AreEqual(5, exited.Task.Result);

            host.SendRequestSync(new DisconnectRequest());
        }
        finally
        {
            if (!process.WaitForExit(5000))
                process.Kill();
        }
    }

    [TestMethod]
    [Timeout(240_000)]
    public void Locals_ShowTheProceduresVariables()
    {
        if (Environment.GetEnvironmentVariable("X16REMOTE_E2E") != "1")
            Assert.Inconclusive("Set X16REMOTE_E2E=1 and start the stub in the emulator.");

        var source = Repo("x16", "sample", "locals.bmasm");
        using var session = new Session(AdapterPath());
        var host = session.Host;
        session.Launch(source);

        // line 23 is "inc calls" in worker
        var set = host.SendRequestSync(new SetBreakpointsRequest(new Source { Path = source }) { Breakpoints = [new SourceBreakpoint(23)] });
        Assert.IsTrue(set.Breakpoints[0].Verified, set.Breakpoints[0].Message);
        host.SendRequestSync(new ConfigurationDoneRequest());
        Assert.AreEqual(StoppedEvent.ReasonValue.Breakpoint, session.NextStop(180).Reason, session.Log());

        var frames = host.SendRequestSync(new StackTraceRequest(1)).StackFrames;
        Assert.AreEqual(23, frames[0].Line, session.Log());

        // the stub in the emulator is built from this repo, so the adapter mustn't think it's another version
        // (PROTOCOL_VERSION in debug.bmasm and the adapter's StubVersion change together)
        Assert.DoesNotContain("DEBUG.PRG on the X16's SD card is from", session.Important());

        Variable[] Locals(int frameId)
        {
            var scopes = host.SendRequestSync(new ScopesRequest(frameId)).Scopes;
            var locals = scopes.Single(s => s.Name == "Locals");
            return host.SendRequestSync(new VariablesRequest(locals.VariablesReference)).Variables.ToArray();
        }

        // in worker: its two variables, typed and read from the X16
        var inWorker = Locals(frames[0].Id);
        CollectionAssert.AreEquivalent(new[] { "calls", "step" }, inWorker.Select(v => v.Name).ToArray(), session.Log());
        Assert.AreEqual("0x0000", inWorker.Single(v => v.Name == "calls").Value);
        StringAssert.StartsWith(inWorker.Single(v => v.Name == "calls").Type, "ushort ($");
        Assert.AreEqual("0x02", inWorker.Single(v => v.Name == "step").Value);

        // the caller's frame (main) doesn't have them
        Assert.IsFalse(Locals(frames[1].Id).Any(v => v.Name is "calls" or "step"));

        // change step to 5 through the Locals view: 3 calls make total 15
        var localsReference = host.SendRequestSync(new ScopesRequest(frames[0].Id)).Scopes.Single(s => s.Name == "Locals").VariablesReference;
        host.SendRequestSync(new VariablesRequest(localsReference));
        Assert.AreEqual("0x05", host.SendRequestSync(new SetVariableRequest(localsReference, "step", "5")).Value);

        // after a step, calls has gone up
        host.SendRequestSync(new NextRequest(1));
        session.NextStop();
        frames = host.SendRequestSync(new StackTraceRequest(1)).StackFrames;
        Assert.AreEqual("0x0001", Locals(frames[0].Id).Single(v => v.Name == "calls").Value);

        host.SendRequestSync(new SetBreakpointsRequest(new Source { Path = source }) { Breakpoints = [] });
        host.SendRequestSync(new ContinueRequest(1));
        Assert.IsTrue(session.Exited.Task.Wait(TimeSpan.FromSeconds(30)), $"Didn't exit.\n{session.Log()}");
        Assert.AreEqual(15, session.Exited.Task.Result);
        host.SendRequestSync(new DisconnectRequest());
    }

    [TestMethod]
    [Timeout(240_000)]
    public void PauseOnTheFirstRun_ThenStopWhileRunning()
    {
        if (Environment.GetEnvironmentVariable("X16REMOTE_E2E") != "1")
            Assert.Inconclusive("Set X16REMOTE_E2E=1 and start the stub in the emulator.");

        var adapter = AdapterPath();
        var spin = Repo("x16", "sample", "spin.bmasm");

        // no stopOnEntry: Pause has to stop the very first run
        using (var session = new Session(adapter))
        {
            session.Launch(spin);
            session.Host.SendRequestSync(new ConfigurationDoneRequest());
            Assert.IsTrue(session.WaitForOutput("Uploading", 180), session.Log());
            System.Threading.Thread.Sleep(1500);

            session.Host.SendRequestSync(new PauseRequest(1));
            Assert.AreEqual(StoppedEvent.ReasonValue.Pause, session.NextStop().Reason, session.Log());
            var frames = session.Host.SendRequestSync(new StackTraceRequest(1)).StackFrames;
            Assert.AreEqual(spin, frames[0].Source?.Path, ignoreCase: true, session.Log());

            // running again, then Stop while it runs
            session.Host.SendRequestSync(new ContinueRequest(1));
            System.Threading.Thread.Sleep(1000);
            session.Host.SendRequestSync(new DisconnectRequest());
        }

        // the X16 notices, and the next session gets it
        using (var session = new Session(adapter))
        {
            session.Launch(spin);
            session.Host.SendRequestSync(new ConfigurationDoneRequest());
            Assert.IsTrue(session.WaitForOutput("X16 connected", 60), $"The X16 didn't come back after Stop.\n{session.Log()}");
            Assert.IsTrue(session.WaitForOutput("Uploading", 30), session.Log());
            System.Threading.Thread.Sleep(1000);
            session.Host.SendRequestSync(new PauseRequest(1));
            Assert.AreEqual(StoppedEvent.ReasonValue.Pause, session.NextStop().Reason, session.Log());
            session.Host.SendRequestSync(new DisconnectRequest());
        }
    }

    [TestMethod]
    [Timeout(120_000)]
    public void PortInUse_SaysWhatToDo()
    {
        // needs no X16: something else has the port
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            using var session = new Session(AdapterPath());
            session.Launch(Repo("x16", "sample", "sample.bmasm"), port);
            session.Host.SendRequestSync(new ConfigurationDoneRequest());

            Assert.IsTrue(session.Terminated.Wait(TimeSpan.FromSeconds(30)), session.Log());
            var important = session.Important();
            StringAssert.Contains(important, $"Port {port} is already in use");
            StringAssert.Contains(important, "press F5 again");
            StringAssert.Contains(session.Log(), "LOAD \"DEBUG.PRG\"", "the waiting message says what to do on the X16");
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    [Timeout(240_000)]
    public void IoAccess_ReadsAndWritesOnlyTheRangesGiven()
    {
        if (Environment.GetEnvironmentVariable("X16REMOTE_E2E") != "1")
            Assert.Inconclusive("Set X16REMOTE_E2E=1 and start the stub in the emulator.");

        var source = Repo("x16", "sample", "sample.bmasm");
        using var session = new Session(AdapterPath());
        var host = session.Host;
        // VERA's address registers: safe to read. Its data port at $9F23 isn't in the range, so it's never read.
        session.Launch(source, ioAccess: ["$9F20-$9F22"]);
        host.SendRequestSync(new SetBreakpointsRequest(new Source { Path = source }) { Breakpoints = [new SourceBreakpoint(19)] });
        host.SendRequestSync(new ConfigurationDoneRequest());
        Assert.AreEqual(StoppedEvent.ReasonValue.Breakpoint, session.NextStop(180).Reason, session.Log());

        // write ADDR_L and read it back: the bytes after the range come back unreadable
        host.SendRequestSync(new WriteMemoryRequest("0x9F20", Convert.ToBase64String([0x5a])));
        var memory = host.SendRequestSync(new ReadMemoryRequest("0x9F20", 4));
        var bytes = Convert.FromBase64String(memory.Data);
        Assert.HasCount(3, bytes, session.Log());
        Assert.AreEqual(0x5a, bytes[0]);
        Assert.AreEqual(1, memory.UnreadableBytes, "$9F23, VERA's data port");

        // a watch reads one byte; a hover never reads I/O; outside the range it says why
        StringAssert.StartsWith(host.SendRequestSync(new EvaluateRequest("$9F20") { Context = EvaluateArguments.ContextValue.Watch }).Result, "$9F20: $5A");
        Assert.AreEqual("$9F20 (I/O)", host.SendRequestSync(new EvaluateRequest("$9F20") { Context = EvaluateArguments.ContextValue.Hover }).Result);
        StringAssert.Contains(host.SendRequestSync(new EvaluateRequest("$9F23") { Context = EvaluateArguments.ContextValue.Watch }).Result, "not in ioAccess");

        // the I/O scope: closed until opened, with the named registers in the range (BitMagic's own VERA names here)
        var frames = host.SendRequestSync(new StackTraceRequest(1)).StackFrames;
        var ioScope = host.SendRequestSync(new ScopesRequest(frames[0].Id)).Scopes.Single(s => s.Name == "I/O");
        Assert.IsTrue(ioScope.Expensive, "nothing is read until it's opened");
        var registers = host.SendRequestSync(new VariablesRequest(ioScope.VariablesReference)).Variables;
        var addrL = registers.Single(v => v.Name.Contains("ADDRx_L"));
        Assert.AreEqual("0x5A", addrL.Value, session.Log());
        Assert.AreEqual("byte ($9F20)", addrL.Type);
        Assert.IsFalse(registers.Any(v => v.Type.Contains("$9F23")), "DATA0 isn't in the range");

        // and changed from there
        Assert.AreEqual("0x33", host.SendRequestSync(new SetVariableRequest(ioScope.VariablesReference, addrL.Name, "$33")).Value);
        Assert.AreEqual(0x33, Convert.FromBase64String(host.SendRequestSync(new ReadMemoryRequest("0x9F20", 1)).Data)[0]);

        // the WiFi card can't be written, even by asking
        Assert.ThrowsExactly<ProtocolException>(() => host.SendRequestSync(new WriteMemoryRequest("0x9FE0", Convert.ToBase64String([0x00]))));

        host.SendRequestSync(new DisconnectRequest());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void IoAccess_TheWifiCardIsRefusedAtLaunch()
    {
        using var session = new Session(AdapterPath());
        session.Host.SendRequestSync(new InitializeRequest("tests"));
        var error = Assert.ThrowsExactly<ProtocolException>(() => session.Host.SendRequestSync(new LaunchRequest
        {
            ConfigurationProperties = new Dictionary<string, JToken?>
            {
                ["program"] = Repo("x16", "sample", "sample.bmasm"),
                ["ioAccess"] = new JArray("$9F00-$9FFF"),
            }
        }));
        StringAssert.Contains(error.Message, "WiFi card");
    }

    [TestMethod]
    [Timeout(240_000)]
    public void Relay_TheX16ConnectedBeforeTheSession()
    {
        if (Environment.GetEnvironmentVariable("X16REMOTE_E2E") != "1")
            Assert.Inconclusive("Set X16REMOTE_E2E=1 and start the stub in the emulator.");

        // play the extension's part: wait for the X16 with no session running, and hold its connection
        var x16Listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, EmulatorPort.Port);
        x16Listener.Start();
        System.Net.Sockets.TcpClient x16;
        try
        {
            var accepting = x16Listener.AcceptTcpClientAsync();
            Assert.IsTrue(accepting.Wait(TimeSpan.FromSeconds(60)), "The emulator's X16 didn't dial in.");
            x16 = accepting.Result;
        }
        finally
        {
            x16Listener.Stop();
        }
        var x16Address = ((System.Net.IPEndPoint)x16.Client.RemoteEndPoint!).Address.MapToIPv4().ToString();
        System.Threading.Thread.Sleep(2000);      // it's sent its first stop by now, which has to be passed on

        // then a session: the adapter connects to a local port, gets the header and everything from the X16
        var local = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        local.Start();
        var relayPort = ((System.Net.IPEndPoint)local.LocalEndpoint).Port;
        var joined = Task.Run(async () =>
        {
            using var adapter = await local.AcceptTcpClientAsync();
            local.Stop();
            var toAdapter = adapter.GetStream();
            var fromX16 = x16.GetStream();
            await toAdapter.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"X16RELAY {x16Address}\n"));
            // as the extension does: when the session's over, the X16's connection goes too
            await Task.WhenAny(fromX16.CopyToAsync(toAdapter), toAdapter.CopyToAsync(fromX16));
            x16.Dispose();
        });

        var source = Repo("x16", "sample", "sample.bmasm");
        using var session = new Session(AdapterPath());
        var host = session.Host;
        session.Launch(source, relay: relayPort);
        host.SendRequestSync(new SetBreakpointsRequest(new Source { Path = source }) { Breakpoints = [new SourceBreakpoint(19)] });
        host.SendRequestSync(new ConfigurationDoneRequest());
        Assert.AreEqual(StoppedEvent.ReasonValue.Breakpoint, session.NextStop(60).Reason, session.Log());

        // which X16, from the relay's header
        StringAssert.Contains(session.Log(), "X16 connected: ");
        StringAssert.Contains(session.Log(), x16Address);   // with its name, if the network has one
        var thread = host.SendRequestSync(new ThreadsRequest()).Threads.Single();
        StringAssert.Contains(thread.Name, x16Address);

        host.SendRequestSync(new DisconnectRequest { TerminateDebuggee = true });
        Assert.IsTrue(joined.Wait(TimeSpan.FromSeconds(10)), "the relay ends with the session");
    }

    /// <summary>The adapter running in its own process, talked to over DAP.</summary>
    private sealed class Session : IDisposable
    {
        private readonly Process _process;
        private readonly BlockingCollection<StoppedEvent> _stops = [];
        private readonly ConcurrentQueue<string> _output = new();
        private readonly ConcurrentQueue<string> _important = new();
        public ManualResetEventSlim Terminated { get; } = new();
        public string Important() => string.Concat(_important);
        private readonly ManualResetEventSlim _initialized = new();

        public DebugProtocolHost Host { get; }
        public TaskCompletionSource<int> Exited { get; } = new();

        public Session(string adapter)
        {
            _process = Process.Start(new ProcessStartInfo("dotnet", $"\"{adapter}\"")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            _process.ErrorDataReceived += (_, _) => { };
            _process.BeginErrorReadLine();

            Host = new DebugProtocolHost(_process.StandardInput.BaseStream, _process.StandardOutput.BaseStream, registerStandardHandlers: false);
            Host.RegisterEventType<StoppedEvent>(e => _stops.Add(e));
            Host.RegisterEventType<OutputEvent>(e =>
            {
                if (e.Category == OutputEvent.CategoryValue.Important)
                    _important.Enqueue(e.Output ?? "");
                else
                    _output.Enqueue(e.Output ?? "");
            });
            Host.RegisterEventType<InitializedEvent>(_ => _initialized.Set());
            Host.RegisterEventType<ExitedEvent>(e => Exited.TrySetResult(e.ExitCode));
            Host.RegisterEventType<TerminatedEvent>(_ => Terminated.Set());
            Host.RegisterEventType<MemoryEvent>(_ => { });
            Host.Run();
        }

        public string Log() => string.Concat(_output);

        public bool WaitForOutput(string text, int seconds)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                if (Log().Contains(text, StringComparison.Ordinal))
                    return true;
                System.Threading.Thread.Sleep(100);
            }
            return false;
        }

        public StoppedEvent NextStop(int seconds = 30) =>
            _stops.TryTake(out var stop, TimeSpan.FromSeconds(seconds)) ? stop : throw new AssertFailedException($"No stop.\n{Log()}");

        public void Launch(string program, int port = EmulatorPort.Port, string[]? ioAccess = null, int? relay = null)
        {
            Host.SendRequestSync(new InitializeRequest("tests"));
            var properties = new Dictionary<string, JToken?> { ["program"] = program, ["port"] = port };
            if (ioAccess != null)
                properties["ioAccess"] = new JArray(ioAccess);
            if (relay != null)
                properties["relay"] = relay.Value;
            Host.SendRequest<LaunchArguments>(new LaunchRequest { ConfigurationProperties = properties }, _ => { }, (_, e) => throw e);
            Assert.IsTrue(_initialized.Wait(TimeSpan.FromSeconds(60)), $"No initialized event.\n{Log()}");
        }

        public void Dispose()
        {
            if (!_process.WaitForExit(5000))
                _process.Kill();
        }
    }

    /// <summary>Opens the tree under <paramref name="reference"/> until it finds <paramref name="name"/>.</summary>
    private static Variable? FindVariable(DebugProtocolHost host, int reference, string name, int depth = 0)
    {
        foreach (var v in host.SendRequestSync(new VariablesRequest(reference)).Variables)
        {
            if (v.Name == name && v.VariablesReference == 0)
                return v;
            if (v.VariablesReference != 0 && depth < 6 && FindVariable(host, v.VariablesReference, name, depth + 1) is { } found)
                return found;
        }
        return null;
    }
}
