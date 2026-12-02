using System.Net;

namespace BitMagic.X16Remote.Tests;

[TestClass]
public class HostAddressTests
{
    [TestMethod]
    public void Query_IsAStandardRecursiveAQuery()
    {
        var query = HostAddress.BuildQuery(0x1234, "mypc.lan")!;
        CollectionAssert.AreEqual(new byte[]
        {
            0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0,
            4, (byte)'m', (byte)'y', (byte)'p', (byte)'c', 3, (byte)'l', (byte)'a', (byte)'n', 0,
            0, 1, 0, 1,
        }, query);
        Assert.IsNull(HostAddress.BuildQuery(1, "bad..name"));
    }

    [TestMethod]
    public void Reply_GivesTheARecords()
    {
        var question = HostAddress.BuildQuery(0x1234, "mypc")!;
        var reply = question.ToList();
        reply[2] = 0x81; reply[3] = 0x80;               // a reply, no error
        reply[7] = 2;                                   // two answers
        foreach (var address in new[] { new byte[] { 192, 168, 1, 5 }, [10, 0, 0, 2] })
        {
            reply.AddRange([0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4]);    // pointer to the name, A, IN, TTL, length
            reply.AddRange(address);
        }
        var result = HostAddress.ParseReply([.. reply], 0x1234)!;
        CollectionAssert.AreEqual(new[] { IPAddress.Parse("192.168.1.5"), IPAddress.Parse("10.0.0.2") }, result.ToArray());

        Assert.IsNull(HostAddress.ParseReply([.. reply], 0x9999), "another query's reply");
        reply[3] = 0x83;                                // NXDOMAIN
        Assert.AreEqual(0, HostAddress.ParseReply([.. reply], 0x1234)!.Count);
    }
}
