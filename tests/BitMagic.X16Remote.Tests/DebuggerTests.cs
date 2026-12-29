namespace BitMagic.X16Remote.Tests;

/// <summary>
/// A pretend X16: 64K of memory, and a stub that "runs" by stopping at the first installed BRK the
/// test says is reached.
/// </summary>
internal sealed class FakeTarget : IX16Target
{
    public byte[] Memory { get; } = new byte[0x10000];
    public List<IReadOnlyList<BreakpointLocation>> BreakpointSets { get; } = [];
    public List<byte?> Continues { get; } = [];
    /// <summary>Given the installed breakpoints, where the program stops next.</summary>
    public Func<IReadOnlyList<BreakpointLocation>, ushort>? Runs { get; set; }
    public byte FrameSp { get; set; } = 0xe0;

    private IReadOnlyList<BreakpointLocation> _installed = [];

    public Task<byte[]> ReadAsync(byte bank, ushort address, int length, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Range(0, length).Select(i => Memory[(ushort)(address + i)]).ToArray());

    public Task WriteAsync(byte bank, ushort address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        data.Span.CopyTo(Memory.AsSpan(address));
        return Task.CompletedTask;
    }

    public Task SetBreakpointsAsync(IReadOnlyList<BreakpointLocation> breakpoints, CancellationToken cancellationToken = default)
    {
        BreakpointSets.Add(breakpoints);
        _installed = breakpoints;
        return Task.CompletedTask;
    }

    public Task ContinueAsync(byte? frameSp = null, CancellationToken cancellationToken = default)
    {
        Continues.Add(frameSp);
        Sent.Add("continue");
        if (frameSp != null)
            FrameSp = frameSp.Value;
        return Task.CompletedTask;
    }

    public int Pauses { get; private set; }
    public List<string> Sent { get; } = [];

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        Pauses++;
        Sent.Add("pause");
        return Task.CompletedTask;
    }

    public List<(bool Say, byte FrameSp)> Unloads { get; } = [];

    public Task UnloadAsync(bool say, byte frameSp, CancellationToken cancellationToken = default)
    {
        Unloads.Add((say, frameSp));
        return Task.CompletedTask;
    }

    public byte[] Vram { get; } = new byte[0x20000];

    public Task<byte[]> ReadVramAsync(int address, int length, CancellationToken cancellationToken = default) =>
        Task.FromResult(Vram[address..(address + length)]);

    public Task WriteVramAsync(int address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        data.Span.CopyTo(Vram.AsSpan(address));
        return Task.CompletedTask;
    }

    public Task<StopInfo> WaitForStopAsync(CancellationToken cancellationToken = default)
    {
        var at = Runs!(_installed);
        // a BRK stop: PC is past the BRK and its signature byte
        return Task.FromResult(Stop((ushort)(at + 2), 0x30));
    }

    public StopInfo Stop(ushort pc, byte p)
    {
        var frame = new byte[FrameLayout.C02.Size];
        frame[FrameLayout.C02.P] = p;
        frame[FrameLayout.C02.Pc] = (byte)pc;
        frame[FrameLayout.C02.Pc + 1] = (byte)(pc >> 8);
        frame.CopyTo(Memory, FrameLayout.Address(FrameSp, 0));
        return new StopInfo { Reason = (p & 0x10) != 0 ? StopReason.Brk : StopReason.Nmi, FrameSp = FrameSp, Frame = frame, LostBreakpoints = [] };
    }
}

[TestClass]
public class DebuggerTests
{
    [TestMethod]
    public async Task Unload_FromTheExitReturnsToBasic_ElseCarriesOn()
    {
        var target = new FakeTarget();
        var debugger = new RemoteDebugger(target, target.Stop(StubInfo.OldExitBrk + 2, 0x30));
        target.Memory[FrameLayout.Address(target.FrameSp, FrameLayout.C02.Size)] = 0x40;
        target.Memory[FrameLayout.Address(target.FrameSp, FrameLayout.C02.Size) + 1] = 0x09;
        var sp = target.FrameSp;
        await debugger.UnloadAsync();
        Assert.AreEqual((true, (byte)(sp + 2)), target.Unloads[^1], "back to BASIC, and the X16 says so");
        var frame = target.Memory.AsSpan(FrameLayout.Address((byte)(sp + 2), 0), FrameLayout.C02.Size).ToArray();
        Assert.AreEqual(0x0941, frame[FrameLayout.C02.Pc] | frame[FrameLayout.C02.Pc + 1] << 8);

        var stopped = new FakeTarget();
        var midway = new RemoteDebugger(stopped, stopped.Stop(0x0820, 0x00));
        await midway.UnloadAsync();
        Assert.AreEqual((false, stopped.FrameSp), stopped.Unloads[^1], "the program carries on where it is");
    }

    [TestMethod]
    public async Task AtExit_ContinueReturnsToTheCaller()
    {
        // the loader stops with JSR exit_brk: its return address is just above the frame
        var target = new FakeTarget();
        var debugger = new RemoteDebugger(target, target.Stop(StubInfo.OldExitBrk + 2, 0x30));
        Assert.IsTrue(debugger.AtExit);
        target.Memory[FrameLayout.Address(target.FrameSp, FrameLayout.C02.Size)] = 0x40;       // return to $0941 (JSR pushed $0940)
        target.Memory[FrameLayout.Address(target.FrameSp, FrameLayout.C02.Size) + 1] = 0x09;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => debugger.StepAsync(StepKind.Into));

        var sp = target.FrameSp;
        byte[] frame = [];
        target.Runs = _ =>
        {
            // what the stub resumes through
            frame = target.Memory.AsSpan(FrameLayout.Address(target.FrameSp, 0), FrameLayout.C02.Size).ToArray();
            return 0x1000;
        };
        await debugger.ContinueAsync();
        Assert.AreEqual((byte?)(sp + 2), target.Continues[^1], "the frame moves up over the return address");
        Assert.AreEqual(0x0941, frame[FrameLayout.C02.Pc] | frame[FrameLayout.C02.Pc + 1] << 8);
    }

    [TestMethod]
    public async Task Breakpoint_HitBacksUpThePc()
    {
        var target = new FakeTarget { Runs = _ => 0x0820 };
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0x00));
        debugger.AddBreakpoint(new BreakpointLocation(0x0820, 0));

        var stop = await debugger.ContinueAsync();

        Assert.AreEqual(StopKind.Breakpoint, stop.Kind);
        Assert.AreEqual((ushort)0x0820, debugger.State.Pc);
        Assert.AreEqual(0x20, target.Memory[FrameLayout.Address(target.FrameSp, FrameLayout.C02.Pc)], "the PC in the frame is moved back too");
    }

    [TestMethod]
    public async Task EndProgram_GoesBackToHowItWasBeforeTheProgram()
    {
        // idle: stopped on the handler's exit BRK, as after connecting
        var target = new FakeTarget { FrameSp = 0xe0 };
        var debugger = new RemoteDebugger(target, target.Stop(StubInfo.OldExitBrk + 2, 0x30));
        Assert.IsTrue(debugger.AtExit);
        Assert.IsFalse(debugger.CanEndProgram, "nothing running");

        // start a program, which stops part way, on a breakpoint
        debugger.AddBreakpoint(new BreakpointLocation(0x0820, 0));
        target.Runs = _ => 0x0820;
        var stop = await debugger.StartAsync(0x0810);
        Assert.AreEqual(StopKind.Breakpoint, stop.Kind);
        Assert.IsTrue(debugger.CanEndProgram);

        // end it: the frame goes back where it was, aimed at the exit BRK, with no breakpoints in
        target.Runs = installed =>
        {
            Assert.IsEmpty(installed, "no breakpoints while it runs to the exit BRK");
            Assert.AreEqual((byte)0xe0, target.FrameSp, "the stack as it was before the program");
            Assert.AreEqual(StubInfo.OldExitBrk & 0xff, target.Memory[FrameLayout.Address(0xe0, FrameLayout.C02.Pc)]);
            Assert.AreEqual(StubInfo.OldExitBrk >> 8, target.Memory[FrameLayout.Address(0xe0, FrameLayout.C02.Pc + 1)]);
            return StubInfo.OldExitBrk;
        };
        var ended = await debugger.EndProgramAsync();

        Assert.AreEqual(StopKind.Exited, ended.Kind);
        Assert.IsTrue(debugger.AtExit, "nothing part way through: the KERNAL is free for files");
        Assert.IsFalse(debugger.CanEndProgram);
    }

    [TestMethod]
    public async Task EndProgram_NeedsToKnowWhereItStarted()
    {
        // connected to an X16 already part way through a program another session started
        var target = new FakeTarget();
        var debugger = new RemoteDebugger(target, target.Stop(0x0820, 0x30));
        Assert.IsFalse(debugger.CanEndProgram);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => debugger.EndProgramAsync());
    }

    [TestMethod]
    public async Task Pause_BeforeRunning_IsSentWhenItRuns()
    {
        // eg Pause pressed while the program is still uploading: the stub would ignore it while stopped
        var target = new FakeTarget { Runs = _ => 0x0900 };
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0x00));

        await debugger.PauseAsync();
        Assert.AreEqual(0, target.Pauses, "not sent while stopped");

        await debugger.ContinueAsync();
        CollectionAssert.AreEqual(new[] { "continue", "pause" }, target.Sent);

        // and it's used up: the next run isn't paused
        await debugger.ContinueAsync();
        Assert.AreEqual(1, target.Pauses);
    }

    [TestMethod]
    public async Task Continue_FromABreakpoint_StepsOffItFirst()
    {
        var target = new FakeTarget();
        target.Memory[0x0820] = 0xea; // NOP
        var debugger = new RemoteDebugger(target, target.Stop(0x0820, 0x00));
        debugger.AddBreakpoint(new BreakpointLocation(0x0820, 0));
        debugger.AddBreakpoint(new BreakpointLocation(0x0830, 0));

        var runs = 0;
        target.Runs = installed => ++runs == 1 ? (ushort)0x0821 : (ushort)0x0830;
        var stop = await debugger.ContinueAsync();

        // first resume: only the step BRK, nothing under the PC; second: all the user's
        CollectionAssert.AreEqual(new[] { new BreakpointLocation(0x0821, 0) }, target.BreakpointSets[0].ToArray());
        CollectionAssert.AreEquivalent(new[] { new BreakpointLocation(0x0820, 0), new BreakpointLocation(0x0830, 0) }, target.BreakpointSets[1].ToArray());
        Assert.AreEqual(StopKind.Breakpoint, stop.Kind);
        Assert.AreEqual((ushort)0x0830, stop.Address);
    }

    [TestMethod]
    public async Task UnknownBrk_IsReportedAndThePcLeftAlone()
    {
        var target = new FakeTarget { Runs = _ => 0x0900 };
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0x00));

        var stop = await debugger.ContinueAsync();

        Assert.AreEqual(StopKind.BrkInstruction, stop.Kind);
        Assert.AreEqual((ushort)0x0900, stop.Address);
        Assert.AreEqual((ushort)0x0902, debugger.State.Pc);
    }

    [TestMethod]
    public async Task StepOver_Jsr_StopsAfterIt()
    {
        var target = new FakeTarget { Runs = _ => 0x0813 };
        target.Memory[0x0810] = 0x20; // JSR $0900
        target.Memory[0x0812] = 0x09;
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0x00));

        var stop = await debugger.StepAsync(StepKind.Over);

        CollectionAssert.AreEqual(new[] { new BreakpointLocation(0x0813, 0) }, target.BreakpointSets[0].ToArray());
        Assert.AreEqual(StopKind.Step, stop.Kind);
        Assert.AreEqual((ushort)0x0813, debugger.State.Pc);
    }

    [TestMethod]
    public async Task StepInto_JsrToRom_StepsOver()
    {
        var target = new FakeTarget { Runs = _ => 0x0813 };
        target.Memory[0x0810] = 0x20; // JSR $FFD2
        target.Memory[0x0811] = 0xd2;
        target.Memory[0x0812] = 0xff;
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0x00));

        await debugger.StepAsync(StepKind.Into);

        CollectionAssert.AreEqual(new[] { new BreakpointLocation(0x0813, 0) }, target.BreakpointSets[0].ToArray());
    }

    [TestMethod]
    public async Task Exit_IsRecognised()
    {
        var target = new FakeTarget { Runs = _ => StubInfo.OldExitBrk };
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0x00));

        var stop = await debugger.StartAsync(0x0900);

        Assert.AreEqual(StopKind.Exited, stop.Kind);
        // started two bytes lower, with the exit BRK - 1 as the return address under the frame
        Assert.AreEqual((byte?)0xde, target.Continues[0]);
        Assert.AreEqual(0x68, target.Memory[FrameLayout.Address(0xde, FrameLayout.C02.Size)]);
        Assert.AreEqual(0x03, target.Memory[FrameLayout.Address(0xde, FrameLayout.C02.Size + 1)]);
    }

    [TestMethod]
    public void Breakpoints_NotInRomOrIo()
    {
        var debugger = new RemoteDebugger(new FakeTarget(), new FakeTarget().Stop(0x0810, 0));
        Assert.ThrowsExactly<ArgumentException>(() => debugger.AddBreakpoint(new BreakpointLocation(0xc000, 0)));
        Assert.ThrowsExactly<ArgumentException>(() => debugger.AddBreakpoint(new BreakpointLocation(0x9f20, 0)));
        Assert.ThrowsExactly<ArgumentException>(() => debugger.AddBreakpoint(new BreakpointLocation(0x0350, 0)));
    }

    [TestMethod]
    public void Prg_SysAddress()
    {
        // 10 SYS2061
        byte[] basic = [0x0b, 0x08, 0x0a, 0x00, 0x9e, (byte)'2', (byte)'0', (byte)'6', (byte)'1', 0, 0, 0];
        Assert.AreEqual((ushort)2061, Prg.SysAddress(basic));
    }

    [TestMethod]
    public void Deploy_HandlerAddress()
    {
        // the block as built: bank, two 64 byte addresses, then the handler's address
        var loader = new byte[] { 1, 8 }.Concat("X16RCFG"u8.ToArray()).Concat(new byte[1 + Deploy.DialLength * 2 + 2]).ToArray();
        var handlerAt = 9 + 1 + Deploy.DialLength * 2;

        var chosen = Deploy.Configure(loader, 63, "mypc", 6464, handler: 0x1000);
        Assert.AreEqual(0x00, chosen[handlerAt]);
        Assert.AreEqual(0x10, chosen[handlerAt + 1]);

        var automatic = Deploy.Configure(chosen, 63, "mypc", 6464);
        Assert.AreEqual(0, automatic[handlerAt] | automatic[handlerAt + 1], "none given: the loader chooses");

        Assert.AreEqual((ushort)0x07e9, Deploy.ParseHandler("$07E9"));
        Assert.AreEqual((ushort)0x1000, Deploy.ParseHandler("0x1000"));
        Assert.AreEqual((ushort)4096, Deploy.ParseHandler("4096"));
        Assert.IsNull(Deploy.ParseHandler(""));
        Assert.IsNull(Deploy.ParseHandler("auto"));
        Assert.ThrowsExactly<ArgumentException>(() => Deploy.ParseHandler("$0080"), "zero page");
        Assert.ThrowsExactly<ArgumentException>(() => Deploy.ParseHandler("$9EF0"), "runs into I/O");
        Assert.ThrowsExactly<ArgumentException>(() => Deploy.ParseHandler("$A000"), "banked");
        Assert.ThrowsExactly<ArgumentException>(() => Deploy.ParseHandler("here"));
    }

    [TestMethod]
    public void Deploy_PatchesTheConfig()
    {
        var loader = new byte[] { 1, 8 }.Concat("X16RCFG"u8.ToArray()).Concat(new byte[1 + Deploy.DialLength * 2]).ToArray();
        var patched = Deploy.Configure(loader, 40, "192.168.1.5", 7000);

        Assert.AreEqual(40, patched[9]);
        Assert.AreEqual("192.168.1.5:7000", System.Text.Encoding.ASCII.GetString(patched, 10, 16));
        Assert.AreEqual(0, patched[26]);
        Assert.AreEqual(0, patched[10 + Deploy.DialLength], "no fallback");

        var withFallback = Deploy.Configure(loader, 40, "mypc", 7000, "192.168.1.5");
        Assert.AreEqual("mypc:7000", System.Text.Encoding.ASCII.GetString(withFallback, 10, 9));
        Assert.AreEqual("192.168.1.5:7000", System.Text.Encoding.ASCII.GetString(withFallback, 10 + Deploy.DialLength, 16));
    }

    [TestMethod]
    public void Deploy_RefusesAnOldLoader()
    {
        var loader = new byte[] { 1, 8 }.Concat("X16RCFG"u8.ToArray()).Concat(new byte[1 + Deploy.DialLength]).ToArray();
        Assert.ThrowsExactly<InvalidDataException>(() => Deploy.Configure(loader, 40, "mypc", 7000));
    }

    [TestMethod]
    public void Deploy_HostFileIsOneLine()
    {
        Assert.AreEqual("mypc.lan:6464\r\n", Deploy.HostFileText("mypc.lan", 6464));
        Assert.AreEqual("mypc:6464 192.168.1.5:6464\r\n", Deploy.HostFileText("mypc", 6464, "192.168.1.5"));
        Assert.ThrowsExactly<ArgumentException>(() => Deploy.HostFileText(new string('a', 60), 6464), "longer than the loader reads");
        Assert.ThrowsExactly<ArgumentException>(() => Deploy.HostFileText("my pc", 6464), "a space ends the line");
    }
}

[TestClass]
public class StubStackTests
{
    [TestMethod]
    public async Task Memory_AroundTheStubStack_IsRedirectedToTheSavedCopy()
    {
        var target = new FakeTarget();
        var stub = new StubInfo(1, 63, 64, 0xa700, 24);
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0), stub);

        // $00fe-$0101: two bytes stay in zero page, two go to the saved copy
        await debugger.WriteAsync(0x00fe, [1, 2, 3, 4]);

        Assert.AreEqual(1, target.Memory[0x00fe]);
        Assert.AreEqual(2, target.Memory[0x00ff]);
        Assert.AreEqual(0, target.Memory[0x0100], "the live stub stack isn't touched");
        Assert.AreEqual(3, target.Memory[0xa700]);
        Assert.AreEqual(4, target.Memory[0xa701]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, await debugger.ReadAsync(0x00fe, 4));

        // past the end of the stub's stack it's real memory again
        await debugger.WriteAsync(0x0117, [5, 6]);
        Assert.AreEqual(5, target.Memory[0xa717]);
        Assert.AreEqual(6, target.Memory[0x0118]);
    }
}

[TestClass]
public class IoTests
{
    [TestMethod]
    [DataRow(0x9f00, 1)]
    [DataRow(0x9eff, 2)]
    [DataRow(0x9ff0, 32)]
    public async Task Memory_InTheIoArea_IsRefused(int address, int length)
    {
        var target = new FakeTarget();
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => debugger.ReadAsync((ushort)address, length));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => debugger.WriteAsync((ushort)address, new byte[length]));
    }

    [TestMethod]
    public async Task Memory_EitherSideOfTheIoArea_IsFine()
    {
        var target = new FakeTarget();
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0));
        await debugger.ReadAsync(0x9ef0, 16);
        await debugger.ReadAsync(0xa000, 16);
    }
}
