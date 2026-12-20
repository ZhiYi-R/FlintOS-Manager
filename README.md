# FlintOS Manager

<p align="left">
  <a href="./README_en.md">English README</a>
</p>

用于备份计算器 Flash、烧录 **FlintOS** 与管理设备文件的跨平台桌面工具。基于 **.NET 10**、**Avalonia 11**、**Semi.Avalonia**、**CommunityToolkit.Mvvm** 和 **HidSharp** 构建。

## 支持硬件

| 型号 | 状态 | 能力 |
| :--- | :--- | :--- |
| **HP 39GII** (`STMP3770`) | 完整支持 | BootROM HID RAM 启动（`066f:3770`）、EDB `FLASHINFO` / `READP` 128 MiB 原始 NAND 备份与恢复、`OSLoader.sb` / `FlintOS.sys` 烧录（含 `BUFCHK` 重试与 `MKNCB`）、USB MSC 文件管理（支持 MBR 分区与 superfloppy 卷）、重启控制 |
| **HP Prime G1 Rev.C** (`S3C2416`) | 初步支持 | USB HID 探测（`03f0:0441`、`03f0:1541`）、`CheckReady` / `GetInfos` 诊断、`0xF9` 逻辑备份与 CRC16-CCITT 校验、双启动固件打包整理、USB 诊断探测 |
| **HP Prime G2** (`i.MX6ULL`) | 仅识别 | 识别（`03f0:2441`）并提示，防止误刷 G1 固件镜像 |

> 注：HP Prime G1 Rev.C 的 256 MiB 原始 NAND 备份与 `BXCBOOT0` USB 直刷将在通过内置诊断页核实其恢复模式端点后启用。

## 工程结构

- `src/FlintOS.Manager.Core`：硬件无关数据模型、校验工具（`EDB` `0x5A` 累加校验、`CRC16-CCITT`、`SHA-256`）、备份归档清单服务、操作日志服务与后端接口。
- `src/FlintOS.Manager.Devices`：`HidSharp` 传输层、跨平台直接块设备 EDB 传输（Linux `O_DIRECT | O_SYNC`、Windows `FILE_FLAG_NO_BUFFERING`）、已挂载 MSC 目录文件系统（支持 Linux 分区自动继承父盘信息与识别）、USB 诊断扫描器、`Hp39gii` 后端（`Stmp3770Sbloader` + `EdbProtocolClient`）与 `HpPrime` 后端（`PrimeHidProtocol` + `PrimeInfoParser` + `PrimeFirmwareBundler`）。
- `src/FlintOS.Manager.App`：克制风格的 Semi.Avalonia 桌面客户端，启用编译期绑定，支持亮/暗主题与中/英文切换。
- `tests/FlintOS.Manager.Tests`：xUnit 单元测试，覆盖协议帧编码、重试、校验、备份归档校验、块设备识别/分区解析与路径越界防护。
- `tests/FlintOS.Manager.UiTests`：基于 Avalonia Headless + Skia 的全页面无头渲染与边界回归测试。

## Linux udev 规则

安装 [`docs/99-flintos-calculators.rules`](docs/99-flintos-calculators.rules) 以获得免 root 的 USB/HID 访问权限：

```bash
sudo cp docs/99-flintos-calculators.rules /etc/udev/rules.d/
sudo udevadm control --reload-rules
sudo udevadm trigger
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
