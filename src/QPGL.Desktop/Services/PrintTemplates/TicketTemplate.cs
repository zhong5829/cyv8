using System.Collections.Generic;
using System.Linq;

namespace QPGL.Desktop.Services.PrintTemplates;

/// <summary>票面区域字段（绝对坐标 px，96dpi；2026-12-19 打印模式设置需求）。
/// 坐标单位与现行 SaleTicketDocument 硬编码一致，默认模板逐值导出自现行布局。</summary>
public sealed class TicketField
{
    /// <summary>稳定 Key（渲染引擎按 Key 映射数据占位符，见 TicketTemplateKeys）</summary>
    public string Key { get; set; } = "";

    public double X { get; set; }
    public double Y { get; set; }

    /// <summary>文本框宽度（px，FixedPage 子元素无自动布局必须显式给宽）</summary>
    public double Width { get; set; } = 720;

    public double FontSize { get; set; } = 11;
    public bool Bold { get; set; }

    /// <summary>Left / Center / Right</summary>
    public string Align { get; set; } = "Left";

    /// <summary>显隐（渲染时与数据条件 PrintCompanyBank 再取 AND）</summary>
    public bool Visible { get; set; } = true;

    public string Color { get; set; } = "#000000";

    /// <summary>自动换行（票尾声明用）</summary>
    public bool Wrap { get; set; }

    /// <summary>距表格底部偏移（仅表格下方的字段用：页脚/票尾/备注随明细行数流动，不存绝对 Y）</summary>
    public double OffsetFromTableBottom { get; set; } = -1;

    public TicketField Clone() => (TicketField)MemberwiseClone();
}

/// <summary>明细表列（2026-12-19 需求）</summary>
public sealed class TicketColumn
{
    /// <summary>稳定 Key：Seq/Nno/Na1/Ty/Qty/Price/Amount/Posi</summary>
    public string Key { get; set; } = "";
    public string Header { get; set; } = "";
    public double Width { get; set; }

    /// <summary>Left / Center / Right</summary>
    public string Align { get; set; } = "Left";

    public bool Visible { get; set; } = true;

    /// <summary>表头字号（0=跟随容器 HeaderFontSize）</summary>
    public double HeaderFontSize { get; set; }

    /// <summary>明细行字号（0=跟随容器 RowFontSize）</summary>
    public double RowFontSize { get; set; }

    public TicketColumn Clone() => (TicketColumn)MemberwiseClone();
}

/// <summary>明细表容器（单个）：外框 X/Y + 行高/字号，外框宽 = 4 + Σ列宽 + 6（现行 18/724 同构）</summary>
public sealed class TicketTable
{
    /// <summary>外框左上角（现行 18,168）</summary>
    public double X { get; set; } = 18;
    public double Y { get; set; } = 168;

    public double HeaderFontSize { get; set; } = 14;
    public double RowFontSize { get; set; } = 14;

    /// <summary>行高（表头同高，现行 25）</summary>
    public double RowHeight { get; set; } = 25;

    public List<TicketColumn> Columns { get; set; } = new();

    public TicketTable Clone() => new()
    {
        X = X, Y = Y, HeaderFontSize = HeaderFontSize, RowFontSize = RowFontSize, RowHeight = RowHeight,
        Columns = Columns.Select(c => c.Clone()).ToList(),
    };
}

public sealed class TicketPage
{
    /// <summary>页宽高开放编辑（2026-12-19 用户确认；配合 FitToPrintableArea 缩放保护）</summary>
    public double WidthPx { get; set; } = 760;
    public double HeightPx { get; set; } = 640;
    public string FontFamily { get; set; } = "Microsoft YaHei";

    public TicketPage Clone() => (TicketPage)MemberwiseClone();
}

public sealed class TicketTemplate
{
    public int Version { get; set; } = 1;

    /// <summary>文档类型（一期仅 Sale=销售/退货清单共用，标题由数据决定）</summary>
    public string DocType { get; set; } = "Sale";

    public TicketPage Page { get; set; } = new();
    public List<TicketField> Fields { get; set; } = new();
    public TicketTable? Table { get; set; }

    public TicketTemplate Clone() => new()
    {
        Version = Version, DocType = DocType,
        Page = Page.Clone(),
        Fields = Fields.Select(f => f.Clone()).ToList(),
        Table = Table?.Clone(),
    };

    /// <summary>按键取字段（缺省返回 null）</summary>
    public TicketField? Field(string key) => Fields.FirstOrDefault(f => f.Key == key);

    /// <summary>补齐缺失的标准字段/列（旧版本 JSON 升级兼容：缺什么补默认值什么）</summary>
    public void EnsureStandardKeys()
    {
        foreach (var def in DefaultSaleTemplate().Fields)
            if (Field(def.Key) is null)
                Fields.Add(def.Clone());
        if (Table is null) { Table = DefaultSaleTemplate().Table!.Clone(); return; }
        var defCols = DefaultSaleTemplate().Table!.Columns;
        foreach (var defCol in defCols)
            if (Table.Columns.FirstOrDefault(c => c.Key == defCol.Key) is null)
                Table.Columns.Add(defCol.Clone());
    }

    /// <summary>
    /// 默认模板 = 现行 SaleTicketDocument 硬编码布局逐值导出（2026-12-19 审核：单默认模板 + 还原默认，
    /// 无副本管理）。值来源 SaleTicketDocument.cs L23-L134，保证未配置机器渲染结果与现状完全一致。
    /// </summary>
    public static TicketTemplate DefaultSaleTemplate()
    {
        // 明细表 8 列（现行 widths {34,130,175,120,60,60,75,60}）
        // 列字号：现行表头 i==2/4→16 其余14；行 i==4(Qty)→18 i==2(Na1)→16 其余14；0=跟随容器
        TicketColumn col(string key, string header, double w, string align, double hFs = 0, double rFs = 0) =>
            new() { Key = key, Header = header, Width = w, Align = align, HeaderFontSize = hFs, RowFontSize = rFs };

        TicketField f(string key, double x, double y, double w, double fs, string align, bool bold = false, bool wrap = false, double off = -1) =>
            new() { Key = key, X = x, Y = y, Width = w, FontSize = fs, Align = align, Bold = bold, Wrap = wrap, OffsetFromTableBottom = off };

        return new TicketTemplate
        {
            DocType = "Sale",
            Page = new TicketPage { WidthPx = 760, HeightPx = 640, FontFamily = "Microsoft YaHei" },
            Fields =
            {
                // ── 表格上方：绝对坐标（现行 flow 值）──
                f("Title",            20,   5, 720, 20, "Center", bold: true),
                f("CompanyInfo",      20,  32, 720, 11, "Center"),
                f("BankInfo",         20,  46, 720, 11, "Center"),
                // 系统信息区（pno='Y' 数据条件显示；隐藏时其下方字段整体上移一个块高）
                f("SysBankInfo",      20,  62, 720, 11, "Center"),
                f("SysDateInfo",      20,  76, 720, 11, "Center"),
                // 收货单位区（带框三列三行，外框 X=18 W=724，行高 21 由渲染器按现行固定值处理）
                f("BoxCustName",      26,  92, 260, 15, "Left"),
                f("BoxDate",         295,  92, 230, 15, "Left"),
                f("BoxPaper",        545,  92, 150, 15, "Left"),
                f("BoxCustAddr",      26, 113, 260, 15, "Left"),
                f("BoxCustTel",      295, 113, 230, 15, "Left"),
                f("BoxPrintTime",    545, 113, 205, 15, "Left"),
                // ── 表格下方：OffsetFromTableBottom（随明细行数流动）──
                f("FooterOperator",   26,  -1, 315, 13, "Left", off: 6),
                f("FooterUpper",     345,  -1, 210, 13, "Left", off: 6),
                f("FooterTotalQty",  560,  -1,  70, 13, "Left", off: 6),
                f("FooterAmount",    634,  -1, 105, 13, "Left", off: 6),
                f("DocFooter",        20,  -1, 720, 10, "Left", wrap: true, off: 26),
                // 备注行 Y 随票尾换行动态计算（OffsetFromTableBottom 仅作占位标记）
                f("Remark",           24,  -1, 700, 18, "Left", off: -2),
            },
            Table = new TicketTable
            {
                X = 18, Y = 136, RowHeight = 25, HeaderFontSize = 14, RowFontSize = 14,
                Columns =
                {
                    col("Seq",    "序号",     34,  "Left"),
                    col("Nno",    "零件编码", 130, "Left"),
                    col("Na1",    "零件名",   175, "Left",  hFs: 16, rFs: 16),
                    col("Ty",     "车型",     120, "Left"),
                    col("Qty",    "出库数",    60,  "Center", hFs: 16, rFs: 18),
                    col("Price",  "售价",      60,  "Center"),
                    col("Amount", "金额",      75,  "Center"),
                    col("Posi",   "仓位",      60,  "Center"),
                },
            },
        };
    }
}

/// <summary>标准字段 Key 常量（渲染器数据映射用）</summary>
public static class TicketTemplateKeys
{
    public const string Title = "Title";
    public const string CompanyInfo = "CompanyInfo";
    public const string BankInfo = "BankInfo";
    public const string SysBankInfo = "SysBankInfo";
    public const string SysDateInfo = "SysDateInfo";
    public const string BoxCustName = "BoxCustName";
    public const string BoxDate = "BoxDate";
    public const string BoxPaper = "BoxPaper";
    public const string BoxCustAddr = "BoxCustAddr";
    public const string BoxCustTel = "BoxCustTel";
    public const string BoxPrintTime = "BoxPrintTime";
    public const string FooterOperator = "FooterOperator";
    public const string FooterUpper = "FooterUpper";
    public const string FooterTotalQty = "FooterTotalQty";
    public const string FooterAmount = "FooterAmount";
    public const string DocFooter = "DocFooter";
    public const string Remark = "Remark";
}
