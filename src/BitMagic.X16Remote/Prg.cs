using System.Text;

namespace BitMagic.X16Remote;

public static class Prg
{
    /// <summary>
    /// The load address, the data and where to start: the SYS address if it's a BASIC stub at $0801,
    /// otherwise the load address.
    /// </summary>
    public static (ushort Load, byte[] Data, ushort Entry) Parse(byte[] prg)
    {
        if (prg.Length < 3)
            throw new ArgumentException("A PRG needs a load address and at least one byte.");
        var load = (ushort)(prg[0] | (prg[1] << 8));
        var data = prg[2..];
        var entry = load == 0x0801 ? SysAddress(data) ?? load : load;
        return (load, data, entry);
    }

    /// <summary>The address in a "10 SYS 2061" style first line, if there is one.</summary>
    public static ushort? SysAddress(byte[] basic)
    {
        // next line pointer (2), line number (2), then tokens; SYS is $9e
        if (basic.Length < 6)
            return null;
        var i = 4;
        while (i < basic.Length && basic[i] == ' ')
            i++;
        if (i >= basic.Length || basic[i] != 0x9e)
            return null;
        i++;
        var digits = new StringBuilder();
        while (i < basic.Length && (basic[i] == ' ' || basic[i] == '('))
            i++;
        while (i < basic.Length && basic[i] is >= (byte)'0' and <= (byte)'9')
            digits.Append((char)basic[i++]);
        return ushort.TryParse(digits.ToString(), out var address) ? address : null;
    }
}
