# FlintOS Manager

<p align="left">
  <a href="./README.md">中文 README</a>
</p>

Cross-platform desktop utility for backing up calculator Flash memory, flashing **FlintOS**, and managing device files. Built with **.NET 10**, **Avalonia 11**, **Semi.Avalonia**, **CommunityToolkit.Mvvm**, and **HidSharp**.

## Supported Hardware

| Model | Status | Capabilities |
| :--- | :--- | :--- |
| **HP 39GII** (`STMP3770`) | Full | BootROM HID RAM-boot (`066f:3770`), EDB `FLASHINFO` / `READP` raw 128 MiB NAND backup & restore, `OSLoader.sb` / `FlintOS.sys` flashing with `BUFCHK` retry & `MKNCB`, USB MSC file manager (supports both MBR-partitioned and superfloppy volumes), reboot |
| **HP Prime G1 Rev.C** (`S3C2416`) | Full | BXCBOOT0 recovery (`03f0:0441` MSC BOT) probe, safe 1 MiB `FlintOS-prime-revc-bootloader.rom` boot-slot flash, verified stock OS restore, and reboot; FlintOS OS mode (`cafe:4003` `FF/F1/02`) detection, status probe, and remote reboot to Bootloader; FlintOS Bootloader (`cafe:4003` `FF/F1/01`) `FLINTOS.ROM` DDR RAM-boot, persistent NAND FAT16 flashing with readback CRC-32 verification, FAT16 formatting, NAND 4-bit ECC tail-block self-test, virtual NAND dump (per-128 KiB CRC-32 verified), and read-only FAT16 browse/download; pure-C# dual-boot bundler; stock HID (`03f0:1541`/`0441`) diagnostics (UTF-16LE calculator names) and `0xF9` multi-file logical backup (`.hpbackup.zip` with per-file `0xF7` CRC16-CCITT and archive SHA-256 verification) |
| **HP Prime G2** (`i.MX6ULL`) | Detection Only | Identified (`03f0:2441`) and warned so G1 images are never applied by mistake |

> Cross-platform transports: Linux uses `usbdevfs` / `O_DIRECT` / `udisksctl`; Windows uses MS OS 1.0 (WCID) auto-bound `WinUSB` (driverless `cafe:4003`) + `IOCTL_SCSI_PASS_THROUGH_DIRECT` (`03f0:0441` recovery; requires Administrator privileges or Zadig WinUSB) + `FILE_FLAG_NO_BUFFERING` + removable volume discovery/eject; macOS uses bundled `libusb-1.0.dylib` inside `.app` (recovery may require unmounting or elevated privileges) + `F_NOCACHE` (non-variadic `__fcntl`) + `diskutil`. BXCBOOT0 writes are strictly bounded to `0x00000000..0x000FFFFF` (1 MiB boot slot) and unconditionally block bootloader-update opcodes `0x0000BEC6` / `0x0000BEC7`.

> Note: Verified on real hardware and protocol docs — stock HP Prime G1 Rev.C `BXCBOOT0` recovery mode (`03f0:0441`, `HP Prime update`) exposes only a virtual FAT16 disk (`HP CALC DEV`) and does not support reading raw 256 MiB NAND over standard SCSI `READ(10)`.

## Architecture

- `src/FlintOS.Manager.Core`: Hardware-agnostic models, checksum helpers (`EDB` 0x5A additive, `CRC16-CCITT`, `CRC-32`, `MD5`, `SHA-256`), backup archive manifest service, operation logging, and backend interfaces.
- `src/FlintOS.Manager.Devices`: `HidSharp` and Linux `usbdevfs` USB bulk transports, cross-platform direct block EDB transports (`O_DIRECT | O_SYNC` on Linux, `FILE_FLAG_NO_BUFFERING` on Windows), mounted MSC directory filesystem, interface-aware USB diagnostics scanner, `Hp39gii` backend (`Stmp3770Sbloader` + `EdbProtocolClient`), and `HpPrime` backend (`PrimePreamble` + `PrimeBxcBoot0Client` + `PrimeFls2Client` + `Fat16ImagePatcher` + `PrimeStage2FileSystem` + `PrimeFirmwareBundler` + `PrimeHidProtocol`).
- `src/FlintOS.Manager.App`: Restrained Semi.Avalonia desktop client with compiled bindings and light/dark + zh-CN/en-US switching.
- `tests/FlintOS.Manager.Tests`: xUnit tests covering protocol framing, retries, checksums, archive verification, block-device classification/partition parsing, and filesystem containment.
- `tests/FlintOS.Manager.UiTests`: Avalonia Headless + Skia visual rendering and layout boundary tests across all pages.

## Linux udev Rules

Install [`udev/55-flintos-calculators.rules`](udev/55-flintos-calculators.rules) for non-root USB/HID access:

```bash
sudo install -m 0644 udev/55-flintos-calculators.rules /etc/udev/rules.d/
sudo udevadm control --reload-rules
sudo udevadm trigger --subsystem-match=usb --subsystem-match=hidraw --subsystem-match=tty --subsystem-match=block --subsystem-match=scsi_generic
```

You can also export this rules file directly from the **Diagnostics** tab inside the app.

## Build & Run

```bash
dotnet restore
dotnet build -c Release
dotnet test -c Release
dotnet run --project src/FlintOS.Manager.App
```

## Protocol Acknowledgements

- HP 39GII STMP3770 HID loader and EDB protocol reference: `FlintOS` / `ExistOS-For-HP39GII`, `flint-sbtools` (Rockbox `sbloader`), and `flint-edb`.
- HP Prime USB HID wire protocol reference: [`debrouxl/hplp`](https://github.com/debrouxl/hplp) (`libhpcalcs`, clean-room reimplementation).
