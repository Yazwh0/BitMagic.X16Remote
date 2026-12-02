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

    public static byte[] Configure(byte[] loader, byte bank, string host, int port, string? fallback = null)
    {
        var at = loader.AsSpan().IndexOf(Signature);
        if (at < 0)
            throw new InvalidDataException("DEBUG.PRG has no X16RCFG block.");
        if (bank == 0)
            throw new ArgumentException("Bank 0 belongs to the KERNAL.", nameof(bank));

        var result = (byte[])loader.Clone();
        var config = at + Signature.Length;
        if (config + 1 + DialLength * 2 > result.Length)
            throw new InvalidDataException("DEBUG.PRG's X16RCFG block is from an older version, with no room for a fallback.");
        result[config] = bank;
        Array.Clear(result, config + 1, DialLength * 2);
        Encoding.ASCII.GetBytes(Dial(host, port, DialLength - 1)).CopyTo(result, config + 1);
        if (fallback != null)
            Encoding.ASCII.GetBytes(Dial(fallback, port, DialLength - 1)).CopyTo(result, config + 1 + DialLength);
        return result;
    }

    public static void Write(string sourceFolder, string destinationFolder, byte bank, string host, int port, string? fallback = null)
    {
        var hostText = HostFileText(host, port, fallback);
        Directory.CreateDirectory(destinationFolder);
        File.WriteAllText(Path.Combine(destinationFolder, HostFile), hostText, Encoding.ASCII);
        foreach (var file in Files)
        {
            var data = File.ReadAllBytes(Path.Combine(sourceFolder, file));
            if (file == "DEBUG.PRG")
                data = Configure(data, bank, host, port, fallback);
            File.WriteAllBytes(Path.Combine(destinationFolder, file), data);
        }
    }
}
