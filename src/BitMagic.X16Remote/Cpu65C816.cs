namespace BitMagic.X16Remote;

/// <summary>
/// The WDC 65816 instruction set. Immediates are one or two bytes depending on the M and X flags, so anything that
/// needs a length has to say how wide the registers are.
/// </summary>
public static class Cpu65C816
{
    private const AddressMode imp = AddressMode.Implied, acc = AddressMode.Accumulator, imm = AddressMode.Immediate,
        imA = AddressMode.ImmediateA, imX = AddressMode.ImmediateX,
        dp = AddressMode.ZeroPage, dpx = AddressMode.ZeroPageX, dpy = AddressMode.ZeroPageY, izp = AddressMode.ZeroPageIndirect,
        izx = AddressMode.ZeroPageIndirectX, izy = AddressMode.ZeroPageIndirectY, izl = AddressMode.ZeroPageIndirectLong,
        ily = AddressMode.ZeroPageIndirectLongY, sr = AddressMode.StackRelative, siy = AddressMode.StackRelativeIndirectY,
        abs = AddressMode.Absolute, abx = AddressMode.AbsoluteX, aby = AddressMode.AbsoluteY, ind = AddressMode.Indirect,
        iax = AddressMode.AbsoluteIndirectX, inl = AddressMode.IndirectLong, lng = AddressMode.Long, lnx = AddressMode.LongX,
        rel = AddressMode.Relative, rll = AddressMode.RelativeLong, blk = AddressMode.BlockMove;

    public static readonly Opcode[] Opcodes =
    [
        // $00
        new("BRK", imp), new("ORA", izx), new("COP", imm), new("ORA", sr), new("TSB", dp), new("ORA", dp), new("ASL", dp), new("ORA", izl),
        new("PHP", imp), new("ORA", imA), new("ASL", acc), new("PHD", imp), new("TSB", abs), new("ORA", abs), new("ASL", abs), new("ORA", lng),
        // $10
        new("BPL", rel), new("ORA", izy), new("ORA", izp), new("ORA", siy), new("TRB", dp), new("ORA", dpx), new("ASL", dpx), new("ORA", ily),
        new("CLC", imp), new("ORA", aby), new("INC", acc), new("TCS", imp), new("TRB", abs), new("ORA", abx), new("ASL", abx), new("ORA", lnx),
        // $20
        new("JSR", abs), new("AND", izx), new("JSL", lng), new("AND", sr), new("BIT", dp), new("AND", dp), new("ROL", dp), new("AND", izl),
        new("PLP", imp), new("AND", imA), new("ROL", acc), new("PLD", imp), new("BIT", abs), new("AND", abs), new("ROL", abs), new("AND", lng),
        // $30
        new("BMI", rel), new("AND", izy), new("AND", izp), new("AND", siy), new("BIT", dpx), new("AND", dpx), new("ROL", dpx), new("AND", ily),
        new("SEC", imp), new("AND", aby), new("DEC", acc), new("TSC", imp), new("BIT", abx), new("AND", abx), new("ROL", abx), new("AND", lnx),
        // $40
        new("RTI", imp), new("EOR", izx), new("WDM", imm), new("EOR", sr), new("MVP", blk), new("EOR", dp), new("LSR", dp), new("EOR", izl),
        new("PHA", imp), new("EOR", imA), new("LSR", acc), new("PHK", imp), new("JMP", abs), new("EOR", abs), new("LSR", abs), new("EOR", lng),
        // $50
        new("BVC", rel), new("EOR", izy), new("EOR", izp), new("EOR", siy), new("MVN", blk), new("EOR", dpx), new("LSR", dpx), new("EOR", ily),
        new("CLI", imp), new("EOR", aby), new("PHY", imp), new("TCD", imp), new("JMP", lng), new("EOR", abx), new("LSR", abx), new("EOR", lnx),
        // $60
        new("RTS", imp), new("ADC", izx), new("PER", rll), new("ADC", sr), new("STZ", dp), new("ADC", dp), new("ROR", dp), new("ADC", izl),
        new("PLA", imp), new("ADC", imA), new("ROR", acc), new("RTL", imp), new("JMP", ind), new("ADC", abs), new("ROR", abs), new("ADC", lng),
        // $70
        new("BVS", rel), new("ADC", izy), new("ADC", izp), new("ADC", siy), new("STZ", dpx), new("ADC", dpx), new("ROR", dpx), new("ADC", ily),
        new("SEI", imp), new("ADC", aby), new("PLY", imp), new("TDC", imp), new("JMP", iax), new("ADC", abx), new("ROR", abx), new("ADC", lnx),
        // $80
        new("BRA", rel), new("STA", izx), new("BRL", rll), new("STA", sr), new("STY", dp), new("STA", dp), new("STX", dp), new("STA", izl),
        new("DEY", imp), new("BIT", imA), new("TXA", imp), new("PHB", imp), new("STY", abs), new("STA", abs), new("STX", abs), new("STA", lng),
        // $90
        new("BCC", rel), new("STA", izy), new("STA", izp), new("STA", siy), new("STY", dpx), new("STA", dpx), new("STX", dpy), new("STA", ily),
        new("TYA", imp), new("STA", aby), new("TXS", imp), new("TXY", imp), new("STZ", abs), new("STA", abx), new("STZ", abx), new("STA", lnx),
        // $A0
        new("LDY", imX), new("LDA", izx), new("LDX", imX), new("LDA", sr), new("LDY", dp), new("LDA", dp), new("LDX", dp), new("LDA", izl),
        new("TAY", imp), new("LDA", imA), new("TAX", imp), new("PLB", imp), new("LDY", abs), new("LDA", abs), new("LDX", abs), new("LDA", lng),
        // $B0
        new("BCS", rel), new("LDA", izy), new("LDA", izp), new("LDA", siy), new("LDY", dpx), new("LDA", dpx), new("LDX", dpy), new("LDA", ily),
        new("CLV", imp), new("LDA", aby), new("TSX", imp), new("TYX", imp), new("LDY", abx), new("LDA", abx), new("LDX", aby), new("LDA", lnx),
        // $C0
        new("CPY", imX), new("CMP", izx), new("REP", imm), new("CMP", sr), new("CPY", dp), new("CMP", dp), new("DEC", dp), new("CMP", izl),
        new("INY", imp), new("CMP", imA), new("DEX", imp), new("WAI", imp), new("CPY", abs), new("CMP", abs), new("DEC", abs), new("CMP", lng),
        // $D0
        new("BNE", rel), new("CMP", izy), new("CMP", izp), new("CMP", siy), new("PEI", izp), new("CMP", dpx), new("DEC", dpx), new("CMP", ily),
        new("CLD", imp), new("CMP", aby), new("PHX", imp), new("STP", imp), new("JMP", inl), new("CMP", abx), new("DEC", abx), new("CMP", lnx),
        // $E0
        new("CPX", imX), new("SBC", izx), new("SEP", imm), new("SBC", sr), new("CPX", dp), new("SBC", dp), new("INC", dp), new("SBC", izl),
        new("INX", imp), new("SBC", imA), new("NOP", imp), new("XBA", imp), new("CPX", abs), new("SBC", abs), new("INC", abs), new("SBC", lng),
        // $F0
        new("BEQ", rel), new("SBC", izy), new("SBC", izp), new("SBC", siy), new("PEA", abs), new("SBC", dpx), new("INC", dpx), new("SBC", ily),
        new("SED", imp), new("SBC", aby), new("PLX", imp), new("XCE", imp), new("JSR", iax), new("SBC", abx), new("INC", abx), new("SBC", lnx),
    ];
}
