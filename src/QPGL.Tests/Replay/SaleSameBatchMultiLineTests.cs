using Dapper;
using Microsoft.Data.SqlClient;
using QPGL.Domain.Common;
using QPGL.Domain.Sales;
using QPGL.Infrastructure.Db;
using QPGL.Infrastructure.DocNo;
using QPGL.Infrastructure.Sales;
using Xunit;

namespace QPGL.Tests.Replay;

/// <summary>
/// 生产缺陷回归（2026-11-29，生产库 XS26 报错）：
///   库存断言失败：tbisto.id=9694 期望 3.00 实际 4.00（触发器语义异常，已回滚）。
/// 根因：同一配件在同一张销售单开两行（生产单据「前下控制臂右」两行各 1 个），
/// 第二行重查批次时读到本单已扣减后的库存，CreateAsync 快照聚合用 Math.Min 污染了
/// 事务前基准 → 断言期望值比实际少一次扣减 → 误报 CONTRACT_VIOLATION 回滚。
/// 语义：事务前快照 = 本事务首次读取值（事务内无其他写者，sale_in 只减不增），
/// 后续同批次重读必须丢弃。修复后期望 = 实际 = 首读库存 - Σckamount。
/// </summary>
[Collection("ReplaySerial")]
public class SaleSameBatchMultiLineTests
{
    private sealed class StaticCs(string cs) : IConnectionStringProvider
    {
        public string ConnectionString { get; } = cs;
    }

    private const string Cp = "R28BRAND";
    private const string Nno = "RN28A";
    private const string Dept = ReplayConfig.Dept;

    private static SaleRepository CreateRepo() => new(
        new SqlConnectionFactory(new StaticCs(ReplayConfig.ConnectionString)),
        new DocNoService(new SqlConnectionFactory(new StaticCs(ReplayConfig.ConnectionString))));

    /// <summary>种子：单批次库存 kc（A1 仓），先清同配件残留。</summary>
    private static int Seed(SqlConnection conn, decimal kc)
    {
        conn.Execute(
            "DELETE FROM tbisto WHERE rtrim(cp) = @cp AND rtrim(nno) = @nno AND dpm = @dpm",
            new { cp = Cp, nno = Nno, dpm = Dept });
        conn.Execute(
            """
            INSERT INTO tbisto (cp, nno, na1, ty, unit, kcamount, iprc, iprj, oprc, oprb, posi, depotno, dpm, cxnno, kcbhdate)
            VALUES (@cp, @nno, N'回放配件R28', N'回放类型', N'个', @kc, 9, 9, 9, 9, N'A1', N'01', @dpm, N'', @today)
            """,
            new { cp = Cp, nno = Nno, kc, dpm = Dept, today = DateTime.Today });
        return conn.ExecuteScalar<int>(
            "SELECT id FROM tbisto WHERE rtrim(cp) = @cp AND rtrim(nno) = @nno AND dpm = @dpm",
            new { cp = Cp, nno = Nno, dpm = Dept });
    }

    private static decimal StockOf(SqlConnection conn, int kcid) => conn.ExecuteScalar<decimal>(
        "SELECT kcamount FROM tbisto WHERE id = @kcid", new { kcid });

    /// <summary>复现生产报错场景：库存 6，同一配件开两行各 1 个（对应截图 OPT C-XC78R）。
    /// 修复前：断言期望 3.00 实际 4.00 → CONTRACT_VIOLATION 误报回滚；修复后：开单成功、库存 6-2=4。</summary>
    [Fact]
    public void Create_SameBatchTwoLines_StockDeductedOncePerLine()
    {
        var repo = CreateRepo();
        ReplayEnv.EnsureSnapshot();
        ReplayEnv.ResetToSnapshot();
        int kcid;
        using (var conn = ReplayEnv.Open())
        {
            conn.Open();
            kcid = Seed(conn, 6);   // 与生产一致：批次库存 6
        }

        var result = repo.CreateAsync(new CreateSaleCommand
        {
            Dept = Dept,
            Gno = ReplayConfig.Gno,
            Gname = ReplayConfig.Gname,
            DocType = "销售",
            Lines =
            [
                new SaleLineInput { Cp = Cp, Nno = Nno, Qty = 1 },
                new SaleLineInput { Cp = Cp, Nno = Nno, Qty = 1 },
            ],
        }, ReplayConfig.Operator).GetAwaiter().GetResult();

        Assert.Equal(2, result.LineCount);
        Assert.All(result.Lines, l => Assert.Equal(kcid, l.Kcid));   // 两行都落在同一批次
        using var check = ReplayEnv.Open();
        check.Open();
        Assert.Equal(4m, StockOf(check, kcid));                       // 6 - 1 - 1 = 4（生产报错时实际值）
    }

    /// <summary>同一批次三行各 2 个（库存 6 恰好扣完）：修复后应成功且库存归 0。</summary>
    [Fact]
    public void Create_SameBatchThreeLines_ExactStock()
    {
        var repo = CreateRepo();
        ReplayEnv.EnsureSnapshot();
        ReplayEnv.ResetToSnapshot();
        int kcid;
        using (var conn = ReplayEnv.Open())
        {
            conn.Open();
            kcid = Seed(conn, 6);
        }

        var result = repo.CreateAsync(new CreateSaleCommand
        {
            Dept = Dept,
            Gno = ReplayConfig.Gno,
            Gname = ReplayConfig.Gname,
            DocType = "销售",
            Lines =
            [
                new SaleLineInput { Cp = Cp, Nno = Nno, Qty = 2 },
                new SaleLineInput { Cp = Cp, Nno = Nno, Qty = 2 },
                new SaleLineInput { Cp = Cp, Nno = Nno, Qty = 2 },
            ],
        }, ReplayConfig.Operator).GetAwaiter().GetResult();

        Assert.Equal(3, result.LineCount);
        using var check = ReplayEnv.Open();
        check.Open();
        Assert.Equal(0m, StockOf(check, kcid));
    }
}
