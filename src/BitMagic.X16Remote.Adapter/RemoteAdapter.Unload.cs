using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json;

namespace BitMagic.X16Remote.Adapter;

/// <summary>
/// Taking the debugger off the X16: the custom request "x16Unload" in any session, or a session launched
/// with "unload": true, which connects, unloads and ends. A running program is paused first, then carries
/// on without the debugger; with nothing part way through the X16 goes back to BASIC.
/// </summary>
internal sealed partial class RemoteAdapter
{
    private bool _unloadOnConnect;
    private bool _unloaded;

    private void RegisterUnloadRequest()
    {
        Protocol.RegisterRequestType<UnloadRequest, UnloadArguments, UnloadResponse>(responder => _ = HandleUnloadAsync(responder));
    }

    private async Task HandleUnloadAsync(IRequestResponder<UnloadArguments, UnloadResponse> responder)
    {
        try
        {
            responder.SetResponse(new UnloadResponse { Message = await UnloadAsync() });
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException)
        {
            responder.SetError(new ProtocolException(e.Message));
        }
    }

    private async Task<string> UnloadAsync()
    {
        var debugger = _debugger ?? throw new InvalidOperationException("The X16 hasn't connected yet.");
        if (_running is { } running)
        {
            await debugger.PauseAsync();
            if (await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(3))) != running)
                throw new InvalidOperationException("The X16 didn't stop to be unloaded: its interrupts may be off. Press its NMI button, then try again.");
        }

        var idle = debugger.AtExit;
        await _fileGate.WaitAsync();
        try
        {
            await debugger.UnloadAsync(_closing.Token);
        }
        finally
        {
            _fileGate.Release();
        }
        _unloaded = true;
        var message = idle
            ? "The debugger is unloaded from the X16, which is back at BASIC. Run DEBUG.PRG to load it again."
            : "The debugger is unloaded from the X16, and the program carries on without it.";
        Log(message + "\n");
        Close();
        Protocol.SendEvent(new TerminatedEvent());
        return message;
    }
}

internal sealed class UnloadRequest : DebugRequestWithResponse<UnloadArguments, UnloadResponse>
{
    public UnloadRequest() : base("x16Unload") { }
}

internal sealed class UnloadArguments : DebugRequestArguments { }

internal sealed class UnloadResponse : ResponseBody
{
    [JsonProperty("message")] public string? Message { get; set; }
}
