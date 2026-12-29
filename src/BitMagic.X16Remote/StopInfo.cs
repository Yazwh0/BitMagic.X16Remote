namespace BitMagic.X16Remote;

public enum StopReason
{
    /// <summary>The NMI button.</summary>
    Nmi,
    /// <summary>A BRK instruction: a breakpoint, a step, or one in the program.</summary>
    Brk,
    /// <summary>The host asked for a pause (UART interrupt).</summary>
    Pause,
}

/// <summary>
/// Where each register is in what the stub sends when it stops: the KERNAL's interrupt frame, which depends on the CPU
/// and ROM. From emulation mode that's what's on the stack at $0101 + frame SP. In native mode it's the program's RAM
/// bank from there, then the KERNAL's native frame, which is wherever the program's stack is.
/// </summary>
/// <param name="B">Where the 65816's own registers are, or 0 when the frame hasn't got them.</param>
public sealed record FrameLayout(int Size, int Y, int X, int RomBank, int A, int P, int Pc, int B = 0, int D = 0, int DataBank = 0, bool Native = false)
{
    public const int RamBank = 0;

    /// <summary>A 65C02, or a 65816 with ROM R46 or older.</summary>
    public static readonly FrameLayout C02 = new(12, Y: 1, X: 2, RomBank: 7, A: 8, P: 9, Pc: 10);
    /// <summary>A 65816 with R47 or later, in emulation mode.</summary>
    public static readonly FrameLayout C816 = new(16, Y: 1, X: 2, RomBank: 7, A: 11, P: 13, Pc: 14, B: 12, D: 9, DataBank: 8);
    /// <summary>The same in native mode, where A, X and Y are two bytes.</summary>
    public static readonly FrameLayout C816Native = new(21, Y: 1, X: 3, RomBank: 11, A: 15, P: 17, Pc: 18, B: 16, D: 13, DataBank: 12, Native: true);

    public static int Address(byte frameSp, int offset) => 0x0101 + frameSp + offset;
}

public sealed record StopInfo
{
    public required StopReason Reason { get; init; }
    public required byte FrameSp { get; init; }
    public required byte[] Frame { get; init; }
    public FrameLayout Layout { get; init; } = FrameLayout.C02;
    /// <summary>Where the KERNAL's native frame is, in native mode.</summary>
    public ushort NativeAt { get; init; }
    /// <summary>Indexes into the breakpoint list sent with SetBreakpoints whose BRK the program overwrote.</summary>
    public required IReadOnlyList<int> LostBreakpoints { get; init; }

    /// <summary>Whether the frame has the 65816's own registers (B, D and the data bank).</summary>
    public bool Has816Registers => Layout.D != 0;
    public bool Native => Layout.Native;
    /// <summary>Which registers are 16 bit. In emulation mode, and on a 65C02, none are.</summary>
    public Widths Widths => Native ? new Widths((P & 0x20) == 0, (P & 0x10) == 0) : default;

    /// <summary>A as the program sees it: 16 bit if that's how wide it is, else the low byte (see <see cref="B"/>).</summary>
    public ushort A => Widths.WideA ? Word(Layout.A) : Frame[Layout.A];
    public ushort X => Widths.WideX ? Word(Layout.X) : Frame[Layout.X];
    public ushort Y => Widths.WideX ? Word(Layout.Y) : Frame[Layout.Y];
    /// <summary>The top half of A.</summary>
    public byte B => Has816Registers ? Frame[Layout.B] : (byte)0;
    public ushort D => Has816Registers ? Word(Layout.D) : (ushort)0;
    public byte DataBank => Has816Registers ? Frame[Layout.DataBank] : (byte)0;
    public byte P => Frame[Layout.P];
    public byte RamBank => Frame[FrameLayout.RamBank];
    public byte RomBank => Frame[Layout.RomBank];
    public ushort Pc => Word(Layout.Pc);
    /// <summary>The program's stack pointer, as it was before the interrupt.</summary>
    public ushort Sp => Native ? (ushort)(NativeAt + Layout.Size - 2) : (ushort)(0x100 + (byte)(FrameSp + Layout.Size));

    private ushort Word(int offset) => (ushort)(Frame[offset] | (Frame[offset + 1] << 8));

    /// <summary>The address of a byte on the program's stack, 1 for the last one pushed.</summary>
    public ushort StackAddress(int offset) => Native ? (ushort)(Sp + offset) : (ushort)(0x100 + (byte)(Sp + offset));

    public static StopInfo Parse(byte[] payload)
    {
        // bit 0: the NMI button. Bits 1 and 2: the 65816's frame, or its native one. Bit 3: a BRK in native mode.
        var layout = payload.Length == 0 ? FrameLayout.C02 : (payload[0] & 0x06) switch
        {
            0 => FrameLayout.C02,
            2 => FrameLayout.C816,
            4 => FrameLayout.C816Native,
            _ => throw new InvalidDataException($"STOPPED has a kind this version doesn't know, ${payload[0]:X2}."),
        };
        var addressSize = layout.Native ? 2 : 0;
        var lostAt = 3 + addressSize + layout.Size;
        if (payload.Length < lostAt)
            throw new InvalidDataException($"STOPPED is {payload.Length} bytes, expected at least {lostAt}.");

        // the native frame's address is after the RAM bank
        var frame = layout.Native ? [payload[3], .. payload[6..lostAt]] : payload[3..lostAt];

        StopReason reason;
        if ((payload[0] & 0x01) != 0)
            reason = StopReason.Nmi;
        else if (layout.Native ? (payload[0] & 0x08) != 0 : (frame[layout.P] & 0x10) != 0)
            reason = StopReason.Brk;
        else
            reason = StopReason.Pause;

        return new StopInfo
        {
            Reason = reason,
            FrameSp = payload[1],
            Frame = frame,
            Layout = layout,
            NativeAt = layout.Native ? (ushort)(payload[4] | (payload[5] << 8)) : (ushort)0,
            LostBreakpoints = payload.Skip(lostAt).Take(payload[2]).Select(i => (int)i).ToArray(),
        };
    }

    public string AText => Text(A, Widths.WideA);
    public string XText => Text(X, Widths.WideX);
    public string YText => Text(Y, Widths.WideX);
    private static string Text(ushort value, bool wide) => wide ? $"${value:X4}" : $"${value:X2}";

    public override string ToString()
    {
        var sp = Native ? $"${Sp:X4}" : $"${(byte)Sp:X2}";
        var extra = Has816Registers ? $" B=${B:X2} D=${D:X4} DB=${DataBank:X2} {(Native ? "native" : "emulation")}" : "";
        return $"PC=${Pc:X4} A={AText} X={XText} Y={YText} SP={sp} P=${P:X2} [{FlagsText}] RAM={RamBank} ROM={RomBank}{extra}";
    }

    public string FlagsText => Flags(P, Native);

    /// <summary>In native mode bits 5 and 4 say whether A and the index registers are 8 bit.</summary>
    public static string Flags(byte p, bool native = false)
    {
        var names = native ? "NVMXDIZC" : "NV-BDIZC";
        return new string(names.Select((c, i) => (p & (0x80 >> i)) != 0 ? c : '.').ToArray());
    }
}
