using Avalonia.Controls;
using Avalonia.Interactivity;
using FlintOS.Manager.App.Services;
using FlintOS.Manager.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace FlintOS.Manager.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Opened += async (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                await vm.RefreshDevicesAsync().ConfigureAwait(true);
            }
        };
    }

    private async void OnCopyLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(vm.ExportLogsText()).ConfigureAwait(true);
        }
    }

    private async void OnExportLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (Avalonia.Application.Current is not App app || app.Services is null) return;
        var picker = app.Services.GetRequiredService<IStoragePickerService>();
        string? path = await picker.PickSaveFileAsync("Export Logs", "flintos-manager.log", "log").ConfigureAwait(true);
        if (!string.IsNullOrEmpty(path))
        {
            await File.WriteAllTextAsync(path, vm.ExportLogsText()).ConfigureAwait(true);
        }
    }
}
