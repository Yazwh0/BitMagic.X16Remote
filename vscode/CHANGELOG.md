# Changes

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
