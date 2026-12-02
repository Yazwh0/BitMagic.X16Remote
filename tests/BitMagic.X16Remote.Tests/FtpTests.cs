using System.Net;
using System.Net.Sockets;
using System.Text;
using BitMagic.X16Remote.Ftp;

namespace BitMagic.X16Remote.Tests;

[TestClass]
public class FtpTests
{
    /// <summary>An SD card in memory: folders are paths in a set, files paths in a dictionary.</summary>
    private sealed class MemoryFiles : IRemoteFileSystem
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Folders = new(StringComparer.OrdinalIgnoreCase) { "/" };
        public string? Busy;

        private void Check()
        {
            if (Busy != null)
                throw new RemoteFileException(RemoteFileException.Unavailable, Busy);
        }

        public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken = default)
        {
            Check();
            if (!Folders.Contains(path))
                throw new RemoteFileException(550, "No such folder");
            var entries = Folders.Where(f => f != "/" && RemotePath.Parent(f) == path).Select(f => new RemoteEntry(RemotePath.Name(f), true, 0, null))
                .Concat(Files.Where(f => RemotePath.Parent(f.Key) == path).Select(f => new RemoteEntry(RemotePath.Name(f.Key), false, f.Value.Length, new DateTime(2026, 11, 30, 12, 34, 56))));
            return Task.FromResult<IReadOnlyList<RemoteEntry>>(entries.ToList());
        }

        public Task<RemoteEntry?> GetAsync(string path, CancellationToken cancellationToken = default)
        {
            Check();
            if (Folders.Contains(path))
                return Task.FromResult<RemoteEntry?>(new RemoteEntry(RemotePath.Name(path), true, 0, null));
            return Task.FromResult(Files.TryGetValue(path, out var data) ? new RemoteEntry(RemotePath.Name(path), false, data.Length, new DateTime(2026, 11, 30, 12, 34, 56)) : null);
        }

        public async Task ReadAsync(string path, Stream destination, CancellationToken cancellationToken = default)
        {
            Check();
            if (!Files.TryGetValue(path, out var data))
                throw new RemoteFileException(550, "Not found");
            await destination.WriteAsync(data, cancellationToken);
        }

        public async Task WriteAsync(string path, Stream source, bool append, CancellationToken cancellationToken = default)
        {
            Check();
            Dos.CheckName(RemotePath.Name(path));
            var memory = new MemoryStream();
            if (append && Files.TryGetValue(path, out var existing))
                memory.Write(existing);
            await source.CopyToAsync(memory, cancellationToken);
            Files[path] = memory.ToArray();
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
        {
            Check();
            if (!Files.Remove(path))
                throw new RemoteFileException(550, "Not found");
            return Task.CompletedTask;
        }

        public Task RenameAsync(string from, string to, CancellationToken cancellationToken = default)
        {
            Check();
            Files[to] = Files[from];
            Files.Remove(from);
            return Task.CompletedTask;
        }

        public Task MakeDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            Check();
            Folders.Add(path);
            return Task.CompletedTask;
        }

        public Task RemoveDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            Check();
            Folders.Remove(path);
            return Task.CompletedTask;
        }
    }

    /// <summary>Just enough of an FTP client to check the replies.</summary>
    private sealed class Client : IAsyncDisposable
    {
        private readonly TcpClient _control = new();
        private StreamReader _reader = null!;
        private StreamWriter _writer = null!;

        public static async Task<Client> ConnectAsync(IPEndPoint endPoint)
        {
            var client = new Client();
            await client._control.ConnectAsync(endPoint);
            var stream = client._control.GetStream();
            client._reader = new StreamReader(stream, Encoding.UTF8);
            client._writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            return client;
        }

        /// <summary>A whole reply, multi-line ones included; the code is the first three characters.</summary>
        public async Task<string> ReadReplyAsync()
        {
            var first = await _reader.ReadLineAsync() ?? throw new IOException("Closed");
            var reply = first;
            if (first.Length > 3 && first[3] == '-')
            {
                string? line;
                do
                {
                    line = await _reader.ReadLineAsync() ?? throw new IOException("Closed");
                    reply += "\n" + line;
                } while (!(line.Length > 3 && line.StartsWith(first[..3]) && line[3] == ' '));
            }
            return reply;
        }

        public async Task<string> SendAsync(string command)
        {
            await _writer.WriteLineAsync(command);
            return await ReadReplyAsync();
        }

        public async Task<int> CodeAsync(string command) => int.Parse((await SendAsync(command))[..3]);

        /// <summary>PASV, then the command, then everything on the data connection, and the final reply's code.</summary>
        public async Task<(byte[] Data, int Code)> PassiveAsync(string command, byte[]? upload = null)
        {
            var pasv = await SendAsync("PASV");
            Assert.StartsWith("227", pasv);
            var numbers = pasv[(pasv.IndexOf('(') + 1)..pasv.IndexOf(')')].Split(',').Select(int.Parse).ToArray();
            using var data = new TcpClient();
            await data.ConnectAsync(new IPAddress(numbers[..4].Select(n => (byte)n).ToArray()), numbers[4] << 8 | numbers[5]);
            await _writer.WriteLineAsync(command);
            var start = await ReadReplyAsync();
            if (!start.StartsWith("150"))
                return ([], int.Parse(start[..3]));
            var received = new MemoryStream();
            var stream = data.GetStream();
            try
            {
                if (upload != null)
                {
                    await stream.WriteAsync(upload);
                    data.Client.Shutdown(SocketShutdown.Send);
                }
                await stream.CopyToAsync(received);
            }
            catch (IOException) { }     // the server refusing an upload closes the data connection unread
            data.Close();
            return (received.ToArray(), int.Parse((await ReadReplyAsync())[..3]));
        }

        public async ValueTask DisposeAsync()
        {
            try { await _writer.WriteLineAsync("QUIT"); } catch { }
            _control.Dispose();
        }
    }

    private static async Task<(FtpServer Server, Client Client)> StartAsync(Func<IRemoteFileSystem?> files)
    {
        var server = new FtpServer(new IPEndPoint(IPAddress.Loopback, 0), files);
        server.Start();
        var client = await Client.ConnectAsync(server.EndPoint);
        Assert.StartsWith("220", await client.ReadReplyAsync());
        Assert.AreEqual(331, await client.CodeAsync("USER anyone"));
        Assert.AreEqual(230, await client.CodeAsync("PASS whatever"));
        return (server, client);
    }

    [TestMethod]
    public async Task UploadListDownloadDelete()
    {
        var files = new MemoryFiles();
        var (server, client) = await StartAsync(() => files);
        await using var _ = server;
        await using var __ = client;

        var content = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        Assert.AreEqual(226, (await client.PassiveAsync("STOR GAME.PRG", content)).Code);
        CollectionAssert.AreEqual(content, files.Files["/GAME.PRG"]);

        var (list, code) = await client.PassiveAsync("LIST -la");
        Assert.AreEqual(226, code);
        var text = Encoding.UTF8.GetString(list);
        StringAssert.Contains(text, "GAME.PRG");
        StringAssert.Contains(text, " 1000 ");
        StringAssert.StartsWith(text, "-rw-r--r--");

        Assert.AreEqual("213 1000", await client.SendAsync("SIZE GAME.PRG"));
        Assert.AreEqual("213 20261130123456", await client.SendAsync("MDTM /GAME.PRG"));

        var (download, downloadCode) = await client.PassiveAsync("RETR GAME.PRG");
        Assert.AreEqual(226, downloadCode);
        CollectionAssert.AreEqual(content, download);

        Assert.AreEqual(226, (await client.PassiveAsync("APPE GAME.PRG", [1, 2, 3])).Code);
        Assert.AreEqual(1003, files.Files["/GAME.PRG"].Length);

        Assert.AreEqual(250, await client.CodeAsync("DELE GAME.PRG"));
        Assert.IsEmpty(files.Files);
        Assert.AreEqual(550, await client.CodeAsync("DELE GAME.PRG"));
    }

    [TestMethod]
    public async Task Folders()
    {
        var files = new MemoryFiles();
        var (server, client) = await StartAsync(() => files);
        await using var _ = server;
        await using var __ = client;

        Assert.AreEqual("257 \"/\" is the current folder.", await client.SendAsync("PWD"));
        Assert.StartsWith("257 \"/GAMES\"", await client.SendAsync("MKD GAMES"));
        Assert.AreEqual(250, await client.CodeAsync("CWD GAMES"));
        Assert.StartsWith("257 \"/GAMES\"", await client.SendAsync("PWD"));
        Assert.AreEqual(226, (await client.PassiveAsync("STOR A.PRG", [1])).Code);
        Assert.IsTrue(files.Files.ContainsKey("/GAMES/A.PRG"));

        var (names, _) = await client.PassiveAsync("NLST");
        Assert.AreEqual("A.PRG\r\n", Encoding.UTF8.GetString(names));
        var (facts, _) = await client.PassiveAsync("MLSD /");
        Assert.AreEqual("type=dir; GAMES\r\n", Encoding.UTF8.GetString(facts));

        Assert.AreEqual(350, await client.CodeAsync("RNFR A.PRG"));
        Assert.AreEqual(250, await client.CodeAsync("RNTO B.PRG"));
        Assert.IsTrue(files.Files.ContainsKey("/GAMES/B.PRG"));

        Assert.AreEqual(550, await client.CodeAsync("CWD NOWHERE"));
        Assert.AreEqual(250, await client.CodeAsync("CDUP"));
        Assert.StartsWith("257 \"/\"", await client.SendAsync("PWD"));
        Assert.AreEqual(250, await client.CodeAsync("CWD /GAMES/../GAMES"));
    }

    [TestMethod]
    public async Task ExtendedPassiveAndActive()
    {
        var files = new MemoryFiles();
        files.Files["/HELLO.TXT"] = "hi"u8.ToArray();
        var (server, client) = await StartAsync(() => files);
        await using var _ = server;
        await using var __ = client;

        // EPSV
        var epsv = await client.SendAsync("EPSV");
        Assert.StartsWith("229", epsv);
        var port = int.Parse(epsv.Split('|')[3]);
        using (var data = new TcpClient())
        {
            await data.ConnectAsync(IPAddress.Loopback, port);
            Assert.StartsWith("150", await client.SendAsync("RETR HELLO.TXT"));
            var received = new MemoryStream();
            await data.GetStream().CopyToAsync(received);
            Assert.AreEqual("hi", Encoding.ASCII.GetString(received.ToArray()));
            Assert.StartsWith("226", await client.ReadReplyAsync());
        }

        // PORT: the server connects back
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var back = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.AreEqual(200, await client.CodeAsync($"PORT 127,0,0,1,{back >> 8},{back & 0xff}"));
        var accept = listener.AcceptTcpClientAsync();
        Assert.StartsWith("150", await client.SendAsync("RETR HELLO.TXT"));
        using (var data = await accept)
        {
            var received = new MemoryStream();
            await data.GetStream().CopyToAsync(received);
            Assert.AreEqual("hi", Encoding.ASCII.GetString(received.ToArray()));
        }
        Assert.StartsWith("226", await client.ReadReplyAsync());
        listener.Stop();

        // never to anyone else
        Assert.AreEqual(504, await client.CodeAsync("PORT 10,1,2,3,4,5"));
        Assert.AreEqual(504, await client.CodeAsync("EPRT |1|10.1.2.3|1029|"));
    }

    [TestMethod]
    public async Task NoX16_BusyAndBadNames()
    {
        IRemoteFileSystem? current = null;
        var (server, client) = await StartAsync(() => current);
        await using var _ = server;
        await using var __ = client;

        var (_, code) = await client.PassiveAsync("LIST");
        Assert.AreEqual(450, code, "no X16 connected");

        var files = new MemoryFiles { Busy = "Running a program" };
        current = files;
        Assert.AreEqual("450 Running a program", await client.SendAsync("SIZE X.PRG"));

        files.Busy = null;
        Assert.AreEqual(553, (await client.PassiveAsync("STOR BAD:NAME", [1])).Code);
        Assert.AreEqual(502, await client.CodeAsync("SITE CHMOD 777 X"));
        Assert.AreEqual(502, await client.CodeAsync("REST 100"));
        Assert.AreEqual(350, await client.CodeAsync("REST 0"));
        Assert.AreEqual(425, (await client.SendAsync("RETR X.PRG")) is var r ? int.Parse(r[..3]) : 0, "no PASV/PORT first");
    }

    [TestMethod]
    public void Dos_ParsesTheLongListing()
    {
        var file = Dos.ParseEntry("KB   \"DEBUG.PRG\"        PRG  2026-12-01 16:38:22 20 000004C4 ", 1)!;
        Assert.AreEqual("DEBUG.PRG", file.Name);
        Assert.IsFalse(file.IsDirectory);
        Assert.AreEqual(0x4c4, file.Size);
        Assert.AreEqual(new DateTime(2026, 12, 1, 16, 38, 22), file.Modified);

        var folder = Dos.ParseEntry("KB   \"NEWDIR\"           DIR  2026-12-01 16:39:10 10 00000000 ", 0)!;
        Assert.IsTrue(folder.IsDirectory);
        Assert.AreEqual("MixedCase.txt", Dos.ParseEntry("   \"MixedCase.txt\"    PRG ", 1)!.Name);

        Assert.AreEqual("@//GAMES/:A.PRG,S,W", Dos.FilePath("/GAMES/A.PRG", Dos.Mode.Write));
        Assert.AreEqual("$=L//:*", Dos.Directory("/", "*"));
        Assert.AreEqual("R//GAMES/:B.PRG=//GAMES/:A.PRG", Dos.Rename("/GAMES/A.PRG", "/GAMES/B.PRG"));
    }

    [TestMethod]
    public void Paths()
    {
        Assert.AreEqual("/A/B", RemotePath.Combine("/A", "B"));
        Assert.AreEqual("/C", RemotePath.Combine("/A/B", "/C"));
        Assert.AreEqual("/", RemotePath.Combine("/A", ".."));
        Assert.AreEqual("/", RemotePath.Combine("/", "../.."));
        Assert.AreEqual("/A", RemotePath.Parent("/A/B"));
        Assert.AreEqual("/", RemotePath.Parent("/A"));
        Assert.AreEqual("B", RemotePath.Name("/A/B"));
    }
}
