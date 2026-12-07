﻿﻿﻿﻿﻿using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QPGL.Desktop.Services;
using QPGL.Desktop.Views;
using QPGL.Domain.Common;
using QPGL.Domain.Parts;
using QPGL.Domain.Partners;
using QPGL.Domain.Sales;
using QPGL.Infrastructure;
using QPGL.Infrastructure.Parts;

namespace QPGL.Desktop.ViewModels;

/// <summary>开单明细行（可编辑数量/单价，自动算金额）。</summary>
public partial class SaleLineRow : ObservableObject
{
    public int Kcid { get; init; }
    public string Cp { get; init; } = "";
    public string Nno { get; init; } = "";
    public string Na1 { get; init; } = "";
    public string Unit { get; init; } = "";
    public string Posi { get; init; } = "";
    public decimal BatchStock { get; init; }   // 批次当时库存
    public decimal Oprb { get; init; }         // 批发价（编辑对话框切换用）

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Amount))]
    private decimal _qty = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Amount))]
    private decimal _price;

    [ObservableProperty] private string _memo = "";

    [ObservableProperty] private string _ty = "";   // 车型（编辑对话框可改，随行保存）

    /// <summary>改单回读行（查询模式"修改"载入）：编辑时按 改单可售上限=当前库存+原单数量 放行；
    /// 正常开单的已加行仍按批次快照库存拦截（2026-10-30 修复：改数量超库存被放过）。</summary>
    public bool IsEditLoad { get; init; }

    public decimal Amount => Qty * Price;
}

/// <summary>
/// 销售开单（qp11 SellControl 单屏复合布局）。
/// 直连模式：直调 IPartRepository / ISaleRepository（触发器语义感知 + 回读断言在仓储内）。
/// </summary>
public partial class SaleViewModel : ObservableObject, IDisposable
{
    public ObservableCollection<PartItem> PartResults { get; } = [];
    public ObservableCollection<SaleLineRow> Lines { get; } = [];

    [ObservableProperty] private string _partCp = "";
    [ObservableProperty] private string _partNa1 = "";
    [ObservableProperty] private string _partTy = "";
    [ObservableProperty] private string _partNote = "";   // 备注查询框（2026-10-30 需求）
    [ObservableProperty] private string _gno = "";
    [ObservableProperty] private string _gname = "";
    [ObservableProperty] private string _remark = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private decimal _totalAmount;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _lastPaper = "";
    /// <summary>查询条厂牌提示（2026-10-29 需求）：正常="厂牌：X"，跨厂牌回退后="临时查看：Y"，未选厂牌为空。</summary>
    [ObservableProperty] private string _brandHint = "";

    /// <summary>改单来源单号（查询模式「修改」载入的原单；保存新单成功后作废它，改单=删旧开新）。</summary>
    private string? _editSourcePaper;

    private string Dept => AppSession.DeptNo;

    /// <summary>单据类型：'销售'（默认）/ '调拨'（菜单 C.3，指定批次单批出库，取号「调拨单」）。</summary>
    public string DocType { get; init; } = "销售";

    public string Title => DocType + "管理";

    /// <summary>实时搜索防抖（300ms，三条件任一变化触发；2026-10-29 远程链路由 500ms 调低缩短感知延迟）。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _debounce = new()
    {
        Interval = TimeSpan.FromMilliseconds(300),
    };

    /// <summary>「最近进价」列当前是否可见（远程优化：默认隐藏时搜索跳过进价回填，省一次 tbistoed 查询+往返；View 空格切换时同步）。</summary>
    public bool IsLastIprjVisible { get; set; }

    /// <summary>配件搜索请求序号（竞态守卫：只接受最新一次请求的结果）。</summary>
    private int _searchSeq;

    /// <summary>当前结果集实际生效的厂牌过滤（空=未过滤；跨厂牌回退后=门市等），LoadMore 翻页沿用同一口径。</summary>
    private string _effectiveBrand = "";

    /// <summary>无限滚动分页状态。</summary>
    private const int PartPageSize = 100;
    private int _partPage = 1;
    private int _partTotal;
    private bool _loadingMore;

    /// <summary>客户名称/拼音码联想防抖（300ms）。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _custDebounce = new()
    {
        Interval = TimeSpan.FromMilliseconds(300),
    };

    public ObservableCollection<Partner> CustomerSuggestions { get; } = [];

    public SaleViewModel()
    {
        _debounce.Tick += async (_, _) =>
        {
            _debounce.Stop();
            await SearchPartsAsync(System.Threading.CancellationToken.None);
        };
        _custDebounce.Tick += async (_, _) =>
        {
            _custDebounce.Stop();
            await SearchCustomerSuggestionsAsync(System.Threading.CancellationToken.None);
        };
    }

    /// <summary>客户输入变化时调用：重置联想防抖（View 的 TextChanged 转发）。</summary>
    public void DebounceCustomerSearch()
    {
        _custDebounce.Stop();
        _custDebounce.Start();
    }

    /// <summary>
    /// 客户联想搜索（旧 cmm_class row326 FRDM 下拉机制 WPF 化）：
    /// tbgu 按 gname/gno/code（拼音码）/code1（数字码）/tel/mobile 前缀匹配，取全量匹配（PageSize=200）。
    /// </summary>
    public async System.Threading.Tasks.Task SearchCustomerSuggestionsAsync(CancellationToken ct = default)
    {
        var kw = Gname?.Trim();
        if (string.IsNullOrEmpty(kw))
        {
            CustomerSuggestions.Clear();
            return;
        }
        try
        {
            var request = new PagedRequest { Page = 1, PageSize = 200, Sort = "partName", Order = "asc", Keyword = kw };
            var result = await Db.Partners.SearchAsync(request, ct);
            CustomerSuggestions.Clear();
            foreach (var p in result.Items) CustomerSuggestions.Add(p);
        }
        catch { /* 联想失败不阻断输入 */ }
    }

    /// <summary>选中联想项：回填编号/名称（等价旧 row298 gname→gno 带出）。</summary>
    public void ApplyCustomer(Partner p)
    {
        Gname = p.PartName.Trim();
        Gno = p.PartNo.Trim();
        CustomerSuggestions.Clear();
        Message = "";
    }

    /// <summary>输入变化时调用：重置防抖计时（View 的 TextChanged 转发）。</summary>
    public void DebounceSearch()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    /// <summary>取消挂起的防抖搜索（回车立即搜时调用，避免防抖到期重复查询）。</summary>
    public void CancelPendingSearch() => _debounce.Stop();

    /// <summary>「最近进价」列切换为可见后：对当前页按需补取进价（远程优化：搜索时不预取）。</summary>
    [RelayCommand]
    public async System.Threading.Tasks.Task FillLastIprjAsync()
    {
        if (PartResults.Count == 0) return;
        var seq = _searchSeq;                       // 竞态守卫：回填期间若换了结果集则丢弃
        var snapshot = PartResults.ToList();        // 快照：回填期间列表可能被搜索替换/追加
        try
        {
            await Db.Parts.FillLastIprjAsync(snapshot, Dept);
            if (seq != _searchSeq) return;
            // PartItem 无属性变更通知，回填只改字段时 DataGrid 不会重画单元格（表现为首次显示全 0）；
            // 按索引替换为新行以刷新「最近进价」列（与 RefreshStockAsync 同款做法）
            for (var i = 0; i < PartResults.Count; i++)
                PartResults[i] = PartResults[i].WithLastIprj(PartResults[i].LastIprj);
        }
        catch { /* 进价回填失败不影响搜索结果 */ }
    }

    /// <summary>客户名称带出编号（row298：查 tbgu by gname 取首行 gno）。</summary>
    public async System.Threading.Tasks.Task LookupCustomerAsync(CancellationToken ct = default)
    {
        var name = Gname?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        try
        {
            var request = new PagedRequest { Page = 1, PageSize = 1, Sort = "partName", Order = "asc", Keyword = name };
            var result = await Db.Partners.SearchAsync(request, ct);
            var hit = result.Items.FirstOrDefault(p => p.PartName.Trim() == name) ?? result.Items.FirstOrDefault();
            if (hit is not null)
            {
                Gno = hit.PartNo;
                Message = "";
            }
            else
            {
                Message = $"客户「{name}」不存在，请先到基础资料建档后再选择";
            }
        }
        catch { /* 客户带出失败不阻断开单 */ }
    }

    [RelayCommand]
    public async System.Threading.Tasks.Task SearchPartsAsync(CancellationToken ct)
    {
        // 竞态守卫：递增序号，慢的旧请求返回后直接丢弃（防止空条件查询晚到覆盖过滤结果）
        var seq = ++_searchSeq;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        DebugLog.Log($"[SaleSearch] 触发 cp='{PartCp.Trim()}' na1='{PartNa1.Trim()}' ty='{PartTy.Trim()}' note='{PartNote.Trim()}'");
        Message = "";
        // 厂牌过滤（2026-10-29 需求）：登录选择的厂牌初始只显示该厂牌编码；未选厂牌不过滤
        var brand = AppSession.Brand.Trim();
        BrandHint = brand.Length > 0 ? $"厂牌：{brand}" : "";
        try
        {
            var request = new PagedRequest { Page = 1, PageSize = PartPageSize };
            var result = await PartCacheService.SearchAsync(Dept, PartCp.Trim(), PartNa1.Trim(), PartTy.Trim(), request,
                PartNote.Trim(), fillLastIprj: IsLastIprjVisible, brand, ct: ct);
            if (seq != _searchSeq) return;
            var tDb = sw.ElapsedMilliseconds;
            PartResults.Clear();
            foreach (var p in result.Items) PartResults.Add(p);
            _partPage = 1;
            _partTotal = result.Total;
            _loadingMore = false;
            _effectiveBrand = brand;
            if (PartCacheService.LastHint is { Length: > 0 } h1)
                BrandHint = BrandHint.Length > 0 ? $"{BrandHint} {h1}" : h1;
            DebugLog.Log($"[SaleSearch] 总耗时={sw.ElapsedMilliseconds}ms (DB={tDb}ms UI替换={sw.ElapsedMilliseconds - tDb}ms) rows={result.Items.Count}");
            var hasCondition = PartCp.Trim().Length > 0 || PartNa1.Trim().Length > 0 || PartTy.Trim().Length > 0 || PartNote.Trim().Length > 0;

            // 跨厂牌回退（2026-10-29 需求）：当前厂牌无命中且带条件时，查其它厂牌命中数，弹窗确认后临时加载
            if (result.Total == 0 && hasCondition && brand.Length > 0)
            {
                var others = await PartCacheService.CountOtherBrandsAsync(Dept, brand, PartCp.Trim(), PartNa1.Trim(), PartTy.Trim(), ct, PartNote.Trim());
                if (seq != _searchSeq) return;
                // 厂牌白名单（角色 usemcp）：非空时仅提示白名单内的厂牌；空 = 无限制
                var wl = AppSession.BrandWhitelist;
                if (wl.Length > 0) others = [.. others.Where(o => wl.Contains(o.Cp))];
                if (others.Count > 0)
                {
                    var detail = string.Join("，", others.Select(o => $"【{o.Cp}】{o.Count} 条"));
                    var top = others.OrderByDescending(o => o.Count).First().Cp;
                    var answer = System.Windows.MessageBox.Show(
                        $"当前厂牌【{brand}】未检索到该配件，{detail}。\n\n是否加载{top}编码？",
                        "跨厂牌检索", System.Windows.MessageBoxButton.YesNo,
                        System.Windows.MessageBoxImage.Question,
                        System.Windows.MessageBoxResult.No);
                    if (answer == System.Windows.MessageBoxResult.Yes)
                    {
                        var alt = await PartCacheService.SearchAsync(Dept, PartCp.Trim(), PartNa1.Trim(), PartTy.Trim(), request,
                            PartNote.Trim(), fillLastIprj: IsLastIprjVisible, top, ct: ct);
                        if (seq != _searchSeq) return;
                        PartResults.Clear();
                        foreach (var p in alt.Items) PartResults.Add(p);
                        _partTotal = alt.Total;
                        _effectiveBrand = top;
                        BrandHint = $"临时查看：{top}";
                        if (PartCacheService.LastHint is { Length: > 0 } h2)
                            BrandHint = $"{BrandHint} {h2}";
                        Message = alt.Total == 0 ? "无匹配配件" : "";
                        DebugLog.Log($"[SaleSearch] 跨厂牌回退 brand='{top}' rows={alt.Items.Count} total={alt.Total}");
                        return;
                    }
                }
            }

            Message = result.Total == 0 && hasCondition ? "无匹配配件" : "";
        }
        catch (Exception ex)
        {
            if (seq == _searchSeq) Message = "查询失败：" + ex.Message;
        }
    }

    /// <summary>多条件查询（2026-10-31 需求）：弹窗逐行输入内部编号，一次查回多个配件并替换结果列表。
    /// 默认精准匹配，行首 / 为包含匹配（与编码框 / 约定一致）；不限厂牌（用户确认口径）。</summary>
    public async System.Threading.Tasks.Task SearchByCodesAsync(string codesText, CancellationToken ct = default)
    {
        var codes = new List<(string Code, bool Contains)>();
        foreach (var raw in (codesText ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var contains = line.StartsWith('/');
            var code = contains ? line[1..].Trim() : line;
            if (code.Length > 0) codes.Add((code, contains));
        }
        if (codes.Count == 0)
        {
            Message = "请输入内部编号（一行一个）";
            return;
        }

        var seq = ++_searchSeq;            // 竞态守卫：作废挂起的防抖/旧请求
        CancelPendingSearch();
        Message = "";
        BrandHint = "多编码查询（不限厂牌）";
        try
        {
            var items = await Db.Parts.SearchByNnosAsync(Dept, codes, ct);
            if (seq != _searchSeq) return;
            // 最近进价列可见时先回填再入列表：PartItem 无属性变更通知，先加列表后回填会让首屏显示 0
            if (IsLastIprjVisible && items.Count > 0)
            {
                await Db.Parts.FillLastIprjAsync(items, Dept);
                if (seq != _searchSeq) return;
            }
            PartResults.Clear();
            foreach (var p in items) PartResults.Add(p);
            _partPage = 1;
            _partTotal = items.Count;      // 多编码查询一次取全，不再触发无限滚动翻页
            _effectiveBrand = "";
            _loadingMore = false;
            Message = items.Count == 0 ? "无匹配配件" : $"多编码查询命中 {items.Count} 行";
        }
        catch (Exception ex)
        {
            if (seq == _searchSeq) Message = "查询失败：" + ex.Message;
        }
    }

    /// <summary>右键编辑配件属性（2026-10-30 需求）：按内部编号+厂牌点查 tbprnoty，弹属性编辑窗
    /// （复刻旧 fr_prnoty frmAdd），确定后保存并重查配件列表（名称/车型/价格可能已变）。
    /// dpmusem 固定 "A"，与零件属性定义页（A1 模块）同口径。</summary>
    public async System.Threading.Tasks.Task EditPartAttributeAsync(PartItem part)
    {
        if (part.Id == 0) { Message = "该行为属性库补集行（无库存批次），请到「零件属性定义」页维护"; return; }
        try
        {
            var nno = part.Nno.Trim().Replace("'", "''");
            var rows = await Db.Prnoty.SearchAsync($"rtrim(nno) = '{nno}'", part.Cp, "A");
            var row = rows.FirstOrDefault();
            if (row is null)
            {
                MessageBox.Show($"配件 {part.Nno} 在厂牌【{part.Cp}】下没有属性记录，请到「零件属性定义」页新增。",
                    "编辑配件属性", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var oldNno = row.Nno;   // 弹窗只改副本，确定前原行不变；改码时保存需旧码
            var dlg = new Views.PartAttributeEditWindow(row, part.Cp) { Owner = Application.Current.MainWindow };
            if (dlg.ShowDialog() != true) return;
            var r = dlg.Row;
            await Db.Prnoty.SaveAsync(new PrnotySaveCommand
            {
                IsAdd = false,
                Id = r.Id,
                Cp = r.Cp,
                Nno = r.Nno,
                OldNno = oldNno,
                Na1 = r.Na1, Ty = r.Ty, Fa = r.Fa, Dc = r.Dc, Unit = r.Unit, Iprj = r.Iprj,
                Code_ts = r.Code_ts, Eng = r.Eng, Nnp = r.Nnp, Nnq = r.Nnq, Uqty = r.Uqty,
                Xno = r.Xno, Tno = r.Tno, Amjj = r.Amjj, Bmjj = r.Bmjj,
                Nvol = decimal.TryParse(r.Nvol, out var nv) ? nv : 0,
                Suttle = r.Suttle, Note = r.Note, Note1 = r.Note1, Oprc_cp = r.Oprc_cp, Oprc_min = r.Oprc_min,
            }, r.Cp, "A");
            Services.PartCacheService.Invalidate();   // 属性库变更 → 配件选择缓存失效
            Message = $"配件 {r.Nno} 属性已保存";
            await SearchPartsAsync(System.Threading.CancellationToken.None);   // 属性改动（名称/车型/零售价）回刷列表
        }
        catch (Exception ex) { Message = "保存配件属性失败：" + ex.Message; }
    }

    /// <summary>右键「修改库存售价」（2026-11-04 需求，复刻旧弹窗）：仓位/产地/售价/批发价改 tbisto 该编码全行
    /// （tbistoch 留痕），最低售价改 tbprnoty.oprc_min；保存后行按索引替换刷新列表。</summary>
    public async System.Threading.Tasks.Task ChangeStockPriceAsync(PartItem part)
    {
        var dlg = new Views.StockPriceEditWindow(part) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true) return;
        try
        {
            IsBusy = true;
            Message = "";
            await Db.Order4.ChangeStockPriceAsync(part.Cp, part.Nno, dlg.Posi, dlg.Dc,
                dlg.Oprc, dlg.Oprb, dlg.OprcMin, AppSession.Operator, Dept);
            Services.PartCacheService.Invalidate();   // tbisto 售价/货位变更 → 配件选择缓存失效
            var idx = PartResults.IndexOf(part);
            if (idx >= 0)
                PartResults[idx] = part.WithStockPrice(dlg.Posi, dlg.Dc, dlg.Oprc, dlg.Oprb, dlg.OprcMin);
            Message = "库存售价已更新。";
        }
        catch (AppException ex)
        {
            Message = ex.Message;
            MessageBox.Show(ex.Message, "修改库存售价", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>右键「库存修改」（2026-11-09 需求）：复用库存查询页的 StockEditWindow（tbisto 批次直改 +
    /// tbistoch 留痕 + 保存前并发校验）；保存后 PartCacheService.Invalidate() + 按批次 id 回查整行替换
    /// （修改窗可改数量/进价/售价/货位/名称/车型/单位/备注多项，WithStock 只刷数量不够）。</summary>
    public async System.Threading.Tasks.Task OpenStockEditAsync(PartItem part)
    {
        if (part.Id <= 0)
        {
            MessageBox.Show("该行没有库存批次（属性库新增配件），不能修改库存。", "库存修改",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var row = new QPGL.Domain.Stock.StockRow
        {
            Id = part.Id, Dpm = part.Dpm, Cp = part.Cp, Nno = part.Nno, Na1 = part.Na1, Ty = part.Ty,
            Fa = part.Fa, Dc = part.Dc, Unit = part.Unit, Kcamount = part.Kcamount,
            Iprj = part.Iprj, Iprc = part.Iprc, Oprc = part.Oprc, Oprb = part.Oprb,
            Posi = part.Posi, Depotno = part.Depotno, Note = part.Note,
        };
        var window = new Views.StockEditWindow(row) { Owner = Application.Current.MainWindow };
        window.ShowDialog();
        if (!window.Changed) return;
        try
        {
            IsBusy = true;
            Services.PartCacheService.Invalidate();   // tbisto 直改 → 配件选择缓存失效
            var latest = await Db.Parts.GetPartByIdAsync(part.Id, Dept);
            var idx = latest is null ? -1 : PartResults.IndexOf(part);
            if (latest is not null && idx >= 0) PartResults[idx] = latest;
            Message = "库存已更新。";
        }
        catch (Exception ex)
        {
            Message = "库存修改后刷新失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>轻量库存刷新（2026-10-30 需求）：按已加载批次 id 点查最新 kcamount，仅替换库存变化的行，
    /// 不重查整表、不打乱列表顺序（确认扣库后/从查询模式切回时刷新快照，避免拿过期库存开单）。</summary>
    public async System.Threading.Tasks.Task RefreshStockAsync(CancellationToken ct = default)
    {
        var ids = PartResults.Select(p => p.Id).Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return;
        try
        {
            var map = await Db.Parts.GetStockByIdsAsync(ids, Dept, ct);
            for (var i = 0; i < PartResults.Count; i++)
            {
                var p = PartResults[i];
                if (p.Id > 0 && map.TryGetValue(p.Id, out var kc) && kc != p.Kcamount)
                    PartResults[i] = p.WithStock(kc);
            }
        }
        catch { /* 刷新失败保持现值，不阻断开单 */ }
    }

    /// <summary>无限滚动：滚动到底自动加载下一页（竞态与防重入由 _loadingMore + seq 守卫）。</summary>
    public async System.Threading.Tasks.Task LoadMorePartsAsync(CancellationToken ct = default)
    {
        if (_loadingMore || PartResults.Count == 0 || PartResults.Count >= _partTotal) return;
        _loadingMore = true;
        var seq = _searchSeq;
        try
        {
            var request = new PagedRequest { Page = _partPage + 1, PageSize = PartPageSize };
            var result = await PartCacheService.SearchAsync(Dept, PartCp.Trim(), PartNa1.Trim(), PartTy.Trim(), request,
                PartNote.Trim(), fillLastIprj: IsLastIprjVisible, _effectiveBrand, ct: ct);
            if (seq != _searchSeq) return;
            _partPage++;
            _partTotal = result.Total;
            foreach (var p in result.Items) PartResults.Add(p);
        }
        catch (Exception ex)
        {
            if (seq == _searchSeq) Message = "加载失败：" + ex.Message;
        }
        finally
        {
            _loadingMore = false;
        }
    }

    /// <summary>双击配件搜索行 → 弹销售编辑对话框（qp11 SellEditDialog 风格），确认后加入明细。</summary>
    private bool _addingLine;   // 防重入锁（生产缺陷修复 2026-11-29）：检查与加行之间有 await+模态弹窗（嵌套消息泵），
                                // 快速重复回车/双击会双双通过防重检查 → 同配件两行（生产 OPT C-XC78R 两行实证）
    public async System.Threading.Tasks.Task AddLineViaDialogAsync(PartItem part)
    {
        if (_addingLine)
        {
            Message = $"配件 {part.Nno.Trim()} 正在编辑中，请勿重复提交";
            return;
        }
        // 防重（2026-10-30 修复）：报价按编码；销售/调拨按编码+厂牌判重（此前按批次 id，
        // 改单回读行批次快照缺失时漏判，同一配件被重复加入明细）
        var isQuote = DocType == "报价";
        bool DupOf(SaleLineRow l) =>
            isQuote
                ? l.Cp == part.Cp && l.Nno == part.Nno
                : string.Equals(l.Cp.Trim(), part.Cp.Trim(), StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(l.Nno.Trim(), part.Nno.Trim(), StringComparison.OrdinalIgnoreCase);
        var dup = Lines.FirstOrDefault(DupOf);
        if (dup is not null)
        {
            // 已存在 → 弹窗确认后进入修改（2026-10-30 需求：提示当前配件已存在，是否修改）
            if (MessageBox.Show($"当前配件 {part.Nno.Trim()} 已存在，是否修改？", DocType + "管理",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
                EditExistingLineAsync(dup);
            return;
        }

        try
        {
            _addingLine = true;
            // 最近进价点查（2026-11-04 需求）：列表默认不回填该列（省远程往返），弹窗前单件补取，供低于进价检测
            try { await Db.Parts.FillLastIprjAsync(new[] { part }, Dept); } catch { /* 回填失败不阻断开单 */ }

            var dialog = new Views.SaleLineEditDialog(part, Dept, customerName: Gname?.Trim());
            if (dialog.ShowDialog() != true) return;

            // 弹窗确认后最终复检（生产缺陷修复 2026-11-29）：ShowDialog/MessageBox 嵌套消息泵期间
            // 其他入口可能已把同配件加入明细，加行前必须再判一次，否则防重形同虚设
            if (Lines.Any(DupOf))
            {
                MessageBox.Show($"当前配件 {part.Nno.Trim()} 已存在（重复添加被拦截），本次未加入明细", DocType + "管理",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var row = new SaleLineRow
            {
                Kcid = part.Id,
                Cp = part.Cp,
                Nno = part.Nno,
                Na1 = part.Na1,
                Unit = part.Unit,
                Posi = part.Posi,
                BatchStock = part.Kcamount,
                Oprb = part.Oprb,
                Price = dialog.Price,
                Qty = dialog.Qty,
                Ty = dialog.LineTy,
                Memo = dialog.LineMemo,
            };
            row.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(SaleLineRow.Amount)) RecalcTotal(); };
            Lines.Add(row);
            RecalcTotal();
            Message = "";
        }
        finally
        {
            _addingLine = false;
        }
    }

    /// <summary>双击/回车明细行 → 再次弹窗修改车型/数量/单价/备注。</summary>
    public async System.Threading.Tasks.Task EditExistingLineAsync(SaleLineRow row)
    {
        var part = new PartItem
        {
            Id = row.Kcid,
            Cp = row.Cp,
            Nno = row.Nno,
            Na1 = row.Na1,
            Ty = row.Ty,
            Fa = "",
            Dc = "",
            Unit = row.Unit,
            Kcamount = row.BatchStock,
            Oprc = row.Price,
            Oprb = row.Oprb,
            Posi = row.Posi,
        };
        // 最近进价点查（2026-11-04 需求）：明细行快照无进价，弹窗前单件补取，供低于进价检测
        try { await Db.Parts.FillLastIprjAsync(new[] { part }, Dept); } catch { /* 回填失败不阻断改行 */ }
        var dialog = new Views.SaleLineEditDialog(part, Dept, row.Qty, row.Price, row.Memo,
            customerName: Gname?.Trim(), ignoreStockCheck: row.IsEditLoad)   // 仅改单回读行放行（上限=库存+原单数量）；
            // 正常开单的已加行保持库存拦截（2026-10-30 修复：改数量超库存被放过）
        {
            Title = "销售编辑 - 修改明细行",
        };
        if (dialog.ShowDialog() != true) return;

        row.Qty = dialog.Qty;
        row.Price = dialog.Price;
        row.Ty = dialog.LineTy;
        row.Memo = dialog.LineMemo;
        RecalcTotal();
    }

    [RelayCommand]
    private void RemoveLine(SaleLineRow? row)
    {
        if (row is null) return;
        Lines.Remove(row);
        RecalcTotal();
    }

    private void RecalcTotal() => TotalAmount = Lines.Sum(l => l.Amount);

    /// <summary>保存后打印（F7）：预览确认后输出打印机（§8.3.1）。</summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task PrintPreviewAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(LastPaper))
        {
            Message = "请先保存单据再打印";
            return;
        }
        try
        {
            await Printing.PrintService.PreviewSaleAsync(LastPaper, DocType, ct);
        }
        catch (Exception ex) { Message = "打印失败：" + ex.Message; }
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task PrintAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(LastPaper))
        {
            Message = "请先保存单据再打印";
            return;
        }
        try
        {
            await Printing.PrintService.PrintSaleAsync(LastPaper, DocType, ct);
            Message = $"已发送打印：{LastPaper}";
        }
        catch (Exception ex) { Message = "打印失败：" + ex.Message; }
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task SaveAsync(CancellationToken ct)
    {
        if (Lines.Count == 0)
        {
            Message = "明细为空";
            return;
        }
        if (string.IsNullOrWhiteSpace(Gname) || string.IsNullOrWhiteSpace(Gno))
        {
            Message = "请选择客户";
            return;
        }
        IsBusy = true;
        Message = "";
        try
        {
            var command = new CreateSaleCommand
            {
                Dept = Dept,
                Gno = Gno.Trim(),
                Gname = Gname.Trim(),
                Remark = Remark.Trim(),
                DocType = DocType,
                // 改单（EMODE）：复用原单号原地更新（旧 ___.row480 语义：mark<>'' 已确认禁改；
                // 删旧行重插同一事务，sale_del 回补 + sale_in 重扣，库存净差额正确）
                Paper = _editSourcePaper,
                Lines = Lines.Select(l => new SaleLineInput
                {
                    Cp = l.Cp,
                    Nno = l.Nno,
                    Qty = l.Qty,
                    Price = l.Price,
                    Remark = l.Memo,
                    Ty = l.Ty,   // 销售编辑窗可改车型（2026-10-30 修复：此前丢弃致落库仍为批次旧值）
                    // 调拨（Lf_.row511）：明细行即所选批次，指定批次单批出库不拆批；销售走自动凑批
                    Kcid = DocType == "调拨" ? l.Kcid : null,
                }).ToList(),
            };
            var result = await Db.Sales.CreateAsync(command, AppSession.Operator, ct);
            LastPaper = result.Paper;
            var wasEdit = !string.IsNullOrEmpty(_editSourcePaper);
            _editSourcePaper = null;
            Message = wasEdit
                ? $"改单完成：{result.Paper} 已更新（{result.LineCount} 行，合计 {result.TotalAmount:N2} 元）"
                : $"保存成功，单号 {result.Paper}（{result.LineCount} 行，合计 {result.TotalAmount:N2} 元）";
            Lines.Clear();
            RecalcTotal();
            // 开单/改单已生成销售历史行：销售编辑窗历史会话缓存整体失效（2026-12-07 缓存方案配套）
            SaleLineEditDialog.ClearHistoryCache();
        }
        catch (AppException ex)
        {
            Message = ex.Message;
        }
        catch (Exception ex)
        {
            Message = "保存失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>确认单据（保存 + row298 FRMOK）：未保存先自动保存取号，再弹整单确认窗采集支付/优惠等，报价跳过应收检查。</summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ConfirmDocAsync(CancellationToken ct)
    {
        var amountBefore = TotalAmount;          // 保存会清空明细，先取优惠前合计
        if (string.IsNullOrEmpty(LastPaper))
        {
            await SaveAsync(ct);
            if (string.IsNullOrEmpty(LastPaper)) return;   // 保存失败（Message 已提示）
        }
        // 出库日期/重开确认合计从单据汇总回读（2026-10-30 修复：改单保留原单日期，确认弹窗不再固定显示当天）
        DateTime? dialogOutdate = DateTime.Today;
        if (!string.IsNullOrEmpty(LastPaper))
        {
            try
            {
                var doc = await Db.DocQuery.GetOutDocSummaryAsync(LastPaper.Trim(), DocType, Dept, ct);
                dialogOutdate = doc.Outdate;
                if (amountBefore == 0) amountBefore = doc.TotalDiscounted;
            }
            catch { /* 回读失败保持现值 */ }
        }
        var dialog = new Views.ConfirmSaleDialog(LastPaper, DocType, Gno.Trim(), Gname.Trim(), amountBefore, Remark.Trim(),
            dialogOutdate);
        if (dialog.ShowDialog() != true) return;
        var printAfter = dialog.PrintAfterConfirm;

        IsBusy = true;
        Message = "";
        try
        {
            var cmd = dialog.Command;
            cmd.Dept = Dept;
            var result = await Db.Sales.ConfirmAsync(cmd, AppSession.Operator, ct);
            // 确认成功：清空开单面板。打印勾选（2026-11-01 需求）→ 留在开单模式并自动弹出打印预览窗
            //（原静默打印取消），用户在预览窗选打印机手动点「打印」，发送成功后预览窗自动关闭；
            // 未勾选 → 通知宿主切到查询模式（旧系统确认后回到单据浏览语义）。
            SkipQuerySwitchAfterConfirm = printAfter;
            ClearBill();
            if (printAfter)
            {
                var status = $"已确认 {result.Paper}（结帐日期 {result.Jzdate:yyyy-MM-dd}）";
                try
                {
                    // 打印预览（勾选立即打印=自动弹预览，不静默打印；closeAfterPrint=预览窗内点「打印」成功后自动关闭）
                    await Printing.PrintService.PreviewSaleAsync(result.Paper, DocType, ct, closeAfterPrint: true);
                    status += "，已打开打印预览";
                }
                catch (Exception pex)
                {
                    status += $"，打印预览失败：{pex.Message}";
                }
                Message = status;
            }
            else
            {
                Message = $"已确认 {result.Paper}（结帐日期 {result.Jzdate:yyyy-MM-dd}）";
            }
            ConfirmSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (AppException ex) { Message = ex.Message; }
        catch (Exception ex) { Message = "确认失败：" + ex.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>整单确认成功事件（宿主 SaleControl 订阅：清屏后自动切查询模式）。</summary>
    public event EventHandler? ConfirmSucceeded;

    /// <summary>确认后是否跳过切查询模式（2026-10-30 需求：勾选"确认后立即打印"时留在开单模式，宿主读取后自行处理）。</summary>
    public bool SkipQuerySwitchAfterConfirm { get; private set; }

    /// <summary>销售转预售（row53 销售分支 M_PD=6：UPDATE 原单改 type/paper/ypaper/note/outdate 换预售号，库存零变动，需 C2 权限）。</summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ConvertSaleToPresaleAsync(CancellationToken ct)
    {
        var paper = PromptPaper("销售转预售", "输入要转为预售的销售单号：", LastPaper);
        if (string.IsNullOrEmpty(paper)) return;
        IsBusy = true;
        Message = "";
        try
        {
            var result = await Db.Sales.ConvertSaleToPresaleAsync(paper, Dept, AppSession.Operator, ct);
            LastPaper = result.NewPaper;
            Message = $"已生成预售单 {result.NewPaper}（{result.LineCount} 行），原销售单 {result.OldPaper} 已转换";
        }
        catch (AppException ex) { Message = ex.Message; }
        catch (Exception ex) { Message = "转单失败：" + ex.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>预售转销售（row53 预售分支：UPDATE 原单改 5 列 + 换销售号，note='预售转销售'+日期，需 CA 权限）。</summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ConvertPresaleToSaleAsync(CancellationToken ct)
    {
        var paper = PromptPaper("预售转销售", "输入要转为销售的预售单号：", LastPaper);
        if (string.IsNullOrEmpty(paper)) return;
        IsBusy = true;
        Message = "";
        try
        {
            var result = await Db.Sales.ConvertPresaleToSaleAsync(paper, Dept, AppSession.Operator, ct);
            LastPaper = result.NewPaper;
            Message = $"已生成销售单 {result.NewPaper}（{result.LineCount} 行），原预售单 {result.OldPaper} 已转换";
        }
        catch (AppException ex) { Message = ex.Message; }
        catch (Exception ex) { Message = "转单失败：" + ex.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>销售单转报价（row53 销售分支）：本页输入原销售单号，生成新报价单并删除原销售单。</summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ConvertToQuoteAsync(CancellationToken ct)
    {
        var paper = PromptPaper("销售转报价", "输入要转为报价的销售单号：", LastPaper);
        if (string.IsNullOrEmpty(paper)) return;
        IsBusy = true;
        Message = "";
        try
        {
            var result = await Db.Sales.ConvertSaleToQuoteAsync(paper, Dept, AppSession.Operator, ct);
            LastPaper = result.NewPaper;
            Message = $"已生成报价单 {result.NewPaper}（{result.LineCount} 行），原销售单 {result.OldPaper} 已删除";
        }
        catch (AppException ex) { Message = ex.Message; }
        catch (Exception ex) { Message = "转单失败：" + ex.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// 查询模式「修改」：回读选中单据的单头+明细填充开单面板（旧 fr_sesa 修改入口语义）。
    /// 明细行单价取实收价 oprct，库存/零售价回读批次补齐；编辑保存将生成新单（旧系统改单=删旧开新）。
    /// </summary>
    public async System.Threading.Tasks.Task LoadForEditAsync(string paper, string type, string dpm, CancellationToken ct = default)
    {
        try
        {
            var doc = await Db.DocQuery.GetOutDocSummaryAsync(paper.Trim(), type.Trim(), dpm.Trim(), ct);
            var lines = await Db.DocQuery.GetOutDocLinesAsync(paper.Trim(), type.Trim(), dpm.Trim(), ct);

            ClearBill();
            Message = "";
            Gno = doc.Gno;
            Gname = doc.Gname;
            Remark = doc.Remark;
            _editSourcePaper = doc.Paper;   // 改单来源（保存成功后作废），不占 LastPaper——确认时须走保存生成新单

            // 改单可售上限/弹窗库存显示需要当前实际库存（2026-10-30 修复）：回读行无批次快照，按批次批量点查
            var kcids = lines.Select(l => l.Kcid).Where(id => id > 0).Distinct().ToList();
            var stockMap = kcids.Count > 0
                ? await Db.Parts.GetStockByIdsAsync(kcids, Dept, ct)
                : new System.Collections.Generic.Dictionary<int, decimal>();

            foreach (var l in lines)
            {
                var row = new SaleLineRow
                {
                    Kcid = l.Kcid,
                    BatchStock = l.Kcid > 0 && stockMap.TryGetValue(l.Kcid, out var kc) ? kc : 0,
                    IsEditLoad = true,   // 改单回读行：编辑弹窗按改单上限（库存+原单数量）放行
                    Cp = l.Cp.Trim(),
                    Nno = l.Nno.Trim(),
                    Na1 = l.Na1.Trim(),
                    Unit = l.Unit.Trim(),
                    Posi = l.Posi.Trim(),
                    Price = l.Oprct,          // 实收价（旧系统改单按折后价带出）
                    Qty = l.Ckamount,
                    Memo = l.Remark.Trim(),
                    Ty = l.Ty.Trim(),         // 回读已保存车型，改单再保存不丢失（2026-10-30 修复）
                };
                row.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(SaleLineRow.Amount)) RecalcTotal(); };
                Lines.Add(row);
            }
            RecalcTotal();
            Message = $"已载入 {doc.Paper}（{Lines.Count} 行），修改后保存将生成新单";
        }
        catch (Exception ex)
        {
            Message = "载入单据失败：" + ex.Message;
        }
    }

    /// <summary>库存分货（fr_kcfh row23）：仅调拨页（用户决策：分货并入调拨管理页按钮打开对话框）。</summary>
    [RelayCommand]
    private void OpenDistribute()
    {
        var owner = System.Windows.Application.Current?.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w.IsActive);
        var dlg = new Views.StockDistributeDialog { Owner = owner };
        dlg.ShowDialog();
        if (dlg.DataContext is StockDistributeDialogViewModel vm && vm.Result is { LineCount: > 0 } r)
            Message = $"分货完成，生成调拨单 {r.FirstPaper} 至 {r.LastPaper}，共 {r.LineCount} 行";
    }

    /// <summary>F9：清空销售开单所有输入内容和已添加的明细。</summary>
    public void ClearBill()
    {
        Gno = "";
        Gname = "";
        Remark = "";
        LastPaper = "";
        _editSourcePaper = null;
        PartCp = "";
        PartNa1 = "";
        PartTy = "";
        PartNote = "";
        Lines.Clear();
        CustomerSuggestions.Clear();
        RecalcTotal();
        Message = "已清空开单内容 (F9)";
    }

    /// <summary>单行文本输入小窗（SupplierPriceViewModel.ShowInputBox 同构）；取消返回 null。</summary>
    private static string? PromptPaper(string title, string label, string value)
    {
        var box = new System.Windows.Controls.TextBox { Text = value, Width = 220, Margin = new System.Windows.Thickness(0, 4, 0, 0) };
        var win = new System.Windows.Window
        {
            Title = title, Width = 380, SizeToContent = System.Windows.SizeToContent.Height,
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner,
            ResizeMode = System.Windows.ResizeMode.NoResize, ShowInTaskbar = false,
        };
        string? result = null;
        var ok = new System.Windows.Controls.Button { Content = "确定", IsDefault = true, Padding = new System.Windows.Thickness(22, 4, 22, 4) };
        if (System.Windows.Application.Current.TryFindResource("PrimaryButtonStyle") is System.Windows.Style s) ok.Style = s;
        ok.Click += (_, _) => { result = box.Text.Trim(); win.DialogResult = true; };
        var cancel = new System.Windows.Controls.Button { Content = "取消", IsCancel = true, Padding = new System.Windows.Thickness(22, 4, 22, 4), Margin = new System.Windows.Thickness(10, 0, 0, 0) };
        var body = new System.Windows.Controls.StackPanel { Margin = new System.Windows.Thickness(16) };
        body.Children.Add(new System.Windows.Controls.TextBlock { Text = label });
        body.Children.Add(box);
        var btns = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new System.Windows.Thickness(0, 12, 0, 0) };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        body.Children.Add(btns);
        win.Content = body;
        win.Owner = System.Windows.Application.Current?.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w.IsActive);
        return win.ShowDialog() == true && result?.Length > 0 ? result : null;
    }

    public void Dispose()
    {
        _debounce.Stop();
    }
}
