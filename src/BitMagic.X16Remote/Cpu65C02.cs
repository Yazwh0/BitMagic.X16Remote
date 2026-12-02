namespace BitMagic.X16Remote;

public enum AddressMode
{
    Implied, Accumulator, Immediate, ZeroPage, ZeroPageX, ZeroPageY, ZeroPageIndirect,
    ZeroPageIndirectX, ZeroPageIndirectY, Absolute, AbsoluteX, AbsoluteY, Indirect,
    AbsoluteIndirectX, Relative, ZeroPageRelative,
}

public readonly record struct Opcode(string Mnemonic, AddressMode Mode)
{
    public int Length => Mode switch
    {
        AddressMode.Implied or AddressMode.Accumulator => Mnemonic == "BRK" ? 2 : 1,
        AddressMode.Absolute or AddressMode.AbsoluteX or AddressMode.AbsoluteY or AddressMode.Indirect
            or AddressMode.AbsoluteIndirectX or AddressMode.ZeroPageRelative => 3,
        _ => 2,
    };
}

/// <summary>Where execution can go after one instruction, for planting step BRKs.</summary>
public sealed record StepTargets(IReadOnlyList<ushort> Addresses, ushort? CallTarget = null, bool Stops = false);

/// <summary>The WDC 65C02 instruction set, as on the X16.</summary>
public static class Cpu65C02
{
    private const AddressMode imp = AddressMode.Implied, acc = AddressMode.Accumulator, imm = AddressMode.Immediate,
        zp = AddressMode.ZeroPage, zpx = AddressMode.ZeroPageX, zpy = AddressMode.ZeroPageY, izp = AddressMode.ZeroPageIndirect,
        izx = AddressMode.ZeroPageIndirectX, izy = AddressMode.ZeroPageIndirectY, abs = AddressMode.Absolute,
        abx = AddressMode.AbsoluteX, aby = AddressMode.AbsoluteY, ind = AddressMode.Indirect, iax = AddressMode.AbsoluteIndirectX,
        rel = AddressMode.Relative, zpr = AddressMode.ZeroPageRelative;

    public static readonly Opcode[] Opcodes =
    [
        // $00
        new("BRK", imp), new("ORA", izx), new("NOP", imm), new("NOP", imp), new("TSB", zp), new("ORA", zp), new("ASL", zp), new("RMB0", zp),
        new("PHP", imp), new("ORA", imm), new("ASL", acc), new("NOP", imp), new("TSB", abs), new("ORA", abs), new("ASL", abs), new("BBR0", zpr),
        // $10
        new("BPL", rel), new("ORA", izy), new("ORA", izp), new("NOP", imp), new("TRB", zp), new("ORA", zpx), new("ASL", zpx), new("RMB1", zp),
        new("CLC", imp), new("ORA", aby), new("INC", acc), new("NOP", imp), new("TRB", abs), new("ORA", abx), new("ASL", abx), new("BBR1", zpr),
        // $20
        new("JSR", abs), new("AND", izx), new("NOP", imm), new("NOP", imp), new("BIT", zp), new("AND", zp), new("ROL", zp), new("RMB2", zp),
        new("PLP", imp), new("AND", imm), new("ROL", acc), new("NOP", imp), new("BIT", abs), new("AND", abs), new("ROL", abs), new("BBR2", zpr),
        // $30
        new("BMI", rel), new("AND", izy), new("AND", izp), new("NOP", imp), new("BIT", zpx), new("AND", zpx), new("ROL", zpx), new("RMB3", zp),
        new("SEC", imp), new("AND", aby), new("DEC", acc), new("NOP", imp), new("BIT", abx), new("AND", abx), new("ROL", abx), new("BBR3", zpr),
        // $40
        new("RTI", imp), new("EOR", izx), new("NOP", imm), new("NOP", imp), new("NOP", zp), new("EOR", zp), new("LSR", zp), new("RMB4", zp),
        new("PHA", imp), new("EOR", imm), new("LSR", acc), new("NOP", imp), new("JMP", abs), new("EOR", abs), new("LSR", abs), new("BBR4", zpr),
        // $50
        new("BVC", rel), new("EOR", izy), new("EOR", izp), new("NOP", imp), new("NOP", zpx), new("EOR", zpx), new("LSR", zpx), new("RMB5", zp),
        new("CLI", imp), new("EOR", aby), new("PHY", imp), new("NOP", imp), new("NOP", abs), new("EOR", abx), new("LSR", abx), new("BBR5", zpr),
        // $60
        new("RTS", imp), new("ADC", izx), new("NOP", imm), new("NOP", imp), new("STZ", zp), new("ADC", zp), new("ROR", zp), new("RMB6", zp),
        new("PLA", imp), new("ADC", imm), new("ROR", acc), new("NOP", imp), new("JMP", ind), new("ADC", abs), new("ROR", abs), new("BBR6", zpr),
        // $70
        new("BVS", rel), new("ADC", izy), new("ADC", izp), new("NOP", imp), new("STZ", zpx), new("ADC", zpx), new("ROR", zpx), new("RMB7", zp),
        new("SEI", imp), new("ADC", aby), new("PLY", imp), new("NOP", imp), new("JMP", iax), new("ADC", abx), new("ROR", abx), new("BBR7", zpr),
        // $80
        new("BRA", rel), new("STA", izx), new("NOP", imm), new("NOP", imp), new("STY", zp), new("STA", zp), new("STX", zp), new("SMB0", zp),
        new("DEY", imp), new("BIT", imm), new("TXA", imp), new("NOP", imp), new("STY", abs), new("STA", abs), new("STX", abs), new("BBS0", zpr),
        // $90
        new("BCC", rel), new("STA", izy), new("STA", izp), new("NOP", imp), new("STY", zpx), new("STA", zpx), new("STX", zpy), new("SMB1", zp),
        new("TYA", imp), new("STA", aby), new("TXS", imp), new("NOP", imp), new("STZ", abs), new("STA", abx), new("STZ", abx), new("BBS1", zpr),
        // $A0
        new("LDY", imm), new("LDA", izx), new("LDX", imm), new("NOP", imp), new("LDY", zp), new("LDA", zp), new("LDX", zp), new("SMB2", zp),
        new("TAY", imp), new("LDA", imm), new("TAX", imp), new("NOP", imp), new("LDY", abs), new("LDA", abs), new("LDX", abs), new("BBS2", zpr),
        // $B0
        new("BCS", rel), new("LDA", izy), new("LDA", izp), new("NOP", imp), new("LDY", zpx), new("LDA", zpx), new("LDX", zpy), new("SMB3", zp),
        new("CLV", imp), new("LDA", aby), new("TSX", imp), new("NOP", imp), new("LDY", abx), new("LDA", abx), new("LDX", aby), new("BBS3", zpr),
        // $C0
        new("CPY", imm), new("CMP", izx), new("NOP", imm), new("NOP", imp), new("CPY", zp), new("CMP", zp), new("DEC", zp), new("SMB4", zp),
        new("INY", imp), new("CMP", imm), new("DEX", imp), new("WAI", imp), new("CPY", abs), new("CMP", abs), new("DEC", abs), new("BBS4", zpr),
        // $D0
        new("BNE", rel), new("CMP", izy), new("CMP", izp), new("NOP", imp), new("NOP", zpx), new("CMP", zpx), new("DEC", zpx), new("SMB5", zp),
        new("CLD", imp), new("CMP", aby), new("PHX", imp), new("STP", imp), new("NOP", abs), new("CMP", abx), new("DEC", abx), new("BBS5", zpr),
        // $E0
        new("CPX", imm), new("SBC", izx), new("NOP", imm), new("NOP", imp), new("CPX", zp), new("SBC", zp), new("INC", zp), new("SMB6", zp),
        new("INX", imp), new("SBC", imm), new("NOP", imp), new("NOP", imp), new("CPX", abs), new("SBC", abs), new("INC", abs), new("BBS6", zpr),
        // $F0
        new("BEQ", rel), new("SBC", izy), new("SBC", izp), new("NOP", imp), new("NOP", zpx), new("SBC", zpx), new("INC", zpx), new("SMB7", zp),
        new("SED", imp), new("SBC", aby), new("PLX", imp), new("NOP", imp), new("NOP", abs), new("SBC", abx), new("INC", abx), new("BBS7", zpr),
    ];

    /// <summary>One instruction as text. <paramref name="bytes"/> starts at the opcode and needs its full length.</summary>
    public static string Disassemble(ushort pc, ReadOnlySpan<byte> bytes)
    {
        var op = Opcodes[bytes[0]];
        var b1 = op.Length > 1 ? bytes[1] : 0;
        var word = op.Length > 2 ? b1 | (bytes[2] << 8) : 0;
        var operand = op.Mode switch
        {
            AddressMode.Implied => op.Mnemonic == "BRK" ? $"${b1:X2}" : "",
            AddressMode.Accumulator => "A",
            AddressMode.Immediate => $"#${b1:X2}",
            AddressMode.ZeroPage => $"${b1:X2}",
            AddressMode.ZeroPageX => $"${b1:X2},X",
            AddressMode.ZeroPageY => $"${b1:X2},Y",
            AddressMode.ZeroPageIndirect => $"(${b1:X2})",
            AddressMode.ZeroPageIndirectX => $"(${b1:X2},X)",
            AddressMode.ZeroPageIndirectY => $"(${b1:X2}),Y",
            AddressMode.Absolute => $"${word:X4}",
            AddressMode.AbsoluteX => $"${word:X4},X",
            AddressMode.AbsoluteY => $"${word:X4},Y",
            AddressMode.Indirect => $"(${word:X4})",
            AddressMode.AbsoluteIndirectX => $"(${word:X4},X)",
            AddressMode.Relative => $"${Branch(pc, 2, (sbyte)b1):X4}",
            AddressMode.ZeroPageRelative => $"${b1:X2},${Branch(pc, 3, (sbyte)bytes[2]):X4}",
            _ => "?",
        };
        return operand.Length == 0 ? op.Mnemonic : $"{op.Mnemonic} {operand}";
    }

    private static ushort Branch(ushort pc, int length, sbyte offset) => (ushort)(pc + length + offset);

    /// <summary>
    /// Where the instruction at <paramref name="pc"/> can go next. <paramref name="readWord"/> reads
    /// a little endian word from the program's memory (for indirect jumps and the stack).
    /// </summary>
    public static StepTargets NextAddresses(ushort pc, ReadOnlySpan<byte> bytes, byte x, byte sp, Func<ushort, ushort> readWord)
    {
        var op = Opcodes[bytes[0]];
        var next = (ushort)(pc + op.Length);
        var word = op.Length > 2 ? (ushort)(bytes[1] | (bytes[2] << 8)) : (ushort)0;

        switch (op.Mnemonic)
        {
            case "BRK":
            case "STP":
                return new StepTargets([], Stops: true);
            case "JSR":
                return new StepTargets([word], CallTarget: word);
            case "RTS":
                return new StepTargets([(ushort)(readWord((ushort)(0x100 + (byte)(sp + 1))) + 1)]);
            case "RTI":
                return new StepTargets([readWord((ushort)(0x100 + (byte)(sp + 2)))]);
            case "JMP":
                return op.Mode switch
                {
                    AddressMode.Absolute => new StepTargets([word]),
                    AddressMode.Indirect => new StepTargets([readWord(word)]),
                    _ => new StepTargets([readWord((ushort)(word + x))]),
                };
            case "BRA":
                return new StepTargets([Branch(pc, 2, (sbyte)bytes[1])]);
        }

        if (op.Mode == AddressMode.Relative)
            return new StepTargets(Distinct(next, Branch(pc, 2, (sbyte)bytes[1])));
        if (op.Mode == AddressMode.ZeroPageRelative)
            return new StepTargets(Distinct(next, Branch(pc, 3, (sbyte)bytes[2])));

        return new StepTargets([next]);
    }

    private static ushort[] Distinct(ushort a, ushort b) => a == b ? [a] : [a, b];
}
