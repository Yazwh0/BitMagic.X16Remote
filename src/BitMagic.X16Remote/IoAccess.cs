using System.Globalization;

namespace BitMagic.X16Remote;

/// <summary>
/// Which parts of the I/O area ($9F00-$9FFF) the debugger may read and write as memory. None by default: reading a
/// register can change it (VERA's data ports move on, a FIFO pops, a status bit clears). Ranges are opted into, for
/// hardware the person is debugging. The WiFi card is never allowed, as it's the link to the PC.
/// </summary>
public sealed class IoAccess
{
    public const int IoStart = 0x9f00;
    public const int IoEnd = 0x9fff;
    public const int WifiStart = 0x9fe0;
    public const int WifiEnd = 0x9fef;

    private readonly List<(int Start, int End)> _ranges;

    public static readonly IoAccess None = new([]);

    private IoAccess(List<(int Start, int End)> ranges) => _ranges = ranges;

    public IReadOnlyList<(int Start, int End)> Ranges => _ranges;

    public static bool IsIo(int address) => address is >= IoStart and <= IoEnd;

    /// <summary>Whether the byte at <paramref name="address"/> can be read or written: anything outside I/O, or in a range given.</summary>
    public bool Allows(int address) =>
        !IsIo(address) || (address is < WifiStart or > WifiEnd && _ranges.Any(r => address >= r.Start && address <= r.End));

    public bool AllowsAll(int address, int length)
    {
        for (var i = 0; i < length; i++)
            if (!Allows(address + i))
                return false;
        return true;
    }

    /// <summary>
    /// Ranges such as "$9F60-$9F7F", "0x9F60-0x9F7F", "9F60-9F7F" or a single "$9F60". Each must be in the I/O area,
    /// and none can include the WiFi card ($9FE0-$9FEF).
    /// </summary>
    public static IoAccess Parse(IEnumerable<string>? ranges)
    {
        var parsed = new List<(int, int)>();
        foreach (var text in ranges ?? [])
        {
            var parts = text.Split('-', StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 2 || !TryHex(parts[0], out var start) || !TryHex(parts[^1], out var end))
                throw new ArgumentException($"'{text}' isn't an I/O range. Write it like \"$9F60-$9F7F\", or \"$9F60\" for one address.");
            if (end < start)
                (start, end) = (end, start);
            if (!IsIo(start) || !IsIo(end))
                throw new ArgumentException($"'{text}' isn't in the I/O area, $9F00-$9FFF. Memory outside it can always be read.");
            if (start <= WifiEnd && end >= WifiStart)
                throw new ArgumentException($"'{text}' includes the WiFi card at ${WifiStart:X4}-${WifiEnd:X4}, which is the debugger's link to the PC.");
            parsed.Add((start, end));
        }
        return new IoAccess(parsed);
    }

    private static bool TryHex(string text, out int value)
    {
        text = text.Trim();
        if (text.StartsWith('$'))
            text = text[1..];
        else if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];
        return int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    public override string ToString() =>
        _ranges.Count == 0 ? "none" : string.Join(", ", _ranges.Select(r => r.Start == r.End ? $"${r.Start:X4}" : $"${r.Start:X4}-${r.End:X4}"));
}
