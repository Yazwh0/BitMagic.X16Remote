using BitMagic.X16Remote;

namespace BitMagic.X16Remote.Tests;

[TestClass]
public class Cpu65816Tests
{
    private static readonly Widths Wide = new(true, true);

    private static StepTargets Next(byte[] bytes, Widths widths = default, ushort x = 0, ushort sp = 0x01f0, Dictionary<ushort, ushort>? words = null) =>
        Decoder.C816.NextAddresses(0x0810, bytes, widths, x, i => (ushort)(sp + i),
            a => words?.TryGetValue(a, out var w) == true ? w : throw new AssertFailedException($"read {a:X4}"));

    [TestMethod]
    [DataRow(0xa9, 2, 3)] // lda #
    [DataRow(0xa2, 2, 3)] // ldx #
    [DataRow(0xc2, 2, 2)] // rep #, always 8 bit
    [DataRow(0xaf, 4, 4)] // lda long
    [DataRow(0x22, 4, 4)] // jsl
    [DataRow(0x54, 3, 3)] // mvn
    [DataRow(0xf4, 3, 3)] // pea
    [DataRow(0x07, 2, 2)] // ora [dp], RMB0 on a 65C02
    public void Lengths(int opcode, int narrow, int wide)
    {
        Assert.AreEqual(narrow, Decoder.C816[(byte)opcode].LengthWith(default));
        Assert.AreEqual(wide, Decoder.C816[(byte)opcode].LengthWith(Wide));
    }

    [TestMethod]
    public void OnlyTheRightImmediatesWiden()
    {
        Assert.AreEqual(2, Decoder.C816[0xa9].LengthWith(new Widths(false, true)));
        Assert.AreEqual(2, Decoder.C816[0xa2].LengthWith(new Widths(true, false)));
    }

    [TestMethod]
    [DataRow("LDA #$1234", new byte[] { 0xa9, 0x34, 0x12 })]
    [DataRow("LDA $123456", new byte[] { 0xaf, 0x56, 0x34, 0x12 })]
    [DataRow("LDA ($03,S),Y", new byte[] { 0xb3, 0x03 })]
    [DataRow("MVN $01,$02", new byte[] { 0x54, 0x02, 0x01 })]
    [DataRow("BRL $0913", new byte[] { 0x82, 0x00, 0x01 })]
    [DataRow("JMP [$1000]", new byte[] { 0xdc, 0x00, 0x10 })]
    public void Disassemble(string expected, byte[] bytes) => Assert.AreEqual(expected, Decoder.C816.Disassemble(0x0810, bytes, Wide));

    [TestMethod]
    public void NextAddresses()
    {
        CollectionAssert.AreEqual(new ushort[] { 0x0813 }, Next([0xa9, 0, 0], Wide).Addresses.ToArray(), "lda # 16 bit");
        CollectionAssert.AreEqual(new ushort[] { 0x0812 }, Next([0xa9, 0], default).Addresses.ToArray(), "lda # 8 bit");
        // BBS2 on a 65C02, with two places to go
        CollectionAssert.AreEqual(new ushort[] { 0x0814 }, Next([0xaf, 0x20, 0xf0, 0x00]).Addresses.ToArray(), "lda long");
        CollectionAssert.AreEqual(new ushort[] { 0x0913 }, Next([0x82, 0x00, 0x01]).Addresses.ToArray(), "brl");
        CollectionAssert.AreEqual(new ushort[] { 0x0901 }, Next([0x6b], words: new() { [0x01f1] = 0x0900 }).Addresses.ToArray(), "rtl");
        CollectionAssert.AreEqual(new ushort[] { 0x0900 }, Next([0x40], words: new() { [0x01f2] = 0x0900 }).Addresses.ToArray(), "rti");
        CollectionAssert.AreEqual(new ushort[] { 0x0900 }, Next([0xdc, 0x00, 0x10], words: new() { [0x1000] = 0x0900 }).Addresses.ToArray(), "jmp [abs]");
        Assert.AreEqual((ushort)0x3456, Next([0x22, 0x56, 0x34, 0x12]).CallTarget, "jsl, whose bank the X16 ignores");
        Assert.AreEqual((ushort)0x0900, Next([0xfc, 0x00, 0x10], Wide, x: 0x0104, words: new() { [0x1104] = 0x0900 }).CallTarget, "jsr (abs,x)");
    }

    // stub payloads: kind, frame SP, lost count, registers, lost
    private static readonly byte[] Emulation =
        [0x02, 0xe0, 0x01, /* bank, Y, X, A, P' */ 5, 0x22, 0x11, 0xaa, 0x04, 0x9a, 0x03, /* rom, DB, D, A, B, P, PC */ 4, 7, 0x00, 0x30, 0x34, 0x12, 0x31, 0x22, 0x08, /* lost */ 9];

    private static byte[] Native(byte kind, byte p) =>
        [kind, 0xe0, 0x00, 5, 0x00, 0x30, /* Y, X, A, P' */ 0x21, 0x43, 0x65, 0x87, 0, 0, 0x04, 0x9a, 0x03, 0, /* rom, DB, D, A, P, PC, bank */ 4, 7, 0x00, 0x30, 0x34, 0x12, p, 0x22, 0x08, 0];

    [TestMethod]
    public void Stopped_InEmulationMode()
    {
        var stop = StopInfo.Parse(Emulation);
        Assert.AreEqual(StopReason.Brk, stop.Reason);
        Assert.AreEqual("PC=$0822 A=$34 X=$11 Y=$22 SP=$F0 P=$31 [..-B...C] RAM=5 ROM=4 B=$12 D=$3000 DB=$07 emulation", stop.ToString());
        CollectionAssert.AreEqual(new[] { 9 }, stop.LostBreakpoints.ToArray());
    }

    [TestMethod]
    public void Stopped_InNativeMode()
    {
        var stop = StopInfo.Parse(Native(0x0c, 0x01));
        Assert.AreEqual(StopReason.Brk, stop.Reason);
        Assert.AreEqual("PC=$0822 A=$1234 X=$8765 Y=$4321 SP=$3013 P=$01 [.......C] RAM=5 ROM=4 B=$12 D=$3000 DB=$07 native", stop.ToString());

        // P's bit 4 is how wide X is, not a BRK
        stop = StopInfo.Parse(Native(0x04, 0x30));
        Assert.AreEqual(StopReason.Pause, stop.Reason);
        Assert.AreEqual(0x34, stop.A);
        Assert.AreEqual(0x65, stop.X);
        Assert.AreEqual(StopReason.Nmi, StopInfo.Parse(Native(0x05, 0x30)).Reason);
    }

    private static readonly StubInfo Stub = new(1, 63, 64, 0xb000, 24, Is65816: true);

    [TestMethod]
    public async Task NativeBreakpoint_BacksUpThePcInTheNativeFrame()
    {
        var target = new FakeTarget();
        var state = StopInfo.Parse(Native(0x0c, 0x00));
        var debugger = new RemoteDebugger(target, state, Stub);

        await debugger.SetRegisterAsync("PC", 0x0820);
        Assert.AreEqual(0x20, target.Memory[0x3000 + 17], "in the frame at $3000");
        await debugger.SetRegisterAsync("A", 0xbeef);
        Assert.AreEqual(0xef, target.Memory[0x3000 + 14]);
        Assert.AreEqual(0xbe, target.Memory[0x3000 + 15]);
        await debugger.SetRegisterAsync("RAMBANK", 9);
        Assert.AreEqual(9, target.Memory[0x01e1], "the RAM bank is still in page 1");
        Assert.AreEqual(0xbeef, debugger.State.A);

        await debugger.SetRegisterAsync("P", 0x30);
        Assert.AreEqual(0x00, target.Memory[0x3000 + 1], "8 bit index registers lose the top half");
        Assert.AreEqual(0x00, target.Memory[0x3000 + 3]);
    }

    [TestMethod]
    public async Task Step_PastALongInstruction()
    {
        var target = new FakeTarget();
        target.Runs = _ => 0x0824;
        new byte[] { 0xaf, 0x00, 0x10, 0x00 }.CopyTo(target.Memory, 0x0820); // lda $001000
        var debugger = new RemoteDebugger(target, target.Stop(0x0820, 0x20), Stub);
        await debugger.StepAsync(StepKind.Into);
        CollectionAssert.AreEqual(new[] { new BreakpointLocation(0x0824, 0) }, target.BreakpointSets[^1].ToArray());
    }

    [TestMethod]
    public async Task Run_WithTheLongerFrame()
    {
        // stopped on the exit BRK, as the loader does
        var target = new FakeTarget();
        var payload = (byte[])Emulation.Clone();
        payload[2] = 0;
        payload[3 + 14] = (byte)(Stub.ExitBrk + 2);
        payload[3 + 15] = (byte)((Stub.ExitBrk + 2) >> 8);
        var debugger = new RemoteDebugger(target, StopInfo.Parse(payload[..^1]), Stub);
        Assert.IsTrue(debugger.AtExit);

        target.Runs = _ => throw new OperationCanceledException();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => debugger.StartAsync(0x0810));
        Assert.AreEqual((byte)0xde, target.Continues[^1], "two bytes lower");
        var frame = target.Memory.AsSpan(0x01df, 18).ToArray();
        Assert.AreEqual(0x0810, frame[14] | frame[15] << 8, "the PC");
        Assert.AreEqual(Stub.ExitBrk - 1, frame[16] | frame[17] << 8, "and where it returns to, above the frame");
        Assert.AreEqual(0x039a, frame[5] | frame[6] << 8, "the KERNAL's way back is left alone");
    }

    [TestMethod]
    public async Task B_NeedsA65816Frame()
    {
        var target = new FakeTarget();
        var debugger = new RemoteDebugger(target, target.Stop(0x0820, 0), Stub);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => debugger.SetRegisterAsync("B", 1));
    }
}
