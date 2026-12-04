using System;
using System.Windows.Controls;

namespace QPGL.Desktop.Views;

public partial class DesktopControl : UserControl, IDisposable
{
    private readonly ViewModels.DesktopViewModel _vm;

    public DesktopControl(ViewModels.MainViewModel main)
    {
        InitializeComponent();
        _vm = new ViewModels.DesktopViewModel(main);
        DataContext = _vm;
    }

    public void Dispose() => _vm.Dispose();
}
