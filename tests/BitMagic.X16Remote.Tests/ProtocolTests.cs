namespace BitMagic.X16Remote.Tests;

[TestClass]
public class ProtocolTests
{
    [TestMethod]
    public void Encode_SumsCommandAndPayload()
    {
        var data = PacketCodec.Encode(Command.Read, [1, 0x00, 0x08, 16]);
        CollectionAssert.AreEqual(new byte[] { 0xa5, 4, 0x03, 1, 0x00, 0x08, 16, 0x03 + 1 + 0x08 + 16 }, data);
    }

    [TestMethod]
    public void Decoder_RoundTripsAcrossSplitReads()
    {
        var data = PacketCodec.Encode(Command.Data, Enumerable.Range(0, 255).Select(i => (byte)i).ToArray());
        var decoder = new PacketDecoder();

        var packets = decoder.Feed(data.AsSpan(0, 100)).ToList();
        Assert.IsEmpty(packets);
        packets = decoder.Feed(data.AsSpan(100)).ToList();

        Assert.HasCount(1, packets);
        Assert.AreEqual(Command.Data, packets[0].Command);
        CollectionAssert.AreEqual(data[3..^1], packets[0].Payload);
    }

    [TestMethod]
    public void Decoder_SkipsModemTextAndBadPackets()
    {
        var good = PacketCodec.Encode(Command.Ack, []);
        var bad = PacketCodec.Encode(Command.Data, [1, 2, 3]);
        bad[^1]++;
        var data = "\r\nNO CARRIER\r\n"u8.ToArray().Concat(bad).Concat(good).ToArray();

        var decoder = new PacketDecoder();
        var packets = decoder.Feed(data).ToList();

        Assert.HasCount(1, packets);
        Assert.AreEqual(Command.Ack, packets[0].Command);
        Assert.AreEqual(1, decoder.BadPackets);
    }

    [TestMethod]
    public void StopInfo_ReadsTheFrame()
    {
        // kind, frame sp, lost count, frame (bank, Y, X, A', P', IRQ_RET, rom bank, A, P, PC), lost list
        byte[] payload = [0, 0xe0, 1, 5, 0x22, 0x11, 0x99, 0x04, 0xc3, 0x03, 4, 0x33, 0x30, 0x12, 0x08, 7];
        var stop = StopInfo.Parse(payload);

        Assert.AreEqual(StopReason.Brk, stop.Reason);
        Assert.AreEqual(0x0812, stop.Pc);
        Assert.AreEqual(0x33, stop.A);
        Assert.AreEqual(0x11, stop.X);
        Assert.AreEqual(0x22, stop.Y);
        Assert.AreEqual(5, stop.RamBank);
        Assert.AreEqual(4, stop.RomBank);
        Assert.AreEqual(0x1ec, stop.Sp);
        CollectionAssert.AreEqual(new[] { 7 }, stop.LostBreakpoints.ToArray());
    }

    [TestMethod]
    public void StopInfo_ReasonFromKindAndBFlag()
    {
        byte[] Frame(byte kind, byte p) => [kind, 0xe0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, p, 0, 0];

        Assert.AreEqual(StopReason.Nmi, StopInfo.Parse(Frame(1, 0x00)).Reason);
        Assert.AreEqual(StopReason.Brk, StopInfo.Parse(Frame(0, 0x10)).Reason);
        Assert.AreEqual(StopReason.Pause, StopInfo.Parse(Frame(0, 0x00)).Reason);
    }
}
