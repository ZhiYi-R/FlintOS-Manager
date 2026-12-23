using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.App.ViewModels;
using FlintOS.Manager.App.Views;
using Microsoft.Extensions.DependencyInjection;

namespace FlintOS.Manager.App;

public sealed partial class App : Application
{
    public IServiceProvider? Services { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var collection = new ServiceCollection();
        ServiceRegistration.ConfigureServices(collection);
        Services = collection.BuildServiceProvider();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainVm = Services.GetRequiredService<MainWindowViewModel>();
            mainVm.RestorePersistedSettings();
            var window = new MainWindow { DataContext = mainVm };
            var picker = Services.GetRequiredService<StoragePickerService>();
            picker.AttachWindow(window);
            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
