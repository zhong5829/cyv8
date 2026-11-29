using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QPGL.Desktop.Services;
using QPGL.Domain.Common;
using QPGL.Domain.Parts;

namespace QPGL.Desktop.ViewModels;

/// <summary>重复配件组行（上表；包裹领域模型 + 勾选状态）。</summary>
public partial class DuplicateGroupRow : ObservableObject
{
    public DuplicateGroup Model { get; }
    public string Cp => Model.Cp;
    public string Nno => Model.Nno;
    public string Na1 => Model.Na1;
    public string Ty => Model.Ty;
    public string Posi => Model.Posi;
    public string Depotno => Model.Depotno;
    public int BatchCount => Model.BatchCount;
    public decimal StockSum => Model.StockSum;
    public int KeeperId => Model.KeeperId;
    public int TotalRefs => Model.TotalRefs;

    /// <summary>成因提示（方案三类口径）：同价异常重复（红）/ 进价不同·合法分批加权（橙）/ 历史遗留零值（黄）。</summary>
    public string TagText => Model.SamePrice ? "同价异常重复"
        : Model.PriceDiff ? "进价不同·合并后加权"
        : Model.ZeroRow ? "历史遗留零值批次" : "";

    public string TagKind => Model.SamePrice ? "Same" : Model.PriceDiff ? "Price" : Model.ZeroRow ? "Zero" : "";

    [ObservableProperty] private bool _isSelected = true;   // 用户拍板：默认全选

    public DuplicateGroupRow(DuplicateGroup model) => Model = model;
}

/// <summary>
/// 重复配件合并（属性定义 A8DUP，2026-11-29 需求）：一键扫描业务键重复批次组 →
/// 勾选（默认全选）→ 一键合并（库存求和、进价按库存加权、tbsada/tbistopd 引用改指向）。
/// 合并为单事务原子操作，任一组校验失败整体回滚（仓储断言 CONTRACT_VIOLATION）。
/// </summary>
public partial class DuplicatePartMergeViewModel : ObservableObject
{
    public ObservableCollection<DuplicateGroupRow> Groups { get; } = [];
    public ObservableCollection<DuplicateBatchRow> DetailRows { get; } = [];   // 选中组的批次明细（下表）

    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private DuplicateGroupRow? _selectedGroup;

    public DuplicatePartMergeViewModel()
    {
        // 选中组变化 → 刷新下表明细
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SelectedGroup)) LoadDetails();
        };
    }

    /// <summary>一键扫描（当前登录部门，排除急件行）。</summary>
    [RelayCommand]
    public async Task ScanAsync(CancellationToken ct = default)
    {
        try
        {
            IsBusy = true;
            var groups = await Db.DuplicateParts.ScanAsync(AppSession.DeptNo, ct);
            Groups.Clear();
            foreach (var g in groups) Groups.Add(new DuplicateGroupRow(g));
            SelectedGroup = Groups.FirstOrDefault();
            Message = groups.Count == 0
                ? "未发现重复配件。"
                : $"发现 {groups.Count} 组重复配件（默认全选），确认后点「一键合并」。";
        }
        catch (AppException ex) { Message = ex.Message; }
        catch (Exception ex) { Message = "扫描失败：" + ex.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void SelectAll() { foreach (var g in Groups) g.IsSelected = true; }

    [RelayCommand]
    private void SelectNone() { foreach (var g in Groups) g.IsSelected = false; }

    /// <summary>一键合并（执行前二次确认：组数/删行数/进价加权影响）。</summary>
    [RelayCommand]
    public async Task MergeAsync(CancellationToken ct = default)
    {
        var selected = Groups.Where(g => g.IsSelected).ToList();
        if (selected.Count == 0)
        {
            Message = "请先勾选要合并的重复配件组。";
            return;
        }

        var delRows = selected.Sum(g => g.BatchCount - 1);
        var priceDiff = selected.Count(g => g.Model.PriceDiff);
        var tip = $"将合并 {selected.Count} 组重复配件，删除 {delRows} 行冗余批次，改指向 {selected.Sum(g => g.TotalRefs)} 处单据引用。";
        if (priceDiff > 0)
            tip += $"\n其中 {priceDiff} 组进价不同，合并后主批次进价将按库存加权平均（影响成本口径）！";
        if (MessageBox.Show(tip + "\n\n确认执行合并？", "重复配件合并",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        try
        {
            IsBusy = true;
            var result = await Db.DuplicateParts.MergeAsync(new MergeDuplicateCommand
            {
                Dept = AppSession.DeptNo,
                Groups = selected.Select(g => (IReadOnlyList<int>)g.Model.Rows.Select(r => r.Id).ToList()).ToList(),
            }, AppSession.Operator, ct);
            Services.PartCacheService.Invalidate();   // tbisto 变更 → 配件选择缓存失效（照 B4 调价同款兜底）
            Message = $"合并完成：{result.MergedGroups} 组，删除 {result.DeletedRows} 行，改指向 {result.RetargetedRefs} 处引用。";
            await ScanAsync(ct);
        }
        catch (AppException ex) { Message = ex.Message; }
        catch (Exception ex) { Message = "合并失败：" + ex.Message; }
        finally { IsBusy = false; }
    }

    private void LoadDetails()
    {
        DetailRows.Clear();
        if (SelectedGroup is null) return;
        foreach (var r in SelectedGroup.Model.Rows) DetailRows.Add(r);
    }
}
