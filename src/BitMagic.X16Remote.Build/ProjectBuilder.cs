using BitMagic.Common;
using BitMagic.Compiler;
using BitMagic.Compiler.Files;
using BitMagic.TemplateEngine.Compiler;
using BitMagic.TemplateEngine.X16;
using Newtonsoft.Json.Linq;

namespace BitMagic.X16Remote.Build;

/// <summary>A line in a source file. <see cref="Line"/> is 1 based, as editors show it.</summary>
public sealed record SourceLine(string Path, int Line);

/// <summary>Which addresses each source line assembled to, and back.</summary>
public sealed class SourceMap
{
    private readonly Dictionary<ushort, SourceLine> _byAddress = [];
    private readonly Dictionary<(string File, int Line), List<ushort>> _byLine = [];
    private readonly Dictionary<string, string> _files = [];
    private readonly Dictionary<ushort, string> _procedures = [];

    /// <summary>Paths compared the way the file system does: without case on Windows.</summary>
    public static string Key(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    internal void Add(ushort address, SourceLine line, string? procedure = null)
    {
        if (procedure != null)
            _procedures.TryAdd(address, procedure);
        _byAddress.TryAdd(address, line);
        var key = (Key(line.Path), line.Line);
        if (!_byLine.TryGetValue(key, out var addresses))
            _byLine[key] = addresses = [];
        if (!addresses.Contains(address))
            addresses.Add(address);
        _files.TryAdd(Key(line.Path), line.Path);
    }

    public SourceLine? Find(ushort address) => _byAddress.GetValueOrDefault(address);

    /// <summary>The procedure an instruction is in, eg "main".</summary>
    public string? ProcedureAt(ushort address) => _procedures.GetValueOrDefault(address);

    /// <summary>The addresses a line assembled to: none for a comment or directive, several for a line a template repeats.</summary>
    public IReadOnlyList<ushort> Addresses(string path, int line) =>
        _byLine.TryGetValue((Key(path), line), out var addresses) ? addresses : [];

    /// <summary>The nearest line at or after <paramref name="line"/> that has code, within <paramref name="lookAhead"/> lines.</summary>
    public (int Line, IReadOnlyList<ushort> Addresses)? NearestCode(string path, int line, int lookAhead = 20)
    {
        for (var i = line; i <= line + lookAhead; i++)
        {
            var addresses = Addresses(path, i);
            if (addresses.Count != 0)
                return (i, addresses);
        }
        return null;
    }

    public IEnumerable<string> Files => _files.Values;
    public int Count => _byAddress.Count;
}

public sealed record BuildResult(byte[] Prg, string MainFile, SourceMap Map, IReadOnlyDictionary<string, int> Symbols, IReadOnlyList<string> Warnings)
{
    /// <summary>The typed variables, for the Locals and Globals views.</summary>
    public ProgramVariables Variables { get; init; } = ProgramVariables.Empty;

    /// <summary>Every file the build makes (the main PRG and each segment with a filename), as BitMagic writes them.</summary>
    public IReadOnlyList<BuildFile> Files { get; init; } = [];

    /// <summary>Where a project.json's "outputFolder" says the files go, or null for a .bmasm on its own.</summary>
    public string? OutputFolder { get; init; }
}

public sealed record BuildFile(string Name, byte[] Data);

/// <summary>
/// Compiles a BitMagic project the way X16D does (template engine, then compiler) and keeps what the
/// debugger needs: the main PRG and where each source line ended up.
/// </summary>
public static class ProjectBuilder
{
    // the template engine keeps shared caches that aren't thread safe, so one build at a time
    private static readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <param name="target">A project.json (its "source" and "compileOptions" are used) or a .bmasm file.</param>
    /// <param name="binFolder">Where compiled templates go, instead of the project's bin folder. Its own folder keeps
    /// it clear of other tools (eg BitMagic's debugger) building the same project.</param>
    public static async Task<BuildResult> BuildAsync(string target, IEmulatorLogger logger, string? binFolder = null)
    {
        await _oneAtATime.WaitAsync();
        try
        {
            return await BuildCoreAsync(target, logger, binFolder);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>
    /// The path cased the way BitMagic's template engine records it (BitMagic.Common's FixFilename: the casing on
    /// disk, with a lowercase drive letter, as VS Code has it). The engine matches file names case sensitively, so
    /// any other casing ("C:\" from a terminal, say) breaks the build: "cannot find file in build state".
    /// </summary>
    internal static string ActualCase(string path) => path.FixFilename();

    private static async Task<BuildResult> BuildCoreAsync(string target, IEmulatorLogger logger, string? binFolder)
    {
        target = ActualCase(Path.GetFullPath(target));
        var basePath = Path.GetDirectoryName(target)!;
        var source = target;
        var options = new CompileOptions();
        string? outputFolder = null;

        if (target.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var json = JObject.Parse(await File.ReadAllTextAsync(target));
            if (json["basePath"]?.Value<string>() is { Length: > 0 } relativeBase)
                basePath = Path.GetFullPath(Path.Combine(basePath, relativeBase));
            source = json["source"]?.Value<string>() ?? throw new InvalidDataException($"'{target}' has no \"source\".");
            source = Path.GetFullPath(Path.Combine(basePath, source));
            if (json["outputFolder"]?.Value<string>() is { Length: > 0 } output)
                outputFolder = Path.GetFullPath(Path.Combine(basePath, output));
            if (json["compileOptions"] is JObject compileOptions)
                options = compileOptions.ToObject<CompileOptions>() ?? options;
        }

        var project = new Project { CompileOptions = options };
        var codeFile = new BitMagicProjectFile(source);
        project.Code = codeFile;
        await codeFile.Load();

        var templateOptions = new TemplateOptions
        {
            BinFolder = binFolder ?? Path.GetFullPath(Path.Combine(basePath, string.IsNullOrWhiteSpace(options.BinFolder) ? "bin" : options.BinFolder)),
            Rebuild = options.Rebuild,
            BasePath = basePath,
            Names = new BuildNames(basePath),
        };
        Directory.CreateDirectory(templateOptions.BinFolder);

        var engine = CsasmEngine.CreateEngine();
        var templateResult = await engine.ProcessFile(codeFile, source, templateOptions, logger);
        templateResult.SetName(Path.GetFileNameWithoutExtension(source) + ".generated.bmasm");
        templateResult.SetParentAndMap(codeFile);
        project.Code = templateResult;

        var compiler = new BitMagic.Compiler.Compiler(project, new DebugActionManager(), logger);
        var result = await compiler.Compile();

        var main = result.Data.Values.FirstOrDefault(i => i.IsMain) ?? throw new InvalidDataException("The build made no main file.");
        var prg = main.ToArray();
        if (!main.HasHeader)
        {
            // add the load address, from the main segment
            var start = result.State.Segments.Values.FirstOrDefault(s => s.Name == main.SegmentName)?.StartAddress ?? 0x0801;
            prg = [(byte)start, (byte)(start >> 8), .. prg];
        }

        var variables = new ProgramVariables(GlobalVariables(result.State));
        var files = result.Data.Values
            .Where(i => !string.IsNullOrEmpty(i.FileName) && !i.FileName.StartsWith(':'))
            // the main file is named after the source ("debug.prg"); X16D writes it in capitals, as the X16 shows it
            .Select(i => new BuildFile(i.IsMain ? i.FileName.ToUpperInvariant() : i.FileName, i.ToArray()))
            .ToList();
        return new BuildResult(prg, main.FileName, MapSource(result.State, variables), Symbols(result.State), result.Warnings)
        {
            Variables = variables,
            Files = files,
            OutputFolder = outputFolder,
        };
    }

    private static SourceMap MapSource(CompileState state, ProgramVariables variables)
    {
        var map = new SourceMap();
        foreach (var segment in state.Segments.Values)
            foreach (var procedure in segment.DefaultProcedure.Values)
                Walk(procedure, map, variables);
        return map;
    }

    private static void Walk(Procedure procedure, SourceMap map, ProgramVariables variables)
    {
        IReadOnlyList<ProgramVariable>? locals = null;
        foreach (var line in procedure.Data)
        {
            if (!line.CanStep || line.Data.Length == 0 || line.Address is < 0 or > 0xffff)
                continue;
            if (Resolve(line.Source) is { } source)
                map.Add((ushort)line.Address, source, procedure.Anonymous ? null : procedure.Name);
            locals ??= SafeLocals(procedure);
            variables.AddLocals((ushort)line.Address, locals);
        }

        foreach (var child in procedure.Procedures)
            Walk(child, map, variables);
    }

    // variables are a nicety; a build is still usable without them
    private static IReadOnlyList<ProgramVariable> SafeLocals(Procedure procedure)
    {
        try
        {
            return ProgramVariables.Locals(procedure);
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>Each of the compiler's scopes, as BitMagic's Globals shows them.</summary>
    private static IReadOnlyList<VariableGroup> GlobalVariables(CompileState state)
    {
        try
        {
            var seen = new HashSet<Variables>();
            return state.ScopeFactory.AllScopes
                .Where(s => seen.Add(s.Variables))
                .Select(s => ProgramVariables.Tree(s.Variables))
                .OfType<VariableGroup>()
                .ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Follows a line in generated code back through the template engine's maps to the file it was
    /// written in. Each generated line records the line and the index of the file (in Parents) it came from.
    /// </summary>
    internal static SourceLine? Resolve(SourceFilePosition position)
    {
        var file = position.SourceFile;
        // the compiler's line numbers are 1 based, the parent maps are 0 based; work in 0 based
        var index = position.LineNumber - 1;

        for (var depth = 0; file != null && !file.ActualFile && depth < 16; depth++)
        {
            if (index < 0 || index >= file.ParentMap.Count)
                return null;
            var parent = file.ParentMap[index];
            if (parent.relativeId < 0 || parent.relativeId >= file.Parents.Count)
                return null;
            file = file.Parents[parent.relativeId];
            index = parent.relativeLineNumber;
        }

        return file != null && file.ActualFile && index >= 0 ? new SourceLine(file.Path, index + 1) : null;
    }

    /// <summary>Labels and constants by their full name (eg "Main:add_one"), for evaluating.</summary>
    private static IReadOnlyDictionary<string, int> Symbols(CompileState state)
    {
        var symbols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (name, variable) in state.Globals.GetChildVariables(""))
                symbols.TryAdd(name, variable.Value);
        }
        catch (Exception)
        {
            // symbols are a nicety; a build is still usable without them
        }
        return symbols;
    }
}

/// <summary>Sends the build's messages somewhere, eg the debug console.</summary>
public sealed class ActionLogger(Action<string> write) : IEmulatorLogger
{
    public void Log(string message) => write(message);
    public void LogLine(string message) => write(message + "\n");
    public void LogError(string message) => write(message + "\n");
    public void LogError(string message, ISourceFile source, int lineNumber) => write($"{source.Path}({lineNumber}): {message}\n");
}
