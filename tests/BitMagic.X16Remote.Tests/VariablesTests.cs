using BitMagic.Common;
using BitMagic.X16Remote.Build;

namespace BitMagic.X16Remote.Tests;

[TestClass]
public class VariablesTests
{
    private static string Sample(string name) =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "x16", "sample", name));

    private static Func<int, int, byte[]?> Memory(Dictionary<int, byte> bytes) =>
        (address, count) => address is >= 0x9f00 and < 0xa000 ? null
            : Enumerable.Range(address, count).Select(a => bytes.TryGetValue(a, out var b) ? b : (byte)0).ToArray();

    [TestMethod]
    public void Format_MatchesBitMagic()
    {
        var memory = Memory(new() { [0x10] = 0x34, [0x11] = 0x12, [0x12] = 0xff, [0x1234] = 0x42, [0x20] = (byte)'H', [0x21] = (byte)'I' });

        Assert.AreEqual("0x34", new ProgramVariable("b", 0x10, VariableDataType.Byte, 0, false).Format(memory));
        Assert.AreEqual("0x1234", new ProgramVariable("w", 0x10, VariableDataType.Ushort, 0, false).Format(memory));
        Assert.AreEqual("-1", new ProgramVariable("s", 0x12, VariableDataType.Sbyte, 0, false).Format(memory));
        Assert.AreEqual("0x1234 -> 0x42", new ProgramVariable("p", 0x10, VariableDataType.BytePtr, 0, false).Format(memory));
        Assert.AreEqual("HI", new ProgramVariable("t", 0x20, VariableDataType.String, 0, false).Format(memory));
        Assert.AreEqual("0x12", new ProgramVariable("a", 0x10, VariableDataType.Byte, 3, true).Format(memory, 1));
        Assert.AreEqual("(unreadable)", new ProgramVariable("io", 0x9f20, VariableDataType.Byte, 0, false).Format(memory));
    }

    [TestMethod]
    public void Encode_WritesLittleEndian()
    {
        CollectionAssert.AreEqual(new byte[] { 0x34, 0x12 }, new ProgramVariable("w", 0, VariableDataType.Ushort, 0, false).Encode("$1234"));
        CollectionAssert.AreEqual(new byte[] { 0xff }, new ProgramVariable("b", 0, VariableDataType.Sbyte, 0, false).Encode("-1"));
        Assert.IsNull(new ProgramVariable("t", 0, VariableDataType.String, 0, false).Encode("1"), "strings can't be set");
        Assert.IsNull(new ProgramVariable("b", 0, VariableDataType.Byte, 0, false).Encode("lots"));
    }

    [TestMethod]
    public async Task Sample_HasCounterInGlobals()
    {
        var result = await ProjectBuilder.BuildAsync(Sample("project.json"), new ActionLogger(_ => { }));

        var all = Flatten(result.Variables.Globals).ToList();
        var counter = all.Single(v => v.Name == "counter");
        Assert.AreEqual(0x0826, counter.Address);
        Assert.AreEqual(VariableDataType.Byte, counter.Type);
        Assert.IsFalse(all.Any(v => v.Name is "main" or "add_one" or "loop"), "procedures and labels aren't variables");
    }

    [TestMethod]
    public async Task HardwareRegisters_AreNamesNotVariables()
    {
        // the example on the docs' Debugging New Hardware page. As in BitMagic's debugger, a .constvar is kept out of
        // Globals (an include of register names would flood it), but both are names, for watches and the I/O scope.
        var folder = Path.Combine(Path.GetTempPath(), "X16RemoteTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, "card.bmasm");
        await File.WriteAllTextAsync(source, """
            .machine CommanderX16R40
            .org $0810
            .constvar byte CARD_STATUS $9f60
            .const CARD_DATA $9f61
            .proc main
                lda CARD_STATUS
                sta last_status
                lda CARD_DATA
                rts
            .endproc
            .var byte last_status 0
            """);
        try
        {
            var result = await ProjectBuilder.BuildAsync(source, new ActionLogger(_ => { }), Path.Combine(folder, "bin"));
            var all = Flatten(result.Variables.Globals).ToList();
            Assert.IsFalse(all.Any(v => v.Name is "CARD_STATUS" or "CARD_DATA"), "registers aren't in Globals");
            Assert.IsTrue(all.Any(v => v.Name == "last_status"), "the .var is");
            Assert.AreEqual(0x9f60, result.Symbols.Single(s => s.Key.EndsWith(":CARD_STATUS")).Value);
            Assert.AreEqual(0x9f61, result.Symbols.Single(s => s.Key.EndsWith(":CARD_DATA")).Value);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Locals_AreTheProceduresVariables()
    {
        var folder = Path.Combine(Path.GetTempPath(), "X16RemoteTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, "locals.bmasm");
        await File.WriteAllTextAsync(source, """
            .machine CommanderX16R40
            .org $0810
            .proc main
                lda #1
                jsr worker
                rts
            .endproc
            .var byte shared 0

            .proc worker
                .var ushort calls 0
                inc calls
                rts
            .endproc
            """);

        try
        {
            var result = await ProjectBuilder.BuildAsync(source, new ActionLogger(_ => { }), Path.Combine(folder, "bin"));
            var worker = result.Symbols.Single(s => s.Key.EndsWith(":worker")).Value;
            var main = result.Symbols.Single(s => s.Key.EndsWith(":main")).Value;

            // worker's code starts after its .var (2 bytes)
            var inWorker = result.Variables.LocalsAt((ushort)(worker + 2));
            CollectionAssert.AreEqual(new[] { "calls" }, inWorker.Select(v => v.Name).ToArray());
            Assert.AreEqual(VariableDataType.Ushort, inWorker[0].Type);
            Assert.IsFalse(result.Variables.LocalsAt((ushort)main).Any(v => v.Name == "calls"));
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private static IEnumerable<ProgramVariable> Flatten(IEnumerable<VariableGroup> groups) =>
        groups.SelectMany(g => g.Variables.Concat(Flatten(g.Groups)));
}
