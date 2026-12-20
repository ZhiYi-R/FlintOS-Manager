# FlintOS Manager

<p align="left">
  <a href="./README.md">中文 README</a>
</p>

Cross-platform desktop utility for backing up calculator Flash memory, flashing **FlintOS**, and managing device files. Built with **.NET 10**, **Avalonia 11**, **Semi.Avalonia**, **CommunityToolkit.Mvvm**, and **HidSharp**.

## Supported Hardware

| Model | Status | Capabilities |
| :--- | :--- | :--- |
| **HP 39GII** (`STMP3770`) | Full | BootROM HID RAM-boot (`066f:3770`), EDB `FLASHINFO` / `READP` raw 128 MiB NAND backup & restore, `OSLoader.sb` / `FlintOS.sys` flashing with `BUFCHK` retry & `MKNCB`, USB MSC file manager (supports both MBR-partitioned and superfloppy volumes), reboot |
| **HP Prime G1 Rev.C** (`S3C2416`) | Initial | USB HID detection (`03f0:0441`, `03f0:1541`), `CheckReady` / `GetInfos` probe, `0xF9` logical backup with CRC16-CCITT verification, dual-boot firmware staging bundler, USB diagnostics probe |
| **HP Prime G2** (`i.MX6ULL`) | Detection Only | Identified (`03f0:2441`) and warned so G1 images are never applied by mistake |

> Note: Raw 256 MiB NAND backup and direct `BXCBOOT0` USB flashing for HP Prime G1 Rev.C will be enabled once its recovery-mode endpoints are verified via the built-in Diagnostics page.

## Architecture

- `src/FlintOS.Manager.Core`: Hardware-agnostic models, checksum helpers (`EDB` 0x5A additive, `CRC16-CCITT`, `SHA-256`), backup archive manifest service, operation logging, and backend interfaces.
- `src/FlintOS.Manager.Devices`: `HidSharp` transport, cross-platform direct block EDB transports (`O_DIRECT | O_SYNC` on Linux, `FILE_FLAG_NO_BUFFERING` on Windows), mounted MSC directory filesystem (with Linux partition parent-metadata inheritance and size-based mode classification), USB diagnostics scanner, `Hp39gii` backend (`Stmp3770Sbloader` + `EdbProtocolClient`), and `HpPrime` backend (`PrimeHidProtocol` + `PrimeInfoParser` + `PrimeFirmwareBundler`).
- `src/FlintOS.Manager.App`: Restrained Semi.Avalonia desktop client with compiled bindings and light/dark + zh-CN/en-US switching.
- `tests/FlintOS.Manager.Tests`: xUnit tests covering protocol framing, retries, checksums, archive verification, block-device classification/partition parsing, and filesystem containment.
- `tests/FlintOS.Manager.UiTests`: Avalonia Headless + Skia visual rendering and layout boundary tests across all pages.

## Linux udev Rules

Install [`docs/99-flintos-calculators.rules`](docs/99-flintos-calculators.rules) for non-root USB/HID access:

```bash
sudo cp docs/99-flintos-calculators.rules /etc/udev/rules.d/
sudo udevadm control --reload-rules
sudo udevadm trigger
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
