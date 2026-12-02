using BitMagic.Common;
using BitMagic.Compiler;
using System.Globalization;
using System.Text;

namespace BitMagic.X16Remote.Build;

/// <summary>A typed variable in the program (a .var, .padvar or .constvar), at a fixed address.</summary>
public sealed record ProgramVariable(string Name, int Address, VariableDataType Type, int Length, bool Array)
{
    /// <summary>Bytes in one element.</summary>
    public int ElementSize => Type switch
    {
        VariableDataType.Short or VariableDataType.Ushort => 2,
        VariableDataType.Int or VariableDataType.Uint => 4,
        VariableDataType.Long or VariableDataType.Ulong => 8,
        VariableDataType.FixedStrings => Math.Max(1, Length),
        VariableDataType.Ptr or >= VariableDataType.BytePtr => 2,
        _ => 1,
    };

    public int Count => Array ? Math.Max(0, Length) : 1;

    public int ElementAddress(int index) => Address + index * ElementSize;

    /// <summary>The type as the BitMagic debugger shows it, eg "byte" or "ushort ptr".</summary>
    public string TypeText => Type switch
    {
        VariableDataType.Byte => "byte",
        VariableDataType.Sbyte => "sbyte",
        VariableDataType.Short => "short",
        VariableDataType.Ushort => "ushort",
        VariableDataType.Int => "int",
        VariableDataType.Uint => "uint",
        VariableDataType.Long => "long",
        VariableDataType.Ulong => "ulong",
        VariableDataType.Ptr => "ptr",
        VariableDataType.BytePtr => "byte ptr",
        VariableDataType.SbytePtr => "sbyte ptr",
        VariableDataType.ShortPtr => "short ptr",
        VariableDataType.UshortPtr => "ushort ptr",
        VariableDataType.IntPtr => "int ptr",
        VariableDataType.UintPtr => "uint ptr",
        VariableDataType.LongPtr => "long ptr",
        VariableDataType.UlongPtr => "ulong ptr",
        VariableDataType.StringPtr or VariableDataType.FixedStringsPtr => "string ptr",
        _ => "string",
    };

    /// <summary>Whether a plain number can be written to it (not strings, nor the pointers that show "address -> value").</summary>
    public bool Writable => Type is VariableDataType.Byte or VariableDataType.Sbyte or VariableDataType.Short or VariableDataType.Ushort
        or VariableDataType.Int or VariableDataType.Uint or VariableDataType.Long or VariableDataType.Ulong or VariableDataType.Ptr;

    /// <summary>
    /// The value of element <paramref name="index"/>, formatted as the BitMagic debugger does. <paramref name="read"/>
    /// reads memory from the X16 and returns null for memory that can't be read (eg I/O).
    /// </summary>
    public string Format(Func<int, int, byte[]?> read, int index = 0)
    {
        var at = ElementAddress(index);
        if (Type is VariableDataType.String or VariableDataType.FixedStrings)
            return Text(read, at) ?? "(unreadable)";

        if (Type >= VariableDataType.BytePtr)
        {
            if (Number(read, at, 2) is not { } target)
                return "(unreadable)";
            var pointee = Type switch
            {
                VariableDataType.StringPtr or VariableDataType.FixedStringsPtr => Text(read, (int)target),
                _ => Number(read, (int)target, PointeeSize) is { } value ? Show(PointeeType, value) : null,
            };
            return $"0x{target:X4} -> {pointee ?? "(unreadable)"}";
        }

        return Number(read, at, ElementSize) is { } number ? Show(Type, number) : "(unreadable)";
    }

    /// <summary>The bytes to write for <paramref name="text"/> ($FF, 0xFF or 255), or null if it isn't a number.</summary>
    public byte[]? Encode(string text)
    {
        if (!Writable || !TryParse(text, out var value))
            return null;
        var bytes = new byte[ElementSize];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(value >> (i * 8));
        return bytes;
    }

    private VariableDataType PointeeType => Type switch
    {
        VariableDataType.BytePtr => VariableDataType.Byte,
        VariableDataType.SbytePtr => VariableDataType.Sbyte,
        VariableDataType.CharPtr => VariableDataType.Byte,
        VariableDataType.ShortPtr => VariableDataType.Short,
        VariableDataType.UshortPtr => VariableDataType.Ushort,
        VariableDataType.IntPtr => VariableDataType.Int,
        VariableDataType.UintPtr => VariableDataType.Uint,
        VariableDataType.LongPtr => VariableDataType.Long,
        VariableDataType.UlongPtr => VariableDataType.Ulong,
        _ => VariableDataType.Byte,
    };

    private int PointeeSize => new ProgramVariable("", 0, PointeeType, 0, false).ElementSize;

    private static ulong? Number(Func<int, int, byte[]?> read, int address, int size)
    {
        if (address < 0 || address + size > 0x10000 || read(address, size) is not { } bytes || bytes.Length < size)
            return null;
        ulong value = 0;
        for (var i = size - 1; i >= 0; i--)
            value = (value << 8) | bytes[i];
        return value;
    }

    private static string Show(VariableDataType type, ulong value) => type switch
    {
        VariableDataType.Byte => $"0x{value:X2}",
        VariableDataType.Sbyte => $"{(sbyte)value}",
        VariableDataType.Short => $"{(short)value}",
        VariableDataType.Ushort or VariableDataType.Ptr => $"0x{value:X4}",
        VariableDataType.Int => $"{(int)value}",
        VariableDataType.Uint => $"0x{value:X8}",
        VariableDataType.Long => $"{(long)value}",
        VariableDataType.Ulong => $"0x{value:X16}",
        _ => $"{value}",
    };

    private const int MaxString = 80;

    /// <summary>A string: zero terminated, or Length characters for a fixed string.</summary>
    private string? Text(Func<int, int, byte[]?> read, int address)
    {
        var fixedLength = Type is VariableDataType.FixedStrings or VariableDataType.FixedStringsPtr ? Length : 0;
        var wanted = Math.Min(fixedLength > 0 ? fixedLength : MaxString, 0x10000 - address);
        if (wanted <= 0 || read(address, wanted) is not { } bytes)
            return null;

        var text = new StringBuilder();
        foreach (var b in bytes)
        {
            if (b == 0 && fixedLength == 0)
                break;
            text.Append(b is >= 0x20 and < 0x7f ? (char)b : '.');
        }
        return text.ToString();
    }

    public static bool TryParse(string text, out long value)
    {
        text = text.Trim();
        if (text.StartsWith('$'))
            return long.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        if (text.StartsWith('-'))
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        var ok = ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsigned);
        value = unchecked((long)unsigned);
        return ok;
    }
}

/// <summary>A scope or procedure's variables, and the ones inside it, as BitMagic's Globals shows them.</summary>
public sealed record VariableGroup(string Name, IReadOnlyList<ProgramVariable> Variables, IReadOnlyList<VariableGroup> Groups);

/// <summary>The program's variables: the Globals tree, and the Locals for each procedure's code.</summary>
public sealed class ProgramVariables
{
    private readonly Dictionary<ushort, IReadOnlyList<ProgramVariable>> _locals = [];

    public static readonly ProgramVariables Empty = new([]);

    public ProgramVariables(IReadOnlyList<VariableGroup> globals) => Globals = globals;

    /// <summary>The compiler's scopes, each with its procedures inside it.</summary>
    public IReadOnlyList<VariableGroup> Globals { get; }

    /// <summary>The variables of the procedure the code at <paramref name="address"/> is in, and of those it's in.</summary>
    public IReadOnlyList<ProgramVariable> LocalsAt(ushort address) => _locals.TryGetValue(address, out var found) ? found : [];

    internal void AddLocals(ushort address, IReadOnlyList<ProgramVariable> locals) => _locals.TryAdd(address, locals);

    // The same rules as BitMagic's debugger (IAsmVariableExtensions.ShowInVariables): constants, procedures,
    // segments and labels are names, not data, and some variables opt out. Debugger expressions (.debugalias) need
    // BitMagic's expression evaluator, so they're left out here.
    internal static bool Show(IAsmVariable variable) =>
        variable.VariableType != VariableType.DebuggerExpression
        && variable.VariableDataType is not (VariableDataType.Constant or VariableDataType.ProcStart or VariableDataType.ProcEnd
            or VariableDataType.SegmentStart or VariableDataType.LabelPointer)
        && variable is not AsmVariable { HideInVariables: true };

    internal static ProgramVariable From(string name, IAsmVariable variable) =>
        new(name, variable.Value, variable.VariableDataType, variable.Length, variable.Array);

    internal static IReadOnlyList<ProgramVariable> Of(Variables variables) =>
        variables.Values.Where(i => Show(i.Value)).Select(i => From(i.Key, i.Value)).ToList();

    /// <summary>Like BitMagic's Globals: each scope's variables, with the scopes inside it, leaving out empty ones.</summary>
    internal static VariableGroup? Tree(Variables variables)
    {
        var groups = variables.Children.Select(Tree).OfType<VariableGroup>().ToList();
        var own = Of(variables);
        return own.Count == 0 && groups.Count == 0 ? null : new VariableGroup(variables.Namespace, own, groups);
    }

    /// <summary>
    /// Like BitMagic's Locals: the procedure's variables and those of the procedures it's in, but not the top level
    /// ones (they're in Globals) unless the code is at the top level.
    /// </summary>
    internal static IReadOnlyList<ProgramVariable> Locals(Procedure procedure)
    {
        var top = procedure;
        while (top.Parent != null)
            top = top.Parent;

        var found = new List<ProgramVariable>();
        var done = new HashSet<string>();
        for (var s = procedure; s != null; s = s.Parent)
        {
            if (s != procedure && s.Variables == top.Variables)
                break;
            foreach (var (name, variable) in s.Variables.Values)
                if (Show(variable) && done.Add(name))
                    found.Add(From(name, variable));
        }
        return found;
    }
}
