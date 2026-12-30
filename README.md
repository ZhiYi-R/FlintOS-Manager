# FlintOS Manager

<p align="left">
  <a href="./README_en.md">English README</a>
</p>

用于备份计算器 Flash、烧录 **FlintOS** 与管理设备文件的跨平台桌面工具。基于 **.NET 10**、**Avalonia 11**、**Semi.Avalonia**、**CommunityToolkit.Mvvm** 和 **HidSharp** 构建。

## 支持硬件

| 型号 | 状态 | 能力 |
| :--- | :--- | :--- |
| **HP 39GII** (`STMP3770`) | 支持 | USB HID `cafe:4008`：系统下支持状态查询、远程计算、文件读写与电源控制；维护模式下支持 128 MiB NAND 备份、块 `31..159` 恢复、`OSLoader.sb` / `FlintOS.sys` 烧录与只读文件浏览。另支持 BootROM `066f:3770` RAM 启动，并兼容旧版 `cafe:4007`、EDB 与 USB MSC |
| **HP Prime G1 Rev.C** (`S3C2416`) | 支持 | USB HID `cafe:4009`（系统）与 `cafe:400a`（Bootloader）：支持状态查询、远程计算、文件管理、RAM 启动、NAND 烧录与回读校验、FAT16 格式化、NAND 自检与虚拟 NAND 导出。另支持 BXCBOOT0 恢复模式 `03f0:0441` 刷写 1 MiB 引导槽与还原官方 OS、离线双启动打包、官方 HID `03f0:1541` 逻辑备份，并兼容旧版 `cafe:4003` / `4004` / `4005` |
| **HP Prime G2** (`i.MX6ULL`) | 仅识别 | 识别 `03f0:2441` 并提示不兼容 G1 固件 |

> 跨平台传输说明：Linux 使用 `hidraw`、`usbdevfs`、`O_DIRECT` 与 `udisksctl`；Windows 使用原生 HID、WinUSB、`IOCTL_SCSI_PASS_THROUGH_DIRECT` 与可移动卷接口；macOS 使用原生 HID、`libusb-1.0.dylib` 与 `diskutil`。HP Prime 原厂恢复模式 `03f0:0441` 仅暴露 8 MiB 虚拟 FAT16 磁盘，不支持导出原始 NAND；写操作限定在 1 MiB 引导槽 `0x00000000..0x000FFFFF`。

## USB 协议与使用说明

* **USB 身份**：HP 39GII 统一使用 `cafe:4008`；HP Prime Rev.C 系统使用 `cafe:4009`，Bootloader 使用 `cafe:400a`。旧版 `cafe:4003` / `4004` / `4005` / `4007` 固件仍可识别与升级。
* **切换 Bootloader 后重新选择**：从系统重启进入 Bootloader 后，点击刷新并选中新出现的 Bootloader 设备，再执行烧录、备份、恢复、格式化或自检。
* **HP 39GII 原始恢复范围**：只接受块对齐且无不可纠正 ECC 的块 `31..159` 归档。写入中断时可通过 `ON/C` + USB 的 BootROM 路径重新引导恢复。
* **HP 39GII 调试输出**：内核日志通过硬件 UART 输出。

## 工程结构

- `src/FlintOS.Manager.Core`：数据模型、校验工具、备份清单服务、操作日志与后端接口。
- `src/FlintOS.Manager.Devices`：FHID v2 协议客户端与文件系统、HID / USB Bulk / 块设备传输层、USB 诊断扫描器、HP 39GII 与 HP Prime 后端（含旧协议兼容）。
- `src/FlintOS.Manager.App`：Semi.Avalonia 桌面客户端，支持亮/暗主题与中/英文切换。
- `tests/FlintOS.Manager.Tests`：xUnit 协议、归档与设备后端单元测试。
- `tests/FlintOS.Manager.UiTests`：Avalonia Headless 页面渲染回归测试。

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
