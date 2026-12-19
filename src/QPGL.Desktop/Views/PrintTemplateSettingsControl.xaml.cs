using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using QPGL.Desktop.Printing;
using QPGL.Desktop.Services;
using QPGL.Desktop.Services.PrintTemplates;
using QPGL.Domain.Printing;

namespace QPGL.Desktop.Views;

/// <summary>
/// 打印模式设置页（2026-12-19 需求）：销售/退货清单票面可视化模板编辑。
/// 所见即所得画布（样例数据渲染，文字映射与 TicketLayoutBuilder 打印引擎同源）+ 属性面板 +
/// 拖拽/边缘调宽/列分隔线调列宽/方向键微调/网格吸附/对齐辅助线；单默认模板 + 还原默认
/// （2026-12-19 用户确认），本地 %LOCALAPPDATA%\QPGL\printtemplates.json 按设备独立。
/// 拖拽路径仅单元素属性更新（无全量重绘），属性面板提交单元素就地更新，仅结构变化才全量渲染。
/// </summary>
public partial class PrintTemplateSettingsControl : UserControl
{
    private const string DocType = "Sale";
    private const double ResizeZone = 6;      // 字段边缘调宽热区（px）
    private const double SepHitZone = 5;      // 列分隔线热区（px）
    private const double GuideTolerance = 4;  // 对齐辅助线吸附容差（px）
    private const double SampleRows = 3;      // 编辑画布样例行数

    private TicketTemplate _tpl = new();
    private SalePrintDoc _sample = null!;

    // 视觉元素登记（就地更新路径）
    private readonly Dictionary<TicketField, (Border B, TextBlock T)> _fieldEls = new();
    private Border? _pageBorder;
    private Canvas? _tableCanvas;
    private Rectangle? _tableFrame;
    private readonly List<(Rectangle Sep, int SepIdx)> _seps = new();    // 列间分隔热区（SepIdx=右侧可见列序）
    private readonly List<(TextBlock Tb, int ColIdx)> _headerEls = new();
    private readonly List<List<TextBlock>> _rowEls = new();
    private Line? _guideV;
    private Line? _guideH;

    // 选中状态
    private TicketField? _selField;
    private TicketColumn? _selCol;
    private bool _selTable;
    private bool _syncingTree;

    // 拖拽状态
    private Border? _dragFieldEl;
    private TicketField? _dragField;
    private string? _resizeKind;                       // "e"/"w"（null=移动）
    private Point _startMouse;
    private double _startX, _startY, _startW;
    private bool _dragTable;
    private double _tableStartX, _tableStartY;
    private bool _dragSep;
    private int _sepIdx;                               // 分隔线右侧列索引
    private double _sepStartX, _wLeft, _wRight;

    public PrintTemplateSettingsControl()
    {
        InitializeComponent();
        CmbFAlign.SelectedIndex = 0;
        CmbColAlign.SelectedIndex = 0;
        CmbFont.ItemsSource = new[] { "Microsoft YaHei", "SimSun", "SimHei", "KaiTi" };
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _tpl = PrintTemplateService.GetActive(DocType).Clone();
        var company = "示例公司";
        try
        {
            var s = await Db.PrintSettings.GetAsync();
            if (!string.IsNullOrWhiteSpace(s.CompanyName)) company = s.CompanyName;
        }
        catch { /* 取不到公司信息用样例值渲染 */ }
        _sample = TicketLayoutBuilder.CreateSampleDoc(company);
        LoadPagePanel();
        LoadTree();
        Render();
    }

    // ═══════════════ 渲染 ═══════════════

    private void Render()
    {
        _fieldEls.Clear();
        _seps.Clear();
        _headerEls.Clear();
        _rowEls.Clear();
        editCanvas.Children.Clear();
        editCanvas.Width = _tpl.Page.WidthPx + 40;
        editCanvas.Height = _tpl.Page.HeightPx + 40;

        _pageBorder = new Border
        {
            Width = _tpl.Page.WidthPx, Height = _tpl.Page.HeightPx,
            Background = Brushes.White, BorderBrush = Brushes.Black, BorderThickness = new Thickness(1),
        };
        editCanvas.Children.Add(_pageBorder);

        var family = new FontFamily(_tpl.Page.FontFamily);

        // 收货区外框（由框内字段包围盒推导，与打印引擎同式）
        var boxFields = _tpl.Fields.Where(f => f.Visible && f.OffsetFromTableBottom < 0 &&
            f.Key is TicketTemplateKeys.BoxCustName or TicketTemplateKeys.BoxDate or TicketTemplateKeys.BoxPaper
                or TicketTemplateKeys.BoxCustAddr or TicketTemplateKeys.BoxCustTel or TicketTemplateKeys.BoxPrintTime).ToList();
        if (boxFields.Count > 0)
        {
            var left = boxFields.Min(f => f.X) - 8;
            var right = boxFields.Max(f => f.X + f.Width) - 8;
            var top = boxFields.Min(f => f.Y);
            var bottom = boxFields.Max(f => f.Y) + 21;
            editCanvas.Children.Add(new Rectangle
            {
                Width = Math.Max(right - left, 10), Height = Math.Max(bottom - top, 10),
                Stroke = Brushes.Black, StrokeThickness = 1,
            });
            Canvas.SetLeft(editCanvas.Children[^1], left);
            Canvas.SetTop(editCanvas.Children[^1], top);
        }

        // 明细表（子画布：整体拖动；表头=选列；分隔热区=调列宽；样例行不命中 → 点击落到底层画布=拖整表）
        var table = _tpl.Table!;
        var cols = VisibleCols();
        double frameW = 4 + cols.Sum(c => c.Width) + 6;
        double frameH = table.RowHeight + 3 + SampleRows * table.RowHeight;
        _tableCanvas = new Canvas { Width = frameW, Height = frameH, Background = Brushes.Transparent };
        Canvas.SetLeft(_tableCanvas, table.X);
        Canvas.SetTop(_tableCanvas, table.Y);
        _tableCanvas.MouseLeftButtonDown += TableCanvas_MouseDown;
        editCanvas.Children.Add(_tableCanvas);

        _tableFrame = new Rectangle { Width = frameW, Height = frameH, Stroke = Brushes.Black, StrokeThickness = 1 };
        Canvas.SetLeft(_tableFrame, 0); Canvas.SetTop(_tableFrame, 0);
        _tableCanvas.Children.Add(_tableFrame);
        _tableCanvas.Children.Add(new Line
        { X1 = 4, Y1 = table.RowHeight, X2 = frameW - 6, Y2 = table.RowHeight, Stroke = Brushes.Black, StrokeThickness = 0.8 });

        // 表头单元格（点选=选列）+ 列分隔线（拖动=调列宽）
        double x = 4;
        for (var i = 0; i < cols.Count; i++)
        {
            var pad = cols[i].Align == "Left" ? 3 : 0;
            var fs = cols[i].HeaderFontSize > 0 ? cols[i].HeaderFontSize : table.HeaderFontSize;
            var tb = new TextBlock
            {
                Text = cols[i].Header, FontSize = fs, FontFamily = family,
                Height = table.RowHeight, Width = cols[i].Width - pad,
                TextAlignment = ParseAlign(cols[i].Align), Background = Brushes.Transparent,
            };
            var fullIdx = _tpl.Table!.Columns.IndexOf(cols[i]);
            tb.Tag = fullIdx;
            tb.MouseLeftButtonDown += HeaderCell_MouseDown;
            Canvas.SetLeft(tb, x + pad); Canvas.SetTop(tb, 0);
            _tableCanvas.Children.Add(tb);
            _headerEls.Add((tb, i));

            if (i < cols.Count - 1)
            {
                var sep = new Rectangle
                {
                    Width = SepHitZone * 2, Height = frameH, Fill = Brushes.Transparent, Cursor = Cursors.SizeWE,
                };
                sep.Tag = i + 1;   // 右侧可见列序
                sep.MouseLeftButtonDown += Sep_MouseDown;
                Canvas.SetLeft(sep, x + cols[i].Width - SepHitZone); Canvas.SetTop(sep, 0);
                _tableCanvas.Children.Add(sep);
                _seps.Add((sep, i + 1));
                _tableCanvas.Children.Add(new Line
                { X1 = x + cols[i].Width, Y1 = 0, X2 = x + cols[i].Width, Y2 = frameH, Stroke = Brushes.Black, StrokeThickness = 0.8 });
            }
            x += cols[i].Width;
        }

        // 样例明细行
        for (var r = 0; r < SampleRows && r < _sample.Lines.Count; r++)
        {
            var rowList = new List<TextBlock>();
            double rx = 4;
            for (var i = 0; i < cols.Count; i++)
            {
                var pad = cols[i].Align == "Left" ? 3 : 0;
                var fs = cols[i].RowFontSize > 0 ? cols[i].RowFontSize : table.RowFontSize;
                var tb = new TextBlock
                {
                    Text = TicketLayoutBuilder.CellText(cols[i].Key, _sample.Lines[r]),
                    FontSize = fs, FontFamily = family, Height = table.RowHeight,
                    Width = cols[i].Width - pad, TextAlignment = ParseAlign(cols[i].Align),
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(tb, rx + pad); Canvas.SetTop(tb, table.RowHeight + 3 + r * table.RowHeight);
                _tableCanvas.Children.Add(tb);
                rowList.Add(tb);
                rx += cols[i].Width;
            }
            _rowEls.Add(rowList);
        }

        // 对齐辅助线（虚线，拖拽时显示）
        _guideV = new Line { Stroke = Brushes.DodgerBlue, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 2 }, Visibility = Visibility.Collapsed };
        _guideH = new Line { Stroke = Brushes.DodgerBlue, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 2 }, Visibility = Visibility.Collapsed };
        editCanvas.Children.Add(_guideV);
        editCanvas.Children.Add(_guideH);

        // 区域字段（表格下方字段按"表格底部+偏移"定位，随表联动）
        double tableBottomVisual = table.Y + frameH;
        foreach (var f in _tpl.Fields)
        {
            if (!f.Visible) continue;
            double y;
            if (f.Key == TicketTemplateKeys.Remark)
                y = tableBottomVisual + 26 + EstimateWrappedHeight(_sample.Footer, 10, 700) + 2;
            else if (f.OffsetFromTableBottom >= 0)
                y = tableBottomVisual + f.OffsetFromTableBottom;
            else
                y = f.Y;
            var tb = new TextBlock
            {
                Text = TicketLayoutBuilder.FieldText(f.Key, _sample),
                FontSize = f.FontSize, FontFamily = family,
                FontWeight = f.Bold ? FontWeights.Bold : FontWeights.Normal,
                Foreground = ParseBrush(f.Color), Width = f.Width,
                TextAlignment = ParseAlign(f.Align),
                TextWrapping = f.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            };
            var brd = new Border { Child = tb, Background = Brushes.Transparent, Tag = f, Cursor = Cursors.SizeAll };
            brd.MouseLeftButtonDown += FieldEl_MouseDown;
            Canvas.SetLeft(brd, f.X); Canvas.SetTop(brd, y);
            editCanvas.Children.Add(brd);
            _fieldEls[f] = (brd, tb);
        }

        RestoreSelectionHighlight();
    }

    private static double EstimateWrappedHeight(string text, double size, double width)
    {
        var charsPerLine = (int)(width / size);
        var lines = Math.Max(1, (int)Math.Ceiling(text.Length / (double)charsPerLine));
        return lines * (size + 2);
    }

    // ═══════════════ 选中 ═══════════════

    private void SelectField(TicketField? f)
    {
        _selField = f; _selCol = null; _selTable = false;
        txtSelTitle.Text = f is null ? "未选中" : "字段：" + FieldDisplayName(f.Key);
        panelField.Visibility = f is null ? Visibility.Collapsed : Visibility.Visible;
        panelColumn.Visibility = Visibility.Collapsed;
        panelTable.Visibility = Visibility.Collapsed;
        if (f is not null) LoadFieldPanel();
        RestoreSelectionHighlight();
        SyncTreeSelection();
    }

    private void SelectColumn(TicketColumn? c)
    {
        _selField = null; _selCol = c; _selTable = false;
        txtSelTitle.Text = c is null ? "未选中" : "明细列：" + c.Header;
        panelField.Visibility = Visibility.Collapsed;
        panelColumn.Visibility = c is null ? Visibility.Collapsed : Visibility.Visible;
        panelTable.Visibility = Visibility.Collapsed;
        if (c is not null) LoadColumnPanel();
        RestoreSelectionHighlight();
        SyncTreeSelection();
    }

    private void SelectTable()
    {
        _selField = null; _selCol = null; _selTable = true;
        txtSelTitle.Text = "明细表（整体）";
        panelField.Visibility = Visibility.Collapsed;
        panelColumn.Visibility = Visibility.Collapsed;
        panelTable.Visibility = Visibility.Visible;
        LoadTablePanel();
        RestoreSelectionHighlight();
        SyncTreeSelection();
    }

    private void ClearSelection()
    {
        _selField = null; _selCol = null; _selTable = false;
        txtSelTitle.Text = "未选中";
        panelField.Visibility = Visibility.Collapsed;
        panelColumn.Visibility = Visibility.Collapsed;
        panelTable.Visibility = Visibility.Collapsed;
        RestoreSelectionHighlight();
        SyncTreeSelection();
    }

    /// <summary>重算选中高亮（就地，不重绘）</summary>
    private void RestoreSelectionHighlight()
    {
        foreach (var (_, el) in _fieldEls)
        {
            bool sel = _selField is not null && _fieldEls.TryGetValue(_selField, out var pair) && pair.B == el.B;
            el.B.BorderBrush = sel ? Brushes.DodgerBlue : null;
            el.B.BorderThickness = sel ? new Thickness(1) : new Thickness(0);
        }
        foreach (var (tb, _) in _headerEls)
        {
            var col = tb.Tag is int idx && idx >= 0 && idx < _tpl.Table!.Columns.Count ? _tpl.Table.Columns[idx] : null;
            tb.Background = _selCol is not null && col == _selCol
                ? new SolidColorBrush(Color.FromRgb(0xB3, 0xE5, 0xFC)) : Brushes.Transparent;
        }
        if (_tableFrame is not null)
        {
            _tableFrame.Stroke = _selTable ? Brushes.DodgerBlue : Brushes.Black;
            _tableFrame.StrokeThickness = _selTable ? 2 : 1;
        }
    }

    private void SyncTreeSelection()
    {
        if (_syncingTree) return;
        _syncingTree = true;
        try
        {
            object? tag = (object?)_selField ?? _selCol;
            if (_selTable) tag = "TABLE";
            SelectByTag(tvItems, tag);
        }
        finally { _syncingTree = false; }
    }

    private static void SelectByTag(ItemsControl parent, object? tag)
    {
        foreach (var item in parent.Items)
        {
            if (item is not TreeViewItem tvi) continue;
            if (tvi.Tag == tag) { tvi.IsSelected = true; return; }
            SelectByTag(tvi, tag);
        }
    }

    // ═══════════════ 元素树 ═══════════════

    private static readonly Dictionary<string, string> FieldNames = new()
    {
        [TicketTemplateKeys.Title] = "抬头（公司名+清单标题）",
        [TicketTemplateKeys.CompanyInfo] = "公司信息行（电话/传真/地址）",
        [TicketTemplateKeys.BankInfo] = "开户行/帐号行",
        [TicketTemplateKeys.SysBankInfo] = "系统信息·开户行/税号（按数据显隐）",
        [TicketTemplateKeys.SysDateInfo] = "系统信息·开票日期/单号（按数据显隐）",
        [TicketTemplateKeys.BoxCustName] = "收货单位",
        [TicketTemplateKeys.BoxDate] = "出库/退货日期",
        [TicketTemplateKeys.BoxPaper] = "单号",
        [TicketTemplateKeys.BoxCustAddr] = "客户地址",
        [TicketTemplateKeys.BoxCustTel] = "客户电话",
        [TicketTemplateKeys.BoxPrintTime] = "打印时间",
        [TicketTemplateKeys.FooterOperator] = "页脚·营业员/付款/发货",
        [TicketTemplateKeys.FooterUpper] = "页脚·人民币大写",
        [TicketTemplateKeys.FooterTotalQty] = "页脚·总数",
        [TicketTemplateKeys.FooterAmount] = "页脚·合计",
        [TicketTemplateKeys.DocFooter] = "票尾声明（自动换行）",
        [TicketTemplateKeys.Remark] = "票尾备注",
    };

    private static string FieldDisplayName(string key) => FieldNames.TryGetValue(key, out var n) ? n : key;

    private void LoadTree()
    {
        tvFieldsRoot.Items.Clear();
        foreach (var f in _tpl.Fields)
            tvFieldsRoot.Items.Add(new TreeViewItem { Header = FieldDisplayName(f.Key), Tag = f });
        tvTableRoot.Items.Clear();
        tvTableRoot.Items.Add(new TreeViewItem { Header = "表格本体（拖动/行高/字号）", Tag = "TABLE" });
        foreach (var c in _tpl.Table!.Columns)
            tvTableRoot.Items.Add(new TreeViewItem { Header = $"列：{c.Header}" + (c.Visible ? "" : "（隐藏）"), Tag = c });
    }

    private void TvItems_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_syncingTree) return;
        if (tvItems.SelectedItem is not TreeViewItem tvi) return;
        _syncingTree = true;
        try
        {
            switch (tvi.Tag)
            {
                case TicketField f: SelectField(f); break;
                case TicketColumn c: SelectColumn(c); break;
                case "TABLE": SelectTable(); break;
                default: ClearSelection(); break;
            }
        }
        finally { _syncingTree = false; }
    }

    // ═══════════════ 画布交互（拖拽/调宽/列宽，移植 LabelPreviewEditor 视觉坐标算法） ═══════════════

    private void FieldEl_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border brd || brd.Tag is not TicketField f) return;
        var pos = e.GetPosition(editCanvas);
        bool left = pos.X - Canvas.GetLeft(brd) <= ResizeZone;
        bool right = pos.X - Canvas.GetLeft(brd) >= f.Width - ResizeZone;
        _resizeKind = right ? "e" : left ? "w" : null;
        brd.Cursor = _resizeKind is null ? Cursors.SizeAll : Cursors.SizeWE;

        _dragFieldEl = brd; _dragField = f;
        _startMouse = pos; _startX = f.X; _startY = f.Y; _startW = f.Width;
        SelectField(f);
        brd.CaptureMouse();
        e.Handled = true;
    }

    private void TableCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_tableCanvas is null) return;
        _dragTable = true;
        _startMouse = e.GetPosition(editCanvas);
        _tableStartX = _tpl.Table!.X; _tableStartY = _tpl.Table.Y;
        SelectTable();
        _tableCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void HeaderCell_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBlock { Tag: int idx }) return;
        _dragTable = false; _dragSep = false;
        if (idx >= 0 && idx < _tpl.Table!.Columns.Count) SelectColumn(_tpl.Table.Columns[idx]);
        e.Handled = true;
    }

    private void Sep_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Rectangle { Tag: int rightIdx }) return;
        var cols = VisibleCols();
        if (rightIdx <= 0 || rightIdx >= cols.Count) return;
        _dragTable = false; _dragSep = true;
        _sepIdx = rightIdx;
        _sepStartX = e.GetPosition(editCanvas).X;
        _wLeft = cols[rightIdx - 1].Width; _wRight = cols[rightIdx].Width;
        SelectColumn(cols[rightIdx - 1]);
        ((Rectangle)sender).CaptureMouse();
        e.Handled = true;
    }

    private void EditCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(editCanvas);
        HideGuides();

        if (_dragSep)
        {
            // 拖列分隔线：左列宽 += dx、右列宽 -= dx（两侧 ≥20px），就地重排表内元素
            double dx = pos.X - _sepStartX;
            var cols = VisibleCols();
            if (_sepIdx <= 0 || _sepIdx >= cols.Count) return;
            double newL = Math.Clamp(_wLeft + dx, 20, _wLeft + _wRight - 20);
            cols[_sepIdx - 1].Width = newL;
            cols[_sepIdx].Width = _wLeft + _wRight - newL;
            RelayoutTable();
            e.Handled = true;
            return;
        }

        if (_dragTable && _tableCanvas is not null)
        {
            double dx = pos.X - _startMouse.X, dy = pos.Y - _startMouse.Y;
            double nx = Math.Clamp(_tableStartX + dx, 0, _tpl.Page.WidthPx - 40);
            double ny = Math.Clamp(_tableStartY + dy, 0, _tpl.Page.HeightPx - 40);
            _tpl.Table!.X = Math.Round(nx); _tpl.Table.Y = Math.Round(ny);
            Canvas.SetLeft(_tableCanvas, _tpl.Table.X);
            Canvas.SetTop(_tableCanvas, _tpl.Table.Y);
            RepositionBelowFields();
            LoadTablePanel();
            e.Handled = true;
            return;
        }

        if (_dragField is null || _dragFieldEl is null) return;
        double fdx = pos.X - _startMouse.X, fdy = pos.Y - _startMouse.Y;

        if (_resizeKind is not null)
        {
            // 边缘调宽：右缘=宽+=dx；左缘=右缘固定（X+=dx、宽-=dx）
            double newW = _resizeKind == "e" ? _startW + fdx : _startW - fdx;
            newW = Math.Clamp(Math.Round(newW), 10, _tpl.Page.WidthPx);
            double newX = _resizeKind == "e"
                ? _startX
                : Math.Clamp(Math.Round(_startX + _startW - newW), 0, _tpl.Page.WidthPx - newW);
            _dragField.X = newX; _dragField.Width = newW;
            Canvas.SetLeft(_dragFieldEl, newX);
            _dragFieldEl.Width = newW;
            _fieldEls[_dragField].T.Width = newW;
            LoadFieldPanel();
            e.Handled = true;
            return;
        }

        // 移动（网格吸附 + 对齐辅助线）
        double tx = _startX + fdx, ty = _startY + fdy;
        (tx, ty) = ApplySnapAndGuides(_dragField, tx, ty, _dragField.Width);
        tx = Math.Clamp(Math.Round(tx), 0, _tpl.Page.WidthPx - 10);
        ty = Math.Clamp(Math.Round(ty), 0, _tpl.Page.HeightPx - 5);
        _dragField.X = tx; _dragField.Y = ty;
        Canvas.SetLeft(_dragFieldEl, tx);
        Canvas.SetTop(_dragFieldEl, ty);
        LoadFieldPanel();
        e.Handled = true;
    }

    private void EditCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragFieldEl?.ReleaseMouseCapture();
        _tableCanvas?.ReleaseMouseCapture();
        _dragFieldEl = null;
        _dragField = null;
        _resizeKind = null;
        _dragTable = false;
        _dragSep = false;
        HideGuides();
    }

    /// <summary>网格吸附 + 对齐辅助线（与其它字段左缘/右缘/水平中心比对）</summary>
    private (double X, double Y) ApplySnapAndGuides(TicketField f, double x, double y, double width)
    {
        if (ChkSnap.IsChecked == true)
        {
            x = Math.Round(x / 5) * 5;
            y = Math.Round(y / 5) * 5;
        }
        foreach (var o in _tpl.Fields.Where(o => o != f && o.Visible))
        {
            if (Math.Abs(x - o.X) <= GuideTolerance) { x = o.X; ShowGuideV(o.X); break; }
            if (Math.Abs(x + width - (o.X + o.Width)) <= GuideTolerance) { x = o.X + o.Width - width; ShowGuideV(o.X + o.Width); break; }
            if (Math.Abs(x + width / 2 - (o.X + o.Width / 2)) <= GuideTolerance) { x = o.X + o.Width / 2 - width / 2; ShowGuideV(o.X + o.Width / 2); break; }
        }
        return (x, y);
    }

    private void ShowGuideV(double x)
    {
        if (_guideV is null) return;
        _guideV.X1 = x; _guideV.X2 = x; _guideV.Y1 = 0; _guideV.Y2 = _tpl.Page.HeightPx;
        _guideV.Visibility = Visibility.Visible;
    }

    private void HideGuides()
    {
        if (_guideV is not null) _guideV.Visibility = Visibility.Collapsed;
        if (_guideH is not null) _guideH.Visibility = Visibility.Collapsed;
    }

    private List<TicketColumn> VisibleCols() => _tpl.Table!.Columns.Where(c => c.Visible).ToList();

    /// <summary>列宽变化后就地重排表内元素（拖拽路径无全量重绘）</summary>
    private void RelayoutTable()
    {
        var table = _tpl.Table!;
        var cols = VisibleCols();
        double frameW = 4 + cols.Sum(c => c.Width) + 6;
        double frameH = table.RowHeight + 3 + SampleRows * table.RowHeight;
        if (_tableCanvas is not null) { _tableCanvas.Width = frameW; _tableCanvas.Height = frameH; }
        if (_tableFrame is not null) { _tableFrame.Width = frameW; _tableFrame.Height = frameH; }

        double x = 4;
        for (var i = 0; i < cols.Count && i < _headerEls.Count; i++)
        {
            var pad = cols[i].Align == "Left" ? 3 : 0;
            var (tb, _) = _headerEls[i];
            tb.Width = cols[i].Width - pad;
            Canvas.SetLeft(tb, x + pad);
            for (var r = 0; r < _rowEls.Count; r++)
            {
                var row = _rowEls[r];
                if (i < row.Count)
                {
                    row[i].Width = cols[i].Width - pad;
                    Canvas.SetLeft(row[i], x + pad);
                }
            }
            x += cols[i].Width;
            if (i < cols.Count - 1 && i < _seps.Count)
            {
                var (sep, _) = _seps[i];
                Canvas.SetLeft(sep, x - SepHitZone);
            }
        }
        RepositionBelowFields();
    }

    /// <summary>表格下方字段（页脚/票尾/备注）随表格底部联动（就地 SetTop）</summary>
    private void RepositionBelowFields()
    {
        var table = _tpl.Table!;
        var cols = VisibleCols();
        double frameH = table.RowHeight + 3 + SampleRows * table.RowHeight;
        double tableBottomVisual = table.Y + frameH;
        foreach (var f in _tpl.Fields)
        {
            if (!f.Visible || !_fieldEls.TryGetValue(f, out var pair)) continue;
            if (f.OffsetFromTableBottom >= 0)
                Canvas.SetTop(pair.B, tableBottomVisual + f.OffsetFromTableBottom);
            else if (f.Key == TicketTemplateKeys.Remark)
                Canvas.SetTop(pair.B, tableBottomVisual + 26 + EstimateWrappedHeight(_sample.Footer, 10, 700) + 2);
        }
    }

    private static TextAlignment ParseAlign(string align) => align switch
    {
        "Center" => TextAlignment.Center,
        "Right" => TextAlignment.Right,
        _ => TextAlignment.Left,
    };

    private static Brush ParseBrush(string hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && new BrushConverter().ConvertFromString(hex) is Brush b)
                return b;
        }
        catch { }
        return Brushes.Black;
    }

    // ═══════════════ 属性面板 ═══════════════

    private void LoadPagePanel()
    {
        TxtPageW.Text = _tpl.Page.WidthPx.ToString("0");
        TxtPageH.Text = _tpl.Page.HeightPx.ToString("0");
        var idx = CmbFont.Items.IndexOf(_tpl.Page.FontFamily);
        CmbFont.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void LoadFieldPanel()
    {
        var f = _selField!;
        TxtFX.Text = f.X.ToString("0");
        TxtFY.Text = f.Y.ToString("0");
        TxtFW.Text = f.Width.ToString("0");
        TxtFFs.Text = f.FontSize.ToString("0.#");
        ChkFBold.IsChecked = f.Bold;
        ChkFVisible.IsChecked = f.Visible;
        BtnFColor.Content = "颜色: " + ColorName(f.Color);
        CmbFAlign.SelectedIndex = f.Align switch { "Center" => 1, "Right" => 2, _ => 0 };
    }

    private void LoadColumnPanel()
    {
        var c = _selCol!;
        TxtColHeader.Text = c.Header;
        TxtColW.Text = c.Width.ToString("0");
        TxtColHfs.Text = c.HeaderFontSize.ToString("0.#");
        TxtColRfs.Text = c.RowFontSize.ToString("0.#");
        ChkColVisible.IsChecked = c.Visible;
        CmbColAlign.SelectedIndex = c.Align switch { "Center" => 1, "Right" => 2, _ => 0 };
    }

    private void LoadTablePanel()
    {
        var t = _tpl.Table!;
        TxtTabX.Text = t.X.ToString("0");
        TxtTabY.Text = t.Y.ToString("0");
        TxtTabRowH.Text = t.RowHeight.ToString("0");
        TxtTabHfs.Text = t.HeaderFontSize.ToString("0.#");
        TxtTabRfs.Text = t.RowFontSize.ToString("0.#");
    }

    private static string ColorName(string hex) => hex.ToUpperInvariant() switch
    {
        "#FF0000" => "红",
        "#0000FF" => "蓝",
        _ => "黑",
    };

    private static string NextColor(string hex) => hex.ToUpperInvariant() switch
    {
        "#000000" => "#FF0000",
        "#FF0000" => "#0000FF",
        _ => "#000000",
    };

    // ── 页面设置提交 ──
    private void PageProp_Changed(object sender, RoutedEventArgs e)
    {
        if (_pageBorder is null) return;
        if (double.TryParse(TxtPageW.Text.Trim(), out var w) && w >= 200) _tpl.Page.WidthPx = Math.Round(w);
        if (double.TryParse(TxtPageH.Text.Trim(), out var h) && h >= 200) _tpl.Page.HeightPx = Math.Round(h);
        _pageBorder.Width = _tpl.Page.WidthPx;
        _pageBorder.Height = _tpl.Page.HeightPx;
        editCanvas.Width = _tpl.Page.WidthPx + 40;
        editCanvas.Height = _tpl.Page.HeightPx + 40;
    }

    private void CmbFont_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_pageBorder is null || CmbFont.SelectedItem is not string fam) return;
        _tpl.Page.FontFamily = fam;
        Render();   // 字体族影响所有元素 → 全量重绘
    }

    // ── 字段属性提交（就地更新） ──
    private void FieldProp_Changed(object sender, RoutedEventArgs e)
    {
        var f = _selField;
        if (f is null || !_fieldEls.TryGetValue(f, out var pair)) return;
        if (double.TryParse(TxtFX.Text.Trim(), out var x)) f.X = Math.Max(0, Math.Round(x));
        if (double.TryParse(TxtFY.Text.Trim(), out var y)) f.Y = Math.Max(0, Math.Round(y));
        if (double.TryParse(TxtFW.Text.Trim(), out var w)) f.Width = Math.Clamp(Math.Round(w), 10, _tpl.Page.WidthPx);
        if (double.TryParse(TxtFFs.Text.Trim(), out var fs) && fs > 0) f.FontSize = fs;
        f.Bold = ChkFBold.IsChecked == true;
        f.Align = (CmbFAlign.SelectedItem as ComboBoxItem)?.Tag as string ?? "Left";
        Canvas.SetLeft(pair.B, f.X);
        Canvas.SetTop(pair.B, f.Y);
        pair.B.Width = f.Width;
        pair.T.Width = f.Width;
        pair.T.FontSize = f.FontSize;
        pair.T.FontWeight = f.Bold ? FontWeights.Bold : FontWeights.Normal;
        pair.T.TextAlignment = ParseAlign(f.Align);
        pair.T.Foreground = ParseBrush(f.Color);
        if (f.Visible != (ChkFVisible.IsChecked == true))
        {
            f.Visible = ChkFVisible.IsChecked == true;
            Render();   // 显隐变化影响收货区外框推导 → 全量重绘
            return;
        }
        LoadFieldPanel();
    }

    private void CmbFAlign_SelectionChanged(object sender, SelectionChangedEventArgs e) => FieldProp_Changed(sender, e);

    private void BtnFColor_Click(object sender, RoutedEventArgs e)
    {
        var f = _selField;
        if (f is null) return;
        f.Color = NextColor(f.Color);
        BtnFColor.Content = "颜色: " + ColorName(f.Color);
        if (_fieldEls.TryGetValue(f, out var pair)) pair.T.Foreground = ParseBrush(f.Color);
    }

    // ── 明细列属性提交（表格布局变化 → 全量重绘） ──
    private void ColProp_Changed(object sender, RoutedEventArgs e)
    {
        var c = _selCol;
        if (c is null) return;
        c.Header = TxtColHeader.Text.Trim();
        if (double.TryParse(TxtColW.Text.Trim(), out var w)) c.Width = Math.Max(20, Math.Round(w));
        if (double.TryParse(TxtColHfs.Text.Trim(), out var hfs) && hfs >= 0) c.HeaderFontSize = hfs;
        if (double.TryParse(TxtColRfs.Text.Trim(), out var rfs) && rfs >= 0) c.RowFontSize = rfs;
        c.Visible = ChkColVisible.IsChecked == true;
        c.Align = (CmbColAlign.SelectedItem as ComboBoxItem)?.Tag as string ?? "Left";
        Render();
        SyncTreeLabels();
    }

    private void CmbColAlign_SelectionChanged(object sender, SelectionChangedEventArgs e) => ColProp_Changed(sender, e);

    private void TxtColHeader_LostFocus(object sender, RoutedEventArgs e) => ColProp_Changed(sender, e);

    private void SyncTreeLabels()
    {
        // 列头改名/显隐后刷新元素树标签（不重触发选中事件）
        _syncingTree = true;
        try
        {
            foreach (var item in tvTableRoot.Items.OfType<TreeViewItem>())
                if (item.Tag is TicketColumn c)
                    item.Header = $"列：{c.Header}" + (c.Visible ? "" : "（隐藏）");
        }
        finally { _syncingTree = false; }
    }

    // ── 表格属性提交 ──
    private void TableProp_Changed(object sender, RoutedEventArgs e)
    {
        var t = _tpl.Table;
        if (t is null || _tableCanvas is null) return;
        if (double.TryParse(TxtTabX.Text.Trim(), out var x)) t.X = Math.Clamp(Math.Round(x), 0, _tpl.Page.WidthPx - 40);
        if (double.TryParse(TxtTabY.Text.Trim(), out var y)) t.Y = Math.Clamp(Math.Round(y), 0, _tpl.Page.HeightPx - 40);
        if (double.TryParse(TxtTabRowH.Text.Trim(), out var rh) && rh >= 12) t.RowHeight = Math.Round(rh);
        if (double.TryParse(TxtTabHfs.Text.Trim(), out var hfs) && hfs > 0) t.HeaderFontSize = hfs;
        if (double.TryParse(TxtTabRfs.Text.Trim(), out var rfs) && rfs > 0) t.RowFontSize = rfs;
        Render();   // 行高/字号影响样例行布局 → 全量重绘
    }

    // ═══════════════ 键盘微调 ═══════════════

    private void Control_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var f = _selField;
        if (f is null || !_fieldEls.ContainsKey(f)) return;
        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 5 : 1;
        double dx = e.Key switch { Key.Left => -step, Key.Right => step, _ => 0 };
        double dy = e.Key switch { Key.Up => -step, Key.Down => step, _ => 0 };
        if (dx == 0 && dy == 0) return;
        f.X = Math.Clamp(f.X + dx, 0, _tpl.Page.WidthPx - 10);
        f.Y = Math.Clamp(f.Y + dy, 0, _tpl.Page.HeightPx - 5);
        var pair = _fieldEls[f];
        Canvas.SetLeft(pair.B, f.X);
        Canvas.SetTop(pair.B, f.Y);
        LoadFieldPanel();
        e.Handled = true;
    }

    // ═══════════════ 保存/还原 ═══════════════

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (PrintTemplateService.SaveTemplate(_tpl))
            MessageBox.Show("模板已保存到本机，打印立即生效（不影响其它电脑）。", "打印模式设置",
                MessageBoxButton.OK, MessageBoxImage.Information);
        else
            MessageBox.Show("保存失败：无法写入本地配置文件。", "打印模式设置", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ResetDefault_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确认丢弃本机修改、恢复系统默认票面吗？", "还原默认",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        PrintTemplateService.ResetToDefault(DocType);
        _tpl = PrintTemplateService.GetActive(DocType).Clone();
        LoadPagePanel();
        LoadTree();
        Render();
        ClearSelection();
    }
}
