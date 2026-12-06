using BitMagic.X16Remote;
using BitMagic.X16Remote.Adapter;

// VS Code starts this and talks DAP over stdin/stdout. The extension also uses it to write the
// debugger to an SD card, or just the address it dials:
//   X16RemoteAdapter deploy <stub folder> <destination> [--bank 63] [--host name or address] [--port 6464]
//   X16RemoteAdapter hostfile <destination> [--host name or address] [--port 6464]
// Without --host, this PC's name is used if the network's DNS knows it, with its address as the fallback.
if (args.Length > 0 && args[0] is "deploy" or "hostfile")
{
    var deploy = args[0] == "deploy";
    var fixedArgs = deploy ? 3 : 2;
    if (args.Length < fixedArgs)
    {
        Console.Error.WriteLine(deploy
            ? "deploy <stub folder> <destination> [--bank 63] [--host name or address] [--port 6464] [--handler $07E9]"
            : "hostfile <destination> [--host name or address] [--port 6464]");
        return 2;
    }
    byte bank = 63;
    string? host = null;
    var port = 6464;
    ushort? handler = null;
    for (var i = fixedArgs; i + 1 < args.Length; i += 2)
    {
        switch (args[i])
        {
            case "--bank": bank = byte.Parse(args[i + 1]); break;
            case "--host": host = args[i + 1]; break;
            case "--port": port = int.Parse(args[i + 1]); break;
            case "--handler":
                try { handler = Deploy.ParseHandler(args[i + 1]); }
                catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
                break;
            default: Console.Error.WriteLine($"Unknown option '{args[i]}'"); return 2;
        }
    }
    try
    {
        string? fallback = null;
        var reason = "";
        if (host == null)
        {
            var choice = await HostAddress.ChooseAsync();
            (host, fallback, reason) = (choice.Primary, choice.Fallback, choice.Reason + " ");
        }
        var destination = args[fixedArgs - 1];
        if (deploy)
            Deploy.Write(args[1], destination, bank, host, port, fallback, handler);
        else
        {
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, Deploy.HostFile), Deploy.HostFileText(host, port, fallback), System.Text.Encoding.ASCII);
        }
        var dialling = $"dialling {host}:{port}{(fallback != null ? $", else {fallback}:{port}" : "")}";
        Console.WriteLine(deploy
            ? $"{reason}Wrote {string.Join(", ", Deploy.AllFiles)} to {destination}: bank {bank}, {dialling}."
            : $"{reason}Wrote {Deploy.HostFile} to {destination}: {dialling}.");
    }
    catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
    return 0;
}

new RemoteAdapter(Console.OpenStandardInput(), Console.OpenStandardOutput()).Run();
return 0;
