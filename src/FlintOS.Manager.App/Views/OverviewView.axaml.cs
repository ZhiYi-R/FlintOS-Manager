using System.ComponentModel;
using Avalonia.Controls;
using FlintOS.Manager.App.ViewModels;

namespace FlintOS.Manager.App.Views;

public sealed partial class OverviewView : UserControl
{
    private OverviewViewModel? _vm;

    public OverviewView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null) _vm.L.PropertyChanged -= OnLocalizationChanged;
        _vm = DataContext as OverviewViewModel;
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
        PartitionsGrid.Columns[0].Header = _vm.L.ColPartition;
        PartitionsGrid.Columns[1].Header = _vm.L.ColBlocks;
        PartitionsGrid.Columns[2].Header = _vm.L.ColStartPage;
        PartitionsGrid.Columns[3].Header = _vm.L.ColSize;
        PartitionsGrid.Columns[4].Header = _vm.L.ColAccess;
    }
}
