namespace BitMagic.X16Remote;

public enum StopKind
{
    /// <summary>A user breakpoint.</summary>
    Breakpoint,
    /// <summary>A step finished.</summary>
    Step,
    /// <summary>A BRK the debugger didn't put there, eg running into zeroed memory.</summary>
    BrkInstruction,
    /// <summary>The NMI button.</summary>
    Nmi,
    /// <summary>The host asked for a pause.</summary>
    Pause,
    /// <summary>The program started with Run returned.</summary>
    Exited,
}

public sealed record StopEvent(StopKind Kind, ushort Address, StopInfo State, IReadOnlyList<BreakpointLocation> LostBreakpoints)
{
    public override string ToString() => Kind switch
    {
        StopKind.Breakpoint => $"Breakpoint at ${Address:X4}",
        StopKind.Step => $"Stepped to ${Address:X4}",
        StopKind.BrkInstruction => $"BRK at ${Address:X4}",
        StopKind.Nmi => $"NMI at ${Address:X4}",
        StopKind.Pause => $"Paused at ${Address:X4}",
        StopKind.Exited => "Program returned",
        _ => Kind.ToString(),
    };
}

public enum StepKind { Into, Over, Out }

/// <summary>
/// The debugger's side of things: the user's breakpoints, stepping with temporary BRKs and
/// making sense of each stop. The stub only does what it's told.
/// </summary>
public sealed class RemoteDebugger
{
    /// <summary>
    /// The BRK at the end of the stub's handler in fixed RAM, that Run gives the program as its return address.
    /// The loader puts the handler where the ROM leaves room ($0342 on R47 on, golden RAM on R46), and says where.
    /// </summary>
    public ushort ExitBrk => _stub?.ExitBrk ?? StubInfo.OldExitBrk;

    /// <summary>The first byte of the stub's handler: it runs from HandlerStart to ExitBrk.</summary>
    public ushort HandlerStart => _stub?.HandlerStart ?? StubInfo.OldHandlerStart;

    private readonly IX16Target _target;
    private readonly SortedSet<BreakpointLocation> _breakpoints = new(Comparer<BreakpointLocation>.Create((a, b) =>
        a.Address != b.Address ? a.Address.CompareTo(b.Address) : a.Bank.CompareTo(b.Bank)));
    private IReadOnlyList<BreakpointLocation> _installed = [];
    private HashSet<BreakpointLocation> _temporary = [];

    private readonly StubInfo? _stub;

    /// <param name="stub">From HELLO; without it $0100-$0117 isn't redirected (for tests).</param>
    public RemoteDebugger(IX16Target target, StopInfo initial, StubInfo? stub = null)
    {
        _target = target;
        State = initial;
        _stub = stub;
    }

    /// <summary>
    /// While stopped the stub's own stack is at $0100-$0117 and the program's bytes from there are
    /// in the stub bank, so accesses to that range go there instead.
    /// </summary>
    private IEnumerable<(byte Bank, ushort Address, int Offset, int Length)> Map(byte bank, ushort address, int length)
    {
        var offset = 0;
        while (offset < length)
        {
            var at = (ushort)(address + offset);
            var inStack = _stub != null && at >= 0x100 && at < 0x100 + _stub.StackSize;
            var run = 1;
            while (offset + run < length)
            {
                var next = (ushort)(at + run);
                var nextInStack = _stub != null && next >= 0x100 && next < 0x100 + _stub.StackSize;
                if (nextInStack != inStack)
                    break;
                run++;
            }
            yield return inStack
                ? (_stub!.Bank, (ushort)(_stub.SavedStack + at - 0x100), offset, run)
                : (bank, at, offset, run);
            offset += run;
        }
    }

    private async Task<byte[]> ReadMappedAsync(byte bank, ushort address, int length, CancellationToken cancellationToken)
    {
        var result = new byte[length];
        foreach (var piece in Map(bank, address, length))
            (await _target.ReadAsync(piece.Bank, piece.Address, piece.Length, cancellationToken)).CopyTo(result, piece.Offset);
        return result;
    }

    private async Task WriteMappedAsync(byte bank, ushort address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        foreach (var piece in Map(bank, address, data.Length))
            await _target.WriteAsync(piece.Bank, piece.Address, data.Slice(piece.Offset, piece.Length), cancellationToken);
    }

    public StopInfo State { get; private set; }

    /// <summary>The instructions of the X16's CPU.</summary>
    public Decoder Decoder => _stub?.Is65816 == true ? Decoder.C816 : Decoder.C02;

    /// <summary>The top of the stub's own stack, $0100-$0117, which it saves and puts back.</summary>
    public const int StubStackSize = 24;

    /// <summary>
    /// True when the program's stack has grown down into the stub's own stack area, so stopping
    /// there has trodden on it.
    /// </summary>
    public bool StackOverlapsStub => State.FrameSp < StubStackSize;
    public IReadOnlyCollection<BreakpointLocation> Breakpoints => _breakpoints;

    /// <summary>The RAM or ROM bank an address is read through, given the program's current banks.</summary>
    public byte BankFor(ushort address) => address switch
    {
        >= 0xa000 and < 0xc000 => State.RamBank,
        >= 0xc000 => State.RomBank,
        _ => 0,
    };

    public BreakpointLocation LocationFor(ushort address) => new(address, address is >= 0xa000 and < 0xc000 ? State.RamBank : (byte)0);

    /// <summary>Only RAM outside the I/O area can hold a BRK.</summary>
    public static bool CanPlace(ushort address) => address < 0x9f00 || address is >= 0xa000 and < 0xc000;

    public bool AddBreakpoint(BreakpointLocation location)
    {
        if (!CanPlace(location.Address))
            throw new ArgumentException($"${location.Address:X4} is ROM or I/O, it can't hold a breakpoint.");
        if (location.Address >= HandlerStart && location.Address <= ExitBrk)
            throw new ArgumentException($"${location.Address:X4} is the debugger's own handler.");
        return _breakpoints.Add(location);
    }

    public bool RemoveBreakpoint(BreakpointLocation location) => _breakpoints.Remove(location);

    public Task<byte[]> ReadAsync(ushort address, int length, CancellationToken cancellationToken = default)
    {
        CheckIo(address, length);
        return ReadMappedAsync(BankFor(address), address, length, cancellationToken);
    }

    public Task WriteAsync(ushort address, byte[] data, CancellationToken cancellationToken = default)
    {
        CheckIo(address, data.Length);
        return WriteMappedAsync(BankFor(address), address, data, cancellationToken);
    }

    /// <summary>The parts of the I/O area that may be read and written as memory, see <see cref="IoAccess"/>.</summary>
    public IoAccess Io { get; set; } = IoAccess.None;

    /// <summary>
    /// Reading the I/O area has side effects (VERA's data ports move on, the UART loses a byte), so it's left alone
    /// unless a range has been opted into. VRAM has its own commands.
    /// </summary>
    private void CheckIo(ushort address, int length)
    {
        if (Io.AllowsAll(address, length))
            return;
        var wifi = Enumerable.Range(address, length).Any(a => a is >= IoAccess.WifiStart and <= IoAccess.WifiEnd);
        throw new ArgumentException(wifi
            ? $"${address:X4}-${address + length - 1:X4} reaches the WiFi card at ${IoAccess.WifiStart:X4}-${IoAccess.WifiEnd:X4}, the debugger's link to the PC, so it's never read or written."
            : $"${address:X4}-${address + length - 1:X4} reaches the I/O area at $9F00-$9FFF, which isn't read or written as memory unless it's in ioAccess (now {Io}). Use VRAM access for VERA.");
    }

    public Task<byte[]> ReadVramAsync(int address, int length, CancellationToken cancellationToken = default) =>
        _target.ReadVramAsync(address, length, cancellationToken);

    public Task WriteVramAsync(int address, byte[] data, CancellationToken cancellationToken = default) =>
        _target.WriteVramAsync(address, data, cancellationToken);

    /// <summary>Changes a register by writing its slot in the stub's frame.</summary>
    public async Task SetRegisterAsync(string register, ushort value, CancellationToken cancellationToken = default)
    {
        var frame = (byte[])State.Frame.Clone();
        var layout = State.Layout;
        var name = register.ToUpperInvariant();
        if (name is "B" or "D" or "DB" && !State.Has816Registers)
            throw new ArgumentException($"There's no {name} here: it needs a 65816 with ROM R47 or later.");

        void Set(int offset, bool word)
        {
            frame[offset] = (byte)value;
            if (word)
                frame[offset + 1] = (byte)(value >> 8);
        }

        switch (name)
        {
            case "A": Set(layout.A, State.Widths.WideA); break;
            case "B": Set(layout.B, false); break;
            case "X": Set(layout.X, State.Widths.WideX); break;
            case "Y": Set(layout.Y, State.Widths.WideX); break;
            case "D": Set(layout.D, true); break;
            case "DB": Set(layout.DataBank, false); break;
            case "P": Set(layout.P, false); break;
            case "PC": Set(layout.Pc, true); break;
            case "RAMBANK": Set(FrameLayout.RamBank, false); break;
            case "ROMBANK": Set(layout.RomBank, false); break;
            default: throw new ArgumentException($"Unknown register '{register}'. A, X, Y, P, PC, RAMBANK or ROMBANK, and B, D or DB on a 65816.");
        }
        // 8 bit index registers have no top half on a 65816
        if (layout.Native && (frame[layout.P] & 0x10) != 0)
            frame[layout.X + 1] = frame[layout.Y + 1] = 0;
        await WriteFrameAsync(frame, cancellationToken);
    }

    private async Task WriteFrameAsync(byte[] frame, CancellationToken cancellationToken)
    {
        var at = (ushort)FrameLayout.Address(State.FrameSp, 0);
        if (State.Native)
        {
            await WriteMappedAsync(0, at, frame.AsMemory(0, 1), cancellationToken);
            await WriteMappedAsync(0, State.NativeAt, frame.AsMemory(1), cancellationToken);
        }
        else
            await WriteMappedAsync(0, at, frame, cancellationToken);
        State = State with { Frame = frame };
    }

    /// <summary>
    /// True when stopped on the handler's exit BRK: just connected (the loader ends there) or a program has
    /// returned. Nothing is part way through, so the KERNAL is free, eg for files.
    /// </summary>
    public bool AtExit => State.Reason == StopReason.Brk && State.Pc == ExitBrk + 2;

    // the frame on the exit BRK from before the program started, see StartAsync
    private StopInfo? _idle;

    /// <summary>Whether a program started here is part way through and can be ended with <see cref="EndProgramAsync"/>.</summary>
    public bool CanEndProgram => !AtExit && _idle != null;

    /// <summary>
    /// Ends a program part way through, as if it had returned: the stack goes back to how it was before the
    /// program started, and the X16 runs into the handler's exit BRK, which stops it with nothing part way
    /// through (so the KERNAL is free, eg for files). What the program changed (memory, VERA, vectors) stays.
    /// Only for a program started by this debugger, which knows how things were before it.
    /// </summary>
    public async Task<StopEvent> EndProgramAsync(CancellationToken cancellationToken = default)
    {
        if (AtExit)
            return new StopEvent(StopKind.Exited, ExitBrk, State, []);
        if (_idle is not { } idle)
            throw new InvalidOperationException("The program wasn't started by this debugger, so there's nothing to go back to. Reset the X16 and run DEBUG.PRG again.");

        var frame = (byte[])idle.Frame.Clone();
        SetPc(frame, idle.Layout, ExitBrk);
        frame[idle.Layout.P] &= unchecked((byte)~0x08); // no decimal
        await WriteMappedAsync(0, (ushort)FrameLayout.Address(idle.FrameSp, 0), frame, cancellationToken);
        State = idle with { Reason = State.Reason, Frame = frame, LostBreakpoints = [] };

        // no breakpoints: the only BRK it meets is the handler's own
        return await ResumeAsync([], [], cancellationToken, idle.FrameSp);
    }

    private static void SetPc(byte[] frame, FrameLayout layout, ushort pc)
    {
        frame[layout.Pc] = (byte)pc;
        frame[layout.Pc + 1] = (byte)(pc >> 8);
    }

    public async Task<StopEvent> ContinueAsync(CancellationToken cancellationToken = default)
    {
        // on the exit BRK there's nothing after it to run: return to whatever called, as the code that
        // got here (the loader's JSR, or a program's RTS back into it) would have
        if (AtExit)
            return await ReturnFromExitAsync(cancellationToken);

        // sitting on a breakpoint: step off it first, with no BRK under the PC
        if (_breakpoints.Contains(LocationFor(State.Pc)))
        {
            var stepped = await StepAsync(StepKind.Into, includeUserBreakpoints: false, cancellationToken);
            if (stepped.Kind != StopKind.Step)
                return stepped;
        }

        return await ResumeAsync([], null, cancellationToken);
    }

    public Task<StopEvent> StepAsync(StepKind kind, CancellationToken cancellationToken = default) => AtExit
        ? throw new InvalidOperationException("Stopped where a program finishes, with nothing to step: continue returns to whatever called (BASIC, from the loader).")
        : StepAsync(kind, includeUserBreakpoints: true, cancellationToken);

    private async Task<StopEvent> StepAsync(StepKind kind, bool includeUserBreakpoints, CancellationToken cancellationToken)
    {
        var startSp = State.Sp;
        var (targets, deeperIsRecursion) = await StepTargetsAsync(kind, cancellationToken);

        while (true)
        {
            var stop = await ResumeAsync(targets, includeUserBreakpoints ? null : [], cancellationToken);

            // stepping over/out of a recursive call: the same address deeper in the stack doesn't count
            // (unless it changed stacks: a 65816 program can have one outside page 1)
            var sameStack = State.Sp < 0x200 == startSp < 0x200;
            if (stop.Kind == StopKind.Step && deeperIsRecursion && sameStack && State.Sp < startSp)
                continue;

            return stop;
        }
    }

    private async Task<(IReadOnlyList<ushort> Targets, bool DeeperIsRecursion)> StepTargetsAsync(StepKind kind, CancellationToken cancellationToken)
    {
        var pc = State.Pc;
        var returnAddress = await ReturnAddressAsync(cancellationToken);

        if (kind == StepKind.Out || !CanPlace(pc))
            return ([returnAddress], true);

        // not past the end of what can be read: an instruction never runs into the I/O area
        var bytes = new byte[Decoder.MaxLength];
        var readable = Math.Min(Decoder.MaxLength, (pc < 0x9f00 ? 0x9f00 : 0xc000) - pc);
        (await ReadAsync(pc, readable, cancellationToken)).CopyTo(bytes, 0);
        var length = Decoder[bytes[0]].LengthWith(State.Widths);

        // what NextAddresses might need: the top of the stack and an indirect jump's pointer
        var known = new Dictionary<ushort, byte>();
        var stack = await ReadMappedAsync(0, State.StackAddress(1), 4, cancellationToken);
        for (var i = 0; i < 4; i++)
            known[State.StackAddress(1 + i)] = stack[i];
        if (Decoder.Pointer(bytes, State.X) is { } pointer)
        {
            var target = await ReadAsync(pointer, 2, cancellationToken);
            known[pointer] = target[0];
            known[(ushort)(pointer + 1)] = target[1];
        }
        ushort ReadWord(ushort a) => (ushort)(known.GetValueOrDefault(a) | (known.GetValueOrDefault((ushort)(a + 1)) << 8));

        var next = Decoder.NextAddresses(pc, bytes, State.Widths, State.X, State.StackAddress, ReadWord);
        if (next.Stops)
            return ([(ushort)(pc + length)], false);

        if (next.CallTarget is { } call && (kind == StepKind.Over || !CanPlace(call)))
            return ([(ushort)(pc + length)], true);

        var placeable = next.Addresses.Where(CanPlace).ToList();
        if (placeable.Count == 0)
            return ([returnAddress], true); // a jump into ROM: catch it coming back
        return (placeable, false);
    }

    private async Task<ushort> ReturnAddressAsync(CancellationToken cancellationToken)
    {
        var bytes = await ReadMappedAsync(0, State.StackAddress(1), 2, cancellationToken);
        return (ushort)((bytes[0] | (bytes[1] << 8)) + 1);
    }

    /// <summary>
    /// Plants <paramref name="temporary"/> plus the user's breakpoints (or <paramref name="userOverride"/>),
    /// never one under the PC, resumes and waits for the next stop.
    /// </summary>
    private async Task<StopEvent> ResumeAsync(IReadOnlyList<ushort> temporary, IReadOnlyList<BreakpointLocation>? userOverride, CancellationToken cancellationToken, byte? frameSp = null)
    {
        var pc = LocationFor(State.Pc);
        _temporary = temporary.Select(LocationFor).ToHashSet();
        var all = (userOverride ?? _breakpoints.ToList()).Concat(_temporary).Distinct().Where(b => b != pc || frameSp != null).ToList();
        if (all.Count > 64)
            throw new InvalidOperationException("More than 64 breakpoints.");

        await _target.SetBreakpointsAsync(all, cancellationToken);
        _installed = all;
        await _target.ContinueAsync(frameSp, cancellationToken);
        _resumed = true;
        // a pause asked for before the X16 was running (eg while the program uploaded) is sent now
        if (_pauseRequested)
            await _target.PauseAsync(cancellationToken);
        return await WaitForStopAsync(cancellationToken);
    }

    private volatile bool _resumed;
    private volatile bool _pauseRequested;

    public async Task<StopEvent> WaitForStopAsync(CancellationToken cancellationToken = default)
    {
        var stop = await _target.WaitForStopAsync(cancellationToken);
        _resumed = false;
        _pauseRequested = false;
        State = stop;

        var lost = stop.LostBreakpoints.Where(i => i < _installed.Count).Select(i => _installed[i]).ToList();
        foreach (var location in lost)
            _breakpoints.Remove(location);

        StopEvent result;
        if (stop.Reason == StopReason.Brk)
        {
            var at = (ushort)(stop.Pc - 2);
            var location = LocationFor(at);
            if (at == ExitBrk)
                result = new StopEvent(StopKind.Exited, at, stop, lost);
            else if (_installed.Contains(location))
            {
                // one of ours: back up so the original instruction runs next
                await SetRegisterAsync("PC", at, cancellationToken);
                result = new StopEvent(_breakpoints.Contains(location) ? StopKind.Breakpoint : StopKind.Step, at, State, lost);
            }
            else
                result = new StopEvent(StopKind.BrkInstruction, at, stop, lost);
        }
        else
            result = new StopEvent(stop.Reason == StopReason.Nmi ? StopKind.Nmi : StopKind.Pause, stop.Pc, stop, lost);

        _installed = [];
        _temporary = [];
        return result;
    }

    /// <summary>
    /// Asks a running program to stop; the pending Continue or step returns the stop. Before the X16 is running
    /// (eg while a program is uploading) the pause is held and sent when it starts, as the stub ignores a pause
    /// while it's stopped.
    /// </summary>
    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        _pauseRequested = true;
        return _resumed ? _target.PauseAsync(cancellationToken) : Task.CompletedTask;
    }

    /// <summary>
    /// Loads a PRG and starts it with a return address that stops in the debugger, so a program that
    /// returns reports <see cref="StopKind.Exited"/>. A BASIC SYS line at $0801 gives the entry point.
    /// </summary>
    public async Task<StopEvent> RunAsync(byte[] prg, CancellationToken cancellationToken = default)
    {
        var (load, data, entry) = Prg.Parse(prg);
        var end = load + data.Length;
        if (end > 0x9f00)
            throw new ArgumentException($"The PRG runs to ${end:X4}, past the I/O area at $9F00.");
        if (load <= ExitBrk && end > HandlerStart)
            throw new ArgumentException($"The PRG (${load:X4}-${end - 1:X4}) overlaps the debugger's handler at ${HandlerStart:X4}-${ExitBrk:X4}.");

        await WriteMappedAsync(0, load, data, cancellationToken);
        return await StartAsync(entry, cancellationToken);
    }

    /// <summary>
    /// From the exit BRK, an RTS: the return address is just above the frame. The frame moves up over it,
    /// with the PC set to the address plus one.
    /// </summary>
    private async Task<StopEvent> ReturnFromExitAsync(CancellationToken cancellationToken)
    {
        var newSp = await PopReturnFromExitAsync(cancellationToken);
        return await ResumeAsync([], null, cancellationToken, newSp);
    }

    /// <summary>Moves the frame off the exit BRK as an RTS would, returning the new frame SP.</summary>
    private async Task<byte> PopReturnFromExitAsync(CancellationToken cancellationToken)
    {
        var above = await ReadMappedAsync(0, (ushort)FrameLayout.Address(State.FrameSp, State.Layout.Size), 2, cancellationToken);
        var target = (ushort)((above[0] | above[1] << 8) + 1);
        var newSp = (byte)(State.FrameSp + 2);
        var frame = (byte[])State.Frame.Clone();
        SetPc(frame, State.Layout, target);
        await WriteMappedAsync(0, (ushort)FrameLayout.Address(newSp, 0), frame, cancellationToken);
        State = State with { FrameSp = newSp, Frame = frame, LostBreakpoints = [] };
        return newSp;
    }

    /// <summary>
    /// Takes the debugger off the X16: the vectors go back, and it carries on without it. From the exit BRK
    /// (nothing part way through) that's back to BASIC, saying so; otherwise the stopped program carries on
    /// from where it is, with no breakpoints. The connection is finished with afterwards.
    /// </summary>
    public async Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        var atExit = AtExit;
        var frameSp = atExit ? await PopReturnFromExitAsync(cancellationToken) : State.FrameSp;
        await _target.UnloadAsync(atExit, frameSp, cancellationToken);
    }

    /// <summary>Starts code at <paramref name="entry"/> as a subroutine that returns into the debugger.</summary>
    public async Task<StopEvent> StartAsync(ushort entry, CancellationToken cancellationToken = default)
    {
        // how things were with nothing running, for ending the program early (EndProgramAsync)
        if (AtExit)
            _idle = State with { Frame = (byte[])State.Frame.Clone() };
        // the stub reports a program that has returned as in emulation mode, whichever it was in
        if (State.Native)
            throw new InvalidOperationException("The X16 is stopped in native mode, part way through a program. End that program first.");

        // move the frame down two bytes and put the return address under it. The stub runs on its
        // own stack at $0100-$0117, so this doesn't touch it.
        var newSp = (byte)(State.FrameSp - 2);
        var frame = (byte[])State.Frame.Clone();
        SetPc(frame, State.Layout, entry);
        frame[State.Layout.P] &= unchecked((byte)~0x18); // no decimal, no B
        var returnAddress = (ushort)(ExitBrk - 1); // RTS adds one
        var stack = frame.Concat(new[] { (byte)(returnAddress & 0xff), (byte)(returnAddress >> 8) }).ToArray();
        await WriteMappedAsync(0, (ushort)FrameLayout.Address(newSp, 0), stack, cancellationToken);
        State = State with { FrameSp = newSp, Frame = frame, LostBreakpoints = [] };

        return await ResumeAsync([], null, cancellationToken, newSp);
    }
}
