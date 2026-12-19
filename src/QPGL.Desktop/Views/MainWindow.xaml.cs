using System.Windows;
using System.Windows.Input;
using QPGL.Desktop.Services;
using QPGL.Desktop.ViewModels;

namespace QPGL.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    /// <summary>VIN 查询窗单例（qp11 _vinQueryWindow 同构）：已打开时再次点菜单仅激活，避免多开</summary>
    private VinQueryWindow? _vinQueryWindow;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.RequestClose += Close;
        _vm.UnprintedReminderReady += bills => ShowUnprintedDialog(bills, isReminder: true);
        Loaded += (_, _) => _vm.OpenDefault();
        // 启动静默检查更新（appsettings.json Update:AutoCheck=false 可关闭）
        Loaded += async (_, _) => await StartupUpdateCheckAsync();
        // 旧 pg_main.prg L115：F11 热键随时弹出厂牌切换（fr_cp）
        // F3（qp11 MainWindow_KeyDown）：激活 Tab 为销售开单页时切换开单/查询双模式，否则打开客户资料
        KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.F11)
            {
                var brand = new BrandWindow(mandatory: false);
                brand.ShowDialog();
                // 旧 fr_cp T_.row5：只改标题不刷新已开页面（会话变量下次取数生效）
                Title = $"QP12 配件管理系统 帐套：{AppSession.DeptNo} 厂牌：[{AppSession.Brand}]";
            }
            else if (e.Key == System.Windows.Input.Key.F3)
            {
                e.Handled = true;
                if (_vm.ActiveTab?.Content is SaleControl sale)
                    sale.OnQuery();
                else
                    _vm.OpenPartnersCommand.Execute(null);
            }
            else if (e.Key == System.Windows.Input.Key.F9)
            {
                // F9：清空销售开单所有输入与明细
                if (_vm.ActiveTab?.Content is SaleControl sc)
                {
                    e.Handled = true;
                    sc.ClearBill();
                }
            }
            else if (e.Key == System.Windows.Input.Key.F5)
            {
                // F5：确认单据（销售开单页，等价点「确认单据」按钮）
                if (_vm.ActiveTab?.Content is SaleControl sc2)
                {
                    e.Handled = true;
                    sc2.ConfirmBill();
                }
            }
            else if (e.Key == System.Windows.Input.Key.F7)
            {
                // F7：查询模式重打印（选中单据直接发送打印机）
                if (_vm.ActiveTab?.Content is SaleControl sale7 && sale7.IsQueryMode)
                {
                    e.Handled = true;
                    _ = sale7.ReprintSelectedAsync();
                }
            }
            else if (e.Key == System.Windows.Input.Key.F8)
            {
                // F8：修改库存售价（选中配件，2026-11-04 需求）
                if (_vm.ActiveTab?.Content is SaleControl sale8)
                {
                    e.Handled = true;
                    _ = sale8.OpenStockPriceEditorAsync();
                }
            }
        };
        // 双击 Shift：销售开单页光标定位到客户名称框并全选（旧 VFP ON KEY LABEL SHIFT 习惯）
        KeyUp += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.LeftShift || e.Key == System.Windows.Input.Key.RightShift)
            {
                if (_vm.ActiveTab?.Content is SaleControl sale)
                    sale.OnShiftDoubleTap();
            }
        };
    }

    /// <summary>退出确认标记：本次关闭流程已通过「确定要退出软件吗？」，避免脏检查循环里重复弹窗；
    /// 中途放弃关闭时复位，下次关闭重新询问。</summary>
    private bool _exitConfirmed;

    /// <summary>关闭确认已全部通过：再次进入 OnClosing 时直接放行，不再拦截。</summary>
    private bool _closeApproved;

    /// <summary>异步确认进行中：期间再次触发关闭（X/菜单）直接忽略，避免嵌套确认窗或死循环。</summary>
    private bool _confirmingClose;

    /// <summary>软件退出前：先弹退出确认（2026-11-04 需求，防误点直接退出）；
    /// 确认后再做脏检查（2026-11-02 暂存需求）：任一散件入库页有未暂存改动 → 逐页弹窗，取消则不退出。
    /// 窗口 X 与菜单「退出」两条路径均经过此方法。
    /// 注意：Closing 是同步事件，异步确认期间必须保持 e.Cancel = true；
    /// 确认全部通过后必须经 Dispatcher 排队再 Close()，确保真正的关闭动作发生在
    /// OnClosing 返回之后。确认链若同步完成（await 未让出线程），续体仍在本次关闭的
    /// 调用栈内，直接 Close() 会命中 Window.VerifyNotClosing 抛
    /// InvalidOperationException（原有崩溃即此原因）。</summary>
    protected override async void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_closeApproved)
        {
            base.OnClosing(e);
            return;
        }

        // 先取消本次关闭，等异步确认结果（确认期间窗口保持打开，弹窗/存库才能正常进行）
        e.Cancel = true;
        if (_confirmingClose) return;

        _confirmingClose = true;
        try
        {
            if (!_exitConfirmed)
            {
                if (MessageBox.Show(this, "确定要退出软件吗？", "退出确认",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                _exitConfirmed = true;
            }

            foreach (var instock in _vm.Tabs.Select(t => t.Content).OfType<InStockControl>().ToList())
            {
                if (!await instock.ConfirmCloseAsync())
                {
                    _exitConfirmed = false;
                    return;
                }
            }

            _closeApproved = true;
            // 排队到 OnClosing 返回之后再真正关窗：同步完成的确认链不会让出线程，
            // 直接在事件内 Close() 仍处于关闭中，会再次命中 VerifyNotClosing。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal,
                new Action(() => Close()));
        }
        finally
        {
            _confirmingClose = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.Dispose();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }

    private void OpenPrintSettings_Click(object sender, RoutedEventArgs e)
    {
        new PrintFooterSettingsWindow().ShowDialog();
    }

    // ==== 未打印单据提醒（§8.3.1，qp11 MainWindow 同构）====

    /// <summary>到点提醒弹窗（非模态置顶+提示音，不阻塞主窗口操作；去重已在 MainViewModel 按「当天已提醒单号」完成）。</summary>
    private void ShowUnprintedDialog(IReadOnlyList<Infrastructure.Printing.UnprintedBill> bills, bool isReminder)
    {
        var dialog = new UnprintedBillRemindDialog(bills.ToList(), isReminder) { Owner = this };
        dialog.Show();
    }

    /// <summary>点击状态栏「未打印单据 N 张」：现查现显查看清单（qp11 UnprintedCount_Click 同构）。</summary>
    private async void UnprintedCount_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            var bills = await _vm.GetUnprintedNowAsync();
            if (bills.Count == 0)
            {
                MessageBox.Show(this, "当前没有未打印的单据。", "未打印单据",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            ShowUnprintedDialog(bills, isReminder: false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"查询未打印单据失败：{ex.Message}", "未打印单据",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>系统管理(S) → 标签打印（qp11 复刻：三条件查询 + 模板/条码/预览编辑 + 批量打印，以标签页打开）。</summary>
    private void OpenLabelPrint_Click(object sender, RoutedEventArgs e)
    {
        _vm.OpenTab("labelPrint", "标签打印", () => new LabelPrintControl());
    }

    /// <summary>系统管理(S) → 打印模式设置（2026-12-19 需求：销售/退货清单票面可视化模板编辑，本地存储按设备独立）。</summary>
    private void OpenPrintTemplateSettings_Click(object sender, RoutedEventArgs e)
    {
        _vm.OpenTab("printTemplate", "打印模式设置", () => new PrintTemplateSettingsControl());
    }

    /// <summary>系统管理(S) → 工厂编号绑定（qp11 复刻：维护工厂发货表格编号 ↔ 零件号绑定，以标签页打开）。</summary>
    private void OpenFactoryNoBind_Click(object sender, RoutedEventArgs e)
    {
        _vm.OpenTab("factoryNoBind", "工厂编号绑定", () => new PartFactoryNoControl());
    }

    /// <summary>系统管理(S) → VIN 查询（qp11 复刻：VIN 解码 + 318car/品秀 适配配件查询）。</summary>
    private void OpenVinQuery_Click(object sender, RoutedEventArgs e)
    {
        EnsureVinQueryWindow();
    }

    /// <summary>VIN 查询窗单例打开（菜单入口 + 顶部快捷框共用）：非模态、不设 Owner（qp11 同款语义）。</summary>
    private bool EnsureVinQueryWindow()
    {
        if (Db.VinQuery is null || Db.VinLocalMatch is null)
        {
            MessageBox.Show("VIN 查询功能初始化失败，请检查 appsettings.json 的 VinQuery/Pinxiu 配置段。",
                "VIN 查询", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        // qp11 OpenVinQueryWindow 语义：非模态单例；不设置Owner，使VIN窗口与主窗口平级，可自由切换焦点
        // （设Owner会使被拥有窗口永远压在主窗口上方，表现为"置顶覆盖主程序"）
        if (_vinQueryWindow != null && _vinQueryWindow.IsLoaded)
        {
            _vinQueryWindow.Activate();
            return true;
        }
        _vinQueryWindow = new VinQueryWindow();
        _vinQueryWindow.Closed += (_, _) => _vinQueryWindow = null;
        _vinQueryWindow.Show();
        return true;
    }

    // ==== 顶部 VIN 快捷查询框（2026-11-01 需求）====
    private DateTime _lastAltUtc = DateTime.MinValue;

    /// <summary>全局双击 Alt 键（600ms 内两次，按住不松的自动重复不计）定位到顶部 VIN 快捷框（隧道事件对任意页面/控件焦点均生效）。</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var isAlt = e.Key is Key.LeftAlt or Key.RightAlt
            || (e.Key == Key.System && e.SystemKey is Key.LeftAlt or Key.RightAlt);
        // 只认单独的 Alt（排除 Ctrl+Alt / Shift+Alt 等；Alt 本身不算修饰冲突），长按自动重复不计
        if (!isAlt || e.IsRepeat || (Keyboard.Modifiers & ~(ModifierKeys.Alt | ModifierKeys.None)) != 0) return;
        var now = DateTime.UtcNow;
        if ((now - _lastAltUtc).TotalMilliseconds <= 600)
        {
            _lastAltUtc = DateTime.MinValue;
            e.Handled = true;
            TxtVinQuick.Focus();
            TxtVinQuick.SelectAll();
        }
        else
        {
            _lastAltUtc = now;
        }
    }

    /// <summary>快捷框回车 = 点查询按钮：文本送入 VIN 查询窗执行并聚焦该窗。</summary>
    private void TxtVinQuick_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SendQuickVinQuery();
    }

    private void BtnVinQuickQuery_Click(object sender, RoutedEventArgs e) => SendQuickVinQuery();

    /// <summary>非空时经 QueryFromExternal 送入 VIN 查询窗（填入文本 + Activate + 自动执行查询）。</summary>
    private async void SendQuickVinQuery()
    {
        var vin = TxtVinQuick.Text.Trim();
        if (vin.Length == 0)
        {
            TxtVinQuick.Focus();
            return;
        }
        if (!EnsureVinQueryWindow()) return;
        TxtVinQuick.Clear();
        await _vinQueryWindow!.QueryFromExternal(vin);
    }

    // ==== 快捷框图片粘贴/拖入（2026-12-07 需求）：图片 → VIN 查询窗 OCR 流程 ====

    /// <summary>Ctrl+V 粘贴车架号图片：拦截并送入 VIN 查询窗 OCR（文本粘贴不干预）。</summary>
    private async void TxtVinQuick_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control) return;
        var png = VinQueryWindow.TryGetClipboardImage();
        if (png == null) return;   // 剪贴板无图片 → 走默认文本粘贴
        e.Handled = true;
        await SendQuickVinImage(png, "image/png", "剪贴板粘贴");
    }

    private void TxtVinQuick_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void TxtVinQuick_Drop(object sender, DragEventArgs e)
    {
        var img = await VinQueryWindow.TryGetImageFromDropFilesAsync(e);
        if (img == null)
        {
            MessageBox.Show("请拖入图片文件（png/jpg/webp/gif/bmp）", "VIN 图片识别",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await SendQuickVinImage(img.Value.Bytes, img.Value.Mime, img.Value.FileName);
    }

    /// <summary>快捷框图片 → 打开 VIN 查询窗并进入 OCR 全流程（气泡+识别+自动查询）。</summary>
    private async Task SendQuickVinImage(byte[] bytes, string mime, string originDesc)
    {
        if (!EnsureVinQueryWindow()) return;
        TxtVinQuick.Clear();
        _vinQueryWindow!.Activate();
        await _vinQueryWindow.SendImageExternalAsync(bytes, mime, originDesc);
    }

    /// <summary>VIN 查询窗添加配件入口：优先取激活 Tab 的销售开单页，其次任意已打开的销售开单 Tab
    /// （qp11 MainWindow.GetActiveSellControl 同构）。</summary>
    public SaleControl? GetActiveSaleControl()
    {
        if (_vm.ActiveTab?.Content is SaleControl active)
            return active;
        return _vm.Tabs.Select(t => t.Content).OfType<SaleControl>().FirstOrDefault();
    }

    /// <summary>启动静默检查更新：有新版本才提示，网络失败不打扰；确认后打开在线更新管理窗。</summary>
    private async Task StartupUpdateCheckAsync()
    {
        if (!UpdateService.Options.AutoCheck) return;
        try
        {
            var info = await UpdateService.CheckLatestAsync();
            if (info == null) return;
            var r = MessageBox.Show(this,
                $"发现新版本 {info.Tag}（当前 v{UpdateService.CurrentVersion.ToString(3)}），是否下载并升级？\n" +
                "升级将退出程序并自动运行安装包，数据库连接与打印配置会保留。",
                "在线更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes)
                new UpdateManageWindow(info) { Owner = this }.ShowDialog();
        }
        catch
        {
            // 静默失败不打扰用户
        }
    }

    /// <summary>帮助(H) → 在线更新：打开管理窗（窗内自动检查，失败原因在窗内显示）。</summary>
    private void OpenUpdate_Click(object sender, RoutedEventArgs e)
    {
        new UpdateManageWindow { Owner = this }.ShowDialog();
    }
}
