using System.ComponentModel;
using Avalonia.Controls;
using FlintOS.Manager.App.ViewModels;

namespace FlintOS.Manager.App.Views;

public sealed partial class FileManagerView : UserControl
{
    private FileManagerViewModel? _vm;

    public FileManagerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null) _vm.L.PropertyChanged -= OnLocalizationChanged;
        _vm = DataContext as FileManagerViewModel;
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
        FilesGrid.Columns[0].Header = _vm.L.ColName;
        FilesGrid.Columns[1].Header = _vm.L.ColKind;
        FilesGrid.Columns[2].Header = _vm.L.ColSize;
        FilesGrid.Columns[3].Header = _vm.L.ColModified;
    }

    private void OnFilesGridDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (_vm?.CanOpenSelected == true && _vm.EnterSelectedDirectoryCommand.CanExecute(null))
        {
            _vm.EnterSelectedDirectoryCommand.Execute(null);
        }
    }
}
