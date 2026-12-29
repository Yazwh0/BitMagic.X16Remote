namespace BitMagic.X16Remote;

/// <summary>
/// The stub's file commands: KERNAL OPEN, CHRIN, CHROUT and CLOSE on a logical file. Only safe while
/// no program is part way through, as the KERNAL's state is the program's.
/// </summary>
public interface IKernalFiles
{
    Task<KernalResult> FileOpenAsync(byte logicalFile, byte device, byte secondary, ReadOnlyMemory<byte> name, CancellationToken cancellationToken = default);
    /// <summary>Up to <see cref="KernalFiles.MaxRead"/> bytes; fewer at the end of the file or on an error.</summary>
    Task<KernalResult> FileReadAsync(byte logicalFile, int count, CancellationToken cancellationToken = default);
    Task<KernalResult> FileWriteAsync(byte logicalFile, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
    Task<KernalResult> FileCloseAsync(byte logicalFile, CancellationToken cancellationToken = default);
    /// <summary>
    /// Reads to the end of the file (or <paramref name="most"/> bytes) in one request, the stub sending data
    /// back to back. Throws if any of it went missing.
    /// </summary>
    Task<KernalResult> FileReadStreamAsync(byte logicalFile, Stream destination, long most = KernalFiles.MaxStream, CancellationToken cancellationToken = default);
    /// <summary>Writes all of <paramref name="data"/> in one request, streamed. Throws if the X16 didn't get it all intact.</summary>
    Task<KernalResult> FileWriteStreamAsync(byte logicalFile, ReadOnlyMemory<byte> data, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}

public static class KernalFiles
{
    /// <summary>The stub copies names to $0118, under the program's stack.</summary>
    public const int MaxName = 64;
    /// <summary>The KERNAL's error for opening a logical file that's already open.</summary>
    public const byte AlreadyOpen = 2;
    public const int MaxRead = 250;
    public const int MaxWrite = 250;
    public const ushort NameAddress = 0x0118;
    /// <summary>The most one stream request moves: the length is 3 bytes.</summary>
    public const long MaxStream = 0xffffff;

    /// <summary>
    /// The stub runs the KERNAL on the program's stack, under the frame, and the name sits at $0118,
    /// so the frame has to be well above that. 0xB0 leaves about 80 bytes of stack.
    /// </summary>
    public const byte MinFrameSp = 0xb0;
}

/// <summary>
/// A file command's reply: the KERNAL's error (0 for none, else the code it returned with carry
/// set), READST, and any bytes read.
/// </summary>
public sealed record KernalResult(byte Error, byte Status, byte[] Data)
{
    public bool EndOfFile => (Status & 0x40) != 0;
    /// <summary>READST bits other than end of file: a time out, or the device not being there.</summary>
    public bool Failed => Error != 0 || (Status & 0xbf) != 0;

    public static KernalResult Parse(byte[] payload)
    {
        if (payload.Length < 2)
            throw new InvalidDataException($"A file reply is at least 2 bytes, got {payload.Length}.");
        return new KernalResult(payload[0], payload[1], payload[2..]);
    }

    public string Describe() => Error switch
    {
        0 => $"status ${Status:X2}",
        1 => "too many files open",
        KernalFiles.AlreadyOpen => "file already open",
        3 => "file not open",
        4 => "file not found",
        5 => "device not present",
        6 => "not an input file",
        7 => "not an output file",
        8 => "missing file name",
        9 => "illegal device number",
        _ => $"KERNAL error {Error}",
    };
}
