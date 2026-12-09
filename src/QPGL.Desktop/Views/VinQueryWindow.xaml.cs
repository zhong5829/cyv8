using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using QPGL.Desktop.Services;
using QPGL.Infrastructure.Vin;

namespace QPGL.Desktop.Views;

/// <summary>聊天消息模型</summary>
public class VinChatMessage : INotifyPropertyChanged
{
    public bool IsUser { get; set; }
    private string? _text;
    public string? Text { get => _text; set { _text = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasText)); } }
    public VinDecodeResult? VehicleInfo { get; set; }
    public List<VinPartCategoryGroup>? PartCategories { get; set; }
    public VinPartCard? ExpandedCard { get; set; }
    public string? Vin { get; set; }

    /// <summary>图片消息（车架号图片 OCR，2026-12-07 需求）：原始字节 + 缩略图预览。</summary>
    public byte[]? ImageBytes { get; set; }
    public string? ImageMime { get; set; }
    public System.Windows.Media.ImageSource? ImagePreview { get; set; }
    public bool HasImage => ImageBytes is not null && ImageBytes.Length > 0;
    /// <summary>缩略图解码成功（失败时隐藏图片区避免大气泡空白，2026-12-07 修复）。</summary>
    public bool HasImagePreview => ImagePreview is not null;
    public bool HasText => !string.IsNullOrEmpty(Text);

    /// <summary>按编号搜索时的关键词（VIN查询时为null）</summary>
    public string? SearchKeyword { get; set; }

    public int PartCount => PartCategories?.SelectMany(c => c.Products).Count() ?? 0;
    public int MatchedCount => PartCategories?.SelectMany(c => c.Products).Count(p => p.IsLocalMatched) ?? 0;

    /// <summary>配件汇总卡片标题（编号搜索与VIN适配区分显示）</summary>
    public string SummaryTitle => string.IsNullOrEmpty(SearchKeyword) ? "配件适配结果" : $"编号搜索：{SearchKeyword}";

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>数据源登录项（用于登录面板绑定）</summary>
public class VinSourceLoginItem : INotifyPropertyChanged
{
    public string SourceName { get; set; } = "";
    public bool IsSourceLoggedIn { get; set; }
    public string Phone { get; set; } = "";
    public string SmsCode { get; set; } = "";
    public string LoginStatus { get; set; } = "";
    public bool IsSendingSms { get; set; }
    public int SmsCountdown { get; set; }
    public string SendSmsButtonText => SmsCountdown > 0 ? $"重发({SmsCountdown}s)" : "发送验证码";
    public string TokenExpiryText { get; set; } = "";

    public event PropertyChangedEventHandler? PropertyChanged;
    public void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>配件分类导航项</summary>
public class VinCategoryNavItem
{
    public string DisplayName { get; set; } = "";
    public List<VinPartCard> Products { get; set; } = [];
}

public partial class VinQueryWindow : Window, INotifyPropertyChanged
{
    private readonly IVinQueryService _vinService;
    private readonly IVinLocalMatchService _localMatchService;

    // 配件列表视图状态
    private bool _isShowingPartList;
    private List<VinPartCategoryGroup>? _currentPartCategories;

    // 登录相关
    private bool _isLoggedIn;
    public bool IsLoggedIn
    {
        get => _isLoggedIn;
        set { _isLoggedIn = value; OnPropertyChanged(); }
    }

    private ObservableCollection<VinSourceLoginItem> _sourceLoginItems = [];
    public ObservableCollection<VinSourceLoginItem> SourceLoginItems => _sourceLoginItems;

    // 查询相关
    private string _vinInput = "";
    public string VinInput
    {
        get => _vinInput;
        set { _vinInput = value; OnPropertyChanged(); }
    }

    public ObservableCollection<VinChatMessage> Messages { get; } = [];

    private bool _isQuerying;
    public bool IsQuerying
    {
        get => _isQuerying;
        set { _isQuerying = value; OnPropertyChanged(); }
    }

    // 当前查询状态
    private string? _currentVin;
    private VinDecodeResult? _currentVehicleInfo;

    // 适配页当前展示的车架号/车型（来自对应结果消息，可能与最后一次查询不同——
    // 打开历史结果气泡时二者会不一致，复制/点击复制必须用展示值而非最新查询值；qp11 bug 修复移植 2026-12-08）
    private string? _displayedVin;
    private VinDecodeResult? _displayedVehicleInfo;

    // 车架号信息区文字刷（标签灰 / 值深色 / 车架号链接蓝，冻结静态复用）
    private static readonly System.Windows.Media.Brush InfoLabelBrush = CreateFrozenBrush(0x88, 0x88, 0x88);
    private static readonly System.Windows.Media.Brush InfoValueBrush = CreateFrozenBrush(0x33, 0x33, 0x33);
    private static readonly System.Windows.Media.Brush InfoVinLinkBrush = CreateFrozenBrush(0x15, 0x65, 0xC0);

    private static System.Windows.Media.Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public VinQueryWindow()
    {
        InitializeComponent();
        // qp11 由 DI 注入服务 → 新系统静态门面（QPGL.Desktop.Services.Db）
        _vinService = Db.VinQuery;
        _localMatchService = Db.VinLocalMatch;

        InitializeSourceLoginItems();
        _vinService.SourceStatusChanged += OnSourceStatusChanged;

        DataContext = this;
        Loaded += VinQueryWindow_Loaded;
    }

    private async void VinQueryWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await _vinService.StartupRefreshAsync();
        RefreshSourceLoginStatus();

        if (IsLoggedIn)
            txtVinInput.Focus();
    }

    #region 登录

    private void OnSourceStatusChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => RefreshSourceLoginStatus());
    }

    private void RefreshSourceLoginStatus()
    {
        var allSources = _vinService.GetAllSources();
        var loggedInSources = _vinService.GetLoggedInSources();
        var loggedInNames = loggedInSources.Select(s => s.SourceName).ToHashSet();

        foreach (var item in _sourceLoginItems)
        {
            var wasLoggedIn = item.IsSourceLoggedIn;
            item.IsSourceLoggedIn = loggedInNames.Contains(item.SourceName);
            item.OnPropertyChanged(nameof(item.IsSourceLoggedIn));

            var source = allSources.FirstOrDefault(s => s.SourceName == item.SourceName);
            var expiry = source?.GetTokenExpiryTime();
            item.TokenExpiryText = expiry.HasValue
                ? $"到期: {expiry.Value:HH:mm}" + (expiry.Value.Date != DateTime.Today ? $" ({expiry.Value:MM/dd})" : "")
                : (item.IsSourceLoggedIn ? "已登录" : "");
            item.OnPropertyChanged(nameof(item.TokenExpiryText));

            if (wasLoggedIn && !item.IsSourceLoggedIn)
            {
                item.LoginStatus = "登录已过期，请重新登录";
                item.OnPropertyChanged(nameof(item.LoginStatus));
                panelSourceLogin.Visibility = Visibility.Visible;
            }
        }

        IsLoggedIn = _sourceLoginItems.Any(s => s.IsSourceLoggedIn);
    }

    /// <summary>从持久化文件加载上次使用的手机号</summary>
    private static string LoadLastPhone()
    {
        try
        {
            var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "vin_last_phone.json");
            if (!System.IO.File.Exists(path)) return "";
            var json = System.IO.File.ReadAllText(path);
            var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("phone", out var p) ? p.GetString() ?? "" : "";
        }
        catch { return ""; }
    }

    /// <summary>保存手机号到持久化文件</summary>
    private static void SaveLastPhone(string phone)
    {
        try
        {
            var dir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data");
            System.IO.Directory.CreateDirectory(dir);
            var path = System.IO.Path.Combine(dir, "vin_last_phone.json");
            var json = System.Text.Json.JsonSerializer.Serialize(new { phone });
            System.IO.File.WriteAllText(path, json);
        }
        catch { /* 保存失败不影响主流程 */ }
    }

    private void InitializeSourceLoginItems()
    {
        _sourceLoginItems.Clear();
        var loggedInSources = _vinService.GetLoggedInSources();
        var loggedInNames = loggedInSources.Select(s => s.SourceName).ToHashSet();
        var lastPhone = LoadLastPhone();

        _sourceLoginItems.Add(new VinSourceLoginItem
        {
            SourceName = "318car",
            Phone = lastPhone,
            IsSourceLoggedIn = loggedInNames.Contains("318car")
        });

        if (_vinService is CompositeVinQueryService composite)
        {
            _sourceLoginItems.Add(new VinSourceLoginItem
            {
                SourceName = "品秀",
                Phone = lastPhone,
                IsSourceLoggedIn = loggedInNames.Contains("品秀")
            });
        }

        icSourceLogins.ItemsSource = _sourceLoginItems;
        IsLoggedIn = _sourceLoginItems.Any(s => s.IsSourceLoggedIn);
    }

    private async void BtnSourceSendSms_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is VinSourceLoginItem item)
        {
            if (string.IsNullOrWhiteSpace(item.Phone) || item.Phone.Length != 11)
            {
                item.LoginStatus = "请输入11位手机号";
                item.OnPropertyChanged(nameof(item.LoginStatus));
                return;
            }

            item.IsSendingSms = true;
            item.LoginStatus = "发送中...";
            item.OnPropertyChanged(nameof(item.IsSendingSms));
            item.OnPropertyChanged(nameof(item.LoginStatus));

            try
            {
                var ok = await _vinService.SendSourceSmsAsync(item.SourceName, item.Phone);
                item.LoginStatus = ok ? "验证码已发送" : "发送失败";
                if (ok)
                {
                    SaveLastPhone(item.Phone);
                    item.SmsCountdown = 60;
                    item.OnPropertyChanged(nameof(item.SendSmsButtonText));
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    timer.Tick += (s, ev) =>
                    {
                        item.SmsCountdown--;
                        item.OnPropertyChanged(nameof(item.SendSmsButtonText));
                        item.IsSendingSms = item.SmsCountdown > 0;
                        item.OnPropertyChanged(nameof(item.IsSendingSms));
                        if (item.SmsCountdown <= 0) timer.Stop();
                    };
                    timer.Start();
                }
            }
            catch (Exception ex)
            {
                item.LoginStatus = $"发送失败: {ex.Message}";
            }
            finally
            {
                item.IsSendingSms = false;
                item.OnPropertyChanged(nameof(item.IsSendingSms));
                item.OnPropertyChanged(nameof(item.LoginStatus));
            }
        }
    }

    private async void BtnSourceLogin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is VinSourceLoginItem item)
        {
            if (string.IsNullOrWhiteSpace(item.SmsCode))
            {
                item.LoginStatus = "请输入验证码";
                item.OnPropertyChanged(nameof(item.LoginStatus));
                return;
            }

            item.LoginStatus = "登录中...";
            item.OnPropertyChanged(nameof(item.LoginStatus));

            try
            {
                var ok = await _vinService.LoginSourceAsync(item.SourceName, item.Phone, item.SmsCode);
                if (ok)
                {
                    item.IsSourceLoggedIn = true;
                    item.LoginStatus = "";
                    item.OnPropertyChanged(nameof(item.IsSourceLoggedIn));
                    item.OnPropertyChanged(nameof(item.LoginStatus));
                    IsLoggedIn = _sourceLoginItems.Any(s => s.IsSourceLoggedIn);

                    SaveLastPhone(item.Phone);
                    RefreshSourceLoginStatus();

                    // 自动填充手机号到其他未登录数据源
                    foreach (var other in _sourceLoginItems.Where(s => s != item && !s.IsSourceLoggedIn))
                    {
                        if (string.IsNullOrEmpty(other.Phone))
                        {
                            other.Phone = item.Phone;
                            other.OnPropertyChanged(nameof(other.Phone));
                        }
                    }

                    if (_sourceLoginItems.All(s => s.IsSourceLoggedIn))
                        panelSourceLogin.Visibility = Visibility.Collapsed;

                    txtVinInput.Focus();
                }
                else
                {
                    item.LoginStatus = "登录失败，请检查验证码";
                }
            }
            catch (Exception ex)
            {
                item.LoginStatus = $"登录失败: {ex.Message}";
            }
            item.OnPropertyChanged(nameof(item.LoginStatus));
        }
    }

    private void SourceTag_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1) return;
        if (sender is FrameworkElement fe && fe.DataContext is VinSourceLoginItem item)
        {
            if (!item.IsSourceLoggedIn)
                panelSourceLogin.Visibility = Visibility.Visible;
        }
    }

    private void VehicleCard_CopyInfo(object sender, RoutedEventArgs e)
    {
        if (_currentVehicleInfo is not VinDecodeResult v || string.IsNullOrEmpty(v.Brand)) return;
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(v.Vin)) lines.Add($"车架号: {v.Vin}");
        if (!string.IsNullOrEmpty(v.Brand) || !string.IsNullOrEmpty(v.Series))
            lines.Add($"{v.Brand} {v.Series}".Trim());
        if (!string.IsNullOrEmpty(v.Models)) lines.Add($"车型: {v.Models}");
        if (!string.IsNullOrEmpty(v.YearRange)) lines.Add($"年款: {v.YearRange}");
        if (!string.IsNullOrEmpty(v.EngineModel)) lines.Add($"发动机: {v.EngineModel}");
        if (!string.IsNullOrEmpty(v.DisplacementWithT)) lines.Add($"排量: {v.DisplacementWithT}");
        if (!string.IsNullOrEmpty(v.ChassisCode4)) lines.Add($"底盘号: {v.ChassisCode4}");
        if (!string.IsNullOrEmpty(v.DriveMode)) lines.Add($"驱动: {v.DriveMode}");
        if (!string.IsNullOrEmpty(v.GearboxType)) lines.Add($"变速箱: {v.GearboxType}");
        if (lines.Count > 0)
        {
            // 裸 Win32 剪贴板（qp11 同款）：客户机装剪贴板监听软件时 OLE SetDataObject 会失败
            WinClipboard.SetText(string.Join(Environment.NewLine, lines));
        }
    }

    private void SourceTag_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2 && sender is FrameworkElement fe && fe.DataContext is VinSourceLoginItem item)
        {
            e.Handled = true;
            item.IsSourceLoggedIn = false;
            item.LoginStatus = "请重新登录";
            item.TokenExpiryText = "";
            item.SmsCode = "";
            item.OnPropertyChanged(nameof(item.IsSourceLoggedIn));
            item.OnPropertyChanged(nameof(item.LoginStatus));
            item.OnPropertyChanged(nameof(item.TokenExpiryText));
            item.OnPropertyChanged(nameof(item.SmsCode));
            panelSourceLogin.Visibility = Visibility.Visible;
            IsLoggedIn = _sourceLoginItems.Any(s => s.IsSourceLoggedIn);
        }
    }

    private void BtnCollapseSourcePanel_Click(object sender, RoutedEventArgs e)
    {
        panelSourceLogin.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region VIN查询

    private async void BtnQuery_Click(object sender, RoutedEventArgs e)
    {
        await QueryVinAsync();
    }

    private async void TxtVinInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Ctrl+V 粘贴车架号图片（2026-12-07 需求）：剪贴板含位图时拦截并走 OCR 流程，文本粘贴不干预
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && Clipboard.ContainsImage())
        {
            e.Handled = true;
            var png = TryGetClipboardImage();
            if (png != null)
                _ = SendImageAsync(png, "image/png", "剪贴板粘贴");
            return;
        }

        if (e.Key == Key.Enter && !IsQuerying)
        {
            e.Handled = true;
            await QueryVinAsync();
        }
    }

    private async Task QueryVinAsync(bool autoOpenPartList = false, bool addUserBubble = true)
    {
        // 防重入（2026-11-10 修复）：回车路径已有 IsQuerying 检查，但「查询」按钮没有——
        // 两次查询并发交错时，品秀数据源的解码 mjsid 会互相覆盖，导致匹配出上一个车架号的数据
        if (IsQuerying) return;

        var input = VinInput.Trim();
        if (input.Length == 0)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = "请输入17位VIN码或配件编号" });
            ScrollToBottom();
            return;
        }

        if (input.Length == 17)
            await QueryByVinAsync(input.ToUpperInvariant(), autoOpenPartList, addUserBubble);
        else
            await QueryByKeywordAsync(input);
    }

    /// <summary>VIN查询流程（17位VIN码）。addUserBubble=false：图片 OCR 自动查询场景不重发文字气泡
    /// （VIN 已在「识别到车架号」系统消息中展示，2026-12-07 用户反馈去重）。</summary>
    private async Task QueryByVinAsync(string vin, bool autoOpenPartList = false, bool addUserBubble = true)
    {
        if (addUserBubble)
            Messages.Add(new VinChatMessage { IsUser = true, Text = vin });
        VinInput = "";
        ScrollToBottom();

        IsQuerying = true;
        try
        {
            var loggedInSources = _vinService.GetLoggedInSources();
            if (loggedInSources.Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                RefreshSourceLoginStatus();
                ScrollToBottom();
                return;
            }

            // Step 1: VIN解码
            var vehicleInfo = await _vinService.DecodeVinAsync(vin);
            if (vehicleInfo == null)
            {
                var stillLoggedIn = _vinService.GetLoggedInSources();
                if (stillLoggedIn.Count == 0)
                {
                    Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                    RefreshSourceLoginStatus();
                }
                else
                {
                    Messages.Add(new VinChatMessage { IsUser = false, Text = "VIN解码失败，未找到车型信息" });
                }
                ScrollToBottom();
                return;
            }

            // Step 2: 获取适配配件（自动加载所有页）
            var firstPage = await _vinService.GetPartCardsAsync(vin, vehicleInfo, 1);

            if (firstPage == null && _vinService.GetLoggedInSources().Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                RefreshSourceLoginStatus();
                ScrollToBottom();
                return;
            }

            var allCategories = firstPage?.Categories ?? [];

            if (firstPage != null && firstPage.Current < firstPage.Pages)
            {
                for (int page = 2; page <= firstPage.Pages; page++)
                {
                    var nextPage = await _vinService.GetPartCardsAsync(vin, vehicleInfo, page);
                    if (nextPage == null) break;
                    foreach (var cat in nextPage.Categories)
                    {
                        var existing = allCategories.FirstOrDefault(c => c.TenantCategoryId == cat.TenantCategoryId);
                        if (existing != null)
                            existing.Products.AddRange(cat.Products);
                        else
                            allCategories.Add(cat);
                    }
                }
            }

            // Step 3: 匹配本地库存（委托给VinLocalMatchService）
            allCategories = MergeDisplayCategories(allCategories);   // 适配页分类合并（仅展示层，qp11 v2.2.57 移植）
            if (allCategories.Count > 0)
            {
                await _localMatchService.EnrichWithLocalDataAsync(allCategories.SelectMany(c => c.Products), vehicleInfo);
            }

            // Step 4: 添加系统消息气泡
            var msg = new VinChatMessage
            {
                IsUser = false,
                VehicleInfo = vehicleInfo,
                PartCategories = allCategories,
                Vin = vin
            };
            Messages.Add(msg);

            // Step 5: 检查各数据源错误
            if (_vinService is CompositeVinQueryService composite && composite.LastQueryErrors.Count > 0)
            {
                var errorParts = composite.LastQueryErrors.Select(kv => $"【{kv.Key}】{kv.Value}");
                Messages.Add(new VinChatMessage { IsUser = false, Text = "部分数据源查询异常: " + string.Join("; ", errorParts) });
                RefreshSourceLoginStatus();
            }
            _currentVin = vin;
            _currentVehicleInfo = vehicleInfo;

            // 2026-12-05 修正（取代 2026-11-01「查询成功即自动打开」口径）：VIN 窗口内手动发送车架号
            // 只进会话气泡，点结果卡片「配件汇总」再进适配页；仅外部发送（QueryFromExternal）成功后自动直开。
            // qp11 bug 修复移植：停留在旧适配页时查询结束自动切换到新结果（按最新查询归属传参）
            if (autoOpenPartList && allCategories.Count > 0)
            {
                ShowPartListView(allCategories, vin, vehicleInfo);
            }
            else
            {
                SyncPartListViewAfterQuery(allCategories);
            }
        }
        catch (Exception ex)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = $"查询失败: {ex.Message}" });
        }
        finally
        {
            IsQuerying = false;
            ScrollToBottom();
        }
    }

    /// <summary>按配件编号/型号/名称关键词搜索（不依赖VIN，全库搜索）</summary>
    private async Task QueryByKeywordAsync(string keyword)
    {
        Messages.Add(new VinChatMessage { IsUser = true, Text = keyword });
        VinInput = "";
        ScrollToBottom();

        IsQuerying = true;
        try
        {
            if (_vinService.GetLoggedInSources().Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                RefreshSourceLoginStatus();
                ScrollToBottom();
                return;
            }

            // 单次最多加载10页（150条），避免过短关键词命中全库时产生大量请求
            const int maxPages = 10;
            var firstPage = await _vinService.SearchByKeywordAsync(keyword, 1);

            if (firstPage == null && _vinService.GetLoggedInSources().Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                RefreshSourceLoginStatus();
                ScrollToBottom();
                return;
            }

            var allCategories = firstPage?.Categories ?? [];

            if (firstPage != null && firstPage.Current < firstPage.Pages)
            {
                var lastPage = Math.Min(firstPage.Pages, maxPages);
                for (int page = 2; page <= lastPage; page++)
                {
                    var nextPage = await _vinService.SearchByKeywordAsync(keyword, page);
                    if (nextPage == null) break;
                    foreach (var cat in nextPage.Categories)
                    {
                        var existing = allCategories.FirstOrDefault(c => c.TenantCategoryId == cat.TenantCategoryId);
                        if (existing != null)
                            existing.Products.AddRange(cat.Products);
                        else
                            allCategories.Add(cat);
                    }
                }
            }

            if (allCategories.Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = $"未找到编号/型号/名称包含\"{keyword}\"的配件" });
                ScrollToBottom();
                return;
            }

            // 标记命中的编号（UI高亮），并开启"适配车型"入口（仅编号搜索场景）
            foreach (var card in allCategories.SelectMany(c => c.Products))
            {
                card.IsModelHighlighted = !string.IsNullOrEmpty(card.Model)
                    && card.Model.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                card.ShowAdaptVehicle = true;
            }

            // 本地库存匹配（无车型上下文，跳过车型评分）
            allCategories = MergeDisplayCategories(allCategories);   // 适配页分类合并（仅展示层，qp11 v2.2.57 移植）
            await _localMatchService.EnrichWithLocalDataAsync(allCategories.SelectMany(c => c.Products), null);

            // 编号搜索不依赖车架号，先清空再切页/发消息，避免适配页顶部残留上一个车架号的车型信息（qp11 bug 修复移植）
            _currentVin = null;
            _currentVehicleInfo = null;

            Messages.Add(new VinChatMessage
            {
                IsUser = false,
                SearchKeyword = keyword,
                PartCategories = allCategories
            });
            SyncPartListViewAfterQuery(allCategories);

            if (_vinService is CompositeVinQueryService composite && composite.LastQueryErrors.Count > 0)
            {
                var errorParts = composite.LastQueryErrors.Select(kv => $"【{kv.Key}】{kv.Value}");
                Messages.Add(new VinChatMessage { IsUser = false, Text = "部分数据源查询异常: " + string.Join("; ", errorParts) });
                RefreshSourceLoginStatus();
            }
        }
        catch (Exception ex)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = $"查询失败: {ex.Message}" });
        }
        finally
        {
            IsQuerying = false;
            ScrollToBottom();
        }
    }

    /// <summary>展开/收起某个配件的适配车型（首次点击时才请求）</summary>
    private async void AdaptVehicle_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not VinPartCard card) return;
        e.Handled = true;

        if (fe.Parent is not StackPanel infoPanel) return;
        var box = infoPanel.Children.OfType<Border>().FirstOrDefault(b => b.Name == "adaptBox");
        if (box == null) return;

        // 已加载过则仅切换显隐
        if (box.Tag is true)
        {
            box.Visibility = box.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            return;
        }

        var textBlock = box.Child as TextBlock;
        box.Visibility = Visibility.Visible;
        if (textBlock != null) textBlock.Text = "加载中...";

        try
        {
            var brands = await _vinService.GetAdaptVehiclesAsync(card.Id);
            if (textBlock != null)
            {
                textBlock.Text = brands.Count == 0
                    ? "暂无适配车型数据"
                    : string.Join("\n", brands.Select(b =>
                        $"{b.BrandName}：{string.Join(" / ", b.Vehicles.Select(v => v.DisplayText).Distinct())}"));
            }
            box.Tag = true;
        }
        catch (Exception ex)
        {
            if (textBlock != null) textBlock.Text = $"加载失败: {ex.Message}";
        }
    }

    /// <summary>添加配件到销售明细（qp11 SellEditDialog 环节由新系统 SaleControl.AddExternalPartAsync →
    /// SaleViewModel.AddLineViaDialogAsync 内部的 SaleLineEditDialog 替代，不重复弹编辑窗）</summary>
    public void AddPartToSellDetail(VinPartCard card)
    {
        if (!card.IsLocalMatched || card.LocalPartId == null)
        {
            MessageBox.Show("该配件未匹配到本地库存，无法添加", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // qp11 由 DI 传入 MainWindow → 新系统从 Application.Current.MainWindow 取
        var mainWindow = Application.Current.MainWindow as MainWindow;
        var saleControl = mainWindow?.GetActiveSaleControl();
        if (saleControl == null)
        {
            MessageBox.Show("请先打开销售开单页面后再添加配件", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        VinLocalMatch selected;
        if (card.LocalCandidates.Count > 1)
        {
            var selectDlg = new VinCandidateSelectWindow(card.LocalCandidates, card.Model ?? "");
            selectDlg.Owner = this;
            if (selectDlg.ShowDialog() != true || selectDlg.SelectedItem == null)
                return;
            selected = selectDlg.SelectedItem;
        }
        else
        {
            selected = card.LocalCandidates[0];
        }

        AddSelectedPartToSale(saleControl, selected);
    }

    /// <summary>把选中的本地匹配候选加入新系统销售开单明细。
    /// 修复（2026-10-30 bug）：原直接以 VinLocalMatch 手拼 PartItem 缺 Cp/Posi/Unit/Oprb，导致明细区编码、货位列空白；
    /// 现按零件号回查 tbisto 真实批次行（与正常开单搜索 Db.Parts.SearchAsync 同链路），取库存最多的批次带入完整字段。</summary>
    private async void AddSelectedPartToSale(SaleControl saleControl, VinLocalMatch selected)
    {
        try
        {
            var part = await LoadStockBatchAsync(selected);
            await saleControl.AddExternalPartAsync(part);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"添加配件失败: {ex.Message}", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>按零件号查 tbisto 批次行取完整 PartItem（cp/posi/unit/oprb）；同号多批次取库存最大；查不到回退手拼行</summary>
    private static async Task<Domain.Parts.PartItem> LoadStockBatchAsync(VinLocalMatch selected)
    {
        var nno = (selected.PartNo ?? "").Trim();
        if (nno.Length > 0)
        {
            var result = await Db.Parts.SearchAsync(
                AppSession.DeptNo, cp: nno, na1: null, ty: null,
                new Domain.Common.PagedRequest { Page = 1, PageSize = Domain.Common.PagedRequest.MaxPageSize },
                fillLastIprj: false);
            var batch = result.Items
                .Where(p => string.Equals(p.Nno?.Trim(), nno, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.Kcamount)
                .FirstOrDefault();
            if (batch != null) return batch;
        }

        // 回退：库存行查不到（如其他部门）时保留原字段
        return new Domain.Parts.PartItem
        {
            Id = (int)selected.PartId,
            Nno = selected.PartNo ?? "",
            Na1 = selected.Name ?? "",
            Ty = selected.CarType ?? "",
            Kcamount = selected.StockAmount,
        };
    }

    private void BtnAddPart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is VinPartCard card)
            AddPartToSellDetail(card);
    }

    private void BtnAddPartItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is VinPartCard card)
            AddPartToSellDetail(card);
    }

    private void PartImg_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is VinPartCard card && card.ImgUrlList.Count > 0)
        {
            e.Handled = true;
            var viewer = new VinImageViewerWindow(card.ImgUrlList);
            viewer.Owner = this;
            viewer.Show();
        }
    }

    private void BtnPartSummary_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var msg = fe.DataContext as VinChatMessage;
        if (msg?.PartCategories == null || msg.PartCategories.Count == 0) return;
        // 入口一：点击聊天流里的结果气泡打开适配页——用消息自带归属（修复切换车架号后顶部信息串车）
        ShowPartListView(msg.PartCategories, msg.Vin, msg.VehicleInfo);
    }

    /// <summary>入口二：查询结束后停留在旧适配页时自动切换——用最新查询归属（qp11 bug 修复移植）。</summary>
    private void SyncPartListViewAfterQuery(List<VinPartCategoryGroup>? categories)
    {
        if (!_isShowingPartList) return;
        BackToChatView();
        if (categories != null && categories.Count > 0)
            ShowPartListView(categories, _currentVin, _currentVehicleInfo);
    }

    /// <summary>打开适配列表页。归属（vin/vehicleInfo）必须由调用方传入——点击历史气泡时用消息自带归属，
    /// 查询后切页用最新查询归属；适配页顶部信息与复制输出永远跟随当前展示列表的归属（qp11 bug 修复移植）。</summary>
    private void ShowPartListView(List<VinPartCategoryGroup> categories, string? vin, VinDecodeResult? vehicleInfo)
    {
        _currentPartCategories = categories;
        _isShowingPartList = true;
        _displayedVin = vin;
        _displayedVehicleInfo = vehicleInfo;

        var all = categories.SelectMany(c => c.Products).ToList();
        var allMatched = all.Count(p => p.IsLocalMatched);

        lstPartCategories.Items.Clear();
        lstPartCategories.Items.Add(new VinCategoryNavItem
        {
            DisplayName = $"全部 ({allMatched}/{all.Count})",
            Products = all
        });
        foreach (var cat in categories)
        {
            var matched = cat.Products.Count(p => p.IsLocalMatched);
            lstPartCategories.Items.Add(new VinCategoryNavItem
            {
                DisplayName = $"{cat.CategoryName} ({matched}/{cat.Products.Count})",
                Products = cat.Products
            });
        }
        lstPartCategories.SelectedIndex = 0;

        txtPartListSummary.Text = $"共 {all.Count} 个配件，已匹配 {allMatched} 个本地库存";
        // 复制按钮仅在 VIN 查询结果页显示（编号搜索无车架号信息可复制，qp11 v2.2.57 移植）
        btnCopyPartList.Visibility = string.IsNullOrEmpty(vin) ? Visibility.Collapsed : Visibility.Visible;
        UpdateVinInfoBar();
        partListPanel.Visibility = Visibility.Visible;
    }

    /// <summary>适配页顶部车架号信息区（2026-12-05 需求）：显示当前展示适配列表归属的 VIN 解码信息
    /// （取 _displayedVehicleInfo 而非最后一次查询——qp11 bug 修复移植：切换车架号/打开历史气泡时不再串车）；
    /// 编号搜索无车型上下文时整区隐藏。</summary>
    private void UpdateVinInfoBar()
    {
        var vi = _displayedVehicleInfo;
        if (vi == null)
        {
            vinInfoBar.Visibility = Visibility.Collapsed;
            return;
        }
        vinInfoBar.Visibility = Visibility.Visible;

        var tb = TxtVinInfo;
        tb.Inlines.Clear();

        // 车架号打头（加粗主色），其后 品牌/车系、车型、年款、排量、发动机（空值字段跳过）
        tb.Inlines.Add(new System.Windows.Documents.Run("  车架号：") { Foreground = InfoLabelBrush });

        // 蓝色车架号做成可点击链接（qp11 v2.2.57 移植）：点击复制 VIN 并弹悬浮气泡提示
        var vinLink = new System.Windows.Documents.Hyperlink(
            new System.Windows.Documents.Run(vi.Vin) { Foreground = InfoVinLinkBrush, FontWeight = FontWeights.Bold })
        {
            Foreground = InfoVinLinkBrush,
            TextDecorations = null,
            Cursor = Cursors.Hand,
        };
        vinLink.Click += VinLink_Click;
        tb.Inlines.Add(vinLink);
        AddVinInfoField(tb, "品牌/车系：", string.Join(" ", new[] { vi.Brand, vi.Series }.Where(s => !string.IsNullOrWhiteSpace(s))));
        AddVinInfoField(tb, "车型：", vi.Models);
        AddVinInfoField(tb, "年款：", vi.YearRange);
        AddVinInfoField(tb, "排量：", vi.DisplacementWithT);
        AddVinInfoField(tb, "发动机：", vi.EngineModel);
        AddVinInfoField(tb, "底盘号：", vi.ChassisCode4);
    }

    private void AddVinInfoField(System.Windows.Controls.TextBlock tb, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        tb.Inlines.Add(new System.Windows.Documents.Run("　" + label) { Foreground = InfoLabelBrush });
        tb.Inlines.Add(new System.Windows.Documents.Run(value) { Foreground = InfoValueBrush });
    }

    private void BackToChatView()
    {
        if (!_isShowingPartList) return;
        _isShowingPartList = false;
        partListPanel.Visibility = Visibility.Collapsed;
    }

    private void BtnPartListBack_Click(object sender, RoutedEventArgs e)
    {
        BackToChatView();
    }

    /// <summary>
    /// 拦截分类点击（qp11 v2.2.57 移植）：Shift（或 Shift+Ctrl 等）交给 Multiple 模式原生 toggle（加入/移出选中）；
    /// 无 Shift 的点击（含 Ctrl，Ctrl 不再有特殊行为）替换为仅选中该分类。
    /// </summary>
    private void LstPartCategories_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isShowingPartList) return;
        var container = ItemsControl.ContainerFromElement(lstPartCategories, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container == null) return;
        if (container.DataContext is not VinCategoryNavItem item) return;

        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            return;   // 放行：Multiple 模式原生点击 toggle

        e.Handled = true;
        _syncingCategorySelection = true;
        try
        {
            lstPartCategories.SelectedItems.Clear();
            lstPartCategories.SelectedItems.Add(item);
        }
        finally { _syncingCategorySelection = false; }
    }

    private bool _syncingCategorySelection;

    private void LstPartCategories_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isShowingPartList) return;
        if (!_syncingCategorySelection)
        {
            // 延迟到 ListBox 完成本次内部选区更新之后再移除「全部」，避免与进行中的选择操作冲突
            Dispatcher.BeginInvoke(new Action(EnforceAllExclusiveSelection),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        // 显示：优先最后一个非「全部」选中项（enforce 前的即时反馈），仅选「全部」时显示全部
        var item = lstPartCategories.SelectedItems.OfType<VinCategoryNavItem>()
            .LastOrDefault(i => !i.DisplayName.StartsWith("全部"))
            ?? lstPartCategories.SelectedItem as VinCategoryNavItem;
        if (item != null)
        {
            // DisplayName 形如 "减震器附件 (5/6)"，截掉计数后缀取纯分类名
            var catName = item.DisplayName;
            var idx = catName.LastIndexOf(" (");
            if (idx > 0) catName = catName[..idx];
            icPartItems.ItemsSource = BuildPartDisplayList(item.Products, catName);
        }
    }

    /// <summary>「全部」为独占项：Shift toggle 多选中包含「全部」时自动取消其选中，仅保留具体分类。
    /// ⚠ 多选 ListBox 下严禁对 SelectedItem 赋值——单选语义会清空其他所有选中项（选区塌缩根因）。</summary>
    private void EnforceAllExclusiveSelection()
    {
        if (_syncingCategorySelection) return;
        if (lstPartCategories.SelectedItems.Count <= 1) return;

        var allItem = lstPartCategories.Items.OfType<VinCategoryNavItem>()
            .FirstOrDefault(i => i.DisplayName.StartsWith("全部"));
        if (allItem == null || !lstPartCategories.SelectedItems.Contains(allItem)) return;

        _syncingCategorySelection = true;
        try
        {
            lstPartCategories.SelectedItems.Remove(allItem);
        }
        finally { _syncingCategorySelection = false; }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isShowingPartList)
        {
            e.Handled = true;
            BackToChatView();
        }
    }

    public async Task QueryFromExternal(string vin)
    {
        // 2026-11-01 需求：窗口正停留在旧配件列表时，新查询先切回会话视图（外部发送成功后自动直开新结果列表）
        BackToChatView();
        VinInput = vin;
        Activate();
        txtVinInput.Focus();
        await QueryVinAsync(autoOpenPartList: true);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ScrollToBottom()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (FindName("scrollViewer") is ScrollViewer sv)
                sv.ScrollToEnd();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    #endregion

    #region 适配页展示增强（分类合并/复制/VIN链接，qp11 v2.2.57 移植 2026-12-08）

    // ===== 适配页分类合并（仅改桌面端展示，不影响机器人） =====
    /// <summary>318car 原分类名 → 合并后目标分类名</summary>
    private static readonly Dictionary<string, string> CategoryMergeMap = new(StringComparer.Ordinal)
    {
        ["前平衡杆"] = "稳定杆球头",
        ["后平衡杆"] = "稳定杆球头",
        ["内球头"] = "转向拉杆球头",
        ["外球头"] = "转向拉杆球头",
        ["前控制臂球头"] = "控制臂",
        ["前控制臂"] = "控制臂",
        ["前减振器"] = "恒稳减震器/总成",
        ["后减振器"] = "恒稳减震器/总成",
        ["前减震器"] = "四川减震器",
        ["后减震器"] = "四川减震器",
        ["OPT前减震器"] = "OPT减震器",
        ["OPT后减震器"] = "OPT减震器",
        ["前轮毂轴承"] = "轮毂单元",
        ["前轮毂单元"] = "轮毂单元",
        ["后轮毂单元"] = "轮毂单元",
        ["后轮毂轴承"] = "轮毂单元",
        ["轮胎螺帽"] = "轮毂单元",
        ["轮胎螺杆"] = "轮毂单元",
        ["轮胎螺丝"] = "轮毂单元",
        ["油底壳螺丝"] = "轮毂单元",
        ["后避震修理包"] = "减震器附件",
        ["减震器附件"] = "减震器附件",
        ["平面轴承"] = "减震器附件",
        ["前减振器顶胶"] = "减震器附件",
        ["前平衡杆胶套"] = "稳定杆衬套",
        ["后平衡杆胶套"] = "稳定杆衬套",
        ["稳定杆衬套"] = "稳定杆衬套",
    };

    /// <summary>按产品品牌路由合并目标（分类里混放品牌时兜底），非减振器分类走分类名映射。
    /// ⚠ 非对应品牌必须显式 return sourceName，掉到字典兜底会被错误合并。</summary>
    private static string ResolveMergeTarget(string sourceName, VinPartCard card)
    {
        var brand = card.TenantBrandName ?? "";
        switch (sourceName)
        {
            case "前减振器" or "后减振器" or "前减震器" or "后减震器":
                if (brand.Contains("日昭")) return "四川减震器";
                if (brand.Contains("恒稳") || brand.Contains("HW")) return "恒稳减震器/总成";
                break;   // 品牌无法识别时按分类名兜底
            case "前平衡杆" or "后平衡杆":
                if (brand.Contains("携豹")) return "稳定杆球头";
                return sourceName;   // 非携豹不合并，保持原分类
        }
        return CategoryMergeMap[sourceName];
    }

    /// <summary>合并分类内的小分类标签：默认取原分类名；前/后平衡杆按产品名区分（同一分类里混装前后产品）</summary>
    private static string ResolveSubLabel(string sourceName, VinPartCard card)
    {
        if (sourceName is "前平衡杆" or "后平衡杆")
        {
            var text = $"{card.Model} {card.Name}";
            if (text.Contains("后平衡杆")) return "后平衡杆球头";
            if (text.Contains("前平衡杆")) return "前平衡杆球头";
        }
        return sourceName;
    }

    /// <summary>合并同目标分类并保持首次出现顺序，原分类名不在映射表内的不动；
    /// 合并后的卡片带 SubCategory 标签供列表小分类分组展示（Products 不含标题行——统计/复制/匹配不受影响）</summary>
    private static List<VinPartCategoryGroup> MergeDisplayCategories(List<VinPartCategoryGroup> categories)
    {
        if (categories.Count == 0) return categories;

        var result = new List<VinPartCategoryGroup>();
        var mergedIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var cat in categories)
        {
            var name = cat.CategoryName ?? "";
            if (!CategoryMergeMap.ContainsKey(name))
            {
                result.Add(cat);
                continue;
            }

            foreach (var card in cat.Products)
            {
                var target = ResolveMergeTarget(name, card);
                if (!mergedIndex.TryGetValue(target, out var idx))
                {
                    mergedIndex[target] = result.Count;
                    result.Add(new VinPartCategoryGroup
                    {
                        TenantCategoryId = cat.TenantCategoryId,
                        CategoryName = target
                    });
                    idx = result.Count - 1;
                }
                if (target != name)
                    card.SubCategory = ResolveSubLabel(name, card);
                result[idx].Products.Add(card);
            }
        }

        return result;
    }

    /// <summary>配件列表展示：带 SubCategory 的卡片按小分类分组（组间插标题行，标题与分类名相同时省略），
    /// 无标签的直接已匹配优先排序</summary>
    private static List<VinPartCard> BuildPartDisplayList(List<VinPartCard> products, string categoryName)
    {
        if (!products.Any(p => !string.IsNullOrEmpty(p.SubCategory)))
            return products.OrderByDescending(p => p.IsLocalMatched).ToList();

        var groups = new List<KeyValuePair<string, List<VinPartCard>>>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in products)
        {
            var sub = p.SubCategory ?? "";
            if (!index.TryGetValue(sub, out var i))
            {
                index[sub] = groups.Count;
                groups.Add(new(sub, new List<VinPartCard>()));
                i = groups.Count - 1;
            }
            groups[i].Value.Add(p);
        }

        var list = new List<VinPartCard>();
        foreach (var g in groups)
        {
            if (g.Key.Length > 0 && g.Key != categoryName)
                list.Add(new VinPartCard { IsSubHeader = true, SubHeaderName = g.Key });
            list.AddRange(g.Value.OrderByDescending(p => p.IsLocalMatched));
        }
        return list;
    }

    // ===== 复制按钮（车架号信息 + 选中分类清单，Win32 剪贴板） =====

    /// <summary>
    /// 组装完整车型名：品牌 + 系列/车型去重（qp11 bug 修复移植）。车型(Models)已包含系列(Series)时只显示车型，
    /// 避免出现「广汽埃安 Aion Aion S PLUS」这类重复；车型为空回退系列。
    /// </summary>
    private static string BuildVehicleDisplayName(VinDecodeResult v)
    {
        var series = v.Series ?? "";
        var models = v.Models ?? "";

        var modelPart = models;
        if (string.IsNullOrEmpty(modelPart))
        {
            modelPart = series;
        }
        else if (!string.IsNullOrEmpty(series) && !models.StartsWith(series, StringComparison.Ordinal))
        {
            modelPart = series + models;
        }

        return $"{v.Brand}{modelPart}";
    }

    /// <summary>复制按钮：Win32 剪贴板复制车架号信息 + 当前选中分类的配件清单</summary>
    private void BtnCopyPartList_Click(object sender, RoutedEventArgs e)
    {
        var text = BuildCopyText();
        if (string.IsNullOrEmpty(text)) return;

        WinClipboard.SetText(text);

        // 按钮短暂显示"已复制"反馈
        if (sender is Button btn)
        {
            btn.Content = "已复制";
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            timer.Tick += (s, ev) => { btn.Content = "复制"; timer.Stop(); };
            timer.Start();
        }
    }

    /// <summary>
    /// 组装复制文本：车架号信息三行 + 分隔线 + 选中分类的配件清单（选「全部」时仅车架号信息）。
    /// 空字段自动省略。车架号/车型信息取适配页当前展示的归属（_displayedVin/_displayedVehicleInfo）。
    /// </summary>
    private string? BuildCopyText()
    {
        if (_displayedVehicleInfo is not VinDecodeResult v || string.IsNullOrEmpty(_displayedVin)) return null;

        var lines = new List<string> { $"车架号:{_displayedVin}" };

        // 第二行：完整车型名（品牌+系列/车型去重，修复 Aion S PLUS 只显示 Aion 的缺失）+ 年款
        var line2 = string.Join(" ", new[]
            {
                BuildVehicleDisplayName(v),
                string.IsNullOrEmpty(v.YearRange) ? "" : $"年款:{v.YearRange}",
            }.Where(s => !string.IsNullOrEmpty(s)));
        if (line2.Length > 0) lines.Add(line2);

        // 第三行：发动机 / 排量 / 底盘号 / 驱动 / 变速箱
        var line3 = string.Join(" ", new[]
            {
                string.IsNullOrEmpty(v.EngineModel) ? "" : $"发动机:{v.EngineModel}",
                string.IsNullOrEmpty(v.DisplacementWithT) ? "" : $"排量:{v.DisplacementWithT}",
                string.IsNullOrEmpty(v.ChassisCode4) ? "" : $"底盘号:{v.ChassisCode4}",
                string.IsNullOrEmpty(v.DriveMode) ? "" : $"驱动:{v.DriveMode}",
                string.IsNullOrEmpty(v.GearboxType) ? "" : $"变速箱:{v.GearboxType}",
            }.Where(s => !string.IsNullOrEmpty(s)));
        if (line3.Length > 0) lines.Add(line3);

        // 选中具体分类（Shift 多选，非「全部」）时追加分隔线 + 各分类配件清单
        var selectedCats = lstPartCategories.SelectedItems.OfType<VinCategoryNavItem>()
            .Where(i => i.Products.Count > 0 && !i.DisplayName.StartsWith("全部"))
            .ToList();
        if (selectedCats.Count > 0)
        {
            lines.Add("-------------------------------");
            for (int i = 0; i < selectedCats.Count; i++)
            {
                var item = selectedCats[i];

                // DisplayName 形如 "半轴 (3/5)"，截掉计数后缀取分类名
                var name = item.DisplayName;
                var idx = name.LastIndexOf(" (");
                if (idx > 0) name = name[..idx];

                lines.Add($"*********{name}*********");
                foreach (var p in item.Products)
                {
                    var partLine = string.Join(" ", new[]
                        {
                            p.Model ?? "",
                            p.Name ?? "",
                            p.InstallationLocation ?? "",
                        }.Where(s => !string.IsNullOrEmpty(s)));
                    if (partLine.Length > 0) lines.Add(partLine);
                }
                if (i < selectedCats.Count - 1) lines.Add("");   // 分类块之间空行分隔
            }
            lines.Add("");
            lines.Add("『请核实车架号与实车是否一致，适配数据仅供参考，如有差异请及时反馈』");
        }

        return string.Join(Environment.NewLine, lines);
    }

    // ===== 蓝色车架号点击复制 + 悬浮气泡 =====

    /// <summary>点击蓝色车架号：复制 17 位 VIN 并弹出"车架号已复制"悬浮气泡。
    /// 复制的是适配页当前展示的车架号（_displayedVin）——打开历史结果气泡时不能复制成最后一次查询的值。</summary>
    private void VinLink_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_displayedVin)) return;
        WinClipboard.SetText(_displayedVin);
        ShowCopyHint(TxtVinInfo, "车架号已复制");
        e.Handled = true;
    }

    private System.Windows.Controls.Primitives.Popup? _copyHintPopup;
    private System.Windows.Threading.DispatcherTimer? _copyHintTimer;

    /// <summary>悬浮气泡提示（复用单例，1.5 秒自动关闭）</summary>
    private void ShowCopyHint(System.Windows.FrameworkElement target, string text)
    {
        if (_copyHintPopup == null)
        {
            _copyHintPopup = new System.Windows.Controls.Primitives.Popup
            {
                Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
                AllowsTransparency = true,
                StaysOpen = true,
            };
            var border = new System.Windows.Controls.Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x32)),
                CornerRadius = new System.Windows.CornerRadius(4),
                Padding = new System.Windows.Thickness(12, 6, 12, 6),
            };
            border.Child = new System.Windows.Controls.TextBlock
            {
                Text = text,
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 12,
            };
            _copyHintPopup.Child = border;
            _copyHintTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _copyHintTimer.Tick += (s, ev) =>
            {
                _copyHintTimer!.Stop();
                _copyHintPopup!.IsOpen = false;
            };
        }

        _copyHintPopup.PlacementTarget = target;
        _copyHintPopup.IsOpen = false;
        _copyHintPopup.IsOpen = true;
        _copyHintTimer!.Stop();
        _copyHintTimer.Start();
    }

    #endregion

    #region VIN图片识别（大模型 OCR，2026-12-07 需求）

    private bool _ocrBusy;

    /// <summary>主窗 VIN 快捷框图片入口（2026-12-07 需求）：粘贴/拖入的图片经此进入完整 OCR 流程
    /// （窗口自动打开并显示图片气泡 + 识别 + 自动查询），复用窗口内 SendImageAsync 全部逻辑。</summary>
    public Task SendImageExternalAsync(byte[] bytes, string mime, string originDesc)
        => SendImageAsync(bytes, mime, originDesc, autoOpenPartList: true);   // 主窗 VIN 框发送：识别后自动开适配页

    /// <summary>读取剪贴板位图并编码为 PNG（主窗快捷框 Ctrl+V 粘贴图片用）；无图片返回 null。
    /// 两个已知坑（2026-12-07 实测）：
    /// ①Clipboard.GetImage() 返回 InteropBitmap 直接编码偶发像素异常 → 先 WriteableBitmap 同步拷贝；
    /// ②剪贴板 DIB 的 alpha 通道为 0 → BGRA 直转 PNG 全透明（气泡空白+OCR 收到全透明图）→ 必须转 Bgr24 丢弃 alpha。</summary>
    public static byte[]? TryGetClipboardImage()
    {
        try
        {
            if (!Clipboard.ContainsImage()) return null;
            var img = Clipboard.GetImage();
            if (img == null) return null;
            BitmapSource safe = img;
            try { safe = new WriteableBitmap(img); }   // 同步拷贝像素（失败回退原引用）
            catch { /* 用原引用 */ }
            try { safe = new FormatConvertedBitmap(safe, System.Windows.Media.PixelFormats.Bgr24, null, 0); }   // 丢 alpha 防全透明
            catch { /* 格式不变 */ }
            var png = EncodeBitmap(safe, new PngBitmapEncoder());
            QPGL.Infrastructure.DebugLog.Log($"[VinImg] clipboard encode png bytes={png.Length} fmt={safe.Format}");
            return png;
        }
        catch (Exception ex)
        {
            QPGL.Infrastructure.DebugLog.Log($"[VinImg] clipboard encode FAILED: {ex.Message}");
            return null;   // 剪贴板占用等 COM 异常静默
        }
    }

    /// <summary>从拖放事件中取首个图片文件（bmp 自动转 png）；非图片返回 null。</summary>
    public static async Task<(byte[] Bytes, string Mime, string FileName)?> TryGetImageFromDropFilesAsync(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
        var files = (string[]?)e.Data.GetData(DataFormats.FileDrop) ?? [];
        var file = files.FirstOrDefault(f => IsImageExtension(Path.GetExtension(f)));
        if (file == null) return null;
        var (bytes, mime) = await LoadImageFileAsync(file);
        return (bytes, mime, Path.GetFileName(file));
    }

    /// <summary>📷 图片按钮：文件选择 → 校验 → OCR → 自动查询（原有手动输入路径不受影响）。</summary>
    private async void BtnImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择车架号图片",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var (bytes, mime) = await LoadImageFileAsync(dlg.FileName);
            await SendImageAsync(bytes, mime, Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = $"读取图片失败：{ex.Message}" });
            ScrollToBottom();
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = (string[]?)e.Data.GetData(DataFormats.FileDrop) ?? [];
        var file = files.FirstOrDefault(f => IsImageExtension(Path.GetExtension(f)));
        if (file == null)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = "请拖入图片文件（png/jpg/webp/gif/bmp）" });
            ScrollToBottom();
            return;
        }
        try
        {
            var (bytes, mime) = await LoadImageFileAsync(file);
            await SendImageAsync(bytes, mime, Path.GetFileName(file));
        }
        catch (Exception ex)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = $"读取图片失败：{ex.Message}" });
            ScrollToBottom();
        }
    }

    /// <summary>
    /// 图片 OCR 全流程：用户气泡（缩略图+来源）→ 本地 RapidOcrNet 识别 →
    /// 失败兜底提示（保留手动输入路径）/ 成功显示 VIN 并查询。
    /// 2026-12-07 用户拍板：①仅本地模型识别，云端大模型/图床链路已整体移除；
    /// ②autoOpenPartList 仅主窗 VIN 框发送为 true（自动开适配页），窗口内发送不自动切页。
    /// </summary>
    private async Task SendImageAsync(byte[] bytes, string mime, string originDesc, bool autoOpenPartList = false)
    {
        // autoOpenPartList：仅主窗 VIN 框发送（SendImageExternalAsync）传 true；窗口内发送只识别+查询，不自动切适配页
        if (_ocrBusy || IsQuerying)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = "当前有识别/查询进行中，请稍候再发送图片。" });
            ScrollToBottom();
            return;
        }

        // 图片格式校验（mime 白名单 + 大小上限）
        var invalid = VinImageSupport.ValidateImage(bytes, mime);
        if (invalid != null)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = $"图片无效：{invalid}" });
            ScrollToBottom();
            return;
        }
        QPGL.Infrastructure.DebugLog.Log($"[VinImg] send src=\"{originDesc}\" mime={mime} bytes={bytes.Length}");

        _ocrBusy = true;
        try
        {
            // 用户气泡：缩略图 + 来源说明
            Messages.Add(new VinChatMessage
            {
                IsUser = true,
                Text = $"车架号图片（{originDesc}）",
                ImageBytes = bytes,
                ImageMime = mime,
                ImagePreview = CreateThumbnail(bytes),
            });
            ScrollToBottom();

            var busyMsg = new VinChatMessage { IsUser = false, Text = "正在本地识别车架号…" + (LocalVinOcrEngine.IsEngineReady ? "" : "（首次需加载模型，稍慢）") };
            Messages.Add(busyMsg);
            ScrollToBottom();

            // 本地 PaddleOCR（2026-12-07 换方案）：离线小模型，秒级返回，无云端依赖
            var local = await Task.Run(() => LocalVinOcrEngine.Recognize(bytes));
            QPGL.Infrastructure.DebugLog.Log($"[VinImg] local ocr ok={local.Success} vin={local.Vin} err={local.Error} raw={local.RawText}");

            busyMsg.Text = local.Success
                ? $"✅ 识别到车架号：{local.Vin}，正在查询…"
                : $"❌ 车架号识别失败：{local.Error}\n可重新拍摄更清晰的图片，或手动输入车架号查询。";
            ScrollToBottom();

            if (local.Success)
            {
                VinInput = local.Vin!;
                await QueryVinAsync(autoOpenPartList: autoOpenPartList, addUserBubble: false);   // VIN 已在识别消息中，不重发文字气泡
            }
        }
        finally
        {
            _ocrBusy = false;
        }
    }

    // ---------- 图片读取/编码辅助 ----------

    private static bool IsImageExtension(string ext) => ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp";

    /// <summary>读文件 → 非空校验 → bmp 统一转 png（视觉接口白名单不含 bmp）。返回字节与 mime。</summary>
    private static async Task<(byte[] Bytes, string Mime)> LoadImageFileAsync(string path)
    {
        var mime = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => throw new InvalidOperationException("不支持的图片格式"),
        };
        var bytes = await File.ReadAllBytesAsync(path);
        if (bytes.Length == 0) throw new InvalidOperationException("图片文件为空");
        if (mime == "image/bmp")
            (bytes, mime) = (EncodeBitmap(BitmapFrame.Create(new MemoryStream(bytes)), new PngBitmapEncoder()), "image/png");
        return (bytes, mime);
    }

    /// <summary>BitmapFrame → 指定编码器字节。</summary>
    private static byte[] EncodeBitmap(BitmapSource source, BitmapEncoder encoder)
    {
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>气泡缩略图（DecodePixelWidth 320，控制内存）。解码失败降级为原尺寸帧，仍失败返回 null（气泡隐藏图片区）。</summary>
    private static System.Windows.Media.ImageSource? CreateThumbnail(byte[] bytes)
    {
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 320;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch (Exception ex)
        {
            QPGL.Infrastructure.DebugLog.Log($"[VinImg] thumbnail DecodePixelWidth failed: {ex.Message}");
            try
            {
                var frame = BitmapFrame.Create(new MemoryStream(bytes), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                frame.Freeze();
                return frame;
            }
            catch (Exception ex2)
            {
                QPGL.Infrastructure.DebugLog.Log($"[VinImg] thumbnail fallback failed: {ex2.Message}");
                return null;
            }
        }
    }

    #endregion
}
