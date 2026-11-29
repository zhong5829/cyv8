using Dapper;
using Microsoft.Data.SqlClient;
using QPGL.Domain.Common;
using QPGL.Domain.Parts;
using QPGL.Infrastructure.Db;

namespace QPGL.Infrastructure.Parts;

public interface IDuplicatePartRepository
{
    /// <summary>扫描重复配件组（业务键一致的多行批次；当前部门，排除急件行）。</summary>
    Task<IReadOnlyList<DuplicateGroup>> ScanAsync(string dept, CancellationToken ct = default);

    /// <summary>一键合并（单事务原子）：每组保留主批次（有流水→库存大→id小），库存求和、
    /// 进价按库存加权平均，tbsada.kcid / 未确认 tbistopd.kcid 改指向，冗余行删除。</summary>
    Task<MergeDuplicateResult> MergeAsync(MergeDuplicateCommand command, string per, CancellationToken ct = default);
}

/// <summary>
/// 重复配件批次合并仓储（2026-11-29 需求，属性定义 A8DUP 入口）。
/// 判重口径（批次身份键，RTRIM 比较）：dpm+cp+nno+na1+ty+fa+dc+unit+posi+depotno。
/// 成因三类（rscar 实测核实）：① 同价异常重复（退货重解析 bug 残留，进价一致却分叉）；
/// ② 历史迁移遗留（xno/tno/kcbhdate 零值行）；③ 不同进价合法分批（旧系统入库按进价匹配，
/// 进价不同必然新建一批——合并使进价按库存加权平均，对齐旧算法 MAX(kc,0) 保护，
/// 见 sale_del 触发器 (kcamount*iprc+jine)/(kcamount+amount)）。
/// tbisto.id 引用面（合并必须处理的全部）：
///   tbsada.kcid（销售/调拨/报价/预售/内耗明细）→ 改指向；
///   tbistopd.kcid（盘点行）→ 仅未确认(zt&lt;&gt;'1')行改指向，已确认行是历史快照；
///   tbistoch/tbistosm 按键值匹配无批次外键、tbistoed.ro/tbsada.ro 指向自表 → 均不动。
/// 主批次选择：xno&lt;&gt;0（有进货流水）优先 → kcamount 大优先 → id 小优先。
/// </summary>
public sealed class DuplicatePartRepository(SqlConnectionFactory factory) : IDuplicatePartRepository
{
    private const string BusinessKeyJoin = """
        RTRIM(b.dpm)=d.dpm AND RTRIM(b.cp)=d.cp AND RTRIM(b.nno)=d.nno AND RTRIM(b.na1)=d.na1
        AND RTRIM(b.ty)=d.ty AND RTRIM(b.fa)=d.fa AND RTRIM(b.dc)=d.dc AND RTRIM(b.unit)=d.unit
        AND RTRIM(b.posi)=d.posi AND RTRIM(b.depotno)=d.depotno
        """;

    private sealed class ScanRow
    {
        public int id { get; set; }
        public decimal kcamount { get; set; }
        public decimal iprc { get; set; }
        public decimal iprj { get; set; }
        public decimal oprc { get; set; }
        public decimal oprb { get; set; }
        public int xno { get; set; }
        public int tno { get; set; }
        public DateTime kcbhdate { get; set; }
        public string note { get; set; } = "";
        public int refcount { get; set; }
        public string cp { get; set; } = "";
        public string nno { get; set; } = "";
        public string na1 { get; set; } = "";
        public string ty { get; set; } = "";
        public string posi { get; set; } = "";
        public string depotno { get; set; } = "";
        public int cnt { get; set; }
    }

    public async Task<IReadOnlyList<DuplicateGroup>> ScanAsync(string dept, CancellationToken ct = default)
    {
        await using var conn = await factory.OpenAsync(ct);
        var rows = (await conn.QueryAsync<ScanRow>(new CommandDefinition(
            $"""
            WITH dup AS (
                SELECT RTRIM(dpm) dpm, RTRIM(cp) cp, RTRIM(nno) nno, RTRIM(na1) na1, RTRIM(ty) ty,
                       RTRIM(fa) fa, RTRIM(dc) dc, RTRIM(unit) unit, RTRIM(posi) posi, RTRIM(depotno) depotno,
                       COUNT(1) cnt
                FROM tbisto
                WHERE RTRIM(dpm) = @dpm AND RTRIM(cp) <> N'急件'
                GROUP BY RTRIM(dpm), RTRIM(cp), RTRIM(nno), RTRIM(na1), RTRIM(ty),
                         RTRIM(fa), RTRIM(dc), RTRIM(unit), RTRIM(posi), RTRIM(depotno)
                HAVING COUNT(1) >= 2
            )
            SELECT b.id, b.kcamount, b.iprc, b.iprj, b.oprc, b.oprb, b.xno, b.tno, b.kcbhdate,
                   RTRIM(b.note) note,
                   (SELECT COUNT(1) FROM tbsada WITH (NOLOCK) WHERE kcid = b.id) refcount,
                   d.cp, d.nno, d.na1, d.ty, d.posi, d.depotno, d.cnt
            FROM tbisto b
            JOIN dup d ON {BusinessKeyJoin}
            ORDER BY d.cp, d.nno, b.id
            """,
            new { dpm = Ansi(dept, 10) }, cancellationToken: ct))).AsList();

        var groups = new List<DuplicateGroup>();
        foreach (var g in rows.GroupBy(r => (r.cp, r.nno, r.na1, r.ty, r.posi, r.depotno)))
        {
            var items = g.AsList();
            // 主批次建议：有进货流水(xno≠0)优先 → 库存大 → id 小
            var keeper = items.OrderByDescending(i => i.xno != 0)
                .ThenByDescending(i => i.kcamount)
                .ThenBy(i => i.id)
                .First();
            var prices = items.Select(i => i.iprc).Distinct().ToList();
            groups.Add(new DuplicateGroup
            {
                Dpm = dept.Trim(),
                Cp = g.Key.cp,
                Nno = g.Key.nno,
                Na1 = g.Key.na1,
                Ty = g.Key.ty,
                Posi = g.Key.posi,
                Depotno = g.Key.depotno,
                BatchCount = items.Count,
                StockSum = items.Sum(i => i.kcamount),
                KeeperId = keeper.id,
                PriceDiff = prices.Count > 1,
                SamePrice = prices.Count == 1,
                ZeroRow = items.Any(i => i.xno == 0 && i.kcbhdate.Year <= 1900),
                TotalRefs = items.Sum(i => i.refcount),
                Rows = items.Select(i => new DuplicateBatchRow
                {
                    Id = i.id,
                    Kcamount = i.kcamount,
                    Iprc = i.iprc,
                    Iprj = i.iprj,
                    Oprc = i.oprc,
                    Oprb = i.oprb,
                    Xno = i.xno,
                    Tno = i.tno,
                    Kcbhdate = i.kcbhdate,
                    Note = i.note,
                    RefCount = i.refcount,
                    IsKeeper = i.id == keeper.id,
                }).ToList(),
            });
        }
        return groups;
    }

    private sealed class MergeRow
    {
        public int id { get; set; }
        public string dpm { get; set; } = "";
        public string cp { get; set; } = "";
        public string nno { get; set; } = "";
        public string na1 { get; set; } = "";
        public string ty { get; set; } = "";
        public string fa { get; set; } = "";
        public string dc { get; set; } = "";
        public string unit { get; set; } = "";
        public decimal kcamount { get; set; }
        public decimal iprc { get; set; }
        public decimal iprj { get; set; }
        public decimal oprc { get; set; }
        public decimal oprb { get; set; }
        public string posi { get; set; } = "";
        public DateTime kcbhdate { get; set; }
        public string note { get; set; } = "";
        public int xno { get; set; }
        public int tno { get; set; }
        public string cxnno { get; set; } = "";
        public string depotno { get; set; } = "";
    }

    public async Task<MergeDuplicateResult> MergeAsync(MergeDuplicateCommand command, string per, CancellationToken ct = default)
    {
        if (command.Groups.Count == 0)
            throw new AppException("NO_GROUPS", "请先勾选要合并的重复配件组", 422);

        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var details = new List<MergedGroupDetail>();
            var retargetedTotal = 0;
            foreach (var ids in command.Groups)
            {
                if (ids.Count < 2)
                    throw new AppException("GROUP_TOO_SMALL", "重复组至少需要 2 个批次行", 422);

                // 1) UPDLOCK 锁定入参行（并发防重），以首行业务键重取全组（容忍界面快照过期多带行）
                var locked = (await conn.QueryAsync<MergeRow>(new CommandDefinition(
                    """
                    SELECT id, RTRIM(dpm) dpm, RTRIM(cp) cp, RTRIM(nno) nno, RTRIM(na1) na1, RTRIM(ty) ty,
                           RTRIM(fa) fa, RTRIM(dc) dc, RTRIM(unit) unit, kcamount, iprc, iprj, oprc, oprb,
                           RTRIM(posi) posi, kcbhdate, RTRIM(note) note, xno, tno, RTRIM(cxnnO) cxnno, RTRIM(depotno) depotno
                    FROM tbisto WITH (UPDLOCK, ROWLOCK)
                    WHERE id IN @ids
                    """,
                    new { ids }, transaction: tx, cancellationToken: ct))).AsList();
                if (locked.Count == 0)
                    throw new AppException("BATCH_NOT_FOUND", $"批次行不存在或已被合并（id: {string.Join(",", ids)}），请重新扫描", 409);

                var first = locked[0];
                if (!string.Equals(first.dpm.Trim(), command.Dept.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new AppException("DEPT_MISMATCH", $"批次 {first.id} 不属于部门 {command.Dept}", 422);

                var group = (await conn.QueryAsync<MergeRow>(new CommandDefinition(
                    """
                    SELECT id, RTRIM(dpm) dpm, RTRIM(cp) cp, RTRIM(nno) nno, RTRIM(na1) na1, RTRIM(ty) ty,
                           RTRIM(fa) fa, RTRIM(dc) dc, RTRIM(unit) unit, kcamount, iprc, iprj, oprc, oprb,
                           RTRIM(posi) posi, kcbhdate, RTRIM(note) note, xno, tno, RTRIM(cxnnO) cxnno, RTRIM(depotno) depotno
                    FROM tbisto WITH (UPDLOCK, ROWLOCK)
                    WHERE RTRIM(dpm)=@dpm AND RTRIM(cp)=@cp AND RTRIM(nno)=@nno AND RTRIM(na1)=@na1
                      AND RTRIM(ty)=@ty AND RTRIM(fa)=@fa AND RTRIM(dc)=@dc AND RTRIM(unit)=@unit
                      AND RTRIM(posi)=@posi AND RTRIM(depotno)=@depotno
                    ORDER BY id
                    """,
                    new
                    {
                        dpm = first.dpm.Trim(), cp = first.cp.Trim(), nno = first.nno.Trim(),
                        na1 = first.na1.Trim(), ty = first.ty.Trim(), fa = first.fa.Trim(),
                        dc = first.dc.Trim(), unit = first.unit.Trim(), posi = first.posi.Trim(),
                        depotno = first.depotno.Trim(),
                    },
                    transaction: tx, cancellationToken: ct))).AsList();
                if (group.Count < 2)
                    throw new AppException("NOT_DUPLICATE", $"配件 {first.cp.Trim()}({first.nno.Trim()}) 当前无重复批次（可能已被合并），请重新扫描", 409);

                // 2) 主批次 + 合并值（有流水优先 → 库存大 → id 小）
                var keeper = group.OrderByDescending(r => r.xno != 0)
                    .ThenByDescending(r => r.kcamount)
                    .ThenBy(r => r.id)
                    .First();
                var keeperId = keeper.id;
                var dupIds = group.Select(r => r.id).Where(id => id != keeperId).ToList();
                var stockSum = group.Sum(r => r.kcamount);
                var iprcAfter = WeightedPrice(group.Select(r => (r.iprc, r.kcamount)), keeper.iprc);
                var iprjAfter = WeightedPrice(group.Select(r => (r.iprj, r.kcamount)), keeper.iprj);
                var kcbhAfter = group.Select(r => r.kcbhdate)
                    .Where(d => d.Year > 1900)
                    .OrderBy(d => d)
                    .DefaultIfEmpty(keeper.kcbhdate)
                    .First();

                // 3) 引用改指向：tbsada.kcid（全部类型）；tbistopd.kcid 仅未确认行（已确认=历史快照）
                var retargeted = await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE tbsada SET kcid = @keeperId WHERE kcid IN @dupIds",
                    new { keeperId, dupIds }, transaction: tx, cancellationToken: ct));
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE tbistopd SET kcid = @keeperId WHERE kcid IN @dupIds AND ISNULL(zt, '') <> '1'",
                    new { keeperId, dupIds }, transaction: tx, cancellationToken: ct));
                retargetedTotal += retargeted;

                // 4) 主批次落合并值，冗余行删除
                await conn.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE tbisto SET kcamount = @kc, iprc = @iprc, iprj = @iprj, kcbhdate = @kcbh
                    WHERE id = @keeperId
                    """,
                    new { kc = stockSum, iprc = iprcAfter, iprj = iprjAfter, kcbh = kcbhAfter, keeperId },
                    transaction: tx, cancellationToken: ct));
                await conn.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM tbisto WHERE id IN @dupIds",
                    new { dupIds }, transaction: tx, cancellationToken: ct));

                // 5) 断言（CONTRACT_VIOLATION 即回滚）：组内只剩 1 行且库存等于合并前合计
                var after = await conn.QuerySingleAsync<(int cnt, decimal kc)>(new CommandDefinition(
                    """
                    SELECT COUNT(1) cnt, MAX(kcamount) kc FROM tbisto
                    WHERE RTRIM(dpm)=@dpm AND RTRIM(cp)=@cp AND RTRIM(nno)=@nno AND RTRIM(na1)=@na1
                      AND RTRIM(ty)=@ty AND RTRIM(fa)=@fa AND RTRIM(dc)=@dc AND RTRIM(unit)=@unit
                      AND RTRIM(posi)=@posi AND RTRIM(depotno)=@depotno
                    """,
                    new
                    {
                        dpm = first.dpm.Trim(), cp = first.cp.Trim(), nno = first.nno.Trim(),
                        na1 = first.na1.Trim(), ty = first.ty.Trim(), fa = first.fa.Trim(),
                        dc = first.dc.Trim(), unit = first.unit.Trim(), posi = first.posi.Trim(),
                        depotno = first.depotno.Trim(),
                    },
                    transaction: tx, cancellationToken: ct));
                if (after.cnt != 1 || after.kc != stockSum)
                    throw new AppException("CONTRACT_VIOLATION",
                        $"合并断言失败：{first.cp.Trim()}({first.nno.Trim()}) 期望剩 1 行库存 {stockSum}，实际 {after.cnt} 行库存 {after.kc}（已回滚）",
                        500);

                details.Add(new MergedGroupDetail
                {
                    Cp = first.cp.Trim(),
                    Nno = first.nno.Trim(),
                    KeeperId = keeperId,
                    DeletedIds = dupIds,
                    StockBefore = stockSum,
                    StockAfter = after.kc,
                    IprcBefore = keeper.iprc,
                    IprcAfter = iprcAfter,
                });
            }

            await tx.CommitAsync(ct);
            return new MergeDuplicateResult
            {
                MergedGroups = details.Count,
                DeletedRows = details.Sum(d => d.DeletedIds.Count),
                RetargetedRefs = retargetedTotal,
                Details = details,
            };
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>进价按库存加权（旧算法 MAX(kc,0) 保护；权重合计为 0 时保持保留行原值）。</summary>
    private static decimal WeightedPrice(IEnumerable<(decimal price, decimal kc)> rows, decimal fallback)
    {
        var w = rows.Sum(r => Math.Max(r.kc, 0));
        return w == 0
            ? fallback
            : Math.Round(rows.Sum(r => Math.Max(r.price, 0) * Math.Max(r.kc, 0)) / w, 2);
    }

    private static DbString Ansi(string value, int length = 30) =>
        new() { Value = (value ?? "").Trim(), IsAnsi = true, Length = length };
}
