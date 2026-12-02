# BitMagic X16 Remote

Debug BitMagic programs on a real Commander X16, from VS Code, over the X16's WiFi card.
Breakpoints go on source lines as normal; the X16's screen and VRAM are left alone while it's
stopped.

## What you get

- Breakpoints by source line (and by address in the disassembly view).
- Step over, into and out, continue and pause. The X16's NMI button stops the program too.
- The same variables layout as the BitMagic emulator's debugger: CPU (registers and flags), Kernal
  (R0-R15), Locals and Globals (your `.var` and `.padvar` data, typed and read from the X16).
  Numbers can be changed. The call stack comes from the JSRs on the X16's stack.
- Your own hardware's registers: list the parts of the I/O area the debugger may read and write in
  `ioAccess` (eg `["$9F60-$9F6F"]`), and an I/O view shows every named register there. The WiFi card
  is never touched.
- Memory and disassembly views, and hovering over a label to see its address and value.
- The program is built, uploaded and run each time you press F5.

## Setting up

1. Save your WiFi network on the card (once), in a terminal program on the X16:
   `ATW"YourNetwork,YourPassword"`, then `AT&W`.
2. Run **X16 Remote: Write the Debugger to an SD Card** and pick the SD card (or a folder to copy
   to it) and this PC's address or name. It writes `DEBUG.PRG`, `DBGSTUB.BIN`, `DBGTRAMP.BIN` and
   `DEBUGHOST.TXT`.
3. On the X16, `LOAD "DEBUG.PRG"` and `RUN`. It shows the address it's dialling, and keeps trying
   to reach VS Code until you start debugging.

### Changing the PC's address

`DEBUGHOST.TXT` on the card holds the address the X16 dials, as one line: `192.168.1.10:6464`, or
`mypc.lan:6464` for a name (it keeps working when the PC's address changes, if your router knows the
name). Without a port it's 6464. Edit it in any text editor, or run **X16 Remote: Change the PC
Address on an SD Card**.

### When it can't connect

The X16's screen says what's wrong:

- `NO WIFI CARD FOUND AT $9FE0`: the card isn't fitted or isn't seen.
- `THE WIFI CARD ISN'T ANSWERING`: the card is there but not replying.
- `NO ANSWER FROM THE PC`: the card is working, but nothing answered at that address. Connect
  from VS Code (start debugging, or open the X16 SD Card view), and check the address, that both
  are on the same network, and that Windows Firewall lets `dotnet` accept connections on the port.

VS Code says what it's waiting for too, and after 30 seconds lists what to check.

## Debugging

Add this to `.vscode/launch.json` (or just press F5 in a folder with a `project.json`):

```json
{
    "type": "x16remote",
    "request": "launch",
    "name": "Debug on the X16",
    "program": "${workspaceFolder}/project.json"
}
```

Press F5. VS Code builds the project, waits for the X16, uploads the program and runs it. When you
stop debugging, the X16 holds the program where it was and waits for the next session.

`stopOnEntry` stops at the first instruction; `port` changes the port (the default is 6464, set
with `x16remote.port`, and must match what was written to the SD card).

## Settings

- `x16remote.port`: the port the X16 dials in on (6464).
- `x16remote.bank`: the RAM bank the debugger's stub uses on the X16 (63). Your program mustn't use it.
- `x16remote.ioAccess`: parts of the I/O area the debugger may read and write, eg `["$9F60-$9F6F"]`.
  None by default, as reading a register can change it. A launch configuration's `ioAccess` wins.
- `x16remote.dotnetPath`: the `dotnet` to run the adapter with; it needs .NET 10.

## Limits

- The program can't use the WiFi card while it's being debugged.
- Time doesn't stop when it's stopped: timers and audio carry on, and missed interrupts aren't
  replayed.
- A program that replaces the KERNAL's BRK or NMI vectors takes the debugger with it.

## Trying it without an X16

The BitMagic emulator has the WiFi card too. Run `x16/stub/project.json` (in this repo) in the
emulator: its DEBUGHOST.TXT makes the stub dial `127.0.0.1:6464`. Then F5 here with the sample's launch configuration.
