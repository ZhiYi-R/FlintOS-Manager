using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.App.ViewModels;
using FlintOS.Manager.App.Views;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Hp39gii;
using FlintOS.Manager.Devices.HpPrime;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.UiTests;

public sealed class VisualAuditTests
{
    private static readonly string OutputDir =
        Environment.GetEnvironmentVariable("FLINTOS_UI_AUDIT_DIR")
        ?? Path.Combine(Path.GetTempPath(), "flintos-manager-ui-audit");

    private static readonly DeviceDescriptor Dev39Edb = new(
        "hp39gii-edb:/dev/sda",
        CalculatorModel.Hp39gii,
        DeviceConnectionMode.EdbLoader,
        "HP 39GII (EDB Loader)",
        0xCAFE,
        0x4003,
        "/dev/sda",
        "/run/media/user/EOSRECDISK",
        null,
        DeviceCapabilities.BackupRawFlash | DeviceCapabilities.RestoreRawFlash | DeviceCapabilities.FlashFlintOs | DeviceCapabilities.SwitchToMsc | DeviceCapabilities.Reboot | DeviceCapabilities.DiagnosticProbe,
        "EDB loader ready");

    private static readonly DeviceDescriptor Dev39Rom = new(
        "hp39gii-rom:/dev/hidraw0",
        CalculatorModel.Hp39gii,
        DeviceConnectionMode.BootRomHid,
        "HP 39GII (BootROM)",
        0x066F,
        0x3770,
        "/dev/hidraw0",
        null,
        null,
        DeviceCapabilities.BootRamLoader | DeviceCapabilities.BackupRawFlash | DeviceCapabilities.FlashFlintOs | DeviceCapabilities.DiagnosticProbe,
        "STMP3770 BootROM");

    private static readonly DeviceDescriptor Dev39Msc = new(
        "hp39gii-msc:/dev/sdb",
        CalculatorModel.Hp39gii,
        DeviceConnectionMode.MassStorage,
        "HP 39GII (MSC Data)",
        0xCAFE,
        0x4003,
        "/dev/sdb",
        "/run/media/user/FLINTDATA",
        null,
        DeviceCapabilities.ManageFiles,
        "MSC data volume");

    private static readonly DeviceDescriptor DevPrime = new(
        "hpprime-g1:/dev/hidraw1",
        CalculatorModel.HpPrimeRevC,
        DeviceConnectionMode.PrimeNormalHid,
        "HP Prime G1 Rev.C (1541)",
        0x03F0,
        0x1541,
        "/dev/hidraw1",
        null,
        "5CD9180XYZ",
        DeviceCapabilities.BackupLogical | DeviceCapabilities.BundleFirmware | DeviceCapabilities.DiagnosticProbe,
        "Prime HID");

    private static readonly DeviceDescriptor DevPrimeStage2 = new(
        "hpprime-stage2:/dev/bus/usb/001/030",
        CalculatorModel.HpPrimeRevC,
        DeviceConnectionMode.PrimeStage2Loader,
        "HP Prime Rev.C (Bootloader)",
        0xCAFE,
        0x4003,
        "/dev/bus/usb/001/030",
        null,
        "FLINT-PRIME-BL",
        DeviceCapabilities.BootRamLoader | DeviceCapabilities.FlashPrimeOs | DeviceCapabilities.FormatFat | DeviceCapabilities.NandSelfTest | DeviceCapabilities.BackupRawFlash | DeviceCapabilities.BundleFirmware | DeviceCapabilities.ManageFiles | DeviceCapabilities.Reboot | DeviceCapabilities.DiagnosticProbe,
        "FlintOS Bootloader");

    private static readonly DeviceDescriptor DevPrimeStage3 = new(
        "hpprime-stage3:/dev/bus/usb/001/032",
        CalculatorModel.HpPrimeRevC,
        DeviceConnectionMode.PrimeStage3Os,
        "HP Prime Rev.C (FlintOS)",
        0xCAFE,
        0x4003,
        "/dev/bus/usb/001/032",
        null,
        "FLINT-PRIME-OS",
        DeviceCapabilities.BootRamLoader | DeviceCapabilities.FlashPrimeOs | DeviceCapabilities.FormatFat | DeviceCapabilities.NandSelfTest | DeviceCapabilities.BackupRawFlash | DeviceCapabilities.BundleFirmware | DeviceCapabilities.Reboot | DeviceCapabilities.RebootBootloader | DeviceCapabilities.DiagnosticProbe,
        "FlintOS OS");

    private static readonly DeviceDescriptor DevPrimeRecovery = new(
        "hpprime-rec:/dev/bus/usb/001/031",
        CalculatorModel.HpPrimeRevC,
        DeviceConnectionMode.PrimeRecoveryMsc,
        "HP Prime Rev.C (Recovery)",
        0x03F0,
        0x0441,
        "/dev/bus/usb/001/031",
        null,
        null,
        DeviceCapabilities.FlashFlintOs | DeviceCapabilities.BundleFirmware | DeviceCapabilities.Reboot | DeviceCapabilities.DiagnosticProbe,
        "Recovery mode");
    private static readonly DeviceDescriptor DevPrimeFhid = new(
        "hpprime-fhid-os:/dev/hidraw2",
        CalculatorModel.HpPrimeRevC,
        DeviceConnectionMode.FlintHidOs,
        "HP Prime Rev.C (FlintOS HID)",
        0xCAFE,
        0x4004,
        "/dev/hidraw2",
        null,
        "FLINT-PRIME-OS",
        DeviceCapabilities.FlintInfo | DeviceCapabilities.RemoteCalc | DeviceCapabilities.OtaFlash |
        DeviceCapabilities.Reboot | DeviceCapabilities.RebootBootloader | DeviceCapabilities.PowerOff | DeviceCapabilities.DiagnosticProbe,
        "Prime pure FHID v1");

    [AvaloniaFact]
    public void CaptureAndVerifyAllPages()
    {
        Directory.CreateDirectory(OutputDir);

        var (window, vm) = CreateFixture();
        window.Width = 1120;
        window.Height = 720;
        window.Show();
        Pump();

        // 01: Overview disconnected (Light, 1120x720)
        vm.IsDarkTheme = false;
        SelectNav(vm, "overview");
        vm.SelectedDevice = null;
        vm.Devices.Clear();
        CaptureAndAssertNoClipping(window, "01_overview_disconnected_light_1120.png");

        // Populate mock devices for connected views
        vm.Devices.Add(Dev39Edb);
        vm.Devices.Add(Dev39Rom);
        vm.Devices.Add(Dev39Msc);
        vm.Devices.Add(DevPrime);
        vm.Devices.Add(DevPrimeStage2);
        vm.Devices.Add(DevPrimeStage3);
        vm.Devices.Add(DevPrimeRecovery);
        vm.Devices.Add(DevPrimeFhid);

        // 02: Overview connected 39GII EDB
        vm.SelectedDevice = Dev39Edb;
        SelectNav(vm, "overview");
        CaptureAndAssertNoClipping(window, "02_overview_39gii_light_1120.png");

        // 02b: Overview connected Prime Rev.C FHID (with runtime info card)
        vm.SelectedDevice = DevPrimeFhid;
        SelectNav(vm, "overview");
        Pump();
        CaptureAndAssertNoClipping(window, "02b_overview_prime_fhid_light_1120.png");

        // 02c: Remote Calc page with history items
        SelectNav(vm, "calc");
        vm.RemoteCalcVm.Expression = "expand((x+1)^3)";
        vm.RemoteCalcVm.History.Clear();
        vm.RemoteCalcVm.History.Add(new RemoteCalcHistoryItem("13:45:01", "expand((x+1)^3)", "x^3+3*x^2+3*x+1", "", false, "18 ms · 精确 · status 0", false));
        vm.RemoteCalcVm.History.Add(new RemoteCalcHistoryItem("13:44:50", "pi", "3.14159265", "pi", true, "4 ms · 近似值 · status 0", false));
        CaptureAndAssertNoClipping(window, "02c_remote_calc_light_1120.png");

        // 03: Backup 39GII EDB with archives & restore confirmation (idle)
        vm.SelectedDevice = Dev39Edb;
        SelectNav(vm, "backup");
        PopulateArchives(vm.BackupVm, vm.L.IsChinese);
        vm.IsBusy = false;
        vm.BackupVm.HasProgress = false;
        vm.BackupVm.ConfirmRestoreVisible = true;
        CaptureAndAssertNoClipping(window, "03_backup_39gii_light_1120.png");
        vm.BackupVm.ConfirmRestoreVisible = false;

        // 04: Backup BootROM + OSLoader row + active progress (busy disables buttons & hides confirm)
        vm.SelectedDevice = Dev39Rom;
        SelectNav(vm, "backup");
        PopulateArchives(vm.BackupVm, vm.L.IsChinese);
        vm.BackupVm.IsRawSupported = true;
        vm.IsBusy = true;
        vm.BackupVm.RamLoaderPath = "/path/to/FlintOS/build/FlintOS-hp39gii-OSLoader.sb";
        vm.BackupVm.UpdateProgress(new FlashOperationProgress("Backup NAND", 52_428_800, 134_217_728, 25600, 400, 2_140_000, TimeSpan.FromSeconds(38), "25600/65535"));
        CaptureAndAssertNoClipping(window, "04_backup_bootrom_progress_light_1120.png");
        vm.IsBusy = false;
        vm.BackupVm.HasProgress = false;

        // 05: Flash 39GII with confirm bar (idle)
        vm.SelectedDevice = Dev39Edb;
        SelectNav(vm, "flash");
        vm.FlashVm.OsLoaderPath = "/path/to/FlintOS/build/FlintOS-hp39gii-OSLoader.sb";
        vm.FlashVm.SystemPath = "/path/to/FlintOS/build/FlintOS-hp39gii.sys";
        vm.FlashVm.HasProgress = false;
        vm.FlashVm.ConfirmFlashVisible = true;
        CaptureAndAssertNoClipping(window, "05_flash_39gii_light_1120.png");
        vm.FlashVm.ConfirmFlashVisible = false;

        // 06: Flash Prime Rev.C (Recovery mode, dual-boot bundler + staged results)
        vm.SelectedDevice = DevPrimeRecovery;
        SelectNav(vm, "flash");
        vm.FlashVm.PrimeLoaderPath = "/path/to/FlintOS/build/Prime/RevC/FlintOS-prime-revc-bootloader.rom";
        vm.FlashVm.PrimeCustomPayloadPath = "/path/to/FlintOS/build/Prime/RevC/FLINTOS.ROM";
        vm.FlashVm.PrimeStockDir = "/path/to/HP-Prime-G1-Stock.zip";
        vm.FlashVm.BundleResults.Clear();
        vm.FlashVm.BundleResults.Add("PRIME_OS.ROM (1048576 B, entry=0x31C00020, md5=9f8e7d6c5b4a)");
        vm.FlashVm.BundleResults.Add("PRIME_APP.DAT (16777216 B, md5=1a2b3c4d5e6f)");
        vm.FlashVm.BundleResults.Add("  ::FLINTOS.ROM (524288 B, entry=0x30000020, sha256=aa55cc33ee11)");
        CaptureAndAssertNoClipping(window, "06_flash_prime_light_1120.png");

        // 06b: Prime Stage-2 Overview, Backup (Restore hidden), and read-only Files
        vm.SelectedDevice = DevPrimeStage2;
        SelectNav(vm, "overview");
        CaptureAndAssertNoClipping(window, "14_overview_prime_stage2_light_1120.png");

        SelectNav(vm, "backup");
        PopulateArchives(vm.BackupVm, vm.L.IsChinese);
        vm.BackupVm.HasProgress = false;
        CaptureAndAssertNoClipping(window, "15_backup_prime_stage2_light_1120.png");

        SelectNav(vm, "files");
        Pump();
        CaptureAndAssertNoClipping(window, "16_files_prime_ro_light_1120.png");

        // 07: Files connected + inline prompt
        vm.SelectedDevice = Dev39Msc;
        SelectNav(vm, "files");
        Pump();
        vm.FilesVm.IsNamePromptVisible = true;
        vm.FilesVm.NamePromptPlaceholder = "新建目录";
        vm.FilesVm.NewItemName = "examples";
        CaptureAndAssertNoClipping(window, "07_files_connected_light_1120.png");
        vm.FilesVm.IsNamePromptVisible = false;

        // 08: Files disconnected (EDB state with single Switch to MSC CTA)
        vm.SelectedDevice = Dev39Edb;
        SelectNav(vm, "files");
        Pump();
        CaptureAndAssertNoClipping(window, "08_files_empty_edb_light_1120.png");

        // 09: Diagnostics + probe output + expanded console (chronological order)
        vm.SelectedDevice = DevPrime;
        SelectNav(vm, "diagnostics");
        PopulateDiagnostics(vm.DiagnosticsVm);
        vm.DiagnosticsVm.ProbeOutput = "CheckReady=FF | GetInfos=148 B\nStrings: HP_PRIME_REV_C | V2.1.14730\n0000: FA 01 00 00 00 8E 48 50 5F 50 52 49 4D 45 5F 52  ......HP_PRIME_R";
        string now = DateTime.Now.ToString("HH:mm:ss");
        vm.LogLines.Add(new DisplayLogLine(now, "INF", "HP39GII", "PING: PONG | FLASHINFO: 1024x64x2048", false, false));
        vm.LogLines.Add(new DisplayLogLine(now, "INF", "HPPrime", "CheckReady=FF | GetInfos=148 B", false, false));
        vm.IsConsoleExpanded = true;
        CaptureAndAssertNoClipping(window, "09_diagnostics_console_light_1120.png");
        vm.IsConsoleExpanded = false;

        // 10: Overview Dark 960x600 (min window size, via real toggle property)
        window.Width = 960;
        window.Height = 600;
        vm.IsDarkTheme = true;
        vm.SelectedDevice = Dev39Edb;
        SelectNav(vm, "overview");
        CaptureAndAssertNoClipping(window, "10_overview_dark_960.png");

        // 10b: Overview Prime FHID Dark 960x600 (ScrollViewer bounds check)
        vm.SelectedDevice = DevPrimeFhid;
        SelectNav(vm, "overview");
        Pump();
        CaptureAndAssertNoClipping(window, "10b_overview_prime_fhid_dark_960.png");

        // 10c: Remote Calc Dark 960x600
        SelectNav(vm, "calc");
        CaptureAndAssertNoClipping(window, "10c_remote_calc_dark_960.png");

        SelectNav(vm, "flash");
        vm.FlashVm.PrimeOtaRomPath = "/path/to/FlintOS/build/Prime/RevC/FLINTOS.ROM";
        Assert.True(vm.FlashVm.CanPrimeOta);
        Assert.False(vm.FlashVm.CanFlashPrimeRecovery);
        vm.FlashVm.ConfirmPrimeOtaVisible = true;
        CaptureAndAssertNoClipping(window, "10d_flash_prime_fhid_dark_960.png");
        vm.FlashVm.ConfirmPrimeOtaVisible = false;

        // 11: Backup Dark 960x600
        vm.SelectedDevice = Dev39Edb;
        SelectNav(vm, "backup");
        PopulateArchives(vm.BackupVm, vm.L.IsChinese);
        vm.BackupVm.HasProgress = false;
        CaptureAndAssertNoClipping(window, "11_backup_dark_960.png");

        // 12: Files English 960x600 Light
        vm.IsDarkTheme = false;
        vm.ToggleLanguageCommand.Execute(null);
        vm.SelectedDevice = Dev39Msc;
        SelectNav(vm, "files");
        Pump();
        CaptureAndAssertNoClipping(window, "12_files_en_960.png");

        // 13: Diagnostics English 960x600 Light
        SelectNav(vm, "diagnostics");
        PopulateDiagnostics(vm.DiagnosticsVm);
        var diagnosticsView = window.GetVisualDescendants().OfType<DiagnosticsView>().Single();
        var showAllDevices = diagnosticsView.FindControl<CheckBox>("ShowAllDevicesToggle")!;
        var diagnosticsGrid = diagnosticsView.FindControl<DataGrid>("DiagnosticsGrid")!;
        Pump();
        Assert.Equal("5 / 7", vm.DiagnosticsVm.EntryCountText);
        Assert.Contains(diagnosticsGrid.ItemsSource!.Cast<UsbDiagnosticEntry>(), entry => entry.ProductId == 0x2441);
        Assert.DoesNotContain(diagnosticsGrid.ItemsSource!.Cast<UsbDiagnosticEntry>(), entry => entry.VendorId == 0x258A || entry.Path == "/dev/sdb");
        showAllDevices.IsChecked = true;
        Pump();
        Assert.Equal("7", vm.DiagnosticsVm.EntryCountText);
        Assert.Contains(diagnosticsGrid.ItemsSource!.Cast<UsbDiagnosticEntry>(), entry => entry.VendorId == 0x258A);
        Assert.Contains(diagnosticsGrid.ItemsSource!.Cast<UsbDiagnosticEntry>(), entry => entry.Path == "/dev/sdb");
        showAllDevices.IsChecked = false;
        Pump();
        Assert.Equal("5 / 7", vm.DiagnosticsVm.EntryCountText);
        vm.DiagnosticsVm.ProbeOutput = "PING: PONG | FLASHINFO: 1024 blocks x 64 pages x 2048 B";
        CaptureAndAssertNoClipping(window, "13_diagnostics_en_960.png");

        // 17: Flash Prime Rev.C English Dark 960x600 (check narrow layout with 4 action buttons)
        vm.IsDarkTheme = true;
        vm.SelectedDevice = DevPrimeRecovery;
        SelectNav(vm, "flash");
        vm.FlashVm.ConfirmPrimeActionVisible = false;
        CaptureAndAssertNoClipping(window, "17_flash_prime_en_dark_960.png");

        // 18..21: Prime Stage-3 OS views (Overview, Flash + confirm, narrow English Dark Flash, Diagnostics + NAND self-test)
        vm.ToggleLanguageCommand.Execute(null); // back to Chinese
        window.Width = 1120;
        window.Height = 720;
        vm.IsDarkTheme = false;
        vm.SelectedDevice = DevPrimeStage3;
        SelectNav(vm, "overview");
        CaptureAndAssertNoClipping(window, "18_overview_prime_stage3_light_1120.png");

        SelectNav(vm, "flash");
        vm.FlashVm.ConfirmPrimePrompt = vm.L.ConfirmPrimeFlashOsPrompt;
        vm.FlashVm.ConfirmPrimeActionVisible = true;
        CaptureAndAssertNoClipping(window, "19_flash_prime_stage3_light_1120.png");
        vm.FlashVm.ConfirmPrimeActionVisible = false;

        SelectNav(vm, "diagnostics");
        PopulateDiagnostics(vm.DiagnosticsVm);
        vm.DiagnosticsVm.ProbeOutput =
            "NAND self-test PASS (LockMode=2, NAND_ST=0xE0)\n\n" +
            "Status     : PASS (st=0, step=0x0, resp_step=0x0, LockMode=2)\n" +
            "NFSTAT     : 0x0080001D  NAND_ST=0xE0  ECCERR0=0x00000000\n" +
            "Lock       : NFSBLK=0x00000080  NFEBLK=0x00FFFFE0  NFCONT=0x00010047  GPLDAT=0x00000000\n" +
            "Config     : NFCONF=0x81007770  BootNFCONT=0x00000047  BootNFCONF=0x81007770";
        CaptureAndAssertNoClipping(window, "21_diagnostics_prime_stage3_light_1120.png");

        window.Width = 960;
        window.Height = 600;
        vm.IsDarkTheme = true;
        vm.ToggleLanguageCommand.Execute(null); // English Dark 960x600
        vm.SelectedDevice = DevPrimeStage3;
        SelectNav(vm, "flash");
        CaptureAndAssertNoClipping(window, "20_flash_prime_stage3_en_dark_960.png");

        window.Close();
    }

    private static void SelectNav(MainWindowViewModel vm, string key)
    {
        vm.SelectedNavItem = vm.NavItems.First(n => n.Key == key);
        Pump();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
    }

    private static void CaptureAndAssertNoClipping(MainWindow window, string fileName)
    {
        Pump();
        window.UpdateLayout();
        Pump();

        var violations = FindClippingViolations(window);
        string fullPath = Path.Combine(OutputDir, fileName);
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(fullPath);

        Assert.True(
            violations.Count == 0,
            $"{fileName} has {violations.Count} clipping violation(s):\n" + string.Join("\n", violations));
    }

    private static List<string> FindClippingViolations(MainWindow window)
    {
        var issues = new List<string>();
        double maxW = window.Bounds.Width + 1.5;
        double maxH = window.Bounds.Height + 1.5;

        foreach (var visual in window.GetVisualDescendants())
        {
            if (visual is not Control ctrl || !ctrl.IsEffectivelyVisible || ctrl.Bounds.Width <= 0 || ctrl.Bounds.Height <= 0)
            {
                continue;
            }

            bool isTarget = ctrl is Button or TextBox or CheckBox or ComboBox ||
                            (ctrl is Border b && b.Classes.Contains("Card"));
            if (!isTarget)
            {
                continue;
            }

            if (ctrl.GetVisualAncestors().Any(a => a is DataGridRow or DataGridCellsPresenter or DataGridColumnHeadersPresenter or ScrollBar))
            {
                continue;
            }

            bool inVerticalScroll = ctrl.GetVisualAncestors().OfType<ScrollViewer>().Any();
            Point? topLeft = ctrl.TranslatePoint(new Point(0, 0), window);
            Point? bottomRight = ctrl.TranslatePoint(new Point(ctrl.Bounds.Width, ctrl.Bounds.Height), window);
            if (topLeft is null || bottomRight is null)
            {
                continue;
            }

            if (bottomRight.Value.X > maxW)
            {
                string label = (ctrl as ContentControl)?.Content?.ToString() ?? ctrl.Name ?? ctrl.GetType().Name;
                issues.Add($"Horizontal overflow: {ctrl.GetType().Name}('{label}') right={bottomRight.Value.X:F1} > window={window.Bounds.Width:F1}");
            }
            if (!inVerticalScroll && bottomRight.Value.Y > maxH)
            {
                string label = (ctrl as ContentControl)?.Content?.ToString() ?? ctrl.Name ?? ctrl.GetType().Name;
                issues.Add($"Vertical overflow: {ctrl.GetType().Name}('{label}') bottom={bottomRight.Value.Y:F1} > window={window.Bounds.Height:F1}");
            }
        }

        return issues;
    }

    private static void PopulateArchives(FlashBackupViewModel vm, bool isChinese)
    {
        var geom = Hp39giiFlashLayout.DefaultGeometry;
        vm.Archives.Clear();
        var m1 = new FlashBackupManifest(1, CalculatorModel.Hp39gii, BackupKind.RawNand, DateTimeOffset.Now.AddMinutes(-20), DeviceConnectionMode.EdbLoader, "hp39gii-nand-stock.bin", 134_217_728, "9a8b7c6d5e4f3210abcd1234", geom, 0, 1024, [], "clean");
        var m2 = new FlashBackupManifest(1, CalculatorModel.HpPrimeRevC, BackupKind.LogicalArchive, DateTimeOffset.Now.AddHours(-3), DeviceConnectionMode.PrimeNormalHid, "hpprime-revc.hpbackup", 4_194_304, "11223344556677889900aabb", null, 0, 0, [], "ok");
        vm.Archives.Add(new BackupRow(new FlashBackupArchiveEntry("/tmp/a.json", "/tmp/a.bin", m1), "2026-12-20 16:15", FormatHelpers.FormatModel(m1.CalculatorModel), FormatHelpers.FormatBackupKind(m1.BackupKind, isChinese), "128.00 MiB", "0..1023", "0", "9a8b7c6d5e4f"));
        vm.Archives.Add(new BackupRow(new FlashBackupArchiveEntry("/tmp/b.json", "/tmp/b.hpbackup", m2), "2026-12-20 13:30", FormatHelpers.FormatModel(m2.CalculatorModel), FormatHelpers.FormatBackupKind(m2.BackupKind, isChinese), "4.00 MiB", "-", "0", "112233445566"));
        vm.SelectedArchive = vm.Archives[0];
    }

    private static void PopulateDiagnostics(DiagnosticsViewModel vm)
    {
        vm.SetScanResults([
            new UsbDiagnosticEntry("HID", 0x066F, 0x3770, "Freescale", "STMP3770", "", "HP 39GII BootROM HID", "/dev/hidraw0") { IsCalculatorRelated = true },
            new UsbDiagnosticEntry("HID", 0x03F0, 0x1541, "HP", "HP Prime", "5CD9180XYZ", "HP Prime G1 (Rev.A/C)", "/dev/hidraw1") { IsCalculatorRelated = true },
            new UsbDiagnosticEntry("Block", 0, 0, "FlintOS", "EOSRECDISK", "", "HP 39GII EDB Virtual Disk", "/dev/sda") { IsCalculatorRelated = true },
            new UsbDiagnosticEntry("USB", 0xCAFE, 0x4003, "HP", "HP 39GII", "CNA00000000", "FlintOS USB CDC+MSC", "/sys/bus/usb/devices/1-2") { IsCalculatorRelated = true },
            new UsbDiagnosticEntry("HID", 0x03F0, 0x2441, "HP", "HP Prime G2", "", "HP Prime G2 (Unsupported)", "/dev/hidraw2", HasAccess: false) { IsCalculatorRelated = true },
            new UsbDiagnosticEntry("HID", 0x258A, 0x013B, "Peripheral", "USB Keyboard", "", "-", "/dev/hidraw3"),
            new UsbDiagnosticEntry("Block", 0, 0, "Generic", "External disk", "", "Hotplug Block Device", "/dev/sdb"),
        ]);
    }

    private static (MainWindow Window, MainWindowViewModel Vm) CreateFixture()
    {
        var log = new OperationLogService();
        var archives = new FakeArchiveService();
        var hid = new FakeHidTransport();
        var scanner = new UsbDiagnosticsScanner(hid);
        var loc = new LocalizationService();
        var picker = new NoOpPicker();
        var backend39 = new FakeBackend(CalculatorModel.Hp39gii, "HP 39GII", Hp39giiFlashLayout.DefaultGeometry);
        var backendPrime = new FakeBackend(CalculatorModel.HpPrimeRevC, "HP Prime G1 Rev.C", HpPrimeRevCBackend.CreateGeometry(2048));
        var manager = new DeviceManagerService([backend39, backendPrime], log);

        var overviewVm = new OverviewViewModel(manager, log, loc);
        var remoteCalcVm = new RemoteCalcViewModel(manager, log, loc);
        var backupVm = new FlashBackupViewModel(manager, archives, picker, log, loc);
        var flashVm = new FirmwareFlashViewModel(manager, picker, log, loc);
        var filesVm = new FileManagerViewModel(manager, picker, log, loc);
        var diagVm = new DiagnosticsViewModel(scanner, manager, picker, log, loc);
        var mainVm = new MainWindowViewModel(manager, log, loc, overviewVm, remoteCalcVm, backupVm, flashVm, filesVm, diagVm);
        var window = new MainWindow { DataContext = mainVm };
        return (window, mainVm);
    }

    private sealed class NoOpPicker : IStoragePickerService
    {
        public Task<string?> PickOpenFileAsync(string title, IReadOnlyList<string>? extensions = null) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(string title, string suggestedName, string? defaultExtension = null) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
    }

    private sealed class FakeHidTransport : IHidTransport
    {
        public IReadOnlyList<HidDeviceDescriptor> Enumerate(ushort? vendorId = null, ushort? productId = null) => [];
        public IHidStream Open(HidDeviceDescriptor device) => throw new NotSupportedException();
    }

    private sealed class FakeArchiveService : IBackupArchiveService
    {
        public Task<string> WriteManifestAsync(string imagePath, FlashBackupManifest manifest, CancellationToken ct = default) => Task.FromResult(imagePath + ".json");
        public Task<IReadOnlyList<FlashBackupArchiveEntry>> ScanDirectoryAsync(string directory, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<FlashBackupArchiveEntry>>([]);
        public Task<BackupVerificationResult> VerifyArchiveAsync(FlashBackupArchiveEntry entry, CancellationToken ct = default) => Task.FromResult(new BackupVerificationResult(true, "ok", entry.Manifest.Sha256, entry.Manifest.Sha256));
        public BackupVerificationResult CheckRestoreCompatibility(FlashBackupArchiveEntry entry, CalculatorModel targetModel, FlashGeometry? targetGeometry) => new(true, "ok", null, null);
    }

    private sealed class FakeBackend(CalculatorModel model, string name, FlashGeometry geometry) : ICalculatorBackend
    {
        public CalculatorModel Model => model;
        public string DisplayName => name;
        public FlashGeometry DefaultGeometry => geometry;
        public bool Supports(DeviceDescriptor device) => device.Model == model;
        public Task<IReadOnlyList<DeviceDescriptor>> DiscoverAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeviceDescriptor>>([]);
        public Task<FlashGeometry> QueryGeometryAsync(DeviceDescriptor device, CancellationToken ct = default) => Task.FromResult(geometry);
        public Task<OperationResult> BootRamLoaderAsync(DeviceDescriptor device, string loaderPath, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
        public Task<FlashBackupResult> BackupRawFlashAsync(DeviceDescriptor device, string outputDirectory, uint? startBlock, uint? blockCount, string? ramLoaderPath, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(new FlashBackupResult(true, "", "", null, [], "ok"));
        public Task<OperationResult> RestoreRawFlashAsync(DeviceDescriptor device, FlashBackupArchiveEntry archive, bool allowProtectedBlocks, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
        public Task<FlashBackupResult> BackupLogicalAsync(DeviceDescriptor device, string outputDirectory, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(new FlashBackupResult(true, "", "", null, [], "ok"));
        public Task<OperationResult> FlashFirmwareAsync(DeviceDescriptor device, FirmwarePackageSpec spec, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
        public Task<PrimeBundleResult> BundleFirmwareAsync(FirmwarePackageSpec spec, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(new PrimeBundleResult(true, "", "", [], "ok"));
        public Task<ICalculatorFileSystem> OpenFileSystemAsync(DeviceDescriptor device, CancellationToken ct = default) =>
            Task.FromResult<ICalculatorFileSystem>(new FakeFileSystem(device.Mode == DeviceConnectionMode.PrimeStage2Loader));
        public Task<OperationResult> SwitchToMscAsync(DeviceDescriptor device, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
        public Task<OperationResult> RebootAsync(DeviceDescriptor device, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
        public Task<OperationResult> RebootToBootloaderAsync(DeviceDescriptor device, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
        public Task<OperationResult> FormatFatAsync(DeviceDescriptor device, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
        public Task<OperationResult> RunNandSelfTestAsync(DeviceDescriptor device, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
        public Task<FlintDeviceInfo?> QueryFlintInfoAsync(DeviceDescriptor device, CancellationToken ct = default) =>
            Task.FromResult<FlintDeviceInfo?>(device.Mode == DeviceConnectionMode.FlintHidOs
                ? new FlintDeviceInfo(0x0100, FlintModelId.HpPrimeRevC, FlintStage.Os, 1u << 14,
                    400_000_000, 133_000_000, 66_000_000, 4050,
                    24 * 1024 * 1024, 32 * 1024 * 1024, 12000, 16384,
                    256 * 1024 * 1024, 3_267_868, 4_000_000, 95_000,
                    0x30000000, 0x31C00000, 0x31C00000, "2026.12.21-fhid", "HP Prime Rev.C")
                : null);
        public Task<OperationResult> ProbeDiagnosticsAsync(DeviceDescriptor device, CancellationToken ct = default) => Task.FromResult(OperationResult.Ok("ok"));
    }

    private sealed class FakeFileSystem(bool readOnly) : ICalculatorFileSystem
    {
        public string RootLabel => readOnly ? "HP Prime FAT16 (RO)" : "FlintOS";
        public string MountPath => readOnly ? "fls2://0x00502000" : "/mnt/fake";
        public long TotalBytes => 113_246_208;
        public long FreeBytes => 99_614_720;
        public bool IsReadOnly => readOnly;
        public Task<IReadOnlyList<RemoteFileEntry>> ListAsync(string relativePath, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemoteFileEntry>>(readOnly
                ? [
                    new("FLINTOS.ROM", "FLINTOS.ROM", false, 3_145_728, DateTimeOffset.Now.AddMinutes(-10)),
                    new("STOCK_OS.ROM", "STOCK_OS.ROM", false, 1_048_576, DateTimeOffset.Now.AddDays(-2)),
                  ]
                : [
                    new("apps", "apps", true, 0, DateTimeOffset.Now.AddDays(-1)),
                    new("notes", "notes", true, 0, DateTimeOffset.Now.AddHours(-6)),
                    new("config.ini", "config.ini", false, 512, DateTimeOffset.Now.AddMinutes(-30)),
                    new("matrix_lab.cas", "matrix_lab.cas", false, 18_432, DateTimeOffset.Now.AddMinutes(-12)),
                    new("bode_plot.png", "bode_plot.png", false, 24_576, DateTimeOffset.Now.AddMinutes(-5)),
                  ]);
        public Task DownloadAsync(string relativePath, string localDestinationPath, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task UploadAsync(string localSourcePath, string targetDirectoryRelativePath, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string relativePath, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string relativePath, bool recursive, CancellationToken ct = default) => Task.CompletedTask;
        public Task RenameAsync(string relativePath, string newName, CancellationToken ct = default) => Task.CompletedTask;
        public Task EjectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
