using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FlintOS.Manager.App.ViewModels;

namespace FlintOS.Manager.App.Views;

public sealed partial class DiagnosticsView : UserControl
{
    private DiagnosticsViewModel? _vm;

    public DiagnosticsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null) _vm.L.PropertyChanged -= OnLocalizationChanged;
        _vm = DataContext as DiagnosticsViewModel;
        if (_vm is not null)
        {
            _vm.L.PropertyChanged += OnLocalizationChanged;
            ApplyHeaders();
        }
    }

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e) => ApplyHeaders();

    private void ApplyHeaders()
    {
        if (_vm is null) return;
        DiagnosticsGrid.Columns[0].Header = _vm.L.ColTransport;
        DiagnosticsGrid.Columns[2].Header = _vm.L.ColVendor;
        DiagnosticsGrid.Columns[3].Header = _vm.L.ColProduct;
        DiagnosticsGrid.Columns[4].Header = _vm.L.ColMatch;
        DiagnosticsGrid.Columns[5].Header = _vm.L.PathLabel;
    }

    private async void OnCopyOutputClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || string.IsNullOrWhiteSpace(_vm.ProbeOutput)) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(_vm.ProbeOutput).ConfigureAwait(true);
        }
    }
}
