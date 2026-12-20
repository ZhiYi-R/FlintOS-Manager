# FlintOS Manager

<p align="left">
  <a href="./README_en.md">English README</a>
</p>

用于备份计算器 Flash、烧录 **FlintOS** 与管理设备文件的跨平台桌面工具。基于 **.NET 10**、**Avalonia 11**、**Semi.Avalonia**、**CommunityToolkit.Mvvm** 和 **HidSharp** 构建。

## 支持硬件

| 型号 | 状态 | 能力 |
| :--- | :--- | :--- |
| **HP 39GII** (`STMP3770`) | 完整支持 | BootROM HID RAM 启动（`066f:3770`）、EDB `FLASHINFO` / `READP` 128 MiB 原始 NAND 备份与恢复、`OSLoader.sb` / `FlintOS.sys` 烧录（含 `BUFCHK` 重试与 `MKNCB`）、USB MSC 文件管理（支持 MBR 分区与 superfloppy 卷）、重启控制 |
| **HP Prime G1 Rev.C** (`S3C2416`) | 完整支持 | BXCBOOT0 恢复模式（`03f0:0441` MSC BOT）探测、安全 1 MiB `FlintOS-prime-revc-bootloader.rom` 引导槽位烧录、官方 OS 校验恢复与重启；FlintOS 系统模式（`cafe:4003` `FF/F1/02`）识别、状态探测与远程重启进入 Bootloader；FlintOS Bootloader（`cafe:4003` `FF/F1/01`）`FLINTOS.ROM` DDR RAM 启动、NAND FAT16 持久化烧录（物理回读 CRC-32 校验）、FAT16 格式化、NAND 4-bit ECC 尾块自检、虚拟 NAND 导出（每 128 KiB CRC-32 校验）与只读 FAT16 文件浏览/下载；纯 C# 双启动包构建；官方 HID（`03f0:1541`/`0441`）诊断（识别 UTF-16LE 设备名）与 `0xF9` 多文件逻辑备份（`.hpbackup.zip`，逐文件 `0xF7` CRC16-CCITT 校验与归档 SHA-256 校验） |
| **HP Prime G2** (`i.MX6ULL`) | 仅识别 | 识别（`03f0:2441`）并提示，防止误刷 G1 固件镜像 |

> 跨平台传输层：Linux 使用 `usbdevfs` / `O_DIRECT` / `udisksctl`；Windows 使用 MS OS 1.0 (WCID) 自动绑定 `WinUSB`（`cafe:4003` 免装驱动）+ `IOCTL_SCSI_PASS_THROUGH_DIRECT`（`03f0:0441` Recovery，需管理员权限或通过 Zadig 切换 WinUSB）+ `FILE_FLAG_NO_BUFFERING` + 可移动卷发现/安全弹出；macOS 使用内置于 `.app` 的 `libusb-1.0.dylib`（Recovery 需卸载卷或提权）+ `F_NOCACHE`（`__fcntl` 非变参调用）+ `diskutil`。BXCBOOT0 写操作仅允许 `0x00000000..0x000FFFFF`（1 MiB 引导槽位）并无条件屏蔽 Bootloader 更新操作码 `0x0000BEC6` / `0x0000BEC7`。

> 注：经实机与协议核实，HP Prime G1 Rev.C 原厂 `BXCBOOT0` 恢复模式（`03f0:0441`，`HP Prime update`）对外仅暴露虚拟 FAT16 磁盘（`HP CALC DEV`），不支持通过标准 SCSI `READ(10)` 导出 256 MiB 原始 NAND 固件。

## 工程结构

- `src/FlintOS.Manager.Core`：硬件无关数据模型、校验工具（`EDB` `0x5A` 累加校验、`CRC16-CCITT`、`CRC-32`、`MD5`、`SHA-256`）、备份归档清单服务、操作日志服务与后端接口。
- `src/FlintOS.Manager.Devices`：`HidSharp` 与 Linux `usbdevfs` USB Bulk 传输层、跨平台直接块设备 EDB 传输（Linux `O_DIRECT | O_SYNC`、Windows `FILE_FLAG_NO_BUFFERING`）、已挂载 MSC 目录文件系统、USB 接口级诊断扫描器、`Hp39gii` 后端（`Stmp3770Sbloader` + `EdbProtocolClient`）与 `HpPrime` 后端（`PrimePreamble` + `PrimeBxcBoot0Client` + `PrimeFls2Client` + `Fat16ImagePatcher` + `PrimeStage2FileSystem` + `PrimeFirmwareBundler` + `PrimeHidProtocol`）。
- `src/FlintOS.Manager.App`：克制风格的 Semi.Avalonia 桌面客户端，启用编译期绑定，支持亮/暗主题与中/英文切换。
- `tests/FlintOS.Manager.Tests`：xUnit 单元测试，覆盖协议帧编码、重试、校验、备份归档校验、块设备识别/分区解析与路径越界防护。
- `tests/FlintOS.Manager.UiTests`：基于 Avalonia Headless + Skia 的全页面无头渲染与边界回归测试。

## Linux udev 规则

安装 [`udev/55-flintos-calculators.rules`](udev/55-flintos-calculators.rules) 以获得免 root 的 USB/HID 访问权限：

```bash
sudo install -m 0644 udev/55-flintos-calculators.rules /etc/udev/rules.d/
sudo udevadm control --reload-rules
sudo udevadm trigger --subsystem-match=usb --subsystem-match=hidraw --subsystem-match=tty --subsystem-match=block --subsystem-match=scsi_generic
```

也可以在应用内的 **诊断（Diagnostics）** 页面直接导出该规则文件。

## 构建与运行

```bash
dotnet restore
dotnet build -c Release
dotnet test -c Release
dotnet run --project src/FlintOS.Manager.App
```

## 协议致谢

- HP 39GII STMP3770 HID 加载与 EDB 协议参考：`FlintOS` / `ExistOS-For-HP39GII`、`flint-sbtools`（Rockbox `sbloader`）与 `flint-edb`。
- HP Prime USB HID 线缆协议参考：[`debrouxl/hplp`](https://github.com/debrouxl/hplp)（`libhpcalcs`，洁净室重新实现）。
