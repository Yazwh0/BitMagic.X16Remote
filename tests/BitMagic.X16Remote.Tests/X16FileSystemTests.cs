using System.Text;
using BitMagic.X16Remote.Ftp;

namespace BitMagic.X16Remote.Tests;

[TestClass]
public class X16FileSystemTests
{
    [TestMethod]
    public async Task ReadsAFileAfterTheLastOneWasCutOff()
    {
        // the connection went, or a reply didn't come: the X16 still has both files open
        var x16 = new FakeX16 { Open = { 2, 15 } };
        var files = new X16FileSystem(x16, new SemaphoreSlim(1, 1), () => null);

        var read = new MemoryStream();
        await files.ReadAsync("/HELLO.TXT", read);

        Assert.AreEqual("hello", Encoding.ASCII.GetString(read.ToArray()));
        Assert.IsEmpty(x16.Open, "everything's closed afterwards");
    }

    [TestMethod]
    public async Task SendsACommandAfterTheLastFileWasCutOff()
    {
        var x16 = new FakeX16 { Open = { 2, 15 } };
        var files = new X16FileSystem(x16, new SemaphoreSlim(1, 1), () => null);

        Assert.AreEqual("00, OK,00,00", await files.CommandAsync("I"));
        Assert.IsEmpty(x16.Open);
    }

    /// <summary>One file, "hello", and a command channel that's always OK. Opening an open file is an error, as in the KERNAL.</summary>
    private sealed class FakeX16 : IKernalFiles
    {
        public HashSet<byte> Open { get; } = [];

        private static Task<KernalResult> Reply(byte error = 0, byte status = 0, string data = "") =>
            Task.FromResult(new KernalResult(error, status, Encoding.ASCII.GetBytes(data)));

        public Task<KernalResult> FileOpenAsync(byte logicalFile, byte device, byte secondary, ReadOnlyMemory<byte> name, CancellationToken cancellationToken = default) =>
            Reply(Open.Add(logicalFile) ? (byte)0 : KernalFiles.AlreadyOpen);

        public Task<KernalResult> FileReadAsync(byte logicalFile, int count, CancellationToken cancellationToken = default) =>
            Reply(status: 0x40, data: "00, OK,00,00\r");

        public async Task<KernalResult> FileReadStreamAsync(byte logicalFile, Stream destination, long most = KernalFiles.MaxStream, CancellationToken cancellationToken = default)
        {
            await destination.WriteAsync("hello"u8.ToArray(), cancellationToken);
            return await Reply(status: 0x40);
        }

        public Task<KernalResult> FileCloseAsync(byte logicalFile, CancellationToken cancellationToken = default)
        {
            Open.Remove(logicalFile);
            return Reply();
        }

        public Task<KernalResult> FileWriteAsync(byte logicalFile, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<KernalResult> FileWriteStreamAsync(byte logicalFile, ReadOnlyMemory<byte> data, IProgress<long>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
