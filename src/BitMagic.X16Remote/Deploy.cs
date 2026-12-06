using System.Text;

namespace BitMagic.X16Remote;

/// <summary>
/// Writes DEBUG.PRG, DBGSTUB.BIN and DBGTRAMP.BIN with the settings patched into the loader's
/// config block ("X16RCFG", bank, 64 byte "host:port", 64 byte fallback "host:port").
/// </summary>
public static class Deploy
{
    public const int DialLength = 64;
    private static readonly byte[] Signature = "X16RCFG"u8.ToArray();

    public static readonly string[] Files = ["DEBUG.PRG", "DBGSTUB.BIN", "DBGTRAMP.BIN"];

    /// <summary>
    /// The address to dial, as text, which DEBUG.PRG reads in place of its config block when it's on the card:
    /// "host:port", or "host" for port 6464, then optionally a space and a second one to try when the first
    /// doesn't answer. Edited on the PC to point an SD card at a different machine.
    /// </summary>
    public const string HostFile = "DEBUGHOST.TXT";

    /// <summary>The longest host:port DEBUGHOST.TXT can hold, each (the loader's HOST_MAX).</summary>
    public const int HostFileLength = 58;

    /// <summary>Everything written to the card.</summary>
    public static IEnumerable<string> AllFiles => Files.Append(HostFile);

    public static string HostFileText(string host, int port, string? fallback = null)
    {
        var text = Dial(host, port, HostFileLength);
        if (fallback != null)
            text += " " + Dial(fallback, port, HostFileLength);
        return text + "\r\n";
    }

    private static string Dial(string host, int port, int max)
    {
        var dial = $"{host}:{port}";
        if (dial.Length > max || dial.Any(c => c <= ' ' || c > '~'))
            throw new ArgumentException($"'{dial}' is too long or has spaces in: the most is {max} characters.");
        return dial;
    }

    /// <param name="handler">
    /// Where the loader puts the debugger's 23 byte handler in fixed RAM, or null to let it choose ($0342 on R47 and
    /// later, $07E9 at the top of golden RAM on R46 and earlier). For a program that needs the RAM it would take.
    /// </param>
    public static byte[] Configure(byte[] loader, byte bank, string host, int port, string? fallback = null, ushort? handler = null)
    {
        var at = loader.AsSpan().IndexOf(Signature);
        if (at < 0)
            throw new InvalidDataException("DEBUG.PRG has no X16RCFG block.");
        if (bank == 0)
            throw new ArgumentException("Bank 0 belongs to the KERNAL.", nameof(bank));
        if (handler != null)
            CheckHandler(handler.Value);

        var result = (byte[])loader.Clone();
        var config = at + Signature.Length;
        if (config + 1 + DialLength * 2 > result.Length)
            throw new InvalidDataException("DEBUG.PRG's X16RCFG block is from an older version, with no room for a fallback.");
        result[config] = bank;
        Array.Clear(result, config + 1, DialLength * 2);
        Encoding.ASCII.GetBytes(Dial(host, port, DialLength - 1)).CopyTo(result, config + 1);
        if (fallback != null)
            Encoding.ASCII.GetBytes(Dial(fallback, port, DialLength - 1)).CopyTo(result, config + 1 + DialLength);

        // the handler's address follows: 0 for the loader to choose
        var handlerAt = config + 1 + DialLength * 2;
        if (handlerAt + 2 <= result.Length)
        {
            result[handlerAt] = (byte)(handler ?? 0);
            result[handlerAt + 1] = (byte)((handler ?? 0) >> 8);
        }
        else if (handler != null)
            throw new InvalidDataException("DEBUG.PRG's X16RCFG block is from an older version, with no room for the handler's address.");
        return result;
    }

    /// <summary>The handler's size: what has to stay in fixed RAM (see the TRAMP segment in debug.bmasm).</summary>
    public const int HandlerSize = 23;

    /// <summary>The handler has to be in fixed RAM, clear of zero page, the stack and the I/O area, and not banked.</summary>
    public static void CheckHandler(ushort address)
    {
        if (address < 0x0200 || address + HandlerSize > 0x9f00)
            throw new ArgumentException($"The handler can't go at ${address:X4}: it needs {HandlerSize} bytes of fixed RAM between $0200 and $9EFF (not zero page, the stack, I/O or the banks).");
    }

    /// <summary>"$07E9", "0x07E9" or "2025"; empty or "auto" for the loader to choose.</summary>
    public static ushort? ParseHandler(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;
        var ok = text.StartsWith('$') ? ushort.TryParse(text[1..], System.Globalization.NumberStyles.HexNumber, null, out var value)
            : text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? ushort.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, null, out value)
            : ushort.TryParse(text, out value);
        if (!ok)
            throw new ArgumentException($"'{text}' isn't an address for the handler. Write it like $07E9, or leave it empty for the debugger to choose.");
        CheckHandler(value);
        return value;
    }

    public static void Write(string sourceFolder, string destinationFolder, byte bank, string host, int port, string? fallback = null, ushort? handler = null)
    {
        if (handler != null)
            CheckHandler(handler.Value);
        var hostText = HostFileText(host, port, fallback);
        Directory.CreateDirectory(destinationFolder);
        File.WriteAllText(Path.Combine(destinationFolder, HostFile), hostText, Encoding.ASCII);
        foreach (var file in Files)
        {
            var data = File.ReadAllBytes(Path.Combine(sourceFolder, file));
            if (file == "DEBUG.PRG")
                data = Configure(data, bank, host, port, fallback, handler);
            File.WriteAllBytes(Path.Combine(destinationFolder, file), data);
        }
    }
}
