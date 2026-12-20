using System.ComponentModel;
using Avalonia.Controls;
using FlintOS.Manager.App.ViewModels;

namespace FlintOS.Manager.App.Views;

public sealed partial class FlashBackupView : UserControl
{
    private FlashBackupViewModel? _vm;

    public FlashBackupView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null) _vm.L.PropertyChanged -= OnLocalizationChanged;
        _vm = DataContext as FlashBackupViewModel;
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
        ArchivesGrid.Columns[0].Header = _vm.L.ColTime;
        ArchivesGrid.Columns[1].Header = _vm.L.ColModel;
        ArchivesGrid.Columns[2].Header = _vm.L.ColKind;
        ArchivesGrid.Columns[3].Header = _vm.L.ColSize;
        ArchivesGrid.Columns[4].Header = _vm.L.ColRange;
        ArchivesGrid.Columns[5].Header = _vm.L.ColBadPages;
    }
}
