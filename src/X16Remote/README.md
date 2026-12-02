# x16remote

Debug programs on a real Commander X16 from a terminal, over the X16's WiFi card, and serve its SD
card over FTP. It's the command line side of [BitMagic X16 Remote](https://bitmagic.org/remote/),
for scripts, CI, or a machine without VS Code.

```
dotnet tool install -g BitMagic.X16Remote.Tool
```

It needs the .NET 10 runtime, and an X16 with the WiFi card (ZiModem firmware) on the same network.

> **Preview.** So far it's been tested against the BitMagic emulator's WiFi card, but not yet on a real
> X16. If something doesn't work on yours, please
> [open an issue](https://github.com/Yazwh0/BitMagic.X16Remote/issues).

## Put the debugger on the SD card

```
x16remote deploy E:\
```

Writes `DEBUG.PRG`, `DBGSTUB.BIN`, `DBGTRAMP.BIN` and `DEBUGHOST.TXT` to the SD card (or any folder).
The X16 dials this PC's name if your network's DNS knows it, with its address as the fallback, else
just the address. `--host` and `--port` give your own; `--bank` moves the debugger out of RAM bank 63.

To point a card that already has the debugger at another PC, write just `DEBUGHOST.TXT`:

```
x16remote hostfile E:\ --host mypc.lan
```

On the X16, `LOAD "DEBUG.PRG"` and `RUN`. It keeps dialling until the PC answers; press a key to give up.

## Debug

```
x16remote
```

Waits for the X16 to dial in, then takes commands (`help` lists them):

| Command | Description |
| ------- | ----------- |
| `r` | Registers. |
| `m addr [len]` / `w addr bytes...` | Read or write memory. |
| `vm addr [len]` / `vw addr bytes...` | Read or write VRAM. |
| `d [addr] [count]` | Disassemble. |
| `set reg value` | Set `A`, `X`, `Y`, `P`, `PC`, `RAMBANK` or `ROMBANK`. |
| `b addr [bank]` / `bc addr [bank]` / `bl` | Set, clear and list breakpoints. |
| `s` / `n` / `o` | Step into, over and out. |
| `c` / `go` / `p` / `wait` | Continue, continue in the background, pause, wait for the stop. |
| `run file.prg [&]` | Load a PRG and start it. |
| `ls [folder]` / `get file [local]` / `put local [file]` | List the SD card, and copy files from and to it. |
| `dos command` | Send a CMDR-DOS command, eg `dos MD//:GAMES`. |
| `unload` | Take the debugger off the X16: back to BASIC, or a stopped program carries on. |
| `q` | Quit. The debugger stays on the X16 and waits for the next session. |

`--script file` runs commands from a file instead. `--io $9F60-$9F7F` lets `m` and `w` reach that
part of the I/O area, for your own hardware (never the WiFi card).

## The SD card over FTP

```
x16remote --ftp
```

Serves the SD card on `ftp://127.0.0.1:2121/` as well, for any FTP client: FileZilla, WinSCP, `curl`.
Any user name and password work and nothing is encrypted, so it only listens on this PC unless
`--ftp-address` says otherwise. Files can be reached while nothing is part way through on the X16,
and move at a few KB a second, the WiFi card's speed.

## More

- `x16remote build <project.json or .bmasm> [<to>]` builds a BitMagic project.
- Documentation: [bitmagic.org/remote/commandline](https://bitmagic.org/remote/commandline).
- Source: [github.com/Yazwh0/BitMagic.X16Remote](https://github.com/Yazwh0/BitMagic.X16Remote).
