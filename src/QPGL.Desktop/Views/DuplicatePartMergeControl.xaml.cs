using System.Windows;
using System.Windows.Controls;
using QPGL.Desktop.ViewModels;

namespace QPGL.Desktop.Views;

/// <summary>重复配件合并（属性定义 A8DUP）：扫描 → 勾选 → 一键合并。</summary>
public partial class DuplicatePartMergeControl : UserControl
{
    private readonly DuplicatePartMergeViewModel _vm = new();

    public DuplicatePartMergeControl()
    {
        InitializeComponent();
        DataContext = _vm;
    }

    private async void UserControl_Loaded(object sender, RoutedEventArgs e)
        => await _vm.ScanAsync(System.Threading.CancellationToken.None);
}
