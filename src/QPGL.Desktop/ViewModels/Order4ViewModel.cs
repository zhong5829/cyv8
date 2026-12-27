using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ClosedXML.Excel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QPGL.Desktop.Converters;
using QPGL.Desktop.Services;
using QPGL.Domain.Common;
using QPGL.Domain.Parts;
using QPGL.Infrastructure.Orders;
using QPGL.Infrastructure.Parts;

namespace QPGL.Desktop.ViewModels;

/// <summary>
/// 订单生成 VM（菜单 F.1，权限码 F1；fr_order4 契约）。
/// 左=计划单列表 + 选料检索；右=当前计划单明细；行写路径 I1/I2/U5/D1/I5/U9/U10/U7/U1/D3。
/// 选料建议数：SearchPartsAsync 传 null（不批量算）；选中公式后对选中件用 GetSuggestQtyAsync 在状态栏显示单个建议订数。
/// </summary>
public partial class Order4ViewModel : ObservableObject
{
    public ObservableCollection<PlanHeadRow> Plans { get; } = [];
    public ObservableCollection<PartPickRow> PickRows { get; } = [];
    public ObservableCollection<PartInRecordRow> InRecords { get; } = [];
    public ObservableCollection<PartSaleRecordRow> SaleRecords { get; } = [];
    /// <summary>进货历史（2026-11-06 需求）：选中明细行对应配件的 tbistoed 入库/历史记录。</summary>
    public ObservableCollection<PartPurchaseHistory> PurchaseHistory { get; } = [];
    public ObservableCollection<PlanLineRow> Lines { get; } = [];
    public ObservableCollection<OrderExpRow> Formulas { get; } = [];

    [ObservableProperty] private string _cp = AppSession.Brand;   // 旧 M_WHERE 默认 p.cp=?p_cp（fr_order4 契约）
    [ObservableProperty] private string _currentCno = "";
    [ObservableProperty] private PlanHeadRow? _selectedPlan;
    [ObservableProperty] private PartPickRow? _selectedPick;
    [ObservableProperty] private PlanLineRow? _selectedLine;
    [ObservableProperty] private OrderExpRow? _selectedFormula;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _isBusy;
    /// <summary>进货历史区状态/空态提示（空字符串时隐藏提示文本）。</summary>
    [ObservableProperty] private string _purchaseHistoryHint = NoLinePurchaseHistoryHint;

    // 选料查询条（2026-11-03 需求：编码/名称/车型三条件实时+防抖；名称/车型支持拼音码）
    [ObservableProperty] private string _qNno = "";
    [ObservableProperty] private string _qNa1 = "";
    [ObservableProperty] private string _qTy = "";
    [ObservableProperty] private DateTime _qDate1 = new(1900, 1, 1);   // 出货日期默认全部（2026-11-04 需求，选料窗日期框已移除）
    [ObservableProperty] private DateTime _qDate2 = DateTime.Today;
    [ObservableProperty] private decimal _qNum1;
    [ObservableProperty] private decimal _qNum2 = 9999;
    [ObservableProperty] private decimal _qKc1;
    [ObservableProperty] private decimal _qKc2 = 9999;

    // 联动状态栏
    [ObservableProperty] private string _inInfo = "";
    [ObservableProperty] private string _transitInfo = "";
    [ObservableProperty] private string _supplyInfo = "";
    [ObservableProperty] private string _suggestInfo = "";

    /// <summary>当前明细合计（2026-12-23 需求）：总数=Σ订数，总金额=Σ进价×订数（与导出合计/并入在途同口径）。</summary>
    [ObservableProperty] private string _linesSummary = "总数 0　总金额 0.00";

    public Order4ViewModel()
    {
        Lines.CollectionChanged += (_, _) => UpdateLinesSummary();
    }

    private void UpdateLinesSummary()
    {
        var qty = Lines.Sum(l => l.Oqty);
        var amount = Lines.Sum(l => l.Iprj * l.Oqty);
        LinesSummary = $"总数 {QtyTruncateConverter.Format(qty)}　总金额 {amount:N2}";
    }

    partial void OnSelectedLineChanged(PlanLineRow? value)
    {
        _ = RefreshLinkAsync();
        _ = LoadPurchaseHistoryDebouncedAsync();
    }
    partial void OnSelectedPickChanged(PartPickRow? value)
    {
        _ = RefreshLinkAsync();
        _ = LoadPickHistoriesAsync();
    }

    partial void OnSelectedFormulaChanged(OrderExpRow? value)
    {
        // 旧 ___.row589 L94-98：选定公式 → SETEXP 赋值 → 重查选料与明细（建议数列批量计算）
        _ = RefreshLinkAsync();
        _ = SearchPartsAsync(CancellationToken.None);
        _ = ReloadLinesWithFormulaAsync();
    }

    private async Task ReloadLinesWithFormulaAsync()
    {
        if (string.IsNullOrWhiteSpace(CurrentCno)) return;
        try { await LoadLinesAsync(CancellationToken.None); }
        catch { /* 重查失败不阻断 */ }
    }

    [RelayCommand]
    public async Task LoadedAsync(CancellationToken ct)
    {
        try
        {
            foreach (var f in await Db.OrderExp.GetFormulasAsync(ct)) Formulas.Add(f);
            await LoadPlansAsync(ct);
        }
        catch (AppException ex)
        {
            Message = ex.Message;
        }
    }

    private async Task LoadPlansAsync(CancellationToken ct)
    {
        var rows = await Db.Order4.GetPlanListAsync(AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, ct);
        Plans.Clear();
        foreach (var r in rows) Plans.Add(r);
    }

    [RelayCommand]
    public async Task OpenPlanAsync(CancellationToken ct)
    {
        if (SelectedPlan is null) return;
        CurrentCno = SelectedPlan.Cno;
        await LoadLinesAsync(ct);
        // 2026-11-19 修复：切单后已开的选择配件窗口行色/已订数/定位仍停留上一单 → 重查+重定位
        await RefreshPickWindowForPlanSwitchAsync(ct);
    }

    private async Task LoadLinesAsync(CancellationToken ct)
    {
        Lines.Clear();
        SelectedLine = null;
        if (string.IsNullOrWhiteSpace(CurrentCno)) return;
        // 旧 ___.row183 L22：明细 ydqty=公式相关子查询（无公式=0）；日期区间=选料查询条（备案）
        var sugExp = SuggestExpOrNull();
        foreach (var r in await Db.Order4.GetPlanLinesAsync(CurrentCno, AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions,
            sugExp, QDate1, QDate2, ct)) Lines.Add(r);
    }

    /// <summary>选中公式的表达式（P02=区间月均，2026-11-04 起跟随选料条日期/默认全部，全部公式可执行）。</summary>
    private string? SuggestExpOrNull() => SelectedFormula?.Cexpress;

    // 新建计划单默认单头（2026-11-03 需求：新建时录入供应商/订货日期；tborder 行式存储，
    // 单头随首行订货写入，之后行继承）
    private DateTime? _newPlanDate;
    private string? _newPlanGyname;
    /// <summary>新建计划单付款方式（2026-11-19 需求：弹窗下拉默认挂帐，随单头行落库）。</summary>
    private string _newPlanFkfs = "";
    /// <summary>选料查询竞态序号（实时+防抖下旧请求晚到丢弃）。</summary>
    private int _pickSeq;
    /// <summary>选料无限滑动分页（2026-11-03 需求，PartPickWindow 同机制）。</summary>
    private const int PickPageSize = 100;
    private int _pickPage = 1;
    private bool _pickHasMore;
    /// <summary>历史区竞态序号（快速切换选中行时旧请求晚到丢弃）。</summary>
    private int _histSeq;
    /// <summary>进货历史区空态提示（未选中明细行）。</summary>
    private const string NoLinePurchaseHistoryHint = "未选中配件：请在上方明细中选择配件后查看进货历史";
    /// <summary>进货历史防抖窗口（毫秒）与取消源：连续快速切换选中行只保留最后一次查询。</summary>
    private const int PurchaseHistoryDebounceMs = 200;
    private CancellationTokenSource? _purchaseHistoryCts;

    [RelayCommand]
    public async Task NewPlanAsync(CancellationToken ct)
    {
        var d = new Views.NewPlanDialog();
        if (d.ShowDialog() != true) return;
        try
        {
            IsBusy = true;
            Message = "";
            await Db.Order4.ValidateNewCnoAsync(d.PlanCno, ct);
            CurrentCno = d.PlanCno;
            _newPlanDate = d.Orderdate;
            _newPlanGyname = d.Gyname;
            _newPlanFkfs = d.Fkfs;
            // 单头行立即落库（nno=''、oqty=0）→ 计划单列表马上出现，关软件后可继续
            await Db.Order4.EnsureHeadRowAsync(CurrentCno, d.Orderdate, d.Gyname, d.Fkfs,
                AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, AppSession.Operator, ct);
            await LoadPlansAsync(ct);
            await LoadLinesAsync(ct);
            await RefreshPickWindowForPlanSwitchAsync(ct);   // 新单明细为空：清行色/已订列，定位静默跳过
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>保存计划单（2026-11-03 需求）：确保单头行存在；已订明细行本就逐行落库，
    /// 保存后关闭软件重开 → 计划单列表双击打开即可继续订货。</summary>
    [RelayCommand]
    public async Task SavePlanAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(CurrentCno))
        {
            MessageBox.Show("请先打开或新建计划单。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            IsBusy = true;
            Message = "";
            var head = SelectedPlan ?? Plans.FirstOrDefault(pl => pl.Cno == CurrentCno);
            await Db.Order4.EnsureHeadRowAsync(CurrentCno,
                head?.Orderdate ?? _newPlanDate ?? DateTime.Today,
                head?.Gyname?.Trim() ?? _newPlanGyname ?? "",
                head?.Fkfs?.Trim() ?? _newPlanFkfs ?? "挂帐",
                AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, AppSession.Operator, ct);
            await LoadPlansAsync(ct);
            Message = $"计划单 {CurrentCno} 已保存，关闭软件后可继续订货。";
        }
        catch (AppException ex)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task EditHeadAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(CurrentCno))
        {
            MessageBox.Show("请先打开一张计划单。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // 2026-11-03 需求：付款方式下拉（默认挂帐）、直发客户拼音码联想
        var d = new Views.EditHeadDialog(CurrentCno, SelectedPlan?.Orderdate ?? DateTime.Today,
            SelectedPlan?.Bzlx?.Trim() ?? "", SelectedPlan?.Fkfs?.Trim() ?? "",
            SelectedPlan?.Gyname?.Trim() ?? "", SelectedPlan?.Gname?.Trim() ?? "");
        if (d.ShowDialog() != true) return;
        try
        {
            IsBusy = true;
            Message = "";
            await Db.Order4.UpdateHeadAsync(CurrentCno, new PlanHeadInput
            {
                NewCno = d.NewCno, Orderdate = d.Orderdate, Bzlx = d.Bzlx, Fkfs = d.Fkfs,
                Gyname = d.Gyname, Gname = d.Gname,
            }, AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, ct);
            CurrentCno = d.NewCno;
            await LoadPlansAsync(ct);
            await LoadLinesAsync(ct);
            await RefreshPickWindowForPlanSwitchAsync(ct);   // 改单头可能换单号 → 同步选料窗口
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeletePlanAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(CurrentCno))
        {
            MessageBox.Show("请先打开一张计划单。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show($"确认删除整张计划单 {CurrentCno} 吗？", "订单生成", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes) return;
        try
        {
            IsBusy = true;
            Message = "";
            await Db.Order4.DeletePlanAsync(CurrentCno, AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, ct);
            CurrentCno = "";
            _newPlanDate = null;
            _newPlanGyname = null;
            _newPlanFkfs = "";
            Lines.Clear();
            await LoadPlansAsync(ct);
            await RefreshPickWindowForPlanSwitchAsync(ct);   // 清行色/已订列（已订行已删），定位静默跳过
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task MergeTransitAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(CurrentCno))
        {
            MessageBox.Show("请先打开一张计划单。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // 旧 燂.row162 L8-13：订货总金额为 0 时二次确认
        var amount = SelectedPlan?.Iprj ?? Lines.Where(l => l.Cno == CurrentCno).Sum(l => l.Iprj * l.Oqty);
        if (amount == 0 && MessageBox.Show("订货总金额为0，您是否继续确认！", "提示",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (MessageBox.Show($"你确信要将该定单:{CurrentCno}并入在途吗？", "并入在途", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes) return;
        try
        {
            IsBusy = true;
            Message = "";
            var n = await Db.Order4.MergeToTransitAsync(CurrentCno, AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, ct);
            MessageBox.Show($"已并入在途 {n} 行。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Information);
            CurrentCno = "";
            _newPlanDate = null;
            _newPlanGyname = null;
            _newPlanFkfs = "";
            Lines.Clear();
            await LoadPlansAsync(ct);
            await RefreshPickWindowForPlanSwitchAsync(ct);   // 并入在途后清选料窗口行色/已订列，定位静默跳过
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---------- 选料 ----------

    /// <summary>打开选择配件窗口（2026-11-03 需求：选料区从页面移入独立窗口，PartPickWindow 同模式）。
    /// 2026-11-13 需求：改非模态 Show（去掉 Owner，不压主窗口），订货途中可直接切到销售开单等其它页面；
    /// 已开着再点按钮只把它带到前台，不重复开窗。</summary>
    [RelayCommand]
    public void OpenPick()
    {
        if (Application.Current.Windows.OfType<Views.OrderPickWindow>().FirstOrDefault() is { } w)
        {
            w.Activate();
            // 2026-11-17 需求：窗口已开时同样重新定位到当前计划单最后一次已订行（切换计划单后再开选择配件）
            _ = w.LocateLastOrderedLineAsync();
            return;
        }
        new Views.OrderPickWindow(this).Show();
    }

    /// <summary>
    /// 计划单切换后刷新选料状态（2026-11-19 修复）：
    /// 无论选择配件窗口是否开着都重查——PickRows 与页面共享且切单不自动清，窗口关着时下次开窗
    /// Loaded 因 Count&gt;0 跳过检索 → 显示上一单的行色（已订绿/警戒红黄）与已订数；重查后按新单 Lines 重算。
    /// 窗口开着再重新定位到新单最后一次已订行（无明细/新单时静默跳过）。
    /// 覆盖：双击计划单/新建/改单头/删除/并入在途。
    /// </summary>
    public async Task RefreshPickWindowForPlanSwitchAsync(CancellationToken ct = default)
    {
        await SearchPartsAsync(ct);
        if (Application.Current.Windows.OfType<Views.OrderPickWindow>().FirstOrDefault() is { } w)
            await w.LocateLastOrderedLineAsync();
    }

    [RelayCommand]
    public async Task SearchPartsAsync(CancellationToken ct)
    {
        // 竞态守卫：实时+防抖下连续触发，慢的旧请求返回后直接丢弃
        var seq = ++_pickSeq;
        try
        {
            IsBusy = true;
            Message = "";
            // 旧 __.row2 PR_FILT：SETEXP（选中公式）→ ydqty 列批量公式求值；无公式=0
            // （2026-11-04 弱网缓存：经 PartCacheService——快照内存过滤 + 本页批量实时聚合 1.5s 超时降级）
            var rows = await PartCacheService.PickSearchAsync(new PartPickQuery
            {
                Nno = QNno, Na1 = QNa1, Ty = QTy,
                Date1 = QDate1, Date2 = QDate2, Num1 = QNum1, Num2 = QNum2, Kc1 = QKc1, Kc2 = QKc2,
                Page = 1, PageSize = PickPageSize,
            }, AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, SuggestExpOrNull(), ct);
            if (seq != _pickSeq) return;
            ApplyOrderedNums(rows);
            PickRows.Clear();
            for (var i = 0; i < rows.Count; i++) rows[i].Seq = i + 1;   // 序号列：每次检索重新从 1 编
            foreach (var r in rows) PickRows.Add(r);
            _pickPage = 1;
            _pickHasMore = rows.Count >= PickPageSize;
            if (PartCacheService.LastHint is { Length: > 0 } hint1)
                Message = hint1;
            if (rows.Count == 0)
            {
                Message = "未找到符合条件的配件";
                // 旧 __.row2 L81-86：按编码查无属性记录 → 询问添加新属性（fr_prnoty 新增窗）
                var nno = QNno.Trim();
                if (nno.Length > 0 && !nno.StartsWith("*") && !nno.StartsWith("/") &&
                    MessageBox.Show("无此属性记录，添加新属性吗？", "提示", MessageBoxButton.YesNo,
                        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                {
                    var w = new Views.PartAttributeEditWindow(null, Cp.Trim());
                    w.Row.Nno = nno;
                    w.Owner = Application.Current.MainWindow;
                    if (w.ShowDialog() == true)
                        await Db.Prnoty.SaveAsync(new PrnotySaveCommand
                        {
                            IsAdd = true, Id = 0, Cp = w.Row.Cp, Nno = w.Row.Nno, OldNno = "",
                            Na1 = w.Row.Na1, Ty = w.Row.Ty, Fa = w.Row.Fa, Dc = w.Row.Dc, Unit = w.Row.Unit,
                            Iprj = w.Row.Iprj, Code_ts = w.Row.Code_ts, Eng = w.Row.Eng, Nnp = w.Row.Nnp,
                            Nnq = w.Row.Nnq, Uqty = w.Row.Uqty, Xno = w.Row.Xno, Tno = w.Row.Tno,
                            Amjj = w.Row.Amjj, Bmjj = w.Row.Bmjj,
                            Nvol = decimal.TryParse(w.Row.Nvol, out var nv) ? nv : 0,
                            Suttle = w.Row.Suttle, Note = w.Row.Note, Note1 = w.Row.Note1,
                            Oprc_cp = w.Row.Oprc_cp, Oprc_min = w.Row.Oprc_min,
                        }, Cp.Trim(), AppSession.DeptPermissions);
                        Services.PartCacheService.Invalidate();   // 属性库新增 → 配件选择缓存失效
                    }
            }
        }
        catch (AppException ex)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>无限滑动：选料列表滚到底自动加载下一页（2026-11-03 需求，PartPickWindow 同机制）。</summary>
    public async Task LoadMorePartsAsync(CancellationToken ct)
    {
        if (IsBusy || !_pickHasMore) return;
        var seq = _pickSeq;
        try
        {
            IsBusy = true;
            var rows = await PartCacheService.PickSearchAsync(new PartPickQuery
            {
                Nno = QNno, Na1 = QNa1, Ty = QTy,
                Date1 = QDate1, Date2 = QDate2, Num1 = QNum1, Num2 = QNum2, Kc1 = QKc1, Kc2 = QKc2,
                Page = _pickPage + 1, PageSize = PickPageSize,
            }, AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, SuggestExpOrNull(), ct);
            if (seq != _pickSeq) return;   // 期间发生了新检索 → 丢弃
            _pickPage++;
            _pickHasMore = rows.Count >= PickPageSize;
            ApplyOrderedNums(rows);
            var start = PickRows.Count;
            for (var i = 0; i < rows.Count; i++) rows[i].Seq = start + i + 1;   // 序号列：翻页接续编号
            foreach (var r in rows) PickRows.Add(r);
        }
        catch (AppException ex)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>已订数（row2 L73-77 SET RELATION：当前单该编码的已订 oqty，索引序第一条）。</summary>
    private void ApplyOrderedNums(IEnumerable<PartPickRow> rows)
    {
        if (CurrentCno.Length == 0) return;
        var ordered = Lines.Where(l => l.Cno == CurrentCno).ToList();
        foreach (var r in rows)
            r.Num = ordered.FirstOrDefault(l => l.Nno == r.Nno)?.Oqty ?? 0;
    }

    /// <summary>历史区（2026-11-03 需求）：选中配件的进货历史（tbistoed）与销售历史（tbsada）。</summary>
    private async Task LoadPickHistoriesAsync()
    {
        var p = SelectedPick;
        InRecords.Clear();
        SaleRecords.Clear();
        if (p is null) return;
        var seq = ++_histSeq;
        var cp = Cp.Trim();
        try
        {
            var ins = await Db.Order4.GetInRecordsAsync(cp, p.Nno);
            var sales = await Db.Order4.GetSaleRecordsAsync(cp, p.Nno);
            if (seq != _histSeq || !ReferenceEquals(SelectedPick, p)) return;
            foreach (var r in ins) InRecords.Add(r);
            foreach (var r in sales) SaleRecords.Add(r);
        }
        catch (AppException ex)
        {
            if (seq == _histSeq) Message = ex.Message;
        }
    }

    /// <summary>
    /// 进货历史区（2026-11-06 需求）：明细行选中即查，无需查询按钮。
    /// 口径复用 IPartRepository.GetPurchaseHistoryAsync（与销售编辑窗 SaleLineEditDialog 完全同一套）：
    /// type IN ('入库','历史')、按 indate DESC, id DESC、不过滤 jkamount 正负（进货退货为负数行）。
    /// 防抖 + CancellationToken：连续快速切换选中行时取消旧查询，并用选中行引用复核防串结果。
    /// </summary>
    private async Task LoadPurchaseHistoryDebouncedAsync()
    {
        _purchaseHistoryCts?.Cancel();   // 取消上一次（含仍在防抖等待中的查询）
        var line = SelectedLine;
        PurchaseHistory.Clear();
        if (line is null || string.IsNullOrWhiteSpace(line.Nno))
        {
            PurchaseHistoryHint = NoLinePurchaseHistoryHint;
            return;
        }

        var cts = _purchaseHistoryCts = new CancellationTokenSource();
        var ct = cts.Token;
        PurchaseHistoryHint = $"正在加载 {line.Nno.Trim()} 的进货历史…";
        try
        {
            await Task.Delay(PurchaseHistoryDebounceMs, ct);
            var rows = await Db.Parts.GetPurchaseHistoryAsync(line.Nno, AppSession.DeptNo, 0, null, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(SelectedLine, line)) return;
            foreach (var r in rows) PurchaseHistory.Add(r);
            PurchaseHistoryHint = rows.Count == 0 ? $"配件 {line.Nno.Trim()} 暂无进货记录" : "";
        }
        catch (OperationCanceledException)
        {
            // 快速切换选中行：旧查询被取消，静默丢弃
        }
        catch (AppException ex)
        {
            if (!ct.IsCancellationRequested) PurchaseHistoryHint = ex.Message;
        }
    }

    // ---------- 明细行操作 ----------

    [RelayCommand]
    public async Task OrderLineAsync(CancellationToken ct)
    {
        var p = SelectedPick;
        if (p is null) return;
        if (string.IsNullOrWhiteSpace(CurrentCno))
        {
            MessageBox.Show("请先打开或新建计划单。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var d = new FormDialog($"订货 - {p.Nno.Trim()} {p.Na1.Trim()}");
        var tOqty = d.AddText("订数", (p.Ydqty > 0 ? p.Ydqty : 1).ToString("0.##"));
        IntegerInput.Restrict(tOqty);
        var tIprj = d.AddText("进价", p.Iprj.ToString("0.##"));
        var tOprc = d.AddText("售价(可空)", "0");
        d.ChainEnterFocus(tOqty, tIprj, tOprc);   // 打开聚焦订数全选；回车→进价→售价全选；再回车=确定
        if (!d.ShowOkCancel()) return;
        if (!IntegerInput.IsInteger(tOqty.Text, out var oqty))
        {
            MessageBox.Show("订数必须是整数（不能带小数）", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // 旧 ___.row352 L9-13：新增行继承单头（日期/备注类型/供应商/付款方式/直发客户）；
        // 新单尚无行时用「新建计划单」录入的日期/供应商兜底
        var head = SelectedPlan ?? Plans.FirstOrDefault(pl => pl.Cno == CurrentCno);
        var firstLine = Lines.FirstOrDefault();
        var input = new OrderLineAddInput
        {
            Cno = CurrentCno, Nno = p.Nno, Na1 = p.Na1, Ty = p.Ty, Unit = p.Unit, Dc = p.Dc,
            Oqty = oqty, Iprj = ParseDec(tIprj.Text), Fa = p.Fa.Trim(),
            Oprc = ParseDec(tOprc.Text) is > 0 ? ParseDec(tOprc.Text) : null,
            Orderdate = head?.Orderdate ?? firstLine?.Orderdate ?? _newPlanDate ?? DateTime.Today,
            Bzlx = head?.Bzlx?.Trim() ?? firstLine?.Bzlx ?? "",
            Fkfs = head?.Fkfs?.Trim() ?? firstLine?.Fkfs ?? _newPlanFkfs ?? "",
            Gyname = head?.Gyname?.Trim() ?? firstLine?.Gyname ?? _newPlanGyname ?? "",
            Gname = head?.Gname?.Trim() ?? firstLine?.Gname ?? "",
        };
        await AddLineCoreAsync(input, addQty: false, ct);
    }

    private async Task AddLineCoreAsync(OrderLineAddInput input, bool addQty, CancellationToken ct)
    {
        try
        {
            IsBusy = true;
            Message = "";
            await Db.Order4.AddLineAsync(input, AppSession.DeptNo, Cp.Trim(), AppSession.DeptPermissions, AppSession.Operator, addQty, ct);
            await LoadLinesAsync(ct);
            await LoadPlansAsync(ct);
        }
        catch (AppException ex) when (ex.Code == "LINE_EXISTS" && !addQty)
        {
            if (MessageBox.Show($"{ex.Message}", "订单生成", MessageBoxButton.YesNo, MessageBoxImage.Question)
                == MessageBoxResult.Yes)
            {
                await AddLineCoreAsync(input, addQty: true, ct);
                return;
            }
            Message = "已取消";
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task EditLineAsync(CancellationToken ct)
    {
        var l = SelectedLine;
        if (l is null) return;
        var d = new FormDialog($"修改行 - {l.Nno.Trim()} {l.Na1.Trim()}");
        var tOqty = d.AddText("数量", l.Oqty.ToString("0.##"));
        IntegerInput.Restrict(tOqty);
        var tIprj = d.AddText("进价", l.Iprj.ToString("0.##"));
        var tOprc = d.AddText("售价", l.Oprc.ToString("0.##"));
        if (!d.ShowOkCancel()) return;
        if (!IntegerInput.IsInteger(tOqty.Text, out var oqty))
        {
            MessageBox.Show("数量必须是整数（不能带小数）", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            IsBusy = true;
            Message = "";
            var deleted = await Db.Order4.UpdateLineAsync(l.Id, oqty, ParseDec(tIprj.Text),
                ParseDec(tOprc.Text), l.Fa.Trim(), AppSession.DeptNo, Cp.Trim(), ct);
            if (deleted) MessageBox.Show("数量为 0，该行已删除。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadLinesAsync(ct);
            await LoadPlansAsync(ct);
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteLineAsync(CancellationToken ct)
    {
        if (SelectedLine is null) return;
        if (MessageBox.Show($"确认删除第 {SelectedLine.Item} 项（{SelectedLine.Nno.Trim()}）吗？",
                "订单生成", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            await Db.Order4.DeleteLineAsync(SelectedLine.Id, AppSession.DeptNo, Cp.Trim(), ct);
            await LoadLinesAsync(ct);
            await LoadPlansAsync(ct);
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// 导出明细表格（2026-11-03 需求）：当前计划单明细导出 xlsx——
    /// 首行合并 A1:G1 居中大字体供应商名，第二行列头 编码/内部编号/名称/车型/订货数量/单价/小计，逐行明细。
    /// 内部编号列（2026-12-10 需求）：显示该零件号在绑定表（part_factory_no）绑定的工厂编号，
    /// 多个用逗号拼接，未绑定为空。
    /// 单价/小计/合计（2026-12-19 需求）：单价=行进价 iprj，小计=单价×订数，末行合计=所有小计相加
    /// （与订货总金额口径 Σiprj×oqty 一致，并入在途二次确认同源）。
    /// </summary>
    [RelayCommand]
    public async Task ExportLines()
    {
        if (Lines.Count == 0)
        {
            MessageBox.Show("当前计划单没有明细可导出！", "订单生成", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var gy = (SelectedPlan?.Gyname ?? Lines.FirstOrDefault()?.Gyname ?? "").Trim();
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Excel文件|*.xlsx",
            FileName = $"{(gy.Length > 0 ? gy + "_" : "")}{CurrentCno.Trim()}.xlsx",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            // 绑定映射（nno → 工厂编号串）：绑定表小全量取回，内存拼接
            var bindings = await Db.PartFactoryNo.GetAllAsync();
            var factoryMap = bindings
                .Where(b => !string.IsNullOrWhiteSpace(b.FactoryNo) && !string.IsNullOrWhiteSpace(b.Nno))
                .GroupBy(b => b.Nno.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => string.Join(",", g.Select(x => x.FactoryNo.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)),
                    StringComparer.OrdinalIgnoreCase);

            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("订货明细");
            // 首行：供应商名称（合并居中大字体）
            ws.Range(1, 1, 1, 7).Merge();
            ws.Cell(1, 1).Value = gy;
            ws.Range(1, 1, 1, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Range(1, 1, 1, 7).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            ws.Range(1, 1, 1, 7).Style.Font.Bold = true;
            ws.Range(1, 1, 1, 7).Style.Font.FontSize = 18;
            // 第二行：列头
            string[] heads = ["编码", "内部编号", "名称", "车型", "订货数量", "单价", "小计"];
            for (var i = 0; i < heads.Length; i++)
                ws.Cell(2, i + 1).Value = heads[i];
            ws.Range(2, 1, 2, 7).Style.Font.Bold = true;
            // 明细行：单价=iprj，小计=单价×订数
            var r = 3;
            decimal total = 0;
            foreach (var l in Lines)
            {
                var subtotal = l.Iprj * l.Oqty;
                ws.Cell(r, 1).Value = l.Nno.Trim();
                ws.Cell(r, 2).Value = factoryMap.GetValueOrDefault(l.Nno.Trim());
                ws.Cell(r, 3).Value = l.Na1.Trim();
                ws.Cell(r, 4).Value = l.Ty.Trim();
                ws.Cell(r, 5).Value = l.Oqty;
                ws.Cell(r, 6).Value = l.Iprj;
                ws.Cell(r, 7).Value = subtotal;
                ws.Range(r, 6, r, 7).Style.NumberFormat.Format = "0.00";
                total += subtotal;
                r++;
            }
            // 合计行：所有小计相加（=订货总金额）
            ws.Cell(r, 6).Value = "合计";
            ws.Cell(r, 7).Value = total;
            ws.Cell(r, 7).Style.NumberFormat.Format = "0.00";
            ws.Range(r, 6, r, 7).Style.Font.Bold = true;
            ws.Columns(1, 7).AdjustToContents();
            wb.SaveAs(dlg.FileName);
            MessageBox.Show($"已导出：{dlg.FileName}", "订单生成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    public async Task SplitMoveAsync(CancellationToken ct)
    {
        var l = SelectedLine;
        if (l is null) return;
        var d = new FormDialog("改单号/拆数量");
        var tCno = d.AddText("新单号");
        var tQty = d.AddText("新数量", l.Oqty.ToString("0.##"));
        IntegerInput.Restrict(tQty);
        if (!d.ShowOkCancel()) return;
        var newCno = tCno.Text.Trim();
        if (newCno.Length == 0)
        {
            MessageBox.Show("新单号不能为空。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!IntegerInput.IsInteger(tQty.Text, out var newQty))
        {
            MessageBox.Show("新数量必须是整数（不能带小数）", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // 旧 g__.row510 L21-30：数量校验（TXT3.TAG=原数量）
        if (newQty > l.Oqty)
        {
            MessageBox.Show("新订货数量不能大于原订货数量。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (newQty <= 0)
        {
            MessageBox.Show("新订货数量不能是负数，也不能是零。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            IsBusy = true;
            Message = "";
            if (newCno == l.Cno.Trim())
            {
                // 旧 g__.row510 L31-35 U8：同单号改数量 → 原行直接更新
                if (newQty != l.Oqty)
                    await Db.Order4.ChangeQtyAsync(l.Id, newQty, AppSession.DeptNo, Cp.Trim(), ct);
            }
            else
            {
                // 旧 g__.row510 L37-40：cno or orno 防重（存在 → 询问是否继续，默认否）
                await Db.Order4.ValidateNewCnoAsync(newCno, ct);
                if (newQty < l.Oqty)
                    await Db.Order4.SplitLineAsync(l.Id, newCno, newQty, AppSession.DeptNo, Cp.Trim(), AppSession.Operator, ct);
                else
                    await Db.Order4.MoveLineAsync(l.Id, newCno, AppSession.DeptNo, Cp.Trim(), ct);
            }
            await LoadLinesAsync(ct);
            await LoadPlansAsync(ct);
        }
        catch (AppException ex) when (ex.Code == "CNO_EXISTS")
        {
            IsBusy = false;
            if (MessageBox.Show("该订单号已存在，是否继续？", "提示", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                try
                {
                    if (newQty < l.Oqty)
                        await Db.Order4.SplitLineAsync(l.Id, newCno, newQty, AppSession.DeptNo, Cp.Trim(), AppSession.Operator, ct);
                    else
                        await Db.Order4.MoveLineAsync(l.Id, newCno, AppSession.DeptNo, Cp.Trim(), ct);
                    await LoadLinesAsync(ct);
                    await LoadPlansAsync(ct);
                }
                catch (AppException ex2)
                {
                    Message = ex2.Message;
                    MessageBox.Show(ex2.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ChangePriceAsync(CancellationToken ct)
    {
        // 旧 查.row160 L3（明细入口）/ ㄧ_.row334 L3（选料入口）：B303 / B4 权限点（'@'超级恒可）
        var needCode = SelectedLine is not null ? "B303" : "B4";
        if (!AppSession.Permission.HasMenu(needCode))
        {
            MessageBox.Show("没有权限。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var nno = SelectedLine?.Nno ?? SelectedPick?.Nno;
        if (string.IsNullOrWhiteSpace(nno))
        {
            MessageBox.Show("请先选中明细行或选料行。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var d = new FormDialog($"售价修改 - {nno.Trim()}");
        var tOprc = d.AddText("售价", (SelectedLine?.Oprc ?? SelectedPick?.Oprc ?? 0).ToString("0.##"));
        var tOprb = d.AddText("批发价", (SelectedPick?.Oprb ?? 0).ToString("0.##"));
        if (!d.ShowOkCancel()) return;
        try
        {
            IsBusy = true;
            Message = "";
            await Db.Order4.ChangeSalePriceAsync(Cp.Trim(), nno, ParseDec(tOprc.Text), ParseDec(tOprb.Text),
                AppSession.Operator, AppSession.DeptNo, ct);
            MessageBox.Show("售价/批发价已更新。", "订单生成", MessageBoxButton.OK, MessageBoxImage.Information);
            await RefreshLinkAsync();
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "订单生成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---------- 行联动状态栏 ----------

    private async Task RefreshLinkAsync()
    {
        var nno = SelectedLine?.Nno ?? SelectedPick?.Nno ?? "";
        InInfo = TransitInfo = SupplyInfo = SuggestInfo = "";
        if (string.IsNullOrWhiteSpace(nno)) return;
        try
        {
            var cp = Cp.Trim();
            var ins = await Db.Order4.GetInRecordsAsync(cp, nno);
            var last = ins.FirstOrDefault();
            InInfo = ins.Count == 0
                ? "进仓 0 笔"
                : $"进仓 {ins.Count} 笔，最近 {last!.Indate:yyyy-MM-dd} {last.Gyname.Trim()} 进价 {last.Iprc:N2}";
            var zt = await Db.Order4.GetTransitAsync(cp, nno);
            TransitInfo = zt.Count == 0 ? "无在途" : $"在途 {QtyTruncateConverter.Format(zt.Sum(r => r.Ztqty))} 件 / {zt.Count} 单";
            var sup = await Db.Order4.GetSupplyPricesAsync(cp, nno);
            SupplyInfo = sup.Count == 0
                ? "无供应商价"
                : $"供应商价 {sup.Count} 家，最低 {sup[0].Iprc:N2}（{sup[0].Gyname.Trim()}）";
            if (SelectedFormula is { } f && SelectedPick is not null)
            {
                // 公式执行日期区间=选料查询条（备案：旧为公式窗独立日期）；P02=区间月均（2026-11-04 改，默认全部日期）
                var q = await Db.Order4.GetSuggestQtyAsync(f.Cexpress, SelectedPick.Nno, AppSession.DeptNo, cp,
                    AppSession.DeptPermissions, QDate1, QDate2);
                SuggestInfo = $"公式「{f.Expna.Trim()}」建议订数：{QtyTruncateConverter.Format(q)}";
            }
        }
        catch (AppException ex)
        {
            InInfo = ex.Message;
        }
    }

    private static decimal ParseDec(string s) => decimal.TryParse(s?.Trim(), out var v) ? v : 0;
}
