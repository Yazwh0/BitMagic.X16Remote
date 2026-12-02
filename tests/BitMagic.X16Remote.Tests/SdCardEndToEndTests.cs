using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BitMagic.X16Remote.Tests;

/// <summary>
/// The "sdCard" session and its x16Files requests, as the extension's SD card view uses them, against the
/// stub in the emulator. Only with X16REMOTE_E2E=1, like <see cref="DapEndToEndTests"/>.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SdCardEndToEndTests
{
    private sealed class FilesRequest : DebugRequestWithResponse<FilesArguments, FilesResponse>
    {
        public FilesRequest() : base("x16Files") { }
    }

    private sealed class FilesArguments : DebugRequestArguments
    {
        [JsonProperty("operation")] public string Operation { get; set; } = "";
        [JsonProperty("path")] public string? Path { get; set; }
        [JsonProperty("newPath")] public string? NewPath { get; set; }
        [JsonProperty("data")] public string? Data { get; set; }
    }

    private sealed class Entry
    {
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("isDirectory")] public bool IsDirectory { get; set; }
        [JsonProperty("size")] public long Size { get; set; }
    }

    private sealed class FilesResponse : ResponseBody
    {
        [JsonProperty("ok")] public bool Ok { get; set; }
        [JsonProperty("code")] public int Code { get; set; }
        [JsonProperty("message")] public string? Message { get; set; }
        [JsonProperty("entries")] public List<Entry>? Entries { get; set; }
        [JsonProperty("entry")] public Entry? Entry { get; set; }
        [JsonProperty("data")] public string? Data { get; set; }
    }

    private sealed class SdCardEvent : DebugEvent
    {
        public SdCardEvent() : base("x16SdCard") { }
        [JsonProperty("available")] public bool Available { get; set; }
        [JsonProperty("reason")] public string? Reason { get; set; }
    }

    private static string AdapterPath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "BitMagic.X16Remote.Adapter", "bin", configuration, "net10.0", "X16RemoteAdapter.dll"));
    }

    [TestMethod]
    [Timeout(240_000)]
    public void SdCardSession_ListsWritesReadsRenamesDeletes()
    {
        if (Environment.GetEnvironmentVariable("X16REMOTE_E2E") != "1")
            Assert.Inconclusive("Set X16REMOTE_E2E=1 and start the stub in the emulator.");

        var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{AdapterPath()}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();

        var output = new ConcurrentQueue<string>();
        var initialized = new ManualResetEventSlim();
        var ready = new TaskCompletionSource<SdCardEvent>();
        var host = new DebugProtocolHost(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, registerStandardHandlers: false);
        host.RegisterEventType<OutputEvent>(e => output.Enqueue(e.Output ?? ""));
        host.RegisterEventType<InitializedEvent>(_ => initialized.Set());
        host.RegisterEventType<TerminatedEvent>(_ => { });
        host.RegisterEventType<SdCardEvent>(e => ready.TrySetResult(e));
        host.Run();
        string Log() => string.Concat(output);

        FilesResponse Files(string operation, string? path = null, string? newPath = null, byte[]? data = null)
        {
            var request = new FilesRequest();
            var a = request.Args ?? throw new InvalidOperationException("The request has no arguments object.");
            a.Operation = operation;
            a.Path = path;
            a.NewPath = newPath;
            a.Data = data == null ? null : Convert.ToBase64String(data);
            return host.SendRequestSync(request);
        }

        try
        {
            host.SendRequestSync(new InitializeRequest("tests"));
            host.SendRequest<LaunchArguments>(new LaunchRequest
            {
                ConfigurationProperties = new Dictionary<string, JToken?> { ["sdCard"] = true, ["port"] = 6464 },
            }, _ => { }, (_, e) => throw e);
            Assert.IsTrue(initialized.Wait(TimeSpan.FromSeconds(30)), $"No initialized event.\n{Log()}");
            host.SendRequestSync(new ConfigurationDoneRequest());

            Assert.IsTrue(ready.Task.Wait(TimeSpan.FromSeconds(60)), $"The X16 didn't connect.\n{Log()}");
            if (!ready.Task.Result.Available)
                Assert.Inconclusive($"The X16 isn't free for files (eg another test left a program part way): {ready.Task.Result.Reason} Restart the stub in the emulator.");

            var content = Encoding.ASCII.GetBytes("HELLO FROM THE TESTS");
            Assert.IsTrue(Files("write", "/E2E.TXT", data: content).Ok, Log());
            var listed = Files("list", "/");
            Assert.IsTrue(listed.Ok, listed.Message);
            Assert.AreEqual(content.Length, listed.Entries!.Single(e => e.Name == "E2E.TXT").Size);
            CollectionAssert.AreEqual(content, Convert.FromBase64String(Files("read", "/E2E.TXT").Data!));

            Assert.IsTrue(Files("mkdir", "/E2EDIR").Ok);
            Assert.IsTrue(Files("stat", "/E2EDIR").Entry!.IsDirectory);
            Assert.IsTrue(Files("write", "/E2EDIR/IN.TXT", data: content).Ok);
            Assert.IsTrue(Files("rename", "/E2EDIR/IN.TXT", "/E2EDIR/OUT.TXT").Ok);
            Assert.AreEqual("OUT.TXT", Files("list", "/E2EDIR").Entries!.Single().Name);

            var notEmpty = Files("rmdir", "/E2EDIR");
            Assert.IsFalse(notEmpty.Ok, "a folder with a file in");
            Assert.IsTrue(Files("delete", "/E2EDIR/OUT.TXT").Ok);
            Assert.IsTrue(Files("rmdir", "/E2EDIR").Ok);
            Assert.IsTrue(Files("delete", "/E2E.TXT").Ok);
            Assert.IsNull(Files("stat", "/E2E.TXT").Entry);

            var missing = Files("read", "/NOSUCH.PRG");
            Assert.IsFalse(missing.Ok);
            Assert.AreEqual(550, missing.Code);

            Assert.ThrowsExactly<ProtocolException>(() => host.SendRequestSync(new ContinueRequest(1)), "nothing to run in an SD card session");
        }
        finally
        {
            try { host.SendRequestSync(new DisconnectRequest()); } catch { }
            host.Stop();
            if (!process.WaitForExit(5000))
                process.Kill();
        }
    }
}
