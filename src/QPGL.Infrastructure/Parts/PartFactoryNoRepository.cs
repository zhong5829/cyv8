using Dapper;
using Microsoft.Data.SqlClient;
using QPGL.Infrastructure.Db;

namespace QPGL.Infrastructure.Parts;

/// <summary>工厂编号绑定行（part_factory_no 表，qp11 PartFactoryNo 同构）。</summary>
public sealed class PartFactoryNoRow
{
    public long Id { get; set; }
    /// <summary>零件号（tbprnoty.nno，按 nno 绑定不区分厂牌；同 nno 可绑多个工厂编号）。</summary>
    public string Nno { get; set; } = "";
    /// <summary>工厂编号（工厂发货表格编号，全库唯一，导入时作匹配桥梁）。</summary>
    public string FactoryNo { get; set; } = "";
    /// <summary>工厂名称（可选，取供应商名称）。</summary>
    public string? FactoryName { get; set; }
    public DateTime? CreateTime { get; set; }
}

public interface IPartFactoryNoRepository
{
    /// <summary>确保 part_factory_no 存储表存在（进程内只建表一次；qp11 PrintLogService 同构）。</summary>
    Task EnsureTableAsync(CancellationToken ct = default);

    /// <summary>全部绑定（导入对话框建「工厂编号→nno」映射快照用，表小全量取回）。</summary>
    Task<List<PartFactoryNoRow>> GetAllAsync(CancellationToken ct = default);

    /// <summary>指定零件号的全部绑定。</summary>
    Task<List<PartFactoryNoRow>> GetByNnoAsync(string nno, CancellationToken ct = default);

    /// <summary>
    /// 新增绑定。返回错误消息（null 表示成功）；
    /// 重复检测：同一工厂编号全库仅允许绑定一次，重复时提示已绑定的零件号与配件名称；
    /// 唯一索引兜底并发（SqlException 2601/2627）。
    /// </summary>
    Task<string?> AddAsync(string nno, string factoryNo, string? factoryName, CancellationToken ct = default);

    /// <summary>删除绑定，返回影响行数。</summary>
    Task<int> DeleteAsync(long id, CancellationToken ct = default);
}

/// <summary>
/// 工厂编号绑定仓储（工厂发货表格入库按工厂编号匹配配件，qp11 PartFactoryNoService 同构复刻）。
/// 绑定键为 nno（零件号，不区分厂牌——与导入匹配 PartProfileRepository.GetByNnosAsync 首厂牌口径一致）。
/// 存储于 part_factory_no 表：辅助映射表，不触碰任何业务表结构；首次访问自动建表（进程内仅一次）。
/// </summary>
public sealed class PartFactoryNoRepository(SqlConnectionFactory factory) : IPartFactoryNoRepository
{
    private const string TableName = "part_factory_no";
    private const string IndexName = "UX_part_factory_no_no";

    /// <summary>建表任务缓存，进程内只执行一次（并发安全）。</summary>
    private static Task? _ensureTask;
    private static readonly object EnsureLock = new();

    public Task EnsureTableAsync(CancellationToken ct = default)
    {
        if (_ensureTask != null) return _ensureTask;
        lock (EnsureLock)
        {
            _ensureTask ??= EnsureTableCoreAsync(ct);
        }
        return _ensureTask;
    }

    private async Task EnsureTableCoreAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await factory.OpenAsync(ct);
            // SQL Server 2012：无 CREATE TABLE/INDEX IF NOT EXISTS，先查元数据再建
            var tableExists = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(1) FROM sys.tables WHERE name = @TableName",
                new { TableName }, cancellationToken: ct));
            if (tableExists == 0)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    $@"CREATE TABLE {TableName} (
                        id bigint IDENTITY(1,1) NOT NULL,
                        nno varchar(18) NOT NULL,
                        factory_no varchar(60) NOT NULL,
                        factory_name nvarchar(60) NULL,
                        create_time datetime NULL CONSTRAINT DF_{TableName}_create_time DEFAULT (GETDATE()),
                        CONSTRAINT PK_{TableName} PRIMARY KEY (id)
                    )", cancellationToken: ct));
            }

            var indexExists = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(1) FROM sys.indexes WHERE object_id = OBJECT_ID(@TableName) AND name = @IndexName",
                new { TableName, IndexName }, cancellationToken: ct));
            if (indexExists == 0)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    $"CREATE UNIQUE INDEX {IndexName} ON {TableName}(factory_no)", cancellationToken: ct));
            }
        }
        catch (SqlException ex) when (ex.Number is 2714 or 1913)
        {
            // 多客户端并发建表/建索引窗口：检查时不存在、创建时另一客户端刚建完
            // （2714=对象已存在 / 1913=索引已存在）→ 幂等视为成功，不清缓存不重试
        }
        catch
        {
            // 其它失败时清除缓存，允许下次访问重试
            _ensureTask = null;
            throw;
        }
    }

    // 列别名对齐 PascalCase 属性名（Dapper 默认不做下划线映射：factory_no 匹配不到 FactoryNo，会静默返默认值）
    private const string SelectColumns =
        "id, RTRIM(nno) AS nno, RTRIM(factory_no) AS FactoryNo, RTRIM(factory_name) AS FactoryName, create_time AS CreateTime";

    public async Task<List<PartFactoryNoRow>> GetAllAsync(CancellationToken ct = default)
    {
        await EnsureTableAsync(ct);
        await using var conn = await factory.OpenAsync(ct);
        var rows = await conn.QueryAsync<PartFactoryNoRow>(new CommandDefinition(
            $"SELECT {SelectColumns} FROM {TableName} WITH (NOLOCK)", cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<List<PartFactoryNoRow>> GetByNnoAsync(string nno, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nno)) return [];
        await EnsureTableAsync(ct);
        await using var conn = await factory.OpenAsync(ct);
        var rows = await conn.QueryAsync<PartFactoryNoRow>(new CommandDefinition(
            $"SELECT {SelectColumns} FROM {TableName} WITH (NOLOCK) WHERE nno = @Nno",
            new { Nno = new DbString { Value = nno.Trim(), IsAnsi = true, Length = 18 } },
            cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<string?> AddAsync(string nno, string factoryNo, string? factoryName, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct);
        var no = (factoryNo ?? "").Trim();
        var partNno = (nno ?? "").Trim();
        if (partNno.Length == 0) return "零件号不能为空";
        if (no.Length == 0) return "工厂编号不能为空";

        await using var conn = await factory.OpenAsync(ct);

        // 代码预检（第一道）：同一工厂编号全库仅允许绑定一次，重复时提示已绑定的配件
        var existing = await conn.QueryFirstOrDefaultAsync<BoundPartRow>(new CommandDefinition(
            $"""
            SELECT TOP 1 RTRIM(f.nno) AS nno, RTRIM(p.na1) AS na1
            FROM {TableName} f WITH (NOLOCK)
            LEFT JOIN tbprnoty p WITH (NOLOCK) ON p.nno = f.nno
            WHERE RTRIM(f.factory_no) = @No
            """,
            new { No = no }, cancellationToken: ct));
        if (existing is not null)
        {
            var name = string.IsNullOrWhiteSpace(existing.Na1) ? "" : $"（{existing.Na1}）";
            return $"工厂编号 {no} 已绑定到零件号 {existing.Nno}{name}，不能重复绑定";
        }

        try
        {
            await conn.ExecuteAsync(new CommandDefinition(
                $@"INSERT INTO {TableName} (nno, factory_no, factory_name, create_time)
                   VALUES (@Nno, @No, @Name, GETDATE())",
                new
                {
                    Nno = new DbString { Value = partNno, IsAnsi = true, Length = 18 },
                    No = new DbString { Value = no, IsAnsi = true, Length = 60 },
                    Name = new DbString { Value = (factoryName ?? "").Trim(), IsAnsi = false, Length = 60 },
                }, cancellationToken: ct));
            return null;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            // 唯一索引兜底（第二道）：并发场景下重复插入失败
            return $"工厂编号 {no} 绑定失败，可能已被其他配件占用";
        }
        catch (Exception ex)
        {
            DebugLog.Log($"[PartFactoryNo] 绑定失败 factory_no={no} nno={partNno}: {ex.Message}");
            throw;
        }
    }

    public async Task<int> DeleteAsync(long id, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct);
        await using var conn = await factory.OpenAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition(
            $"DELETE FROM {TableName} WHERE id = @Id", new { Id = id }, cancellationToken: ct));
    }

    /// <summary>重复绑定预检行（已绑定的零件号 + 属性库配件名称）。</summary>
    private sealed class BoundPartRow
    {
        public string Nno { get; set; } = "";
        public string? Na1 { get; set; }
    }
}
