using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using QPGL.Desktop.Converters;
using QPGL.Desktop.Services.PrintTemplates;
using QPGL.Domain.Printing;

namespace QPGL.Desktop.Printing;

/// <summary>
/// 票面模板渲染引擎（2026-12-19 打印模式设置需求）：
/// TicketTemplate(模板, px) + SalePrintDoc(数据) → FixedDocument。替换 SaleTicketDocument 内部实现，
/// 对外签名不变；默认模板逐值导出自现行硬编码布局，未配置机器渲染结果与现状完全一致。
///
/// 布局口径（与现行 flow 逐值对齐）：
/// · 表格上方字段=绝对坐标；SysBankInfo/SysDateInfo（pno='Y' 数据条件）整体隐藏时，
///   其下方字段（含明细表）上移 blockHeight=30（=行距14+行高14+块后间隙2，shown 136 / hidden 106 实测差）；
/// · 收货区外框由框内字段包围盒推导（left=minX−8 / right=maxX+W−8 / top=minY / bottom=maxY+21，
///   默认值 → 18,724,92,42 与现行 18/724 一致）；
/// · 表格下方字段（页脚/票尾/备注）随明细行数流动，Y=表格底部+OffsetFromTableBottom；
///   备注行 Y=票尾 Y+换行估算高+2（现行 EstimateWrappedHeight 同式）。
/// 双击临时改号：Nno/Na1 列按现行打 SaleNno:{seq}/SaleNa1:{seq} Tag。
/// </summary>
public static class TicketLayoutBuilder
{
    public static FixedDocument Build(TicketTemplate tpl, SalePrintDoc doc)
    {
        tpl.EnsureStandardKeys();
        var page = new FixedPage
        {
            Width = tpl.Page.WidthPx,
            Height = tpl.Page.HeightPx,
            Background = Brushes.White,
        };
        var family = new FontFamily(string.IsNullOrWhiteSpace(tpl.Page.FontFamily) ? "Microsoft YaHei" : tpl.Page.FontFamily);
        var table = tpl.Table!;

        // ── 条件字段显隐 + 块位移 ──
        var sysBank = tpl.Field(TicketTemplateKeys.SysBankInfo)!;
        var sysDate = tpl.Field(TicketTemplateKeys.SysDateInfo)!;
        bool sysVisible = sysBank.Visible && sysDate.Visible && doc.PrintCompanyBank;
        // 隐藏时下方字段上移量（现行 flow：shown tableTop=136 / hidden=106）
        double bankShift = sysVisible ? 0 : (sysDate.Y - sysBank.Y) + sysDate.FontSize + 3 + 2;

        // ── 表格上方字段（绝对坐标 + 块位移）──
        var boxFields = new List<TicketField>();
        foreach (var f in tpl.Fields)
        {
            if (!f.Visible) continue;
            // 表格下方字段（OffsetFromTableBottom≥0 的页脚/票尾行 + 动态定位的备注行）随表格底部流动，后置处理
            if (f.OffsetFromTableBottom >= 0) continue;
            if (f.Key == TicketTemplateKeys.Remark) continue;
            bool isSys = f.Key is TicketTemplateKeys.SysBankInfo or TicketTemplateKeys.SysDateInfo;
            if (isSys && !sysVisible) continue;
            var text = FieldText(f.Key, doc);
            if (f.Key is TicketTemplateKeys.BoxCustName or TicketTemplateKeys.BoxDate or TicketTemplateKeys.BoxPaper
                or TicketTemplateKeys.BoxCustAddr or TicketTemplateKeys.BoxCustTel or TicketTemplateKeys.BoxPrintTime)
                boxFields.Add(f);
            page.Children.Add(MakeText(text, f, family, f.Y - (f.Y > sysDate.Y ? bankShift : 0)));
        }

        // ── 收货区外框（由框内字段包围盒推导）──
        if (boxFields.Count > 0)
        {
            var left = boxFields.Min(f => f.X) - 8;
            var right = boxFields.Max(f => f.X + f.Width) - 8;
            var top = boxFields.Min(f => f.Y) - (boxFields.Any(f => f.Y > sysDate.Y) ? bankShift : 0);
            var bottom = boxFields.Max(f => f.Y) + 21 - (boxFields.Any(f => f.Y > sysDate.Y) ? bankShift : 0);
            page.Children.Add(new Rectangle
            {
                Width = right - left,
                Height = bottom - top,
                Stroke = Brushes.Black,
                StrokeThickness = 1,
            });
            FixedPage.SetLeft(page.Children[^1], left);
            FixedPage.SetTop(page.Children[^1], top);
        }

        // ── 明细表 ──
        var cols = table.Columns.Where(c => c.Visible).ToList();
        double tableTop = table.Y - (table.Y > sysDate.Y ? bankShift : 0);
        double cellLeft = table.X + 4;                       // 现行：外框 18、单元格起点 22
        double frameWidth = 4 + cols.Sum(c => c.Width) + 6;  // 现行：724 = 4+714+6
        double rowsStart;

        // 表头（行高同 RowHeight，底线 + 3px 与现行一致）
        double hx = cellLeft;
        for (var i = 0; i < cols.Count; i++)
        {
            var pad = cols[i].Align == "Left" ? 3 : 0;
            var fs = cols[i].HeaderFontSize > 0 ? cols[i].HeaderFontSize : table.HeaderFontSize;
            var tb = new TextBlock
            {
                Text = cols[i].Header,
                FontSize = fs,
                FontWeight = FontWeights.Normal,
                Foreground = Brushes.Black,
                FontFamily = family,
                Height = table.RowHeight,
                LineHeight = table.RowHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Width = cols[i].Width - pad,
                TextAlignment = ParseAlign(cols[i].Align),
            };
            FixedPage.SetTop(tb, tableTop);
            FixedPage.SetLeft(tb, hx + pad);
            page.Children.Add(tb);
            hx += cols[i].Width;
        }
        var headerLineY = tableTop + table.RowHeight;
        page.Children.Add(new Rectangle { Width = frameWidth - 10, Height = 0.8, Fill = Brushes.Black });
        FixedPage.SetLeft(page.Children[^1], cellLeft);
        FixedPage.SetTop(page.Children[^1], headerLineY);
        rowsStart = headerLineY + 3;

        // 明细行（Tag 打标记供预览双击临时改号，现行 SaleNno:/SaleNa1: 机制不变）
        var rowIndex = 0;
        foreach (var line in doc.Lines)
        {
            double lx = cellLeft;
            for (var i = 0; i < cols.Count; i++)
            {
                var pad = cols[i].Align == "Left" ? 3 : 0;
                var fs = cols[i].RowFontSize > 0 ? cols[i].RowFontSize : table.RowFontSize;
                var tb = new TextBlock
                {
                    Text = CellText(cols[i].Key, line),
                    FontSize = fs,
                    Foreground = Brushes.Black,
                    FontFamily = family,
                    Height = table.RowHeight,
                    LineHeight = table.RowHeight,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    Width = cols[i].Width - pad,
                    TextAlignment = ParseAlign(cols[i].Align),
                    FontWeight = FontWeights.Normal,
                };
                if (cols[i].Key == "Nno") tb.Tag = $"SaleNno:{line.Seq}";
                if (cols[i].Key == "Na1") tb.Tag = $"SaleNa1:{line.Seq}";
                FixedPage.SetTop(tb, rowsStart + rowIndex * table.RowHeight);
                FixedPage.SetLeft(tb, lx + pad);
                page.Children.Add(tb);
                lx += cols[i].Width;
            }
            page.Children.Add(new Rectangle { Width = frameWidth - 10, Height = 0.5, Fill = Brushes.Black });
            FixedPage.SetLeft(page.Children[^1], cellLeft);
            FixedPage.SetTop(page.Children[^1], rowsStart + (rowIndex + 1) * table.RowHeight);
            rowIndex++;
        }
        double tableBottom = rowsStart + doc.Lines.Count * table.RowHeight;

        // 表格外框 + 列间竖线
        page.Children.Add(new Rectangle
        {
            Width = frameWidth - 10,
            Height = tableBottom - tableTop,
            Stroke = Brushes.Black,
            StrokeThickness = 1,
        });
        FixedPage.SetLeft(page.Children[^1], table.X);
        FixedPage.SetTop(page.Children[^1], tableTop);
        double vx = cellLeft;
        for (var i = 0; i < cols.Count - 1; i++)
        {
            vx += cols[i].Width;
            page.Children.Add(new Rectangle { Width = 0.8, Height = tableBottom - tableTop, Fill = Brushes.Black });
            FixedPage.SetLeft(page.Children[^1], vx);
            FixedPage.SetTop(page.Children[^1], tableTop);
        }

        // ── 表格下方字段（随表格底部流动）──
        double docFooterY = 0, docFooterFs = 10, docFooterW = 720;
        string? docFooterText = null;
        foreach (var f in tpl.Fields)
        {
            if (!f.Visible) continue;
            if (f.OffsetFromTableBottom < 0 || f.Key is TicketTemplateKeys.Remark) continue;
            var y = tableBottom + f.OffsetFromTableBottom;
            var text = BelowText(f.Key, doc);
            if (f.Key == TicketTemplateKeys.DocFooter) { docFooterY = y; docFooterFs = f.FontSize; docFooterW = f.Width; docFooterText = text; }
            page.Children.Add(MakeText(text, f, family, y));
        }

        // 票尾备注：Y = 票尾底部 + 换行估算高 + 2（现行 EstimateWrappedHeight 同式）
        var remark = tpl.Field(TicketTemplateKeys.Remark);
        if (remark is { Visible: true })
        {
            var est = docFooterText is null ? 0 : EstimateWrappedHeight(docFooterText, docFooterFs, docFooterW);
            var y = docFooterY + est + 2;
            page.Children.Add(MakeText(BelowText(TicketTemplateKeys.Remark, doc), remark, family, y));
        }

        var fixedDoc = new FixedDocument();
        var pageContent = new PageContent { Child = page };
        fixedDoc.Pages.Add(pageContent);
        return fixedDoc;
    }

    /// <summary>设置页样例单据（公司信息取 tbsysset 实值，客户/明细为示例数据）</summary>
    internal static SalePrintDoc CreateSampleDoc(string companyName) => new()
    {
        CompanyName = companyName,
        Tel = "0350-8888888", Fax = "0350-8888889", Address = "忻州市建设北路 1 号",
        Bank = "工商银行忻州分行", Account = "0412-34567890", TaxNo = "91140900MA0XXXXX00",
        Paper = "XS123456", PaperSuffix = "123456",
        OutDate = DateTime.Today, PrintTime = DateTime.Now,
        CustomerName = "忻州示例汽修厂", CustomerAddress = "忻州市长征街 88 号", CustomerTel = "13900000000",
        PayMode = "挂帐", Operator = "管理员",
        Lines = new List<SalePrintLine>
        {
            new() { Seq = 1, Nno = "LYV-1001", Na1 = "机油滤芯", Ty = "CS75", Unit = "个", Qty = 2, Price = 35, Amount = 70, Posi = "A01" },
            new() { Seq = 2, Nno = "LYV-1002", Na1 = "前刹车片（示例配件名称较长用于检验列宽）", Ty = "H6", Unit = "套", Qty = 4, Price = 180, Amount = 720, Posi = "B12" },
            new() { Seq = 3, Nno = "LYV-1003", Na1 = "火花塞", Ty = "K5", Unit = "只", Qty = 10, Price = 19, Amount = 190, Posi = "C03" },
        },
        TotalQty = 16, TotalAmount = 980, Discount = 0, FinalAmount = 980,
        AmountUpper = "玖佰捌拾元整",
        Footer = "退换货请在七日内凭本单办理；易损件安装后不在退换范围内。",
        Remark = "示例备注：到货请当面验货",
    };

    /// <summary>表格上方字段文字映射（设置页画布与打印引擎共用，保证所见即所得）</summary>
    internal static string FieldText(string key, SalePrintDoc doc) => key switch
    {
        TicketTemplateKeys.Title => doc.CompanyName + (doc.Discount < 0 || doc.Lines.Any(l => l.Qty < 0) ? "退货清单" : "销售清单"),
        TicketTemplateKeys.CompanyInfo => $"电话：{doc.Tel}  传真：{doc.Fax}  地址：{doc.Address}",
        TicketTemplateKeys.BankInfo => $"开户银行：{doc.Bank}    帐号：{doc.Account}",
        TicketTemplateKeys.SysBankInfo => $"开户银行：{doc.Bank}  帐号：{doc.Account}  税号：{doc.TaxNo}",
        TicketTemplateKeys.SysDateInfo => $"开票日期：{doc.OutDate:yyyy-MM-dd}  单号：{doc.Paper}",
        TicketTemplateKeys.BoxCustName => $"收货单位: {Trunc(doc.CustomerName, 18)}",
        TicketTemplateKeys.BoxDate => $"{(doc.Discount < 0 || doc.Lines.Any(l => l.Qty < 0) ? "退货" : "出库")}日期: {doc.OutDate:yyyy-MM-dd}",
        TicketTemplateKeys.BoxPaper => $"单号: {doc.PaperSuffix}",
        TicketTemplateKeys.BoxCustAddr => $"地    址: {Trunc(doc.CustomerAddress, 18)}",
        TicketTemplateKeys.BoxCustTel => $"电话: {doc.CustomerTel}",
        TicketTemplateKeys.BoxPrintTime => $"打印时间: {doc.PrintTime:yyyy-MM-dd HH:mm}",
        _ => "",
    };

    /// <summary>表格下方字段文字映射（同上共用）</summary>
    internal static string BelowText(string key, SalePrintDoc doc) => key switch
    {
        TicketTemplateKeys.FooterOperator => $"营业员: {doc.Operator}   【付款方式: {doc.PayMode}】【发货方式: 自提】",
        TicketTemplateKeys.FooterUpper => $"人民币大写: {doc.AmountUpper}",
        TicketTemplateKeys.FooterTotalQty => $"总数: {QtyTruncateConverter.Format(doc.TotalQty)}",
        TicketTemplateKeys.FooterAmount => $"合 计: ¥ {doc.FinalAmount:N2}",
        TicketTemplateKeys.DocFooter => doc.Footer,
        TicketTemplateKeys.Remark => $"备注：{doc.Remark}",
        _ => "",
    };

    /// <summary>明细列单元格文字（同上共用）</summary>
    internal static string CellText(string key, SalePrintLine line) => key switch
    {
        "Seq" => line.Seq.ToString(),
        "Nno" => Trunc(line.Nno, 15),
        "Na1" => Trunc(line.Na1, 17),
        "Ty" => Trunc(line.Ty, 11),
        "Qty" => QtyTruncateConverter.Format(line.Qty) + line.Unit,
        "Price" => line.Price.ToString("N2"),
        "Amount" => line.Amount.ToString("N2"),
        "Posi" => line.Posi,
        _ => "",
    };

    private static TextBlock MakeText(string text, TicketField f, FontFamily family, double y)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = f.FontSize,
            FontWeight = f.Bold ? FontWeights.Bold : FontWeights.Normal,
            Foreground = ParseBrush(f.Color),
            FontFamily = family,
            Width = f.Width,
            TextAlignment = ParseAlign(f.Align),
            TextWrapping = f.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };
        FixedPage.SetTop(tb, y);
        FixedPage.SetLeft(tb, f.X);
        return tb;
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

    /// <summary>换行高度估算（现行 SaleTicketDocument.EstimateWrappedHeight 同式：720 宽文本按有效宽 700 逐字估）</summary>
    private static double EstimateWrappedHeight(string text, double size, double width)
    {
        var charsPerLine = (int)((width - 20) / size);
        var lines = Math.Max(1, (int)Math.Ceiling(text.Length / (double)charsPerLine));
        return lines * (size + 2);
    }

    private static string Trunc(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
