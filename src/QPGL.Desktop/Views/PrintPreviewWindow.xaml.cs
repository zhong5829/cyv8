using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace QPGL.Desktop.Views;

/// <summary>
/// 打印预览窗（qp11 PrintPreviewWindow 同构复刻）：
/// 工具栏打印机下拉（LocalPrintServer 枚举 + 记忆上次选择）+ 份数 + 直接打印（PrintTicket.CopyCount），
/// 免去旧实现每次弹 PrintDialog 选择打印机；文档区保持 DocumentViewer 逐页缩放查看。
/// 2026-11-05 需求：销货/退货清单票面的零件编码列支持双击临时改编号（Popup 内联编辑框），
/// 仅本次打印生效——打印成功后自动恢复原编号，单据数据（tbsada.nno/库存/退货匹配）完全不动。
/// </summary>
public partial class PrintPreviewWindow : Window
{
    private const string NnoTagPrefix = "SaleNno:";
    private const string Na1TagPrefix = "SaleNa1:";
    private readonly FixedDocument _document;
    private readonly string _docName;
    /// <summary>点「打印」成功后是否自动关闭窗口（查询模式重打印入口传 true）。</summary>
    private readonly bool _closeAfterPrint;
    /// <summary>点「打印」成功后的回调（写打印状态 print_log，未打印提醒数据源；PrintService 注入）。</summary>
    private readonly Func<Task>? _onPrintSuccess;
    /// <summary>枚举结果缓存（名→队列）：共享打印机连接复用枚举成功的对象，打印时不再按名重建。</summary>
    private readonly Dictionary<string, PrintQueue> _queues = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>票面编号临时覆盖（行 Seq → (编码单元格, 原文本)）：打印成功后按此恢复原编号。</summary>
    private readonly Dictionary<int, (TextBlock Cell, string Original)> _nnoOverrides = new();
    /// <summary>票面零件名临时覆盖（行 Seq → (零件名单元格, 原文本)）：打印成功后按此恢复（2026-12-10 需求）。</summary>
    private readonly Dictionary<int, (TextBlock Cell, string Original)> _na1Overrides = new();
    /// <summary>双击编号/零件名单元格弹出的内联编辑框（Enter 确认 / Esc 或点击别处取消）。</summary>
    private Popup? _cellPopup;
    /// <summary>打印按钮 4 秒防重复点击（2026-12-10 需求）：误点连续打印会造成单据重复打印。</summary>
    private const int PrintDebounceMs = 4000;

    public PrintPreviewWindow(FixedDocument document, string title, bool closeAfterPrint = false, Func<Task>? onPrintSuccess = null)
    {
        InitializeComponent();
        _document = document;
        _docName = title;
        _closeAfterPrint = closeAfterPrint;
        _onPrintSuccess = onPrintSuccess;
        DocInfoText.Text = title;
        Viewer.Document = document;
        Viewer.MouseDoubleClick += Viewer_MouseDoubleClick;
        LoadPrinters();
    }

    /// <summary>枚举本机打印机并记忆上次选择（qp11 LoadPrinters 同构；本工程记忆值存本地 print.log 同目录 ini）。
    /// 枚举类型须含 Connections——无参默认只列 Local，识别不到其它电脑共享过来的打印机（\\主机\共享名）。</summary>
    private void LoadPrinters()
    {
        var server = new LocalPrintServer();
        foreach (var queue in server.GetPrintQueues(new[]
                 {
                     EnumeratedPrintQueueTypes.Local,
                     EnumeratedPrintQueueTypes.Connections,
                 }))
        {
            _queues[queue.Name] = queue;
            CmbPrinter.Items.Add(queue.Name);
        }

        var saved = ReadLastPrinter();
        if (!string.IsNullOrEmpty(saved))
        {
            for (var i = 0; i < CmbPrinter.Items.Count; i++)
            {
                if (CmbPrinter.Items[i]?.ToString() == saved)
                {
                    CmbPrinter.SelectedIndex = i;
                    break;
                }
            }
        }
        if (CmbPrinter.SelectedIndex < 0 && CmbPrinter.Items.Count > 0)
            CmbPrinter.SelectedIndex = 0;
    }

    private async void Print_Click(object sender, RoutedEventArgs e)
    {
        // 4 秒防重复点击（2026-12-10 需求）：点击后按钮置灰 4 秒，防误点造成单据重复打印
        var btn = BtnPrint;
        if (!btn.IsEnabled) return;
        btn.IsEnabled = false;
        var reenable = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PrintDebounceMs) };
        reenable.Tick += (_, _) => { reenable.Stop(); btn.IsEnabled = true; };

        var printerName = CmbPrinter.SelectedItem?.ToString();
        if (string.IsNullOrEmpty(printerName))
        {
            reenable.Stop();
            btn.IsEnabled = true;   // 未选打印机未产生打印，立即可重试
            MessageBox.Show("未选择打印机", "打印预览", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var copies = 1;
        if (int.TryParse(TxtCopies.Text, out var c) && c > 0) copies = c;

        try
        {
            WriteToPrinter(printerName, copies);
            SaveLastPrinter(printerName);
            // 打印成功回调（写打印状态；失败不影响打印结果）
            if (_onPrintSuccess != null)
            {
                try { await _onPrintSuccess(); }
                catch { /* 状态写入失败已在 PrintService 记审计日志 */ }
            }
            // 编号/零件名覆盖仅本次打印生效：发送成功后恢复票面原文（2026-11-05 / 2026-12-10 需求）
            RestoreEdits();
            // 查询模式重打印：发送成功后自动关闭预览窗（失败保持窗口便于重试）
            if (_closeAfterPrint) Close();
            reenable.Start();   // 成功 → 4 秒后恢复按钮
        }
        catch (Exception ex)
        {
            reenable.Stop();
            btn.IsEnabled = true;   // 打印失败未产生打印，立即可重试
            MessageBox.Show(
                $"打印失败: {ex.Message}\n\n" +
                "共享打印机排查：1) 在本机【设置→打印机和扫描仪】删除该共享打印机后重新添加连接；" +
                "2) 确认本机已安装该型号驱动（位数与主机一致）；3) 重启本机 Print Spooler 服务后重试。",
                "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>输出到所选打印机：优先复用枚举成功的队列对象（共享连接按名重建会报 Win32"打印机无效"）；
    /// 读默认票失败（共享驱动 DevMode 异常）兜底用空票；队列对象取 writer 失败再按名重试一次。</summary>
    private void WriteToPrinter(string printerName, int copies)
    {
        var server = new LocalPrintServer();
        var queue = _queues.TryGetValue(printerName, out var cached)
            ? cached
            : new PrintQueue(server, printerName);   // 共享打印机（\\主机\共享名）不走 GetPrintQueue 按名查找（其只解析本地队列）

        PrintTicket ticket;
        try
        {
            ticket = queue.DefaultPrintTicket?.Clone() ?? new PrintTicket();
        }
        catch
        {
            ticket = new PrintTicket();   // 默认票读取失败 → 按驱动默认设置打印
        }
        ticket.CopyCount = copies;

        try
        {
            var writer = PrintQueue.CreateXpsDocumentWriter(queue);
            writer.Write(_document.DocumentPaginator, ticket);
        }
        catch
        {
            // 队列对象输出失败 → 重建队列 + 空票重试一次
            var fresh = new PrintQueue(server, printerName);
            var writer = PrintQueue.CreateXpsDocumentWriter(fresh);
            writer.Write(_document.DocumentPaginator, new PrintTicket { CopyCount = copies });
        }
    }

    /// <summary>记忆上次打印机（exe 同目录 print.ini，单行：打印机名）。</summary>
    private static string ReadLastPrinter()
    {
        try
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "print.ini");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
        catch { return ""; }
    }

    private static void SaveLastPrinter(string printerName)
    {
        try
        {
            File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "print.ini"), printerName);
        }
        catch { /* 记忆失败不影响打印 */ }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>ESC 关闭预览窗（2026-10-31 需求：确认后弹出的预览窗由用户手动关闭）。</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    // ---- 票面零件编码/零件名临时改号（2026-11-05 编码 / 2026-12-10 零件名：仅本次打印生效，打印成功后恢复原文本） ----

    /// <summary>双击销货/退货清单票面的零件编码或零件名单元格 → 弹内联编辑框
    /// （SaleTicketDocument 渲染时打了 SaleNno:{Seq} / SaleNa1:{Seq} 标记）。</summary>
    private void Viewer_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not TextBlock cell || cell.Tag is not string tag)
            return;
        if (tag.StartsWith(NnoTagPrefix, StringComparison.Ordinal) &&
            int.TryParse(tag[NnoTagPrefix.Length..], out var nnoSeq))
        {
            e.Handled = true;
            ShowCellEditor(cell, nnoSeq, isName: false);
        }
        else if (tag.StartsWith(Na1TagPrefix, StringComparison.Ordinal) &&
                 int.TryParse(tag[Na1TagPrefix.Length..], out var na1Seq))
        {
            e.Handled = true;
            ShowCellEditor(cell, na1Seq, isName: true);
        }
    }

    /// <summary>在目标单元格上方弹 Popup 编辑框（浅黄可编辑样式，同旧系统可编辑输入框约定）。</summary>
    private void ShowCellEditor(TextBlock cell, int seq, bool isName)
    {
        CloseCellEditor();
        var origin = cell.TransformToVisual(Viewer).Transform(new Point(0, 0));
        var box = new TextBox
        {
            Text = cell.Text,
            FontSize = 14,
            FontFamily = new FontFamily("Microsoft YaHei"),
            Width = isName ? 300 : 220,
            Height = 26,
            Padding = new Thickness(3, 0, 3, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.LightYellow,
            BorderBrush = Brushes.Orange,
            MaxLength = isName ? 40 : 18,   // tbsada.na1 char(40) / nno char(18) 同宽
        };
        box.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                CommitCellEdit(cell, seq, box.Text, isName);
                ke.Handled = true;
            }
            else if (ke.Key == Key.Escape)
            {
                CloseCellEditor();
                ke.Handled = true;
            }
        };
        box.LostFocus += (_, _) => CloseCellEditor();   // 点击别处视为取消
        _cellPopup = new Popup
        {
            Placement = PlacementMode.Relative,
            PlacementTarget = Viewer,
            HorizontalOffset = origin.X,
            VerticalOffset = origin.Y - 1,
            StaysOpen = true,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
            Child = new Border
            {
                Background = Brushes.White,
                BorderBrush = Brushes.Orange,
                BorderThickness = new Thickness(1),
                Child = box,
            },
        };
        _cellPopup.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        _cellPopup.IsOpen = true;
    }

    /// <summary>确认覆盖：覆盖票面单元格文本并记录原文本（供打印成功后恢复）；空输入视为取消。</summary>
    private void CommitCellEdit(TextBlock cell, int seq, string text, bool isName)
    {
        CloseCellEditor();
        var value = text.Trim();
        if (value.Length == 0 || value == cell.Text) return;
        var overrides = isName ? _na1Overrides : _nnoOverrides;
        if (!overrides.TryGetValue(seq, out _))
            overrides[seq] = (cell, cell.Text);   // 首次修改记录原文本；二次修改保留最初原文
        cell.Text = value;
    }

    private void CloseCellEditor()
    {
        if (_cellPopup is { IsOpen: true }) _cellPopup.IsOpen = false;
        _cellPopup = null;
    }

    /// <summary>打印成功后恢复票面原编号/原零件名（覆盖仅本次打印生效；重新双击可再次修改打印）。</summary>
    private void RestoreEdits()
    {
        CloseCellEditor();
        foreach (var (_, (cell, original)) in _nnoOverrides)
            cell.Text = original;
        _nnoOverrides.Clear();
        foreach (var (_, (cell, original)) in _na1Overrides)
            cell.Text = original;
        _na1Overrides.Clear();
    }
}
