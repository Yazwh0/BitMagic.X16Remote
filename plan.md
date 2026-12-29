# BitMagic.X16Remote: on-system debugger for the X16

Debug programs running on a real Commander X16, with the X16 talking to a host PC over the
WiFi card. The X16 shows nothing while stopped (VRAM, VERA registers and the screen stay
exactly as the program left them); everything is driven and displayed on the host.

Two halves:

- **Stub** (65C02, BitMagic `.bmasm`, `x16/stub/debug.bmasm`): a small resident monitor.
- **Host** (C#, `src/`): accepts the X16's TCP connection and holds all the intelligence
  (breakpoint list, step logic, disassembly). Driven from VS Code through the debug adapter
  (`src/BitMagic.X16Remote.Adapter`) and extension (`vscode/`), or from the `x16remote` console.
  Kept separate from BitMagic's own debugger (X16D), which isn't changed.

Guiding rule: **keep the stub dumb and tiny; put every decision on the host.** The stub only
reads/writes memory, plants/removes BRK bytes and resumes. Registers are changed by writing the
stub's stack frame through the ordinary memory commands.

## Status (2026-12-01)

Working end to end in the BitMagic emulator (real ZiModem behind the emulated UART), via the
x16m MCP and the scripts in `tests/scripts`:

- Loader loads the stub, hooks the vectors, dials the host, stops in the debugger.
- Memory read/write across banks, with `$0100-$0117` redirected to the stub's saved copy.
- Load and run a PRG (SYS line parsed), exit detected when it returns.
- Breakpoints (BRKs planted on resume, removed on every stop), continuing off a breakpoint.
- Step into / over / out, JSR into ROM stepped over.
- Pause from the host (UART IRQ) and the NMI button, including an NMI inside the KERNAL's IRQ
  entry, with the program carrying on correctly after each.
- VRAM read/write, with VERA's port registers, ADDRSEL, DCSEL and FX_CTRL put back so the
  program can't tell (checked by `VERA.PRG`, which watches them in a loop).
- Reconnecting: drop the link while running or stopped and the X16 holds the program, redials
  and reports where it is; the host keeps its breakpoints.

- VS Code: the `x16remote` debug type. The adapter builds the project in-process with
  BitMagic's template engine and compiler, maps source lines to addresses, waits for the X16,
  uploads and runs the program. Breakpoints by line, step, pause, registers and flags (settable),
  a call stack from the JSRs on the stack, memory, disassembly, labels on hover, exit code. Tested
  by `DapEndToEndTests` (with `X16REMOTE_E2E=1` and the stub in the emulator).
- The loader keeps redialling until a host answers, so the X16 can be started before VS Code.

- Built 2026-12-01, not yet run in the emulator: file commands in the stub (protocol v2), an FTP
  server behind `--ftp`, and `deploy` writing the PC's name with its address as a fallback (see
  "Files and FTP" and "Files and settings"). Unit tests cover the FTP server, paths, DNS and deploy.

Not done yet: real hardware, the NMI-routed card build, the ROM bank version.

## VS Code adapter notes

- I/O ($9F00-$9FFF) is only read or written in the `ioAccess` ranges (launch config, or the
  `x16remote.ioAccess` setting; `--io` for the console tool). `IoAccess` in the core library does the
  checking, so every path (memory view, variables, watches, writes) goes through it. The WiFi card
  ($9FE0-$9FEF) is refused when parsing; breakpoints are never in I/O. Hovers never read I/O, and a watch
  reads one byte (the next address is another register). With ranges set there's an "I/O" scope (marked
  expensive, so it's closed until opened) listing every symbol whose value is in a range.

- The source map comes from the compiler's procedures (each instruction's address and source
  position), followed back through the template engine's parent maps (0 based lines, an index
  into the parent files) to the `.bmasm` line, so imported files map too.
- Compiled templates go in a temp folder per project, not the project's `bin`, and builds are one
  at a time (the template engine's caches aren't thread safe). A build that takes over two
  minutes is reported as an error: during development a few builds hung at "Building assembly"
  and the cause wasn't found; it hasn't happened since these changes.
- Blocking calls from request handlers go through the thread pool, so continuations never need
  the protocol thread.
- Ending a session closes the link; the stub holds the program and redials for the next one.
  Each run starts from wherever the program stopped, two bytes further down the stack.
- Banked code (`$A000-$BFFF`) maps by address only: breakpoints there use the current RAM bank.

Found and fixed on the way:

- **Emulator** (`BitMagic.X16Emulator/X16Emulator/EmulatorCore/Uart.asm`): a received byte
  overwrote LSR, losing THRE/TEMT, so sending after any reply hung. Fixed with a regression test
  in `Uart/InboundBuffer.cs`. (In BitMagic main, PR #237.)
- **X16M**: `disassemble` couldn't read banked RAM/ROM other than bank 0; it now takes a `bank`.
  (In BitMagic main; needs an X16M rebuild with the MCP disconnected to use locally.)
- **bmasm**: `.pad`, `.org` and `.align` only took a literal number. They now take an expression
  (constants defined above, spaces allowed). In BitMagic main, with tests and docs.

## Unloading

The debugger can be taken off the X16 without a reset: the stub puts back `cinv` (from `irq_chain`),
`cbinv` and `nminv` (saved by the loader before hooking them), clears IER, and resumes. From the exit
BRK that's a return to BASIC (`READY.`); with a program stopped part way, the program carries on
without the debugger. The stub and handler stay in memory, unused. Nothing is printed on the X16: the
KERNAL's screen code misbehaves when called with the stub's bank in (tried: it blanked the screen).

- **Host**: `UNLOAD` $0F (say, frame SP), after `RemoteDebugger.UnloadAsync` has moved the frame off
  the exit BRK. Console `unload`; adapter custom request `x16Unload` (pauses a running program first);
  a session launched with `"unload": true` connects, unloads and ends. VS Code: "X16 Remote: Unload
  the Debugger from the X16", also on the debug toolbar and the SD card view.
- **NMI button** while the X16 is waiting for the PC (between sessions) unloads it, the stub doing the
  move off the exit BRK itself. The dialling code (modem_wait) checks for it too, so it's immediate
  rather than waiting for a dial attempt to time out (which looked like the button doing nothing).
- **Any key** while DEBUG.PRG is first dialling gives up (nothing is hooked yet). It reads the keyboard
  buffer between attempts, so a tap is enough. (It was RUN/STOP, but many PC keyboards have no Pause.)
- The loader now ends with `jmp exit_brk`, so the return address above the frame is BASIC's even after
  a program has been loaded over the loader. Checked in the emulator: unload after running SAMPLE.PRG
  gives `READY.` with the vectors back at `$FB09`/`$FACB`/`$FAB8`; the NMI button does the same.

## Who connects to whom

The X16 dials out to the host (`ATD"host:port"`); the host listens (default port 6464). The
ESP32 normally gets its address from DHCP and could only show it on the X16's screen, so this
way round avoids that. ZiModem's `ATA<port>` listener stays a possible fallback.

## Files and settings

- `DEBUG.PRG`: the loader, run from BASIC. Carries a config block (`X16RCFG`, stub bank,
  64 byte `host:port`, 64 byte fallback `host:port`) that `x16remote deploy` patches, so nothing
  is typed on the X16.
- `DBGTRAMP.BIN`: the 40 byte low RAM handler, loaded at `$0342`.
- `DBGSTUB.BIN`: the stub, loaded at `$A000` in the stub bank (default 63).
- `DEBUGHOST.TXT` (optional): one line of `host:port` (or `host`, for 6464), optionally a space
  and a second one, read with OPEN/CHRIN in place of the config block's addresses, so a card can
  be pointed at another PC with a text editor. Leading spaces are skipped; CR or LF ends it; at
  most 58 characters each. With only one, the config block's fallback is dropped.

**No built-in address.** DEBUG.PRG is built with an empty address: a build can't know the PC's, and the
old `127.0.0.1` default never works on real hardware. `deploy`/`hostfile` (or the VS Code commands) write
it; with none in the config block or `DEBUGHOST.TXT`, DEBUG.PRG says so and returns to BASIC. The
emulator project (`x16/stub`) has its own `DEBUGHOST.TXT` with `127.0.0.1:6464`, kept out of the packages.

**Which address.** Without `--host`, `deploy` (console, and the adapter's `deploy`/`hostfile` that
the VS Code commands use, "This PC" in the picker) writes the PC's name with its IPv4 address as
the fallback, when the network's DNS knows the name; otherwise just the address. It checks by
asking the DNS server DHCP gave the PC (the one the card gets too) for the bare name and
`name.<DHCP suffix>`, one query each (`HostAddress`), as Windows always resolves its own name
locally. With a fallback, the loader alternates between the two each time a dial gets no answer,
and says what it's dialling the first time for each. Checked on this network: the router knows
the bare name. `.local` (mDNS) isn't used: ZiModem resolving it is unchecked.

The loader prints what it's dialling, and why it can't connect, each time that changes:
`NO WIFI CARD FOUND AT $9FE0` (the UART scratch register at `$9FE7` doesn't read back; it gives
up), `THE WIFI CARD ISN'T ANSWERING` (no `OK` to `AT`) or `NO ANSWER FROM THE PC` (no `CONNECT`).
`modem_wait` counts down whether or not bytes arrive, as with no card the LSR can read as "byte
waiting" for ever.

The loader checks the KERNAL's IRQ return path (`$03C3`: `pla; sta $01; pla; rti`, or on a 65816 with R47 or
later `$039A`, see "65816"), loads
the two files, patches the bank into the handler, brings up the modem, hooks `cinv`/`cbinv`/
`nminv`, then executes `BRK` to stop in the debugger.

## Hardware facts this relies on

- **UART**: TL16C2550 at `$9FE0-$9FE7` (LSR `$9FE5`: bit 0 data ready, bit 5 THR empty).
  Behind it, ZiModem. Only the ZiModem channel is used (and emulated), not the serial port.
- **NMI path**: ROM `__nmi` does `pha; lda $01; pha; stz $01; jmp (nminv)`. Frame, top first:
  `rom_bank, A, P, PC`.
- **BRK/IRQ path**: `__irq` in RAM pushes `A, rom_bank`, a fake RTI frame to `__irq_ret`
  (`$03C3`), `P'`, then `A, X, Y`, and goes through `cinv` or (B flag) `cbinv`.
- Both arrive with ROM bank 0 selected, interrupts masked and decimal clear.
- No hardware single step: stepping is done with BRKs.

## The 40 byte handler at `$0342-$0369`

Free in the ROM's RAM map, between `KVECTORS` and `KVAR2`. Exactly 40 bytes:

```
irq_tramp:  lda $9FE5 / lsr / bcs brk_tramp / jmp <original cinv>   ; pause only if UART data
brk_tramp:  clc / .byte $24 (bit zp, skips the sec)
nmi_tramp:  sec                                                     ; carry = frame type
            lda $00 / pha / lda #BANK / sta $00 / jmp $A000         ; into the stub
tramp_exit: pla / sta $00 / ply / plx / pla / rti                   ; rti lands in __irq_ret
far_access: stx $00 / lda|sta $FFFF / ldx #BANK / stx $00 / rts     ; one byte from another bank
exit_brk:   .byte $00                                               ; a finished program returns here
```

The stub can't switch `$00` from inside its own bank, so banked access and the final bank
restore go through this low RAM code.

## Entry and exit

On entry the stub:

1. For an NMI, rebuilds the frame to match the IRQ one (pushes `__irq_ret`, `P'`, A, X, Y), so
   there's one layout and one exit. An NMI while already stopped is ignored.
2. Records `frame_sp` (TSX), saves `$0100-$0117` into the bank and switches to its **own stack**
   there (TXS). The host can then rewrite or move the frame freely.
3. Removes every installed BRK. A byte that's no longer `$00` (the program overwrote it) is left
   alone and reported as lost.
4. Saves IER, masks UART interrupts, sends `STOPPED`, and loops on commands.

The frame at `$0101 + frame_sp`, 12 bytes: RAM bank, Y, X, A', P', `__irq_ret` (2), ROM bank, A,
P, PC (2). The program's SP is `frame_sp + 12`.

On `CONTINUE` it installs the BRKs, sets IER to `$01` (received data interrupt, for pausing),
switches back to `frame_sp` (optionally a new one from the host), puts `$0100-$0117` back and
jumps to `tramp_exit`.

A BRK stop: PC in the frame is the BRK + 2. If the BRK was one the host installed, the host moves
PC back; `exit_brk` means the program returned; anything else is reported as "BRK at $xxxx".

## 65816

R46 and older leave the 65C02's frame on a 65816 too. From R47 it's one of these (the same in R47, R48 and R49):

- **Emulation mode**, 16 bytes at `$0101 + frame_sp`: RAM bank, Y, X, A', P', `__irq_native_ret` (`$039A`, 2), ROM bank,
  DB, D (2), A, B, P, PC (2).
- **Native mode**: RAM bank, Y, X, A', P', `__interrupt_65c816_native_ret` (2), then the SP (2) that the KERNAL's native
  frame is above. That's Y (2), X (2), A' (2), P', `$039A` (2), PBR, ROM bank, DB, D (2), A, B, P, PC (2), PBR.

The way out only uses the top of the frame, up to the return address, so it's the same for all three. An NMI doesn't get
the KERNAL's IRQ frame, so the stub makes one: from native mode the KERNAL (R48 on) has saved everything and the PC in
the NMI's own frame is `__interrupt_65c816_native_ret`, which is found by its code as it isn't at a fixed address.

- P has no B flag in native mode. An interrupt has a UART byte waiting; if one turns up with a BRK, B on the way in is
  1 (from the KERNAL's test for a page 1 stack) for a BRK, and the top half of `cinv` for an interrupt.
- A program that gets back to the exit BRK in native mode has its frame made into an emulation mode one by the stub.
- 65816 instructions are `.byte` in the stub, so it still builds with any BitMagic.

Doesn't work, and can't from here:
- Native mode on R46 or older: the KERNAL crashes on any interrupt.
- NMI from native mode on R47: that KERNAL doesn't save the registers.
- Carrying on from an NMI in the first instructions of another interrupt. The CPU fetching the vector sets the ROM bank
  latch to 0, but `$01` still reads as the program's bank until the KERNAL has saved it, and there's no way back to that.
  The emulator's NMI button tends to land there when VSYNC is on: use a program with `sei` to test it.

`x16/sample816` with `tests/scripts/run-native.txt` checks native mode. It needs a BitMagic with the 65816 to build, and
the stub project with `"cpu": "WDC65c816"`.

## Protocol

Packets: `$A5, length, command, payload, checksum` (8 bit sum of command and payload). One
request at a time while stopped; `STOPPED` is the only thing sent unprompted.

| Host to X16 | Payload | Reply |
| --- | --- | --- |
| `HELLO` $01 | | `HELLO` $81: version, stub bank, max breakpoints, saved stack address (2), its size |
| `STATE` $02 | | `STOPPED` |
| `READ` $03 | bank, address (2), length (up to 200) | `DATA` $83 |
| `WRITE` $04 | bank, address (2), data | `ACK` $84 |
| `SET_BPS` $06 | count, count * (address (2), bank) | `ACK` |
| `CONTINUE` $07 | optional new frame SP | none, later `STOPPED` |
| `READ_VRAM` $08 | address (3), length (up to 200) | `DATA` |
| `WRITE_VRAM` $09 | address (3), data | `ACK` |
| `PAUSE` $0A | (sent while running; the byte arriving raises the IRQ) | none, `STOPPED` |
| `FILE_OPEN` $0B | logical file, device, secondary address, name (up to 64) | `FILE` $85 |
| `FILE_READ` $0C | logical file, count (up to 200) | `FILE`, with the bytes |
| `FILE_WRITE` $0D | logical file, data (up to 200) | `FILE` |
| `FILE_CLOSE` $0E | logical file | `FILE` |

`STOPPED` $90: kind, frame SP, lost count, the registers, lost breakpoint indexes. Kind is 1 for an NMI, plus 2 with the
65816's frame, or 4 from native mode, or 12 for a BRK there. The registers are the frame (12 or 16 bytes), or from native
mode the RAM bank, the native frame's address (2) and the frame (20). `HELLO` ends with the handler's start and exit (2
each) and the CPU (0 65C02, 1 65816). A bad checksum gets `NAK` $EE and the host resends.

The bank byte is the RAM bank for `$A000-$BFFF` and the ROM bank for `$C000+`.

`FILE` $85: KERNAL error (0, or the code it returned with carry set), READST, then any bytes read.
A read stops early at the end of the file (READST bit 6, that byte included) or an error (the byte
left out). The adapter checks the version (still 1, as nothing is released).

## Files and FTP

The file commands are KERNAL OPEN/CHRIN/CHROUT/CLOSE on a logical file the host picks, so the host
does everything else with CMDR-DOS names and commands (`Ftp/X16FileSystem.cs`): absolute paths
(`//DIR/SUB/:NAME`) so the X16's current folder never matters, `$=L` listings parsed on the host,
`S`, `R`, `MD`, `RD` on channel 15, status read back after every open and close.

- **When**: the KERNAL's state is the program's, so the host only uses these before a program has
  started (just connected) or after it returned. Stepping, continuing or running turns them off;
  "program returned" turns them back on. FTP gets `450` with the reason otherwise.
- **Stack**: the stub's own 24 bytes aren't enough for the KERNAL, so the commands run on the
  program's stack under the frame, with the name copied to `$0118` (the KERNAL can't read it from
  the stub's bank). The host refuses below frame SP `$B0` (`KernalFiles.MinFrameSp`).
- **Interrupts**: `cinv` goes back to the KERNAL's own handler for the duration, so if the KERNAL
  enables interrupts, a byte from the modem can't re-enter the stub; it's put back after.
- **Size**: about 280 bytes of stub. `DBGSTUB.BIN` is 1810 bytes; the stub with its buffers takes
  `$A000-$AA52` of the 8 KB bank. Blocks are a packet each (200 bytes), no extra buffer.

**Speed** (emulator, real ZiModem, 115200 baud, about 11.5 KB/s on the wire):

| | Write | Read |
| --- | --- | --- |
| Packet per request, CHROUT/CHRIN per byte | 2.3 KB/s | 2.3 KB/s |
| Packet per request, MCIOUT/MACPTR, 250 byte packets | 3.2 KB/s | 3.5 KB/s |
| Streamed (300 KB file) | 8.2 KB/s | 9.7 KB/s |

The KERNAL per byte cost about 2,000 cycles, and each request redid the channel set up. Streaming:
`FILE_WRITE_STREAM` $10 (logical file, length 3): `FILE` to go, then the raw bytes, which the stub
collects 512 at a time (the file's sectors) and writes with MCIOUT (up to 255 a call), then `FILE`
with error, READST, bytes that didn't come (3) and a 16 bit sum. During the data the stub sets MCR
$2B (automatic RTS/CTS) so the WiFi card is held off when the FIFO is full; the emulator just
doesn't refill a full FIFO. If bytes stop coming it waits for the line
to be quiet before replying, so left over data can't be taken for commands. `FILE_READ_STREAM` $11
(logical file, most 3): `FILE_DATA` $86 packets of up to 250 back to back (MACPTR), with automatic
RTS/CTS on too, then `FILE` with
how much of "most" wasn't sent, which the host checks against what arrived. One request moves up to
16 MB; the host loops for more.
Seen on a real X16 (2026-12-29): the WiFi card passes data to the PC 1 to 3 bytes at a time, about 300
bytes a second, and drops what doesn't fit in its buffer (about 370 bytes) unless RTS/CTS is on.

**FTP**: `x16remote --ftp` (`--ftp-port`, default 2121; `--ftp-address`, default 127.0.0.1, with a
warning for anything else). Any login, no TLS, binary only. `Ftp/FtpServer.cs`: PASV, EPSV, PORT
and EPRT (back to the control connection's own address only), LIST/NLST/MLSD/MLST, SIZE, MDTM,
RETR, STOR, APPE, DELE, RNFR/RNTO (same folder), MKD, RMD, CWD/CDUP/PWD. Sessions share one gate
with the console's commands, so the stub has one conversation at a time. Console commands `ls`,
`get`, `put`, `dos`, and raw `fo`/`fr`/`fw`/`fc` for probing.

**VS Code**: an "X16 SD Card" view in the Explorer (`vscode/src/sdCard.ts`), with `x16sd:` documents that
open, edit and save through a `FileSystemProvider`. "X16 Remote: Open the X16's SD Card" starts an
`x16remote` session with `"sdCard": true`: the adapter connects and runs nothing, refuses run/step, and
sends `x16SdCard` (available, reason) once the X16 is in. Each operation is the custom request
`x16Files` (`RemoteAdapter.Files.cs`: list, stat, read, write, delete, rename, mkdir, rmdir), answered by
`X16FileSystem`, failures as FTP style codes the extension maps to `FileSystemError`s. View commands:
copy files in (also by dragging from the PC), save to the PC, new folder, rename, delete (with a
confirmation), refresh; dragging within the view moves. Transfers show a progress notification.

**Knowing nothing is running**: the loader now ends with `jsr exit_brk`, so a fresh connection stops
where a finished program does (`RemoteDebugger.AtExit`), and that's the one test for files everywhere.
Continuing from there pops the return address above the frame and goes on (from the loader, back to
BASIC with the debugger loaded, as before); stepping there is refused. A connection that finds a
program stopped part way (an earlier session dropped mid-run) says files aren't available until it
finishes or DEBUG.PRG runs again.

Checked in the emulator (`tests/scripts/probe-files*.txt`, `files-roundtrip.txt`), 2026-12-01: the
KERNAL calls from the stub work and leave it intact; `$=L//DIR/:*` lists a folder, each line
`KB "NAME" PRG 2026-12-01 16:38:22 20 000004C4` (size in hex at the end); `@//DIR/:NAME,S,W`
overwrites; `MD//:NAME`, `S//DIR/:NAME`; rename needs the folder on both sides,
`R//DIR/:NEW=//DIR/:OLD`; `S` and `RD` say how many went (`01, FILES SCRATCHED,00,00` for none, eg a
folder that isn't empty). Names are stored byte for byte, so `MixedCase.txt` stays mixed case.

**BitMagic bug found on the way**: X16D looks up each file the X16 opens through DiscUtils, and
DiscUtils wrote an access time back on every read, through its cached copy of the directory. That
wiped out entries CMDR-DOS had added since, leaving their clusters allocated. Fixed in
`External/DiscUtils` (reads write nothing; a stream only updates its entry after writing) and X16D
(opens read only). Uncommitted; X16D was built with MSBuild x64 and copied over `X16D/bin/Debug`
(the old one is in `bin/Debug/net10.0.bak-20261201`).

## Running a program

The host writes the PRG (SYS address from a BASIC stub at `$0801`, else the load address), moves
the frame down two bytes and puts `exit_brk - 1` under it as a return address, sets PC to the
entry point and continues with the new frame SP. A final `RTS` lands on `exit_brk` and reports
"program returned".

## Modem setup

- Stay at ZiModem's X16 default of 115200 (UART divisor 8), never `ATB`.
- `ATE0S62=0` (no echo, no telnet support), then `ATD"host:port"`. **Not `ATDT`**: in ZiModem
  the `T` turns on telnet translation, which doubles `$FF` bytes.
- After `CONNECT`, wait for the end of the line, so the CR/LF isn't taken for a pause once the
  IRQ hook is in.
- MCR: DTR, RTS, OUT2. The X16 ZiModem build defaults to RTS/CTS, so RTS stays asserted. FCR
  trigger level 1.
- WiFi credentials are assumed already saved in the card.

## Stepping (host)

The host reads the instruction at PC (plus the top of the stack and any indirect jump pointer)
and plants temporary BRKs on every possible next PC:

| Instruction | Next PC(s) |
| --- | --- |
| Normal | PC + length |
| `Bcc`, `BBRn`/`BBSn` | fall through and target |
| `BRA`, `JMP abs` | target |
| `JMP (abs)`, `JMP (abs,X)` | the pointer |
| `JSR` | into: target; over: PC + 3 |
| `RTS` / `RTI` | from the stack |

ROM and I/O can't hold a BRK: a JSR into ROM is stepped over, and a jump into ROM is caught at
the return address on the stack. Step over/out ignore a stop deeper in the stack (recursion).
Continuing from a breakpoint does a silent step first, with nothing under the PC.

## State the stub doesn't disturb

- VERA: only touched for VRAM access, through data port 0. CTRL, both ports' address registers
  and FX_CTRL are saved first and put back after (FX off while it works, so no cache writes or 4
  bit mode); writing an address back reloads that port's data latch. The host won't read or
  write `$9F00-$9FFF` as memory, since reading a data port moves it on.
- RAM/ROM bank registers and `$0100-$0117`: restored on exit.
- No zero page use; self-modifying absolute code instead.
- The UART belongs to the debugger while it's loaded.
- Time doesn't stop: timers, audio and VSYNC carry on; missed IRQs aren't replayed.

Known limits: a program that resets the KERNAL vectors or replaces `cinv` without chaining loses
the pause; one that replaces `cbinv`/`nminv` loses the debugger. A program stack deep enough to
reach `$0117` gets a warning.

## Development and testing

- `x16/stub/project.json`: the stub in the BitMagic emulator with `"wifi": true`, files on the
  SD card, auto-runs `DEBUG.PRG`.
- `x16/sample`: `SAMPLE.PRG` (calls a subroutine five times, returns 5 in A), `SPIN.PRG`
  (counts forever, for pausing) and `VERA.PRG` (checks VERA's registers in a loop).
- `tests/scripts`: `run-sample.txt`, `run-spin.txt`, `run-vera.txt`, `run-reconnect.txt`. Start
  `x16remote --script <file>` from `tests/scripts`, then launch the stub project with x16m. The
  spin script waits for an NMI press (`press_nmi`); the reconnect one uses `drop`, which closes
  the connection as if the network went.
- `tests/BitMagic.X16Remote.Tests`: protocol, decoder, stepping and debugger logic against a
  fake target.

## Next

1. Releases: CI is in `.github/workflows/workflow.yml` (NuGet, VS Marketplace, Open VSX on a `v*` tag),
   docs are in BitMagic.Documentation under `Remote/`. Needs the GitHub repo and the trusted publishing
   policies set up before the first tag.
2. Real hardware: check OUT2 / RTS needs, timing at 115200, the NMI button, reconnecting over
   real WiFi, the "card isn't answering" message, and whether ZiModem resolves `.local` names.
3. Nice to have: variables views for labels, watch expressions, VRAM in the memory view, a
   multi-file project's other files.
4. Later: `DEBUGNMI.PRG` for cards with the interrupt on NMI; the stub in a ROM bank.
5. Fewer files: put `DBGTRAMP.BIN` (and maybe `DBGSTUB.BIN`) inside `DEBUG.PRG`, with the loader
   copying it to `$0342`. BitMagic can't do it yet: segments that share a file are written by run
   address, so `$0342` lands before `$0801`. It needs a "store here, run at $0342" option on
   `.segment` in the compiler. Also rethink the names then (eg `X16REMOTE.PRG`, `X16REMOTE.TXT`).

## Reconnecting

When the TCP link drops, ZiModem goes back to command mode and sends `NO CARRIER`. If the
program is running, that raises the UART IRQ and it stops in the debugger; if it's stopped, the
stub is already waiting. Between packets the stub watches for `NO CARRIER` and then redials
(the same AT sequence, retried until the host answers) and sends `STOPPED` again, so the program
stays held while the host is away. Inside a packet there's a half second timeout, so a packet cut
off by the drop can't hide the message. The host listens again and keeps its breakpoints.

Limits: if the program has interrupts masked when the link drops, it carries on until its next
stop (breakpoint or NMI); the message waits in the FIFO. The `STOPPED` the stub sends before it
notices goes to ZiModem's command mode, where it's ignored.

## Decisions

- Handler fixed at `$0342-$0369`; stub bank set by the user.
- RAM ("soft") stub first; ROM bank version later.
- Host pause via the UART interrupt on IRQ; NMI-routed cards get a separate build later.
- 115200 baud, never changed.
- **65C02 only.**
- No pure modem mode; everything goes through ZiModem. Flow control is the protocol's request/
  reply with chunks of up to 200 bytes.

## Open questions

- Does the card need MCR OUT2 for its interrupt to reach the IRQ line? The emulator ignores
  MCR. Check on hardware.
