namespace BitMagic.X16Remote.Tests;

[TestClass]
public class CpuTests
{
    private static ushort NoMemory(ushort _) => throw new AssertFailedException("shouldn't read memory");

    [TestMethod]
    [DataRow(0xea, 1)]  // NOP
    [DataRow(0xa9, 2)]  // LDA #
    [DataRow(0xad, 3)]  // LDA abs
    [DataRow(0x00, 2)]  // BRK takes a signature byte
    [DataRow(0x0f, 3)]  // BBR0
    [DataRow(0x7c, 3)]  // JMP (abs,X)
    [DataRow(0xb2, 2)]  // LDA (zp)
    [DataRow(0x5c, 3)]  // NOP abs
    [DataRow(0xcb, 1)]  // WAI
    public void Lengths(int opcode, int length) => Assert.AreEqual(length, Cpu65C02.Opcodes[opcode].Length);

    [TestMethod]
    public void Disassemble_Branch() => Assert.AreEqual("BNE $080A", Cpu65C02.Disassemble(0x0810, [0xd0, 0xf8]));

    [TestMethod]
    public void Disassemble_Bbr() => Assert.AreEqual("BBR3 $12,$0815", Cpu65C02.Disassemble(0x0810, [0x3f, 0x12, 0x02]));

    [TestMethod]
    public void Next_Normal() =>
        CollectionAssert.AreEqual(new ushort[] { 0x0813 }, Cpu65C02.NextAddresses(0x0810, [0xad, 0x00, 0x04], 0, 0xff, NoMemory).Addresses.ToArray());

    [TestMethod]
    public void Next_BranchBothWays() =>
        CollectionAssert.AreEqual(new ushort[] { 0x0812, 0x080a }, Cpu65C02.NextAddresses(0x0810, [0xd0, 0xf8], 0, 0xff, NoMemory).Addresses.ToArray());

    [TestMethod]
    public void Next_BranchToNextInstructionOnce() =>
        CollectionAssert.AreEqual(new ushort[] { 0x0812 }, Cpu65C02.NextAddresses(0x0810, [0xf0, 0x00], 0, 0xff, NoMemory).Addresses.ToArray());

    [TestMethod]
    public void Next_Bra() =>
        CollectionAssert.AreEqual(new ushort[] { 0x0820 }, Cpu65C02.NextAddresses(0x0810, [0x80, 0x0e], 0, 0xff, NoMemory).Addresses.ToArray());

    [TestMethod]
    public void Next_Bbs() =>
        CollectionAssert.AreEqual(new ushort[] { 0x0813, 0x0803 }, Cpu65C02.NextAddresses(0x0810, [0xbf, 0x20, 0xf0], 0, 0xff, NoMemory).Addresses.ToArray());

    [TestMethod]
    public void Next_Jsr()
    {
        var next = Cpu65C02.NextAddresses(0x0810, [0x20, 0x00, 0x09], 0, 0xff, NoMemory);
        CollectionAssert.AreEqual(new ushort[] { 0x0900 }, next.Addresses.ToArray());
        Assert.AreEqual((ushort)0x0900, next.CallTarget);
    }

    [TestMethod]
    public void Next_RtsUsesTheStack()
    {
        // SP $f0: return address $0855 at $01f1, RTS goes to $0856
        var next = Cpu65C02.NextAddresses(0x0900, [0x60], 0, 0xf0, a => a == 0x01f1 ? (ushort)0x0855 : throw new AssertFailedException($"read {a:X4}"));
        CollectionAssert.AreEqual(new ushort[] { 0x0856 }, next.Addresses.ToArray());
    }

    [TestMethod]
    public void Next_RtiSkipsP()
    {
        var next = Cpu65C02.NextAddresses(0x0900, [0x40], 0, 0xf0, a => a == 0x01f2 ? (ushort)0x0855 : throw new AssertFailedException($"read {a:X4}"));
        CollectionAssert.AreEqual(new ushort[] { 0x0855 }, next.Addresses.ToArray());
    }

    [TestMethod]
    public void Next_JmpIndirectX()
    {
        var next = Cpu65C02.NextAddresses(0x0810, [0x7c, 0x00, 0x10], 4, 0xff, a => a == 0x1004 ? (ushort)0x2000 : throw new AssertFailedException($"read {a:X4}"));
        CollectionAssert.AreEqual(new ushort[] { 0x2000 }, next.Addresses.ToArray());
    }

    [TestMethod]
    public void Next_StpStops() => Assert.IsTrue(Cpu65C02.NextAddresses(0x0810, [0xdb], 0, 0xff, NoMemory).Stops);
}
