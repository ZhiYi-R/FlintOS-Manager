# FlintOS Manager

<p align="left">
  <a href="./README.md">中文 README</a>
</p>

Cross-platform desktop utility for backing up calculator Flash memory, flashing **FlintOS**, and managing device files. Built with **.NET 10**, **Avalonia 11**, **Semi.Avalonia**, **CommunityToolkit.Mvvm**, and **HidSharp**.

## Supported Hardware

| Model | Status | Capabilities |
| :--- | :--- | :--- |
| **HP 39GII** (`STMP3770`) | Supported | USB HID `cafe:4008`: telemetry, remote calc, file read/write, and power control in OS mode; 128 MiB NAND backup, block `31..159` restore, `OSLoader.sb` / `FlintOS.sys` flashing, and read-only file browsing in maintenance mode. Also supports BootROM `066f:3770` RAM boot and older `cafe:4007` / EDB / MSC firmware |
| **HP Prime G1 Rev.C** (`S3C2416`) | Supported | USB HID `cafe:4009` (OS) and `cafe:400a` (Bootloader): telemetry, remote calc, file management, RAM boot, verified NAND flashing, FAT16 formatting, NAND self-test, and virtual NAND dump. Also supports BXCBOOT0 recovery `03f0:0441` for the 1 MiB boot slot and stock OS restore, dual-boot bundling, stock HID `03f0:1541` logical backup, and older `cafe:4003` / `4004` / `4005` firmware |
| **HP Prime G2** (`i.MX6ULL`) | Detection only | Identified (`03f0:2441`) and blocked from G1 firmware writes |

> Platform transports: Linux uses `hidraw`, `usbdevfs`, `O_DIRECT`, and `udisksctl`; Windows uses native HID, WinUSB, `IOCTL_SCSI_PASS_THROUGH_DIRECT`, and removable volume APIs; macOS uses native HID, bundled `libusb-1.0.dylib`, and `diskutil`. HP Prime stock recovery `03f0:0441` exposes an 8 MiB virtual FAT16 disk; raw NAND is not accessible here, and writes stay within the 1 MiB boot slot `0x00000000..0x000FFFFF`.

## USB notes

* **USB IDs**: HP 39GII uses `cafe:4008`; HP Prime Rev.C uses `cafe:4009` for OS and `cafe:400a` for Bootloader. Older `cafe:4003`, `4004`, `4005`, and `4007` firmware remains supported for upgrades.
* **Reselect after rebooting to Bootloader**: after rebooting from OS into Bootloader, refresh and select the Bootloader entry before flashing, backing up, restoring, formatting, or running self-tests.
* **HP 39GII raw restore**: accepts block-aligned archives within blocks `31..159` with zero ECC errors. If a flash write is interrupted, recover through `ON/C` + USB BootROM mode.
* **HP 39GII logs**: kernel logs stay on hardware UART.

## Architecture

- `src/FlintOS.Manager.Core`: Models, checksums, backup manifest service, operation logs, and backend interfaces.
- `src/FlintOS.Manager.Devices`: FHID v2 client and filesystem, HID / USB bulk / block transports, USB diagnostics scanner, and HP 39GII / HP Prime backends.
- `src/FlintOS.Manager.App`: Semi.Avalonia desktop app with light/dark themes and Chinese/English localization.
- `tests/FlintOS.Manager.Tests`: xUnit tests for protocol framing, archives, and device backends.
- `tests/FlintOS.Manager.UiTests`: Avalonia Headless rendering tests.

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
