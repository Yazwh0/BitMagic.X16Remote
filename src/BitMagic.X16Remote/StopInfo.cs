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
/// Where the stub keeps the program's state while stopped: the stack frame at $0101 + frame SP.
/// Bank, Y, X, A (junk), P' , IRQ_RET (2), ROM bank, A, P, PC (2).
/// </summary>
public static class Frame
{
    public const int Size = 12;
    public const int RamBank = 0;
    public const int Y = 1;
    public const int X = 2;
    public const int RomBank = 7;
    public const int A = 8;
    public const int P = 9;
    public const int PcLow = 10;
    public const int PcHigh = 11;

    public static int Address(byte frameSp, int offset) => 0x0101 + frameSp + offset;
}

public sealed class StopInfo
{
    public required StopReason Reason { get; init; }
    public required byte FrameSp { get; init; }
    public required byte[] Frame { get; init; }
    /// <summary>Indexes into the breakpoint list sent with SetBreakpoints whose BRK the program overwrote.</summary>
    public required IReadOnlyList<int> LostBreakpoints { get; init; }

    public byte A => Frame[X16Remote.Frame.A];
    public byte X => Frame[X16Remote.Frame.X];
    public byte Y => Frame[X16Remote.Frame.Y];
    public byte P => Frame[X16Remote.Frame.P];
    public byte RamBank => Frame[X16Remote.Frame.RamBank];
    public byte RomBank => Frame[X16Remote.Frame.RomBank];
    public ushort Pc => (ushort)(Frame[X16Remote.Frame.PcLow] | (Frame[X16Remote.Frame.PcHigh] << 8));
    /// <summary>The program's stack pointer, as it was before the interrupt.</summary>
    public byte Sp => (byte)(FrameSp + X16Remote.Frame.Size);

    public static StopInfo Parse(byte[] payload)
    {
        if (payload.Length < 3 + X16Remote.Frame.Size)
            throw new InvalidDataException($"STOPPED is {payload.Length} bytes, expected at least {3 + X16Remote.Frame.Size}.");

        var frame = payload[3..(3 + X16Remote.Frame.Size)];
        var lostCount = payload[2];
        var lost = payload.Skip(3 + X16Remote.Frame.Size).Take(lostCount).Select(i => (int)i).ToArray();

        StopReason reason;
        if (payload[0] == 1)
            reason = StopReason.Nmi;
        else if ((frame[X16Remote.Frame.P] & 0x10) != 0)
            reason = StopReason.Brk;
        else
            reason = StopReason.Pause;

        return new StopInfo { Reason = reason, FrameSp = payload[1], Frame = frame, LostBreakpoints = lost };
    }

    public override string ToString() =>
        $"PC=${Pc:X4} A=${A:X2} X=${X:X2} Y=${Y:X2} SP=${Sp:X2} P=${P:X2} [{Flags(P)}] RAM={RamBank} ROM={RomBank}";

    public static string Flags(byte p)
    {
        const string names = "NV-BDIZC";
        return new string(names.Select((c, i) => (p & (0x80 >> i)) != 0 ? c : '.').ToArray());
    }
}
