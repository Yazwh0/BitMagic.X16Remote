namespace BitMagic.X16Remote.Tests;

[TestClass]
public class IoAccessTests
{
    [TestMethod]
    public void None_AllowsOnlyMemoryOutsideIo()
    {
        Assert.IsTrue(IoAccess.None.Allows(0x9eff));
        Assert.IsTrue(IoAccess.None.Allows(0xa000));
        Assert.IsFalse(IoAccess.None.Allows(0x9f00));
        Assert.IsFalse(IoAccess.None.Allows(0x9f60));
    }

    [TestMethod]
    public void Parse_TakesTheUsualWaysOfWritingIt()
    {
        var io = IoAccess.Parse(["$9F60-$9F7F", "0x9f20-0x9f22", "9F80", " $9FA0 - $9F90 "]);

        Assert.IsTrue(io.Allows(0x9f60));
        Assert.IsTrue(io.Allows(0x9f7f));
        Assert.IsFalse(io.Allows(0x9f80 + 1), "a single address is just that one");
        Assert.IsTrue(io.Allows(0x9f80));
        Assert.IsTrue(io.Allows(0x9f21));
        Assert.IsFalse(io.Allows(0x9f23), "VERA's data port isn't in the range given");
        Assert.IsTrue(io.Allows(0x9f95), "a range written backwards is turned round");
        Assert.AreEqual("$9F60-$9F7F, $9F20-$9F22, $9F80, $9F90-$9FA0", io.ToString());
    }

    [TestMethod]
    public void Parse_RefusesTheWifiCardAndMemoryOutsideIo()
    {
        Assert.ThrowsExactly<ArgumentException>(() => IoAccess.Parse(["$9FE0-$9FE7"]));
        Assert.ThrowsExactly<ArgumentException>(() => IoAccess.Parse(["$9F00-$9FFF"]), "the whole area includes the WiFi card");
        Assert.ThrowsExactly<ArgumentException>(() => IoAccess.Parse(["$9FE8"]));
        Assert.ThrowsExactly<ArgumentException>(() => IoAccess.Parse(["$0400-$04FF"]), "not I/O");
        Assert.ThrowsExactly<ArgumentException>(() => IoAccess.Parse(["VERA"]));
        Assert.IsTrue(IoAccess.Parse(["$9F00-$9FDF", "$9FF0-$9FFF"]).Allows(0x9ff0), "everything but the card is fine");
    }

    [TestMethod]
    public void AllowsAll_NeedsEveryByte()
    {
        var io = IoAccess.Parse(["$9F60-$9F63"]);
        Assert.IsTrue(io.AllowsAll(0x9f60, 4));
        Assert.IsFalse(io.AllowsAll(0x9f60, 5));
        Assert.IsFalse(io.AllowsAll(0x9efe, 4), "runs into $9F00 before the range");
    }

    [TestMethod]
    public async Task Debugger_ReadsAndWritesOnlyTheRangesGiven()
    {
        var target = new FakeTarget();
        target.Memory[0x9f60] = 0x42;
        var debugger = new RemoteDebugger(target, target.Stop(0x0810, 0x00));

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => debugger.ReadAsync(0x9f60, 1), "nothing by default");

        debugger.Io = IoAccess.Parse(["$9F60-$9F6F"]);
        CollectionAssert.AreEqual(new byte[] { 0x42 }, await debugger.ReadAsync(0x9f60, 1));
        await debugger.WriteAsync(0x9f61, [0x99]);
        Assert.AreEqual(0x99, target.Memory[0x9f61]);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => debugger.ReadAsync(0x9f6f, 2), "one byte past the range");
        var wifi = await Assert.ThrowsExactlyAsync<ArgumentException>(() => debugger.ReadAsync(0x9fe0, 1));
        StringAssert.Contains(wifi.Message, "WiFi card");
        Assert.ThrowsExactly<ArgumentException>(() => debugger.AddBreakpoint(new BreakpointLocation(0x9f60, 0)), "never a breakpoint in I/O");
    }
}
