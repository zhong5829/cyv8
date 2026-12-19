using System.Windows.Documents;
using QPGL.Desktop.Services.PrintTemplates;
using QPGL.Domain.Printing;

namespace QPGL.Desktop.Printing;

/// <summary>
/// 销货/退货清单票样（2026-12-19 起改为模板驱动）：布局由 TicketTemplate 定义
/// （默认模板逐值导出自原硬编码布局，本地 printtemplates.json，打印模式设置页可视化编辑），
/// 本类仅保留对外签名 Build(SalePrintDoc) 供 PrintService 三入口/E 组重打印零改动调用。
/// 原硬编码版式的完整字段清单与 flow 口径已迁移至 TicketTemplate.DefaultSaleTemplate 注释。
/// </summary>
public static class SaleTicketDocument
{
    public static FixedDocument Build(SalePrintDoc doc)
        => TicketLayoutBuilder.Build(PrintTemplateService.GetActive("Sale"), doc);
}
