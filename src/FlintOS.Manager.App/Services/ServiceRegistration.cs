using FlintOS.Manager.App.ViewModels;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Hp39gii;
using FlintOS.Manager.Devices.HpPrime;
using FlintOS.Manager.Devices.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace FlintOS.Manager.App.Services;

public static class ServiceRegistration
{
    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IOperationLogService, OperationLogService>();
        services.AddSingleton<IBackupArchiveService, BackupArchiveService>();
        services.AddSingleton<IHidTransport, HidSharpTransport>();
        services.AddSingleton<IUsbBulkTransport, PlatformUsbBulkTransport>();
        services.AddSingleton<IBlockEdbTransportFactory, PlatformBlockEdbTransportFactory>();
        services.AddSingleton<UsbDiagnosticsScanner>();

        services.AddSingleton<ICalculatorBackend, Hp39giiBackend>();
        services.AddSingleton<ICalculatorBackend, HpPrimeRevCBackend>();
        services.AddSingleton<IDeviceManagerService, DeviceManagerService>();

        services.AddSingleton<StoragePickerService>();
        services.AddSingleton<IStoragePickerService>(sp => sp.GetRequiredService<StoragePickerService>());
        services.AddSingleton<IUserSettingsService, JsonUserSettingsService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<LocalizationService>();

        services.AddSingleton<OverviewViewModel>();
        services.AddSingleton<RemoteCalcViewModel>();
        services.AddSingleton<FlashBackupViewModel>();
        services.AddSingleton<FirmwareFlashViewModel>();
        services.AddSingleton<FileManagerViewModel>();
        services.AddSingleton<DiagnosticsViewModel>();
        services.AddSingleton<MainWindowViewModel>();
    }
}
