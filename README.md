# BitMagic.X16Remote

An on-system debugger for the Commander X16. A small stub on the X16 talks to the host PC over
the WiFi card; the host does the rest. The X16's screen and VRAM are left alone while stopped.

See [plan.md](plan.md) for the design and status.

## Building

- The X16 side: build `x16/stub/project.json` with BitMagic, the x16m MCP's `build_project`, or
  `dotnet run --project src/X16Remote -- build x16/stub/project.json`.
  It writes `DEBUG.PRG`, `DBGSTUB.BIN` and `DBGTRAMP.BIN` to `x16/stub/app`.
- The host: `dotnet build`, `dotnet test tests/BitMagic.X16Remote.Tests`.

## Using it

Put the files on the SD card with your settings:

```
dotnet run --project src/X16Remote -- deploy x16/stub/app <sd card folder> --bank 63 --host 192.168.1.10 --port 6464
```

This also writes `DEBUGHOST.TXT`, one line of `host:port` that `DEBUG.PRG` dials in place of the
address patched into it. Edit it to point the card at another machine (a name works too, and without
a port it's 6464).

Start the host, then `LOAD "DEBUG.PRG"` and `RUN` on the X16:

```
dotnet run --project src/X16Remote -- --port 6464
```

Once the X16 has connected, type `help` for the commands: registers, memory, disassembly,
breakpoints, step into/over/out, continue, pause, VRAM (`vm`/`vw`) and `run file.prg`. Press the
NMI button to stop a running program.

If the network drops, the X16 holds the program, redials, and carries on when the host is back.

## VS Code

`vscode/` is a VS Code extension, **BitMagic X16 Remote** (debug type `x16remote`), so you can
debug in VS Code as normal: breakpoints on source lines, stepping, registers, memory and
disassembly. It runs the debug adapter in `src/BitMagic.X16Remote.Adapter`, which builds the
project with BitMagic's compiler, waits for the X16 to dial in, uploads the program and runs it.
See [vscode/README.md](vscode/README.md).

To try it from this repo:

1. `dotnet build`, then in `vscode/`: `npm install` and `npm run compile`.
2. Open `vscode/` in VS Code and press F5 (Run Extension). It opens `x16/sample`.
3. Start the stub: run `x16/stub/project.json` in the BitMagic emulator (its DEBUGHOST.TXT makes it dial `127.0.0.1`), or
   `RUN` `DEBUG.PRG` on a real X16.
4. In the new window, set a breakpoint in `sample.bmasm` and press F5.

To package it: `dotnet build src/BitMagic.X16Remote.Adapter -c Release`, then in `vscode/`
`npm run vscode:prepublish` and `npx @vscode/vsce package`.

## Releasing

`.github/workflows/workflow.yml` builds and tests every push and pull request, against BitMagic's NuGet
packages (`BitMagicPackageVersion` in `Directory.Build.props`). It builds the X16 side with
`x16remote build`, so it needs no X16D. A tag like `v0.2.0` publishes that version:

- NuGet: `BitMagic.X16Remote` (the protocol and debugger), `BitMagic.X16Remote.Build` (the in-process
  build) and `BitMagic.X16Remote.Tool` (the `x16remote` tool, with the X16 side inside it).
- The extension, to the VS Marketplace and Open VSX.

The end-to-end tests don't run in CI, as they need the stub running in the emulator. Before tagging, run
`x16/stub/project.json` in BitMagic's emulator and then `X16REMOTE_E2E=1 dotnet test tests/BitMagic.X16Remote.Tests`.
To check a build against the packages rather than a BitMagic checkout, add `-p:UseLocalBitMagic=false`.
