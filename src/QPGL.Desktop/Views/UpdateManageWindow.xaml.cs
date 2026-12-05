using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using QPGL.Desktop.Services;

namespace QPGL.Desktop.Views;

/// <summary>
/// 在线更新管理窗：版本检查（release notes）+ 代理源管理（增删改/测速/★默认源）+ 下载安装。
/// 源列表持久化 %LOCALAPPDATA%\QPGL\updatesources.json（UpdateService.SourceStore）。
/// 测速结果（延迟/状态）仅会话内显示，★默认源随列表落盘。
/// </summary>
public partial class UpdateManageWindow : Window
{
    /// <summary>源列表行（INPC 包装 UpdateService.UpdateSource，测速结果为会话内字段）。</summary>
    private sealed class SourceRow : INotifyPropertyChanged
    {
        private string _name = "";
        private string _prefix = "";
        private bool _enabled = true;
        private bool _preferred;
        private int? _latencyMs;
        private ProbeState _state = ProbeState.Untested;

        public enum ProbeState { Untested, Probing, Ok, Fail }

        public string Name { get => _name; set { _name = value; OnP(); } }
        public string Prefix { get => _prefix; set { _prefix = value; OnP(); } }
        public bool Enabled { get => _enabled; set { _enabled = value; OnP(); } }
        public bool IsPreferred { get => _preferred; set { _preferred = value; OnP(); } }
        public ProbeState State { get => _state; set { _state = value; OnP(); OnP(nameof(StatusText)); OnP(nameof(IsFailed)); } }
        public int? LatencyMs
        {
            get => _latencyMs;
            set { _latencyMs = value; OnP(); OnP(nameof(LatencyText)); }
        }
        public string Error { get; set; } = "";

        public bool IsFailed => _state == ProbeState.Fail;
        public string LatencyText => _latencyMs is null ? "--" : $"{_latencyMs}ms";
        public string StatusText => _state switch
        {
            ProbeState.Untested => "未测速",
            ProbeState.Probing => "测速中…",
            ProbeState.Ok => "可用",
            _ => Truncate(Error),
        };

        public UpdateService.UpdateSource ToSource() =>
            new() { Name = _name, Prefix = _prefix, Enabled = _enabled, IsPreferred = _preferred };

        private static string Truncate(string s) => s.Length <= 24 ? s : s[..24] + "…";

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnP([CallerMemberName] string? n = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n!));
    }

    private readonly ObservableCollection<SourceRow> _rows = new();
    private UpdateService.UpdateInfo? _info;
    private CancellationTokenSource? _downloadCts;
    private bool _busy;   // 检查/测速/下载互斥

    public UpdateManageWindow(UpdateService.UpdateInfo? initialInfo = null)
    {
        InitializeComponent();
        TxtCurrent.Text = "v" + UpdateService.CurrentVersion.ToString(3);
        foreach (var s in UpdateService.SourceStore.Load())
            _rows.Add(new SourceRow { Name = s.Name, Prefix = s.Prefix, Enabled = s.Enabled, IsPreferred = s.IsPreferred });
        GridSources.ItemsSource = _rows;
        Loaded += async (_, _) =>
        {
            if (initialInfo != null)
                ApplyInfo(initialInfo);
            else
                await CheckAsync();
        };
    }

    // ==================== 版本检查 ====================

    /// <summary>启用源按尝试顺序（★优先，其余列表序；下载场景再按测速延迟细化）。</summary>
    private List<UpdateService.UpdateSource> OrderedEnabledSources()
    {
        var list = _rows.Where(r => r.Enabled).Select(r => r.ToSource()).ToList();
        return UpdateService.OrderedSources(list);
    }

    private async void BtnCheck_Click(object sender, RoutedEventArgs e) => await CheckAsync();

    private async Task CheckAsync()
    {
        if (_busy) return;
        _busy = true;
        BtnCheck.IsEnabled = false;
        TxtLatest.Text = "检查中…";
        TxtStatus.Text = "正在检查更新…";
        try
        {
            var info = await UpdateService.CheckLatestAsync(OrderedEnabledSources());
            if (info != null)
            {
                ApplyInfo(info);
                TxtStatus.Text = $"发现新版本 {info.Tag}，可下载升级。";
            }
            else if (UpdateService.LastError is not null)
            {
                TxtLatest.Text = "检查失败";
                TxtNotes.Text = UpdateService.LastError;
                TxtStatus.Text = "检查更新失败。";
            }
            else
            {
                TxtLatest.Text = "已是最新";
                TxtNotes.Text = $"当前已是最新版本（v{UpdateService.CurrentVersion.ToString(3)}）。";
                TxtStatus.Text = "当前已是最新版本。";
            }
        }
        catch (Exception ex)
        {
            TxtLatest.Text = "检查失败";
            TxtNotes.Text = ex.Message;
            TxtStatus.Text = "检查更新失败。";
        }
        finally
        {
            _busy = false;
            BtnCheck.IsEnabled = true;
        }
    }

    private void ApplyInfo(UpdateService.UpdateInfo info)
    {
        _info = info;
        TxtLatest.Text = info.Tag;
        TxtNotes.Text = string.IsNullOrWhiteSpace(info.Notes) ? "（本次发布无说明）" : info.Notes;
        TxtStatus.Text = $"发现新版本 {info.Tag}，安装包：{info.AssetName}";
        BtnDownload.IsEnabled = true;
    }

    // ==================== 源管理 ====================

    private void Save() => UpdateService.SourceStore.Save(_rows.Select(r => r.ToSource()).ToList());

    private void ChkEnabled_Changed(object sender, RoutedEventArgs e) => Save();

    /// <summary>点击星标把该行设为唯一默认下载源（再点其它行星标即转移）。</summary>
    private void BtnStar_Click(object sender, RoutedEventArgs e)
    {
        if (DataContextSource(sender) is not { } row) return;
        var wasPreferred = row.IsPreferred;
        foreach (var r in _rows) r.IsPreferred = !wasPreferred && ReferenceEquals(r, row);
        Save();
        TxtStatus.Text = wasPreferred
            ? "已取消默认源（下载将按测速延迟顺序选源）。"
            : $"默认下载源已设为「{row.Name}」。";
    }

    private static SourceRow? DataContextSource(object sender) =>
        (sender as FrameworkElement)?.DataContext as SourceRow;

    private void GridSources_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction == DataGridEditAction.Commit) Save();
    }

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var row = new SourceRow { Name = "新源", Prefix = "" };
        _rows.Add(row);
        GridSources.SelectedItem = row;
        GridSources.ScrollIntoView(row);
        Save();
        TxtStatus.Text = "已添加源，请填写名称与代理前缀（前缀留空 = 直连）。";
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        var selected = GridSources.SelectedItems.Cast<SourceRow>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先选中要删除的源。", "在线更新", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var names = string.Join("、", selected.Select(r => r.Name));
        if (MessageBox.Show(this, $"确定删除源：{names} ？", "在线更新",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        foreach (var r in selected) _rows.Remove(r);
        Save();
    }

    // ==================== 测速 ====================

    private async void BtnProbeSelected_Click(object sender, RoutedEventArgs e) =>
        await ProbeAsync(GridSources.SelectedItems.Cast<SourceRow>().ToList());

    private async void BtnProbeAll_Click(object sender, RoutedEventArgs e) =>
        await ProbeAsync(_rows.Where(r => r.Enabled).ToList());

    /// <summary>逐源顺序测速（仅连通延迟口径），测完把 ★ 移到最快的可用源。</summary>
    private async Task ProbeAsync(IReadOnlyList<SourceRow> targets)
    {
        if (_busy || targets.Count == 0) return;
        _busy = true;
        BtnProbeAll.IsEnabled = false;
        BtnCheck.IsEnabled = false;
        BtnDownload.IsEnabled = false;

        try
        {
            var ok = 0;
            for (var i = 0; i < targets.Count; i++)
            {
                var row = targets[i];
                row.State = SourceRow.ProbeState.Probing;
                row.Error = "";
                TxtStatus.Text = $"测速中…（{i + 1}/{targets.Count}）{row.Name}";
                var result = await UpdateService.ProbeSourceAsync(row.ToSource());
                row.LatencyMs = result.LatencyMs;
                row.Error = result.Error;
                row.State = result.Ok ? SourceRow.ProbeState.Ok : SourceRow.ProbeState.Fail;
                if (result.Ok) ok++;
            }

            // 最快可用源自动设为 ★（用户可手动改，改后落盘）
            var best = _rows.Where(r => r.Enabled && r.State == SourceRow.ProbeState.Ok)
                .OrderBy(r => r.LatencyMs ?? int.MaxValue).FirstOrDefault();
            if (best != null)
            {
                foreach (var r in _rows) r.IsPreferred = ReferenceEquals(r, best);
                TxtStatus.Text = $"测速完成：可用 {ok}/{targets.Count}，默认源已设为最快的「{best.Name}」（{best.LatencyText}）。";
            }
            else
            {
                TxtStatus.Text = $"测速完成：无可用源（{targets.Count} 个全部失败），请检查网络或更换代理前缀。";
            }
            Save();
        }
        finally
        {
            _busy = false;
            BtnProbeAll.IsEnabled = true;
            BtnCheck.IsEnabled = true;
            BtnDownload.IsEnabled = _info != null;
        }
    }

    // ==================== 下载与安装 ====================

    /// <summary>下载源顺序：★ → 已测可用（延迟升序）→ 未测 → 失败，同级保持列表序。</summary>
    private List<UpdateService.UpdateSource> OrderedDownloadSources() =>
        _rows.Where(r => r.Enabled)
            .OrderByDescending(r => r.IsPreferred)
            .ThenBy(r => r.State switch
            {
                SourceRow.ProbeState.Ok => 0,
                SourceRow.ProbeState.Untested => 1,
                _ => 2,
            })
            .ThenBy(r => r.LatencyMs ?? int.MaxValue)
            .Select(r => r.ToSource())
            .ToList();

    private async void BtnDownload_Click(object sender, RoutedEventArgs e) => await DownloadAsync();

    private async Task DownloadAsync()
    {
        if (_busy || _info == null) return;
        _busy = true;
        BtnDownload.IsEnabled = false;
        BtnCheck.IsEnabled = false;
        BtnProbeAll.IsEnabled = false;
        BtnCancelDl.IsEnabled = true;
        _downloadCts = new CancellationTokenSource();

        var progress = new Progress<double>(p =>
        {
            Progress.Value = p;
            TxtStatus.Text = $"下载中… {p:F1}%";
        });

        try
        {
            var path = await UpdateService.DownloadAsync(_info, OrderedDownloadSources(), progress,
                _downloadCts.Token, onSourceSwitch: s => TxtStatus.Text = $"正在通过源「{s}」下载…");
            TxtStatus.Text = "下载完成，正在启动安装程序…";
            await Task.Delay(400);
            UpdateService.LaunchInstall(path);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            TxtStatus.Text = "已取消下载。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"更新失败：{ex.Message}", "在线更新", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = "下载失败。";
        }
        finally
        {
            _busy = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
            BtnCancelDl.IsEnabled = false;
            BtnCheck.IsEnabled = true;
            BtnProbeAll.IsEnabled = true;
            BtnDownload.IsEnabled = _info != null;
        }
    }

    private void BtnCancelDl_Click(object sender, RoutedEventArgs e) => _downloadCts?.Cancel();

    protected override void OnClosed(EventArgs e)
    {
        _downloadCts?.Cancel();
        base.OnClosed(e);
    }
}
