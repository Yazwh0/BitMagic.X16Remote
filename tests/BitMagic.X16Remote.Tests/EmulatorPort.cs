namespace BitMagic.X16Remote.Tests;

/// <summary>
/// The port the end-to-end tests wait on: not the usual 6464, so a real X16 on the network that's dialling this
/// PC can't connect to a test (and have programs run, and its SD card written, by it). The stub project the tests
/// use (x16/stub, its DEBUGHOST.TXT) dials this port.
/// </summary>
internal static class EmulatorPort
{
    public const int Port = 6465;
}
