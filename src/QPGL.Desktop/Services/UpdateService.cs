using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace QPGL.Desktop.Services;

/// <summary>
/// 在线更新（更新源：GitHub Releases，仓库 zhong5829/cyv8）。
/// 2026-12-05 重构：代理源从单一 appsettings ProxyPrefix 改为多源列表（用户可在「在线更新」
/// 弹窗手动增删改+测速），持久化 %LOCALAPPDATA%\QPGL\updatesources.json，内置名单兜底。
/// 每个源 = ghproxy 类加速格式：{前缀}/{原始URL}；前缀为空 = 直连 GitHub。
/// 升级 = 下载 Inno 安装包 → 退出本程序 → 运行安装包（AppId 固定覆盖安装，
/// appsettings.json / print.ini 由 onlyifdoesntexist 保护，升级不覆盖用户配置）。
/// </summary>
public static class UpdateService
{
    /// <summary>最新版本信息。</summary>
    public sealed record UpdateInfo(string Tag, Version Version, string AssetName, string DownloadUrl, string Notes);

    /// <summary>单源连通性测速结果。</summary>
    public sealed record ProbeResult(bool Ok, int LatencyMs, string Error);

    public sealed record Config(string Repo, bool AutoCheck);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        // GitHub API 必须携带 User-Agent，否则 403
        c.DefaultRequestHeaders.UserAgent.ParseAdd("cyv8-updater");
        return c;
    }

    public static Config Options { get; } = LoadConfig();

    private static Config LoadConfig()
    {
        var repo = "zhong5829/cyv8";
        var autoCheck = true;
        try
        {
            var config = new ConfigurationBuilder()
                .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .Build();
            repo = config["Update:Repo"] ?? repo;
            var ac = config["Update:AutoCheck"];
            autoCheck = ac == null || !string.Equals(ac.Trim(), "false", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // 配置缺失/损坏时用默认值，更新功能不应阻断启动
        }
        return new Config(repo, autoCheck);
    }

    /// <summary>当前程序版本（csproj Version / CI 由 tag 注入）。</summary>
    public static Version CurrentVersion { get; } =
        Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>最近一次检查失败原因（成功或未检查为 null）。</summary>
    public static string? LastError { get; private set; }

    // ==================== 源列表持久化 ====================

    /// <summary>代理源（Prefix 空 = 直连 GitHub；IsPreferred = ★ 下载默认源）。</summary>
    public sealed class UpdateSource
    {
        public string Name { get; set; } = "";
        public string Prefix { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public bool IsPreferred { get; set; }
    }

    /// <summary>源列表持久化（%LOCALAPPDATA%\QPGL\updatesources.json；首次运行预置内置名单，
    /// 并把旧版 appsettings.json 的 Update:ProxyPrefix 导入为首个源以兼容现有部署）。</summary>
    public static class SourceStore
    {
        private static readonly string StoreDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QPGL");
        private static readonly string StorePath = Path.Combine(StoreDir, "updatesources.json");

        /// <summary>内置预置名单（上线前逐个实测可用性；gh-proxy.com 为当前实测可用主力源）。</summary>
        public static List<UpdateSource> PresetSources() => new()
        {
            new UpdateSource { Name = "gh-proxy", Prefix = "https://gh-proxy.com", IsPreferred = true },
            new UpdateSource { Name = "ghproxy", Prefix = "https://ghproxy.link" },
            new UpdateSource { Name = "直连", Prefix = "" },
        };

        /// <summary>加载源列表：文件存在读文件；否则预置名单 + 导入 appsettings ProxyPrefix。</summary>
        public static List<UpdateSource> Load()
        {
            try
            {
                if (File.Exists(StorePath))
                {
                    var json = File.ReadAllText(StorePath);
                    var list = JsonSerializer.Deserialize<List<UpdateSource>>(json);
                    if (list is { Count: > 0 }) return list;
                }
            }
            catch
            {
                // 文件损坏 → 落回预置名单
            }

            var sources = PresetSources();
            // 旧版配置迁移：appsettings Update:ProxyPrefix（默认 gh-proxy.com 已在预置名单，去重后前置）
            var legacy = LoadLegacyProxyPrefix();
            if (!string.IsNullOrWhiteSpace(legacy) &&
                !sources.Any(s => string.Equals(s.Prefix.TrimEnd('/'), legacy.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
            {
                sources.Insert(0, new UpdateSource { Name = "配置文件导入", Prefix = legacy });
            }
            return sources;
        }

        /// <summary>保存源列表（目录不存在自动创建；失败静默——下次打开仍可重新编辑）。</summary>
        public static void Save(IReadOnlyList<UpdateSource> sources)
        {
            try
            {
                Directory.CreateDirectory(StoreDir);
                var json = JsonSerializer.Serialize(sources, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(StorePath, json);
            }
            catch
            {
                // 持久化失败不阻断更新流程
            }
        }

        private static string? LoadLegacyProxyPrefix()
        {
            try
            {
                var config = new ConfigurationBuilder()
                    .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
                    .AddJsonFile("appsettings.json", optional: true)
                    .Build();
                return config["Update:ProxyPrefix"];
            }
            catch
            {
                return null;
            }
        }
    }

    // ==================== URL 构造 ====================

    /// <summary>按源构造实际请求 URL（前缀空 = 直连原 URL）。</summary>
    public static string BuildUrl(UpdateSource source, string rawUrl)
    {
        var p = source.Prefix?.TrimEnd('/');
        return string.IsNullOrEmpty(p) ? rawUrl : $"{p}/{rawUrl}";
    }

    /// <summary>启用源按尝试顺序排列（IsPreferred 最先，其余保持列表序）。</summary>
    public static List<UpdateSource> OrderedSources(IEnumerable<UpdateSource> sources) =>
        sources.Where(s => s.Enabled)
            .OrderByDescending(s => s.IsPreferred)
            .ToList();

    // ==================== 检查 / 测速 / 下载 ====================

    private static string LatestApiUrl => $"https://api.github.com/repos/{Options.Repo}/releases/latest";

    /// <summary>
    /// 查询最新 Release 的安装包资产（按源顺序尝试，全部失败返回 null 且 LastError 汇总）。
    /// 已是最新版本同样返回 null（LastError 为 null）。
    /// </summary>
    public static async Task<UpdateInfo?> CheckLatestAsync(IEnumerable<UpdateSource>? sources = null, CancellationToken ct = default)
    {
        LastError = null;
        var ordered = OrderedSources(sources ?? SourceStore.Load());
        if (ordered.Count == 0)
        {
            LastError = "没有启用的更新源，请在「在线更新」中添加或启用源";
            return null;
        }

        string? json = null;
        var errors = new List<string>();
        foreach (var source in ordered)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                using var resp = await Http.GetAsync(BuildUrl(source, LatestApiUrl),
                    HttpCompletionOption.ResponseHeadersRead, cts.Token);
                resp.EnsureSuccessStatusCode();
                json = await resp.Content.ReadAsStringAsync(ct);
                break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                errors.Add($"{source.Name}: 连接超时");
            }
            catch (Exception ex)
            {
                errors.Add($"{source.Name}: {ex.Message}");
            }
        }

        if (json == null)
        {
            LastError = ordered.Count == 1 ? errors[0] : string.Join("；", errors);
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            var version = ParseVersion(tag);
            if (version == null || version <= CurrentVersion) return null;

            var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";

            UpdateInfo? found = null;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                var url = asset.GetProperty("browser_download_url").GetString();
                if (string.IsNullOrEmpty(url)) continue;
                // 优先取安装包命名（QP12…_x.y.z_安装包.exe / *setup*.exe），否则任取首个 exe
                if (name.Contains("安装包") || name.Contains("setup", StringComparison.OrdinalIgnoreCase))
                    return new UpdateInfo(tag, version, name, url, notes);
                found ??= new UpdateInfo(tag, version, name, url, notes);
            }
            if (found != null) return found;
            LastError = "最新 Release 中未找到安装包资产";
            return null;
        }
        catch (Exception ex)
        {
            LastError = $"解析版本信息失败：{ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// 单源连通性测速：经该源请求 releases/latest API 计响应耗时，5 秒超时判不可用；
    /// 200 但响应不是 Releases JSON（代理劫持/加速站失效常见）同样判不可用。
    /// </summary>
    public static async Task<ProbeResult> ProbeSourceAsync(UpdateSource source, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp = await Http.GetAsync(BuildUrl(source, LatestApiUrl),
                HttpCompletionOption.ResponseHeadersRead, cts.Token);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tag_name", out _))
                return new ProbeResult(false, 0, "响应不是有效的 Releases 数据");
            sw.Stop();
            return new ProbeResult(true, (int)sw.ElapsedMilliseconds, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeResult(false, 0, "连接超时");
        }
        catch (Exception ex)
        {
            return new ProbeResult(false, 0, ex.Message);
        }
    }

    /// <summary>下载安装包到临时目录（按给定源顺序逐源尝试，失败自动切下一源；带进度回调）。</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IReadOnlyList<UpdateSource> orderedSources,
        IProgress<double>? progress, CancellationToken ct, Action<string>? onSourceSwitch = null)
    {
        var dest = Path.Combine(Path.GetTempPath(), info.AssetName);
        var errors = new List<string>();

        foreach (var source in orderedSources)
        {
            ct.ThrowIfCancellationRequested();
            onSourceSwitch?.Invoke(source.Name);
            try
            {
                using var resp = await Http.GetAsync(BuildUrl(source, info.DownloadUrl),
                    HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? -1;
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None,
                    1 << 16, useAsync: true);

                var buf = new byte[1 << 16];
                long read = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                    read += n;
                    if (total > 0) progress?.Report(read * 100.0 / total);
                }
                progress?.Report(100);
                return dest;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                errors.Add($"{source.Name}: {ex.Message}");
            }
        }
        throw new InvalidOperationException(
            "下载失败（各源错误：" + string.Join("；", errors) + "）。请检查网络或在「在线更新」中测速更换代理源。");
    }

    /// <summary>运行 Inno 安装包（静默升级），调用方随后退出程序。</summary>
    public static void LaunchInstall(string setupPath)
    {
        Process.Start(new ProcessStartInfo(setupPath, "/SILENT") { UseShellExecute = true });
    }

    /// <summary>解析 tag 为版本号（容忍 v 前缀与多余段）。</summary>
    private static Version? ParseVersion(string tag)
    {
        var s = tag.TrimStart('v', 'V');
        // 只取数字与点组成的前缀，滤掉 -beta 等后缀
        var end = 0;
        while (end < s.Length && (char.IsDigit(s[end]) || s[end] == '.')) end++;
        s = s[..end].TrimEnd('.');
        return Version.TryParse(s, out var v) ? v : null;
    }
}
