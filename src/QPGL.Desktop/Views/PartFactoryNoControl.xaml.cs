using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using QPGL.Desktop.Services;
using QPGL.Domain.Common;
using QPGL.Domain.Parts;
using QPGL.Infrastructure.Parts;

namespace QPGL.Desktop.Views;

/// <summary>配件列表行（属性库行 + 绑定数展示列）。</summary>
public sealed class PartListRow
{
    public string Cp { get; set; } = "";
    public string Nno { get; set; } = "";
    public string Na1 { get; set; } = "";
    public string Ty { get; set; } = "";
    public int BindCount { get; set; }
}

/// <summary>
/// 工厂编号绑定页（系统管理菜单，qp11 PartFactoryNoWindow 同构复刻）：
/// 左侧配件列表（tbprnoty 属性库，三条件服务端检索 + 无限滚动），选中后右侧维护其工厂编号绑定。
/// 绑定按 nno（零件号）不区分厂牌；工厂编号全库唯一（重复时后端返回含已绑定配件的错误消息）。
/// 绑定关系供散件入库「表格导入」按工厂编号匹配配件（编号规范化为系统 nno 后全链路一致）。
/// </summary>
public partial class PartFactoryNoControl : UserControl
{
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _gysDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };

    /// <summary>无限滚动分页状态（PartPickWindow 同机制）。</summary>
    private const int PageSize = 100;
    private int _page = 1;
    private int _total;
    private bool _loadingMore;
    private int _searchSeq;

    private readonly ObservableCollection<PartListRow> _parts = [];
    private readonly ObservableCollection<PartFactoryNoRow> _bindings = [];
    private readonly ObservableCollection<Domain.Partners.SupplierRow> _supplierSuggestions = [];

    /// <summary>绑定计数快照（nno→绑定数，Loaded 与增删后刷新）。</summary>
    private Dictionary<string, int> _bindCounts = new(StringComparer.OrdinalIgnoreCase);

    private PartListRow? _selectedPart;
    private int _bindSeq;

    // 用户滚动手势门（PartPickWindow 同机制：每次自动加载后需新的用户手势才允许下一次加载）
    private DateTime _lastUserScrollGesture = DateTime.MinValue;
    private DateTime _lastLoadRequested = DateTime.MinValue;

    public PartFactoryNoControl()
    {
        InitializeComponent();
        PartGrid.ItemsSource = _parts;
        DgBindings.ItemsSource = _bindings;
        FactoryNameList.ItemsSource = _supplierSuggestions;
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await SearchAsync(); };
        _gysDebounce.Tick += async (_, _) => { _gysDebounce.Stop(); await SearchSupplierSuggestionsAsync(); };
        Loaded += async (_, _) =>
        {
            await LoadBindCountsAsync();
            await SearchAsync();
            var sv = FindDescendantScrollViewer(PartGrid);
            if (sv is not null) sv.ScrollChanged += PartGrid_ScrollChanged;
            PartGrid.AddHandler(System.Windows.Controls.Primitives.ScrollBar.ScrollEvent,
                new RoutedEventHandler((_, _) => _lastUserScrollGesture = DateTime.Now));
            PartGrid.PreviewMouseWheel += (_, _) => _lastUserScrollGesture = DateTime.Now;
        };
    }

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var hit = FindDescendantScrollViewer(System.Windows.Media.VisualTreeHelper.GetChild(root, i));
            if (hit is not null) return hit;
        }
        return null;
    }

    // ---- 左侧配件检索（服务端分页 + 无限滚动，PartPickWindow 同构） ----

    private async Task LoadBindCountsAsync()
    {
        try
        {
            var rows = await Db.PartFactoryNo.GetAllAsync();
            _bindCounts = rows.Where(r => !string.IsNullOrWhiteSpace(r.Nno))
                .GroupBy(r => r.Nno.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            _bindCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void Box_TextChanged(object sender, TextChangedEventArgs e)
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        // ←/→ 方向键在 编码→名称→车型 条件框间流转并全选（光标在边界时才切换，框内移动不受影响）
        if (e.Key == Key.Left && box.CaretIndex == 0)
        {
            var target = box == Na1Box ? CpBox : box == TyBox ? Na1Box : null;
            if (target is not null)
            {
                target.Focus();
                target.SelectAll();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Right && box.CaretIndex == box.Text.Length)
        {
            var target = box == CpBox ? Na1Box : box == Na1Box ? TyBox : null;
            if (target is not null)
            {
                target.Focus();
                target.SelectAll();
            }
            e.Handled = true;
        }
    }

    private async Task SearchAsync()
    {
        // 竞态守卫：递增序号，慢的旧请求返回后直接丢弃
        var seq = ++_searchSeq;
        try
        {
            var request = new PartProfileQueryRequest
            {
                Nno = CpBox.Text.Trim(),
                Na1 = Na1Box.Text.Trim(),
                Ty = TyBox.Text.Trim(),
                Page = 1,
                PageSize = PageSize,
            };
            var result = await Db.PartProfiles.SearchAsync(request);
            if (seq != _searchSeq) return;

            _parts.Clear();
            foreach (var p in result.Items)
            {
                _parts.Add(new PartListRow
                {
                    Cp = p.Cp.Trim(),
                    Nno = p.Nno.Trim(),
                    Na1 = p.Na1.Trim(),
                    Ty = p.Ty.Trim(),
                    BindCount = _bindCounts.TryGetValue(p.Nno.Trim(), out var c) ? c : 0,
                });
            }
            _page = 1;
            _total = result.Total;
            _loadingMore = false;
            TxtStatus.Text = result.Total == 0 ? "无匹配配件" : $"共 {result.Total} 条（滚动加载更多）";
        }
        catch (Exception ex)
        {
            if (seq == _searchSeq) TxtStatus.Text = "查询失败：" + ex.Message;
        }
    }

    private async void PartGrid_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        if (sv.VerticalOffset + sv.ViewportHeight >= sv.ExtentHeight - 40 && e.VerticalChange != 0
            && _lastUserScrollGesture > _lastLoadRequested)
        {
            _lastLoadRequested = DateTime.Now;   // 消耗本次手势：下一次加载需新手势
            await LoadMoreAsync();
        }
    }

    private async Task LoadMoreAsync()
    {
        if (_loadingMore || _parts.Count == 0 || _parts.Count >= _total) return;
        _loadingMore = true;
        var seq = _searchSeq;
        try
        {
            var request = new PartProfileQueryRequest
            {
                Nno = CpBox.Text.Trim(),
                Na1 = Na1Box.Text.Trim(),
                Ty = TyBox.Text.Trim(),
                Page = _page + 1,
                PageSize = PageSize,
            };
            var result = await Db.PartProfiles.SearchAsync(request);
            if (seq != _searchSeq) return;
            _page++;
            _total = result.Total;
            foreach (var p in result.Items)
            {
                _parts.Add(new PartListRow
                {
                    Cp = p.Cp.Trim(),
                    Nno = p.Nno.Trim(),
                    Na1 = p.Na1.Trim(),
                    Ty = p.Ty.Trim(),
                    BindCount = _bindCounts.TryGetValue(p.Nno.Trim(), out var c) ? c : 0,
                });
            }
        }
        catch
        {
            // 加载失败保持当前列表
        }
        finally
        {
            _loadingMore = false;
        }
    }

    // ---- 多条件查询（SaleControl.MultiCodeSearch 同构复用） ----

    /// <summary>多条件查询：弹窗逐行输入零件号（默认精准匹配，行首 / 包含匹配），一次查回多个配件替换结果列表。</summary>
    private async void MultiCodeSearch_Click(object sender, RoutedEventArgs e)
    {
        var codesText = ShowMultiCodeDialog();
        if (codesText is null) return;

        // 解析与开单页 SearchByCodesAsync 同构：行首 / = 包含匹配
        var codes = new List<(string Code, bool Contains)>();
        foreach (var raw in codesText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var contains = line.StartsWith('/');
            var code = contains ? line[1..].Trim() : line;
            if (code.Length > 0) codes.Add((code, contains));
        }
        if (codes.Count == 0)
        {
            TxtStatus.Text = "请输入零件号（一行一个）";
            return;
        }

        var seq = ++_searchSeq;   // 竞态守卫：作废挂起的防抖/旧请求
        _debounce.Stop();
        try
        {
            var rows = await Db.PartProfiles.SearchByNnosAsync(codes);
            if (seq != _searchSeq) return;
            _parts.Clear();
            foreach (var p in rows)
            {
                _parts.Add(new PartListRow
                {
                    Cp = p.Cp.Trim(),
                    Nno = p.Nno.Trim(),
                    Na1 = p.Na1.Trim(),
                    Ty = p.Ty.Trim(),
                    BindCount = _bindCounts.TryGetValue(p.Nno.Trim(), out var c) ? c : 0,
                });
            }
            _page = 1;
            _total = rows.Count;   // 多编码一次取全，不再触发无限滚动翻页
            _loadingMore = false;
            TxtStatus.Text = rows.Count == 0 ? "无匹配配件" : $"多编码查询命中 {rows.Count} 行";
        }
        catch (Exception ex)
        {
            if (seq == _searchSeq) TxtStatus.Text = "查询失败：" + ex.Message;
        }
    }

    /// <summary>多编码输入窗（SaleControl.ShowMultiCodeDialog 同构：多行文本框 + 确定/取消）。取消返回 null。</summary>
    private string? ShowMultiCodeDialog()
    {
        var box = new TextBox
        {
            Height = 200,
            Margin = new Thickness(0, 6, 0, 6),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var win = new Window
        {
            Title = "多条件查询",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        var okBtn = new Button
        {
            Content = "确定", IsDefault = true,
            Padding = new Thickness(22, 4, 22, 4), Margin = new Thickness(0, 0, 10, 0),
        };
        var cancelBtn = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(22, 4, 22, 4) };
        if (Application.Current.TryFindResource("PrimaryButtonStyle") is Style primary) okBtn.Style = primary;
        okBtn.Click += (_, _) =>
        {
            if (box.Text.Split('\n').All(l => string.IsNullOrWhiteSpace(l)))
            {
                MessageBox.Show("请输入至少一个零件号（一行一个）。", "多条件查询",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            win.DialogResult = true;
        };

        var body = new StackPanel { Margin = new Thickness(16) };
        body.Children.Add(new TextBlock
        {
            Text = "请输入零件号（一行一个）；默认精准匹配，编码前加 / 表示包含匹配：",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(okBtn);
        buttons.Children.Add(cancelBtn);
        body.Children.Add(buttons);
        win.Content = body;
        win.Loaded += (_, _) => box.Focus();

        return win.ShowDialog() == true ? box.Text : null;
    }

    // ---- 右侧绑定管理 ----

    private async void PartGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedPart = PartGrid.SelectedItem as PartListRow;
        if (_selectedPart is null)
        {
            TxtSelectedPart.Text = "未选择配件";
            _bindings.Clear();
            return;
        }
        TxtSelectedPart.Text = $"{_selectedPart.Nno} - {_selectedPart.Na1}";
        await LoadBindingsAsync();
    }

    private async Task LoadBindingsAsync()
    {
        if (_selectedPart is null) return;
        var seq = ++_bindSeq;
        try
        {
            var rows = await Db.PartFactoryNo.GetByNnoAsync(_selectedPart.Nno);
            if (seq != _bindSeq || _selectedPart is null) return;
            _bindings.Clear();
            foreach (var r in rows) _bindings.Add(r);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"加载绑定数据失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void TxtFactoryNo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await BindAsync();
        }
    }

    private async void BtnBind_Click(object sender, RoutedEventArgs e) => await BindAsync();

    private async Task BindAsync()
    {
        if (_selectedPart is null)
        {
            MessageBox.Show("请先在左侧选择要绑定的配件", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var factoryNo = TxtFactoryNo.Text.Trim();
        if (factoryNo.Length == 0)
        {
            MessageBox.Show("请输入工厂编号", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtFactoryNo.Focus();
            return;
        }

        try
        {
            var error = await Db.PartFactoryNo.AddAsync(_selectedPart.Nno, factoryNo, TxtFactoryName.Text);
            if (error is not null)
            {
                MessageBox.Show(error, "绑定失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            TxtStatus.Text = $"已绑定工厂编号 {factoryNo} → {_selectedPart.Nno}";
            TxtFactoryNo.Text = "";
            TxtFactoryName.Text = "";
            TxtFactoryNo.Focus();
            _selectedPart.BindCount++;
            PartGrid.Items.Refresh();
            // 配件缓存失效：编码框工厂编号扩展映射（PartCacheService）与绑定数快照立即生效
            Services.PartCacheService.Invalidate();
            await LoadBindCountsAsync();
            await LoadBindingsAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"绑定失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnDeleteBinding_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not PartFactoryNoRow binding) return;
        if (MessageBox.Show($"确定删除工厂编号 {binding.FactoryNo} 的绑定？", "确认",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            await Db.PartFactoryNo.DeleteAsync(binding.Id);
            TxtStatus.Text = $"已删除工厂编号 {binding.FactoryNo}";
            // 配件缓存失效：编码框工厂编号扩展映射（PartCacheService）立即生效
            Services.PartCacheService.Invalidate();
            if (_selectedPart is not null && _selectedPart.BindCount > 0) _selectedPart.BindCount--;
            PartGrid.Items.Refresh();
            await LoadBindCountsAsync();
            await LoadBindingsAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---- 工厂名称联想（入库页 cmm_class FRDM 同机制） ----

    private void FactoryNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _gysDebounce.Stop();
        _gysDebounce.Start();
        FactoryNamePopup.IsOpen = true;
    }

    private async Task SearchSupplierSuggestionsAsync()
    {
        var kw = TxtFactoryName.Text.Trim();
        if (kw.Length == 0)
        {
            _supplierSuggestions.Clear();
            FactoryNamePopup.IsOpen = false;
            return;
        }
        try
        {
            var request = new PagedRequest { Page = 1, PageSize = 200, Sort = "gyno", Order = "asc", Keyword = kw };
            var result = await Db.Suppliers.SearchMergedAsync(request);
            _supplierSuggestions.Clear();
            foreach (var s in result.Items) _supplierSuggestions.Add(s);
            FactoryNamePopup.IsOpen = _supplierSuggestions.Count > 0;
        }
        catch { /* 联想失败不阻断输入 */ }
    }

    private void FactoryNameBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                if (FactoryNameList.Items.Count > 0)
                {
                    FactoryNamePopup.IsOpen = true;
                    FactoryNameList.SelectedIndex = Math.Min(FactoryNameList.SelectedIndex + 1, FactoryNameList.Items.Count - 1);
                    FactoryNameList.ScrollIntoView(FactoryNameList.SelectedItem);
                }
                e.Handled = true;
                break;
            case Key.Up:
                if (FactoryNameList.Items.Count > 0 && FactoryNameList.SelectedIndex > 0)
                {
                    FactoryNameList.SelectedIndex--;
                    FactoryNameList.ScrollIntoView(FactoryNameList.SelectedItem);
                }
                e.Handled = true;
                break;
            case Key.Enter:
                // 有高亮项时回车选中，否则交给 TxtFactoryNo_KeyDown 走绑定
                if (FactoryNameList.SelectedItem is Domain.Partners.SupplierRow s)
                {
                    ApplySupplier(s);
                    e.Handled = true;
                }
                break;
        }
    }

    private void FactoryNameList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (FactoryNameList.SelectedItem is Domain.Partners.SupplierRow s) ApplySupplier(s);
    }

    private void ApplySupplier(Domain.Partners.SupplierRow s)
    {
        TxtFactoryName.Text = s.Gyname.Trim();
        TxtFactoryNo.Focus();
    }
}
