using Dapper;
using Microsoft.Data.SqlClient;
using QPGL.Domain.Common;
using QPGL.Domain.Parts;
using QPGL.Infrastructure.Db;
using QPGL.Infrastructure.Parts;
using Xunit;

namespace QPGL.Tests.Replay;

/// <summary>
/// 重复配件合并（属性定义 A8DUP，2026-11-29 需求）：
/// ① 同价异常重复合并（库存求和、进价不漂移、tbsada.kcid 改指向）；
/// ② 不同进价组合并（进价按库存加权 ROUND 2 位，旧算法 MAX(kc,0) 保护）；
/// ③ 未确认盘点行(tbistopd zt&lt;&gt;'1')改指向，已确认行保留历史；
/// ④ 判重口径：不同 posi 不成组；
/// ⑤ 过期快照防御：入参行已被外部删除 → 整体回滚无部分合并。
/// </summary>
[Collection("ReplaySerial")]
public class DuplicatePartMergeTests
{
    private sealed class StaticCs(string cs) : IConnectionStringProvider
    {
        public string ConnectionString { get; } = cs;
    }

    private const string Cp = "R29BRAND";
    private const string Nno = "RN29A";
    private const string Depot = "01";
    private const string Posi = "A1";
    private const string Dept = ReplayConfig.Dept;

    private static DuplicatePartRepository CreateRepo() =>
        new(new SqlConnectionFactory(new StaticCs(ReplayConfig.ConnectionString)));

    /// <summary>种子：清同配件残留后插入两批次（kc/iprc/xno 可配）。</summary>
    private static (int id1, int id2) SeedBatches(SqlConnection conn, decimal kc1, decimal iprc1, int xno1,
        decimal kc2, decimal iprc2, int xno2, string posi2 = Posi, decimal iprj = 100m)
    {
        conn.Execute(
            "DELETE FROM tbisto WHERE rtrim(cp) = @cp AND rtrim(nno) = @nno AND dpm = @dpm",
            new { cp = Cp, nno = Nno, dpm = Dept });
        conn.Execute(
            "DELETE FROM tbsada WHERE rtrim(cp) = @cp AND rtrim(nno) = @nno AND dpm = @dpm AND type = N'销售'",
            new { cp = Cp, nno = Nno, dpm = Dept });
        conn.Execute(
            "DELETE FROM tbistopd WHERE rtrim(cp) = @cp AND rtrim(nno) = @nno AND dpm = @dpm",
            new { cp = Cp, nno = Nno, dpm = Dept });

        var ids = new List<int>();
        var idx = 0;
        foreach (var (kc, iprc, xno) in new[] { (kc1, iprc1, xno1), (kc2, iprc2, xno2) })
        {
            conn.Execute(
                """
                INSERT INTO tbisto (cp, nno, na1, ty, unit, kcamount, iprc, iprj, oprc, oprb, posi, depotno, dpm, cxnno, kcbhdate, xno, tno)
                VALUES (@cp, @nno, N'回放配件R29', N'回放类型', N'个', @kc, @iprc, @iprj, 90, 85, @posi, @depot, @dpm, N'', @kcbh, @xno, @xno)
                """,
                new { cp = Cp, nno = Nno, kc, iprc, iprj, posi = idx == 0 ? Posi : posi2, depot = Depot, dpm = Dept, kcbh = xno > 0 ? DateTime.Today : new DateTime(1900, 1, 1), xno });
            idx++;
        }

        ids.AddRange(conn.Query<int>(
            "SELECT id FROM tbisto WHERE rtrim(cp) = @cp AND rtrim(nno) = @nno AND dpm = @dpm ORDER BY id",
            new { cp = Cp, nno = Nno, dpm = Dept }));
        return (ids[0], ids[1]);
    }

    /// <summary>种子：tbsada 引用行（kcid 指向指定批次）。</summary>
    private static void SeedSaleRef(SqlConnection conn, int kcid, decimal ck = 1m)
    {
        conn.Execute(
            """
            INSERT INTO tbsada
                (cp, nno, na1, ty, unit, type, posi, ckamount, oprc, oprct, iprj, iprc,
                 paper, gno, gname, per, pnno, pna1, pty, pfa, kcamount, outdate, dpm, depotno, kcid, dc, dscp)
            VALUES (@cp, @nno, N'回放配件R29', N'回放类型', N'个', N'销售', @posi, @ck, 90, 90, 100, 79,
                    N'XS29000001', N'KH0001', N'回放客户R29', N'REPLAY',
                    @nno, N'回放配件R29', N'回放类型', N'', @kc0, @today, @dpm, @depot, @kcid, N'', @cp)
            """,
            new { cp = Cp, nno = Nno, posi = Posi, ck, kc0 = 6m, today = DateTime.Today, dpm = Dept, depot = Depot, kcid });
    }

    /// <summary>种子：盘点行（tbistopd，zt='1' 已确认 / 其他未确认）。</summary>
    private static void SeedStocktakeRow(SqlConnection conn, int kcid, string zt, decimal kc)
    {
        conn.Execute(
            """
            INSERT INTO tbistopd
                (cp, dpm, nno, cxnno, na1, ty, fa, unit, iprj, kcamount, iprc, posi, oprc,
                 npd, nyk, dc, depotno, kcid, pdpaper, per, pd_date, mark, pdposi, zt)
            VALUES (@cp, @dpm, @nno, N'', N'回放配件R29', N'回放类型', N'', N'个', 100, @kc, 79, @posi, 90,
                    @kc, 0, N'', @depot, @kcid, N'PD29000001', N'REPLAY', @today, 0, @posi, @zt)
            """,
            new { cp = Cp, nno = Nno, kc, posi = Posi, dpm = Dept, depot = Depot, kcid, zt, today = DateTime.Today });
    }

    private static (int cnt, decimal kc) BatchState(SqlConnection conn, int id) => conn
        .QuerySingle<(int cnt, decimal kc)>("SELECT COUNT(1) cnt, MAX(kcamount) kc FROM tbisto WHERE id = @id", new { id });

    /// <summary>① 同价异常重复：79/6(有流水) + 79/1(零值行，被销售单引用) → 合并后 1 行 kc=7 iprc=79，引用改指向。</summary>
    [Fact]
    public void Merge_SamePriceZeroRow_RetargetsRefs()
    {
        var repo = CreateRepo();
        ReplayEnv.EnsureSnapshot();
        ReplayEnv.ResetToSnapshot();
        int mainId, zeroId;
        using (var conn = ReplayEnv.Open())
        {
            conn.Open();
            // 零值行种 kc=2：SeedSaleRef 插入 tbsada(type='销售',ck=1) 会触发 sale_in 扣减 → 合并前实为 1
            (mainId, zeroId) = SeedBatches(conn, 6, 79m, 32061, 2, 79m, 0);
            SeedSaleRef(conn, zeroId);
        }

        var result = repo.MergeAsync(new MergeDuplicateCommand
        {
            Dept = Dept,
            Groups = [[mainId, zeroId]],
        }, ReplayConfig.Operator).GetAwaiter().GetResult();

        Assert.Equal(1, result.MergedGroups);
        Assert.Equal(1, result.DeletedRows);
        Assert.Equal(1, result.RetargetedRefs);
        using var check = ReplayEnv.Open();
        check.Open();
        var (cnt, kc) = BatchState(check, mainId);
        Assert.Equal(1, cnt);
        Assert.Equal(7m, kc);
        Assert.Equal(0, BatchState(check, zeroId).cnt);                                  // 冗余行已删
        Assert.Equal(79m, check.ExecuteScalar<decimal>("SELECT iprc FROM tbisto WHERE id = @id", new { id = mainId }));
        Assert.Equal(1, check.ExecuteScalar<int>("SELECT COUNT(1) FROM tbsada WHERE kcid = @id", new { id = mainId }));
        Assert.Equal(0, check.ExecuteScalar<int>("SELECT COUNT(1) FROM tbsada WHERE kcid = @id", new { id = zeroId }));
    }

    /// <summary>② 不同进价：170/6 + 200/1 → 合并后 iprc=ROUND((170*6+200*1)/7,2)=174.29。</summary>
    [Fact]
    public void Merge_PriceDiff_WeightsIprc()
    {
        var repo = CreateRepo();
        ReplayEnv.EnsureSnapshot();
        ReplayEnv.ResetToSnapshot();
        int id1, id2;
        using (var conn = ReplayEnv.Open())
        {
            conn.Open();
            (id1, id2) = SeedBatches(conn, 6, 170m, 21004, 1, 200m, 0);
        }

        repo.MergeAsync(new MergeDuplicateCommand
        {
            Dept = Dept,
            Groups = [[id1, id2]],
        }, ReplayConfig.Operator).GetAwaiter().GetResult();

        using var check = ReplayEnv.Open();
        check.Open();
        Assert.Equal(174.29m, check.ExecuteScalar<decimal>("SELECT iprc FROM tbisto WHERE id = @id", new { id = id1 }));
        Assert.Equal(7m, check.ExecuteScalar<decimal>("SELECT kcamount FROM tbisto WHERE id = @id", new { id = id1 }));
    }

    /// <summary>③ 盘点行：未确认(zt='0')改指向；已确认(zt='1')保留历史 id。</summary>
    [Fact]
    public void Merge_StocktakeRows_OnlyUnconfirmedRetargeted()
    {
        var repo = CreateRepo();
        ReplayEnv.EnsureSnapshot();
        ReplayEnv.ResetToSnapshot();
        int mainId, zeroId;
        using (var conn = ReplayEnv.Open())
        {
            conn.Open();
            (mainId, zeroId) = SeedBatches(conn, 6, 79m, 32061, 1, 79m, 0);
            SeedStocktakeRow(conn, mainId, "1", 6m);    // 已确认历史快照
            SeedStocktakeRow(conn, zeroId, "0", 1m);    // 未确认
        }

        repo.MergeAsync(new MergeDuplicateCommand
        {
            Dept = Dept,
            Groups = [[mainId, zeroId]],
        }, ReplayConfig.Operator).GetAwaiter().GetResult();

        using var check = ReplayEnv.Open();
        check.Open();
        Assert.Equal(1, check.ExecuteScalar<int>("SELECT COUNT(1) FROM tbistopd WHERE kcid = @id AND ISNULL(zt,'') <> '1'", new { id = mainId }));
        Assert.Equal(1, check.ExecuteScalar<int>("SELECT COUNT(1) FROM tbistopd WHERE kcid = @id AND ISNULL(zt,'') = '1'", new { id = mainId }));
        Assert.Equal(0, check.ExecuteScalar<int>("SELECT COUNT(1) FROM tbistopd WHERE kcid = @id", new { id = zeroId }));
    }

    /// <summary>④ 判重口径：不同 posi 分属不同批次身份 → 扫描不成组。</summary>
    [Fact]
    public void Scan_DifferentPosi_NotGrouped()
    {
        var repo = CreateRepo();
        ReplayEnv.EnsureSnapshot();
        ReplayEnv.ResetToSnapshot();
        using (var conn = ReplayEnv.Open())
        {
            conn.Open();
            SeedBatches(conn, 6, 79m, 32061, 1, 79m, 0, posi2: "A2");
        }

        var groups = repo.ScanAsync(Dept).GetAwaiter().GetResult();
        Assert.DoesNotContain(groups, g => g.Cp == Cp && g.Nno == Nno);
    }

    /// <summary>⑤ 过期快照：入参行已被外部删除 → NOT_DUPLICATE 抛出且整体回滚（保留行库存/引用原样）。</summary>
    [Fact]
    public void Merge_StaleSnapshot_RollsBackAtomically()
    {
        var repo = CreateRepo();
        ReplayEnv.EnsureSnapshot();
        ReplayEnv.ResetToSnapshot();
        int mainId, zeroId;
        using (var conn = ReplayEnv.Open())
        {
            conn.Open();
            (mainId, zeroId) = SeedBatches(conn, 6, 79m, 32061, 1, 79m, 0);
            SeedSaleRef(conn, zeroId);
            // 模拟并发：零值行被外部删除（入参过期）
            conn.Execute("DELETE FROM tbisto WHERE id = @id", new { id = zeroId });
        }

        var ex = Assert.ThrowsAny<AppException>(() => repo.MergeAsync(new MergeDuplicateCommand
        {
            Dept = Dept,
            Groups = [[mainId, zeroId]],
        }, ReplayConfig.Operator).GetAwaiter().GetResult());
        Assert.Equal("NOT_DUPLICATE", ex.Code);

        using var check = ReplayEnv.Open();
        check.Open();
        var (cnt, kc) = BatchState(check, mainId);                                       // 保留行未被合并污染
        Assert.Equal(1, cnt);
        Assert.Equal(6m, kc);
        Assert.Equal(1, check.ExecuteScalar<int>("SELECT COUNT(1) FROM tbsada WHERE kcid = @id", new { id = zeroId }));
    }
}
