# Changes

## 0.1.5

- Files bigger than about 250 bytes can be read from a real X16's SD card. The X16 sent them faster than the WiFi card
  could pass them on, so the read stopped part way.
- If a file is cut off part way, the next one works. It used to say `file already open` until the X16 was reset.
- Pre-release builds of ROM R47 get the debugger's handler at `$07E9`, as R46 does. Some of them still use the RAM at
  `$0342` for the screen editor.

Write the debugger to the SD card again after updating: the X16 side has changed.

## 0.1.4

- Works on an X16 with a 65816 and ROM R47 or later, which used to say `UNSUPPORTED ROM`. Native mode works too:
  breakpoints, stepping, pausing and the NMI button, with 16 bit registers and the stack anywhere.
- The CPU view shows a 65816's B, D, data bank and mode, and the M and X flags in native mode.
- Stepping and the disassembly use the 65816's instructions when the X16 has one. Before, stepping onto one of the
  16 opcodes that are `BBR` and `BBS` on a 65C02 could put a breakpoint in the middle of an instruction.

Write the debugger to the SD card again after updating: the X16 side has changed.

## 0.1.3

- VS Code only waits for the X16 in windows that use it: from when it's opened if the workspace has an `x16remote`
  launch configuration, or else once you debug on the X16 or open its SD card. It used to in any workspace with a
  `.bmasm` file, so nothing else could use the X16.
- **X16 Remote: Disconnect from the X16** lets the X16 go, for another window or program to use. It's in the status
  bar item's tooltip too.

## 0.1.2

No longer a preview: it's now been used on a real X16.

- Works with ROM R46 and earlier, as shipped on many X16s. Their screen editor uses the memory the debugger's
  handler went in, which left blank lines on the screen and could corrupt the debugger, so on those it goes at the
  top of golden RAM ($07E9) instead. The X16 says where: `HANDLER AT $0342, 23 BYTES`.
- The handler is down from 40 bytes to 23, and can be put anywhere in fixed RAM with the
  `x16remote.handlerAddress` setting, for a program that needs the RAM it takes.
- VS Code waits for the X16 in the background (`x16remote.listen`), so it can connect before you start
  debugging. The status bar shows when it's connected, and F5 uses it straight away.
- Stop ends the program on the X16, so its SD card can be used straight after.
- Shows which X16 you're connected to (its name on the network, or its address) in the Debug Console, the call
  stack and the SD card view. The X16 shows which PC it connected to.
- Pause works from the very first run.
- On R46 and earlier, renaming a file from the SD card view says why it can't (those ROMs can only rename in
  the current folder) instead of failing with a syntax error.

Write the debugger to the SD card again after updating: the X16 side has changed.

## 0.1.1 (preview)

- The icon now matches the other BitMagic extensions'.
- The README says only the BRK vector is essential.

## 0.1.0 (preview)

The first version. Tested against the BitMagic emulator's WiFi card, not yet on a real X16.

- Debug BitMagic programs on a real X16 over its WiFi card: breakpoints on source lines and
  addresses, stepping, pause (and the X16's NMI button), registers, flags, Kernal registers, Locals
  and Globals, the call stack, memory and disassembly.
- Your own hardware's registers, read and written only in the I/O ranges you allow (`ioAccess`).
- The X16's SD card in an **X16 SD Card** view in the Explorer: open, edit and save files, drag files
  in, make folders, rename and delete. Transfers are streamed, at close to the WiFi card's speed.
- **Write the Debugger to an SD Card**, with **This PC**: the PC's name if the network knows it, its
  address as the fallback.
- **Unload the Debugger from the X16**, to get the X16 back without a reset.
- The X16 holds the program and redials if the connection drops, and carries on when VS Code is back.
