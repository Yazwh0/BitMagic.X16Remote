using BitMagic.X16Remote.Build;

namespace BitMagic.X16Remote.Tests;

[TestClass]
public class BuildTests
{
    private static string Sample(string name) =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "x16", "sample", name));

    [TestMethod]
    public async Task Sample_BuildsAndMapsLinesToAddresses()
    {
        var log = new System.Text.StringBuilder();
        var result = await ProjectBuilder.BuildAsync(Sample("sample.bmasm"), new ActionLogger(s => log.Append(s)));

        Assert.AreEqual(0x01, result.Prg[0]);
        Assert.AreEqual(0x08, result.Prg[1]);

        var source = Sample("sample.bmasm");
        // line 7 "stz counter" is the first instruction after the BASIC stub; line 10 is "jsr add_one"
        CollectionAssert.AreEqual(new ushort[] { 0x080d }, result.Map.Addresses(source, 7).ToArray(), log.ToString());
        CollectionAssert.AreEqual(new ushort[] { 0x0812 }, result.Map.Addresses(source, 10).ToArray());
        Assert.AreEqual(new SourceLine(source, 10), result.Map.Find(0x0812) with { Path = source });
        Assert.IsEmpty(result.Map.Addresses(source, 9), "a label has no code");
    }

    [TestMethod]
    public async Task Project_UsesItsSource()
    {
        var result = await ProjectBuilder.BuildAsync(Sample("project.json"), new ActionLogger(_ => { }));
        Assert.IsGreaterThan(5, result.Map.Count);
    }

    [TestMethod]
    public async Task Project_BuildsFromALowercasePath()
    {
        // VS Code hands over "c:\..." for ${workspaceFolder}
        if (!OperatingSystem.IsWindows())
            return;
        var path = Sample("project.json");
        var result = await ProjectBuilder.BuildAsync(char.ToLowerInvariant(path[0]) + path[1..], new ActionLogger(_ => { }));
        Assert.IsGreaterThan(5, result.Map.Count);
        Assert.AreEqual(Sample("sample.bmasm"), result.Map.Find(0x0812)!.Path, ignoreCase: true);
    }
}
