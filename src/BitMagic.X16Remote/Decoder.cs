namespace BitMagic.X16Remote;

/// <summary>Disassembles and works out steps, for the CPU whose opcodes it's given.</summary>
public sealed class Decoder
{
    /// <summary>The longest instruction on any of them.</summary>
    public const int MaxLength = 4;

    public static readonly Decoder C02 = new(Cpu65C02.Opcodes);
    public static readonly Decoder C816 = new(Cpu65C816.Opcodes);

    private readonly Opcode[] _opcodes;

    private Decoder(Opcode[] opcodes) => _opcodes = opcodes;

    public Opcode this[byte opcode] => _opcodes[opcode];

    /// <summary>One instruction as text. <paramref name="bytes"/> starts at the opcode and needs its full length.</summary>
    public string Disassemble(ushort pc, ReadOnlySpan<byte> bytes, Widths widths)
    {
        var op = _opcodes[bytes[0]];
        var length = op.LengthWith(widths);
        var b1 = length > 1 ? bytes[1] : 0;
        var word = length > 2 ? b1 | (bytes[2] << 8) : 0;
        var bank = length > 3 ? bytes[3] : 0;
        var operand = op.Mode switch
        {
            AddressMode.Implied => op.Mnemonic == "BRK" ? $"${b1:X2}" : "",
            AddressMode.Accumulator => "A",
            AddressMode.Immediate => $"#${b1:X2}",
            AddressMode.ImmediateA or AddressMode.ImmediateX => length > 2 ? $"#${word:X4}" : $"#${b1:X2}",
            AddressMode.ZeroPage => $"${b1:X2}",
            AddressMode.ZeroPageX => $"${b1:X2},X",
            AddressMode.ZeroPageY => $"${b1:X2},Y",
            AddressMode.ZeroPageIndirect => $"(${b1:X2})",
            AddressMode.ZeroPageIndirectX => $"(${b1:X2},X)",
            AddressMode.ZeroPageIndirectY => $"(${b1:X2}),Y",
            AddressMode.ZeroPageIndirectLong => $"[${b1:X2}]",
            AddressMode.ZeroPageIndirectLongY => $"[${b1:X2}],Y",
            AddressMode.StackRelative => $"${b1:X2},S",
            AddressMode.StackRelativeIndirectY => $"(${b1:X2},S),Y",
            AddressMode.Absolute => $"${word:X4}",
            AddressMode.AbsoluteX => $"${word:X4},X",
            AddressMode.AbsoluteY => $"${word:X4},Y",
            AddressMode.Indirect => $"(${word:X4})",
            AddressMode.AbsoluteIndirectX => $"(${word:X4},X)",
            AddressMode.IndirectLong => $"[${word:X4}]",
            AddressMode.Long => $"${bank:X2}{word:X4}",
            AddressMode.LongX => $"${bank:X2}{word:X4},X",
            AddressMode.Relative => $"${Branch(pc, 2, (sbyte)b1):X4}",
            AddressMode.RelativeLong => $"${Branch(pc, 3, (short)word):X4}",
            AddressMode.ZeroPageRelative => $"${b1:X2},${Branch(pc, 3, (sbyte)bytes[2]):X4}",
            AddressMode.BlockMove => $"${bytes[2]:X2},${b1:X2}", // source, destination: the other way round in memory
            _ => "?",
        };
        return operand.Length == 0 ? op.Mnemonic : $"{op.Mnemonic} {operand}";
    }

    private static ushort Branch(ushort pc, int length, int offset) => (ushort)(pc + length + offset);

    /// <summary>Where an indirect jump or call reads its target from, or null when the instruction isn't one.</summary>
    public ushort? Pointer(ReadOnlySpan<byte> bytes, ushort x) => _opcodes[bytes[0]].Mode switch
    {
        AddressMode.Indirect or AddressMode.IndirectLong => (ushort)(bytes[1] | (bytes[2] << 8)),
        AddressMode.AbsoluteIndirectX => (ushort)((bytes[1] | (bytes[2] << 8)) + x),
        _ => null,
    };

    /// <summary>
    /// Where the instruction at <paramref name="pc"/> can go next. <paramref name="stack"/> is the address of a byte
    /// on the stack (1 for the last one pushed), and <paramref name="readWord"/> reads a little endian word from the
    /// program's memory. The X16 ignores the 65816's banks, so these do too.
    /// </summary>
    public StepTargets NextAddresses(ushort pc, ReadOnlySpan<byte> bytes, Widths widths, ushort x, Func<int, ushort> stack, Func<ushort, ushort> readWord)
    {
        var op = _opcodes[bytes[0]];
        var length = op.LengthWith(widths);
        var next = (ushort)(pc + length);
        var word = length > 2 ? (ushort)(bytes[1] | (bytes[2] << 8)) : (ushort)0;
        var pointer = Pointer(bytes, x);

        switch (op.Mnemonic)
        {
            case "BRK":
            case "STP":
                return new StepTargets([], Stops: true);
            case "JSR":
            case "JSL":
                var call = pointer is { } p ? readWord(p) : word;
                return new StepTargets([call], CallTarget: call);
            case "RTS":
            case "RTL":
                return new StepTargets([(ushort)(readWord(stack(1)) + 1)]);
            case "RTI":
                return new StepTargets([readWord(stack(2))]);
            case "JMP":
                return new StepTargets([pointer is { } j ? readWord(j) : word]);
            case "BRA":
                return new StepTargets([Branch(pc, 2, (sbyte)bytes[1])]);
            case "BRL":
                return new StepTargets([Branch(pc, 3, (short)word)]);
        }

        if (op.Mode == AddressMode.Relative)
            return new StepTargets(Distinct(next, Branch(pc, 2, (sbyte)bytes[1])));
        if (op.Mode == AddressMode.ZeroPageRelative)
            return new StepTargets(Distinct(next, Branch(pc, 3, (sbyte)bytes[2])));

        return new StepTargets([next]);
    }

    private static ushort[] Distinct(ushort a, ushort b) => a == b ? [a] : [a, b];
}
