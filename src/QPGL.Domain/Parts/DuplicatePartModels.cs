namespace QPGL.Domain.Parts;

/// <summary>重复配件批次行（tbisto 明细投影，合并界面下表）。</summary>
public sealed class DuplicateBatchRow
{
    public int Id { get; init; }               // tbisto.id
    public decimal Kcamount { get; init; }     // 库存
    public decimal Iprc { get; init; }         // 进价
    public decimal Iprj { get; init; }         // 进价j（不含税）
    public decimal Oprc { get; init; }         // 零售价
    public decimal Oprb { get; init; }         // 批发价
    public int Xno { get; init; }              // 进货流水号（0=无流水，异常/遗留行特征）
    public int Tno { get; init; }
    public DateTime Kcbhdate { get; init; }    // 批次日期（1900-01-01=零值行特征）
    public string Note { get; init; } = "";
    public int RefCount { get; init; }         // tbsada.kcid 引用单据行数
    public bool IsKeeper { get; init; }        // 主批次建议（★保留行）
}

/// <summary>重复配件组（业务键一致的多行批次，合并界面上表一行）。</summary>
public sealed class DuplicateGroup
{
    public string Dpm { get; init; } = "";
    public string Cp { get; init; } = "";
    public string Nno { get; init; } = "";
    public string Na1 { get; init; } = "";
    public string Ty { get; init; } = "";
    public string Posi { get; init; } = "";
    public string Depotno { get; init; } = "";
    public int BatchCount { get; init; }       // 重复行数
    public decimal StockSum { get; init; }     // 库存合计
    public int KeeperId { get; init; }         // 主批次建议 id
    public bool PriceDiff { get; init; }       // 组内进价不一致（合并后加权平均）
    public bool ZeroRow { get; init; }         // 存在零值行（xno=0 且 kcbhdate=1900）
    public bool SamePrice { get; init; }       // 同价重复（同价分叉=异常重复）
    public int TotalRefs { get; init; }        // 组内 tbsada 引用总数
    public List<DuplicateBatchRow> Rows { get; init; } = [];
}

/// <summary>一键合并命令：选中组的全部批次 id（保留行由仓储按规则自动重算）。</summary>
public sealed class MergeDuplicateCommand
{
    public string Dept { get; set; } = "";
    /// <summary>每组一个批次 id 集合（组内全部行，含保留行）；跨组可一次提交，单事务原子。</summary>
    public required IReadOnlyList<IReadOnlyList<int>> Groups { get; set; }
}

/// <summary>合并结果。</summary>
public sealed class MergeDuplicateResult
{
    public int MergedGroups { get; init; }     // 成功组数
    public int DeletedRows { get; init; }      // 删除的冗余行数
    public int RetargetedRefs { get; init; }   // 改指向的 tbsada 引用行数
    public List<MergedGroupDetail> Details { get; init; } = [];
}

/// <summary>单组合并明细（日志/界面反馈）。</summary>
public sealed class MergedGroupDetail
{
    public string Cp { get; init; } = "";
    public string Nno { get; init; } = "";
    public int KeeperId { get; init; }
    public List<int> DeletedIds { get; init; } = [];
    public decimal StockBefore { get; init; }
    public decimal StockAfter { get; init; }
    public decimal IprcBefore { get; init; }   // keeper 合并前进价
    public decimal IprcAfter { get; init; }    // 合并后加权进价
}
