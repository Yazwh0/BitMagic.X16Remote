using BitMagic.X16Remote.Ftp;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json;

namespace BitMagic.X16Remote.Adapter;

/// <summary>
/// The X16's SD card for the extension's file view: one custom request, "x16Files", with an operation,
/// answered with <see cref="X16FileSystem"/>. Only while nothing is part way through on the X16. A session
/// launched with "sdCard": true connects without running anything, just for this.
/// </summary>
internal sealed partial class RemoteAdapter
{
    private bool _sdCardOnly;
    private readonly SemaphoreSlim _fileGate = new(1, 1);

    private void RegisterFileRequests()
    {
        Protocol.RegisterRequestType<FilesRequest, FilesArguments, FilesResponse>(responder => _ = HandleFilesAsync(responder));
    }

    private string? WhyNoFiles()
    {
        if (_debugger == null || _link == null)
            return "The X16 hasn't connected yet.";
        if (!_link.Connected)
            return "The X16 has disconnected.";
        if (_running != null)
            return "The X16 is running a program.";
        if (!_debugger.AtExit)
            return "A program is part way through on the X16, so its KERNAL can't be used for files. Let it finish, or reset the X16 and run DEBUG.PRG again.";
        if (_debugger.State.FrameSp < KernalFiles.MinFrameSp)
            return "The X16's stack is too full to use the KERNAL for files.";
        return null;
    }

    /// <summary>Tells the extension whether the SD card can be shown, eg once the X16 has connected.</summary>
    private void SendFilesState()
    {
        var reason = WhyNoFiles();
        Protocol.SendEvent(new FilesEvent { Available = reason == null, Reason = reason, X16 = _x16Name });
    }

    private async Task HandleFilesAsync(IRequestResponder<FilesArguments, FilesResponse> responder)
    {
        var a = responder.Arguments;
        var response = new FilesResponse { Ok = true };
        try
        {
            if (_link == null)
                throw new RemoteFileException(RemoteFileException.Unavailable, WhyNoFiles() ?? "The X16 hasn't connected yet.");
            var files = new X16FileSystem(_link, _fileGate, WhyNoFiles);
            var path = RemotePath.Combine("/", a.Path ?? "/");
            switch (a.Operation)
            {
                case "list":
                    response.Entries = (await files.ListAsync(path, _closing.Token)).Select(FileEntry.From).ToList();
                    break;
                case "stat":
                    response.Entry = await files.GetAsync(path, _closing.Token) is { } entry ? FileEntry.From(entry) : null;
                    break;
                case "read":
                {
                    var memory = new MemoryStream();
                    await files.ReadAsync(path, memory, _closing.Token);
                    response.Data = Convert.ToBase64String(memory.ToArray());
                    break;
                }
                case "write":
                    await files.WriteAsync(path, new MemoryStream(Convert.FromBase64String(a.Data ?? "")), a.Append, _closing.Token);
                    break;
                case "delete":
                    await files.DeleteAsync(path, _closing.Token);
                    break;
                case "rename":
                    await files.RenameAsync(path, RemotePath.Combine("/", a.NewPath ?? throw new ProtocolException("rename needs newPath")), _closing.Token);
                    break;
                case "mkdir":
                    await files.MakeDirectoryAsync(path, _closing.Token);
                    break;
                case "rmdir":
                    await files.RemoveDirectoryAsync(path, _closing.Token);
                    break;
                case "state":
                    response.Message = WhyNoFiles();
                    break;
                default:
                    throw new ProtocolException($"Unknown file operation '{a.Operation}'.");
            }
        }
        catch (RemoteFileException e)
        {
            response = new FilesResponse { Ok = false, Code = e.Code, Message = e.Message };
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidDataException or InvalidOperationException or FormatException)
        {
            response = new FilesResponse { Ok = false, Code = RemoteFileException.Failed, Message = $"The X16 couldn't do that: {e.Message}" };
        }
        catch (ProtocolException e)
        {
            responder.SetError(e);
            return;
        }
        catch (OperationCanceledException)
        {
            response = new FilesResponse { Ok = false, Code = RemoteFileException.Unavailable, Message = "The session has ended." };
        }
        responder.SetResponse(response);
    }
}

internal sealed class FilesRequest : DebugRequestWithResponse<FilesArguments, FilesResponse>
{
    public FilesRequest() : base("x16Files") { }
}

internal sealed class FilesArguments : DebugRequestArguments
{
    /// <summary>list, stat, read, write, delete, rename, mkdir, rmdir or state.</summary>
    [JsonProperty("operation")] public string Operation { get; set; } = "";
    /// <summary>Absolute, '/' separated.</summary>
    [JsonProperty("path")] public string? Path { get; set; }
    [JsonProperty("newPath")] public string? NewPath { get; set; }
    /// <summary>For write, base64.</summary>
    [JsonProperty("data")] public string? Data { get; set; }
    [JsonProperty("append")] public bool Append { get; set; }
}

internal sealed class FileEntry
{
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("isDirectory")] public bool IsDirectory { get; set; }
    [JsonProperty("size")] public long Size { get; set; }
    /// <summary>Milliseconds since 1970 (local time, as the X16's clock has no zone), or null.</summary>
    [JsonProperty("modified")] public long? Modified { get; set; }

    public static FileEntry From(RemoteEntry entry) => new()
    {
        Name = entry.Name,
        IsDirectory = entry.IsDirectory,
        Size = entry.Size,
        Modified = entry.Modified is { } m ? new DateTimeOffset(DateTime.SpecifyKind(m, DateTimeKind.Local)).ToUnixTimeMilliseconds() : null,
    };
}

internal sealed class FilesResponse : ResponseBody
{
    [JsonProperty("ok")] public bool Ok { get; set; }
    /// <summary>On failure, an FTP style code: 450 not now, 451 failed, 550 not found or refused, 553 bad name.</summary>
    [JsonProperty("code")] public int Code { get; set; }
    [JsonProperty("message")] public string? Message { get; set; }
    [JsonProperty("entries")] public List<FileEntry>? Entries { get; set; }
    [JsonProperty("entry")] public FileEntry? Entry { get; set; }
    [JsonProperty("data")] public string? Data { get; set; }
}

/// <summary>"x16SdCard": whether the SD card can be used now, and if not why.</summary>
internal sealed class FilesEvent : DebugEvent
{
    public FilesEvent() : base("x16SdCard") { }

    [JsonProperty("available")] public bool Available { get; set; }
    [JsonProperty("reason")] public string? Reason { get; set; }
    /// <summary>Which X16 this is: its name on the network, or its address.</summary>
    [JsonProperty("x16")] public string? X16 { get; set; }
}
