using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Application.Settings;
using Launcher.Desktop;

namespace Launcher.App.ViewModels;

/// <summary>命令条上的胶囊（筛选 / 密度 / 视图）。IsActive 由 ViewModel 统一同步。</summary>
public sealed partial class HomeChip(string key, string label, string? iconKind = null) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    /// <summary>图标按钮用的图标 Kind（视图切换）；null 表示这一项仍用文字胶囊。</summary>
    public string? IconKind { get; } = iconKind;
    [ObservableProperty] private bool _isActive;
    public override string ToString() => Label;
}

/// <summary>页面底部「动效规格」卡的一行：标题 / 时长缓动 / 变换属性。</summary>
public sealed record HomeMotionSpecItem(string Title, string Tokens, string Transform);

public sealed partial class LibraryEntry
{
    public string LoaderBadgeText => Instance.LoaderName is { Length: > 0 } loader ? loader : Instance.IsModpack ? "整合包" : "原版";
    public string VersionBadgeText => Instance.BaseVersion;

    /// <summary>上次游玩：演示稿的相对时间；没有记录时如实显示「—」。</summary>
    public string LastPlayedText => FormatRelativeTime(LastPlayed, DateTimeOffset.Now);
    /// <summary>排序键：没有记录排到最前（升序时最先出现）。</summary>
    public long LastPlayedKey => LastPlayed?.UtcTicks ?? long.MinValue;

    /// <summary>实例目录的真实字节数；null 表示还没统计出来（目录不存在 / 正在后台扫描）。</summary>
    [ObservableProperty] private long? _sizeBytes;
    /// <summary>占用：按真实字节数格式化，没有数据时显示「—」。</summary>
    public string SizeText => SizeBytes is { } bytes ? FormatSize(bytes) : "—";
    /// <summary>排序键：按真实字节数排，未知排到最后（降序时最后出现）。</summary>
    public long SizeKey => SizeBytes ?? long.MinValue;
    partial void OnSizeBytesChanged(long? value)
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(SizeKey));
    }

    /// <summary>加载器徽标底色：每种加载器一个颜色，未知 / 整合包用中性色。</summary>
    public Avalonia.Media.IBrush LoaderBadgeBackground => LoaderBadgeBackgroundFor(LoaderBadgeText);
    /// <summary>加载器徽标文字色：与底色同色系加深一档（演示稿的 *-ink）。</summary>
    public Avalonia.Media.IBrush LoaderBadgeForeground => LoaderBadgeForegroundFor(LoaderBadgeText);

    [ObservableProperty] private bool _isHomeChecked;
    [ObservableProperty] private bool _isHomeCurrent;
    [ObservableProperty] private bool _isHomeExpanded;
    /// <summary>该实例的游戏进程是否在运行（读 _running，不新增业务状态）。</summary>
    [ObservableProperty] private bool _isHomeRunning;

    // ── 相对时间：刚刚 / N 分钟前 / N 小时前 / 昨天 / N 天前 / N 个月前 ──────
    /// <summary>把上次游玩时间格式化成演示稿的相对时间；<paramref name="now"/> 显式传入便于测试。</summary>
    public static string FormatRelativeTime(DateTimeOffset? value, DateTimeOffset now)
    {
        if (value is not { } last) return "—";
        var local = last.ToLocalTime();
        var current = now.ToLocalTime();
        var elapsed = current - local;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        if (elapsed.TotalSeconds < 60) return "刚刚";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes} 分钟前";
        var dayDiff = (current.Date - local.Date).Days;
        // 跨过零点就按日历天算：昨天永远显示「昨天」，而不是「16 小时前」。
        if (dayDiff <= 0) return $"{(int)elapsed.TotalHours} 小时前";
        if (dayDiff == 1) return "昨天";
        if (dayDiff < 30) return $"{dayDiff} 天前";
        return $"{Math.Max(1, dayDiff / 30)} 个月前";
    }

    /// <summary>占用文案：5.4 GB / 812 MB / 96 KB / 12 B。</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes < 0) bytes = 0;
        const long kb = 1024L, mb = kb * 1024, gb = mb * 1024;
        if (bytes >= gb) return (bytes / (double)gb).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        if (bytes >= mb) return (bytes / mb).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MB";
        if (bytes >= kb) return (bytes / kb).ToString(System.Globalization.CultureInfo.InvariantCulture) + " KB";
        return bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " B";
    }

    // ── 加载器徽标配色（演示稿 token：accent / warn / success / danger / muted / faint）──
    private static readonly Avalonia.Media.IBrush[] LoaderBackgrounds =
    [
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FFF2F3F7")), // 未知 / 整合包：中性 field
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1F269B65")), // NeoForge：success 12%
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1FB98225")), // Forge：warn 12%
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1A6C5CE7")), // Fabric：accent 10%
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1FD34F5D")), // Quilt：danger 12%
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1F5B6273"))  // 原版：muted 12%
    ];
    private static readonly Avalonia.Media.IBrush[] LoaderForegrounds =
    [
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FF858C9C")), // 未知：faint
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FF176B44")), // success-ink
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FF8A5F12")), // warn-ink
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FF5545C9")), // accent-ink
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FFB23C4A")), // danger-ink
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FF5B6273"))  // muted
    ];

    private static int LoaderColorIndex(string? badge)
    {
        if (string.IsNullOrWhiteSpace(badge)) return 0;
        var text = badge.Trim();
        if (text.StartsWith("NeoForge", StringComparison.OrdinalIgnoreCase)) return 1;
        if (text.StartsWith("Forge", StringComparison.OrdinalIgnoreCase)) return 2;
        if (text.StartsWith("Fabric", StringComparison.OrdinalIgnoreCase)) return 3;
        if (text.StartsWith("Quilt", StringComparison.OrdinalIgnoreCase)) return 4;
        if (text.StartsWith("原版", StringComparison.Ordinal) || text.StartsWith("Vanilla", StringComparison.OrdinalIgnoreCase)) return 5;
        return 0;
    }

    /// <summary>徽标底色：Fabric 紫 / Forge 琥珀 / NeoForge 绿 / Quilt 玫红 / 原版灰蓝，未知用中性色。</summary>
    public static Avalonia.Media.IBrush LoaderBadgeBackgroundFor(string? badge) => LoaderBackgrounds[LoaderColorIndex(badge)];
    /// <summary>徽标文字色：与底色同色系加深一档。</summary>
    public static Avalonia.Media.IBrush LoaderBadgeForegroundFor(string? badge) => LoaderForegrounds[LoaderColorIndex(badge)];
}

public sealed partial class MainViewModel
{
    [ObservableProperty] private bool _isHomeSection = true;
    // The home page must not inherit the library page's search/group/favorite filters.
    public ObservableCollection<LibraryEntry> HomeEntries { get; } = [];
    public IReadOnlyList<LibraryEntry> HomePreviewEntries => HomeEntries.Take(3).ToArray();
    public IReadOnlyList<LibraryEntry> RecentHomeEntries => HomeEntries.Take(4).ToArray();
    public bool IsHomePage => ShellPage == "home";
    public string AllInstancesLinkText => $"全部实例 ({Instances.Count}) ›";
    public LibraryEntry? SelectedHomeEntry
    {
        get => HomeEntries.FirstOrDefault(e => e.Instance.InstanceId == SelectedInstance?.InstanceId);
        set { if (value is not null) SelectHomeEntry(value); }
    }
    public string HomeMultiplayerStateText => Multiplayer?.HasSession == true
        ? Multiplayer.IsHost ? "房间共享中" : "已连接房间"
        : Multiplayer?.EngineInstalled == true ? "组件已就绪" : "待安装组件";
    public string HomeMultiplayerStatusIcon => Multiplayer?.HasSession == true ? "StatusOnline"
        : Multiplayer?.EngineInstalled == true ? "StatusCheck" : "StatusInfo";
    public string HomeLatencyText => Multiplayer?.LastPingMs is { } ms
        ? $"{(ms <= 60 ? "优秀" : ms <= 150 ? "良好" : "偏高")} ({ms} ms)" : "未测速";
    public bool HomeHasLatency => Multiplayer?.LastPingMs is not null;
    public bool HomeLatencyHigh => Multiplayer?.LastPingMs > 150;
    public string HomeLatencyStatusIcon => HomeHasLatency ? HomeLatencyHigh ? "StatusWarning" : "StatusCheck" : "StatusInfo";
    public string HomeNetworkSummary
    {
        get
        {
            var mode = ActiveNetworkText.StartsWith("直接连接", StringComparison.Ordinal) ? "直连"
                : ActiveNetworkText.StartsWith("自定义代理", StringComparison.Ordinal) ? "自定义代理"
                : ActiveNetworkText.StartsWith("自动选择", StringComparison.Ordinal) ? "系统 / 环境代理" : "网络配置异常";
            return mode + " · " + (_downloadSource.Current == DownloadSource.Bmclapi ? "BMCLAPI" : "官方源");
        }
    }
    public string HomeGameRootSummary => "游戏库 · " + Path.GetFileName(Path.TrimEndingDirectorySeparator(GameRoot));
    public string HomeJavaSummary => SelectedJava?.ExecutablePath is not null ? "Java · " + SelectedJava.Title
        : JavaOptions.Any(j => j.ExecutablePath is not null) ? "Java · 已发现，自动选择" : "Java · 自动检测 / 按需准备";
    public string HomeLastPlayedText => HomeEntries.Where(e => e.LastPlayed is not null).MaxBy(e => e.LastPlayed)?.LastPlayed is { } last
        ? "最近游玩 " + last.LocalDateTime.ToString("MM-dd HH:mm") : "尚无启动记录";
    public string HomeSelectionText => HasInstances ? "当前实例 · " + SelectedGameName : "先新建或导入一个游戏实例";

    // ── 联机与网络状态卡：三态状态点 + 等宽延迟数字 ──────────────────────────
    public string HomeMultiplayerDotState => Multiplayer?.HasSession == true ? "ok"
        : Multiplayer?.EngineInstalled == true ? "warn" : "bad";
    public string HomeLatencyDotState => Multiplayer?.LastPingMs is not { } ms ? "warn"
        : ms <= 60 ? "ok" : ms <= 150 ? "warn" : "bad";
    public string HomeNatDotState => "warn";
    /// <summary>折线与等宽数字的最新样本；null 时折线不画。</summary>
    public double? HomeLatencyValue => Multiplayer?.LastPingMs;
    public string HomeLatencyNumberText => Multiplayer?.LastPingMs is { } ms ? ms + " ms" : "—";

    // ── 当前实例条 ─────────────────────────────────────────────────────────
    public string HomeStageName => SelectedGameName;
    public string HomeStageVersionBadge => SelectedInstance?.BaseVersion ?? "";
    public string HomeStageLoaderBadge => SelectedHomeEntry?.LoaderBadgeText ?? "";
    public string HomeStageJavaBadge => SelectedJava?.ExecutablePath is not null ? SelectedJava.Title : "Java 自动";
    public string HomeStageMemoryBadge => AllocatedMemoryText;
    public string HomeStageIconKind => SelectedHomeEntry?.TypeIcon ?? "vanilla";
    public Avalonia.Media.Imaging.Bitmap? HomeStageCover => SelectedHomeEntry?.Cover;
    public bool HomeStageHasCover => HomeStageCover is not null;
    public Avalonia.Media.Stretch HomeStageCoverStretch => SelectedHomeEntry?.CoverStretch ?? Avalonia.Media.Stretch.Uniform;

    // ── 启动状态机：待机 → 准备中 → 启动中 → 运行中 ─────────────────────────
    // 全部信号来自现有业务状态，不新增任何启动能力：
    //   IsGameStarting(instanceId)  启动链路在飞（准备 + 进程已起但窗口未确认）
    //   _running[versionId]         进程已起（WatchStartupAsync 退出时清掉）
    // 「可停止」未做：启动器没有保留 IGameProcess 句柄，也没有停止命令。
    private string _homeLaunchState = "idle";
    private DateTimeOffset? _homeRunStartedAt;
    private string _homeRunClockText = "00:00";
    private DispatcherTimer? _homeRunTimer;

    public string HomeLaunchState => _homeLaunchState;
    public string HomeLaunchStateText => _homeLaunchState switch
    {
        "preparing" => "准备中",
        "launching" => "启动中",
        "running" => "运行中",
        _ => "待机"
    };
    public string HomeLaunchStateDot => _homeLaunchState switch
    {
        "preparing" or "launching" => "warn",
        "running" => "ok",
        _ => "none"
    };
    public string HomeRunClockText => _homeRunClockText;
    public string HomeLaunchIcon => _homeLaunchState == "running" ? "ActionCheck" : "ActionPlay";
    public string HomeLaunchButtonText => _homeLaunchState switch
    {
        "preparing" => "正在准备…",
        "launching" => "启动中…",
        "running" => "运行中 · " + _homeRunClockText,
        _ => "启动"
    };
    public bool HomeLaunchRunning => _homeLaunchState == "running";
    public bool HomeLaunchBusy => _homeLaunchState is "preparing" or "launching";
    /// <summary>按钮内填充：准备阶段跟随真实 ProgressPercent。</summary>
    public double HomeLaunchFillScale => _homeLaunchState switch
    {
        "preparing" => Math.Clamp(ProgressPercent / 100d, 0, 1),
        "launching" => 1,
        _ => 0
    };
    public double HomeLaunchFillOpacity => HomeLaunchBusy ? 0.55 : 0;
    /// <summary>整卡进度条：启动中展开到 92%，运行中铺满并换成成功色。</summary>
    public double HomeLaunchBarReveal => _homeLaunchState is "launching" or "running" ? 1 : 0;
    public double HomeLaunchBarOpacity => _homeLaunchState is "launching" or "running" ? 1 : 0;
    public double HomeLaunchBarScale => _homeLaunchState switch
    {
        "launching" => 0.92,
        "running" => 1,
        _ => 0
    };

    // ── 命令条：搜索 / 筛选 / 排序 / 视图 / 密度 ────────────────────────────
    [ObservableProperty] private string _homeSearchText = "";
    [ObservableProperty] private string _homeLoaderFilter = "all";
    [ObservableProperty] private string _homeSortKey = "name";
    [ObservableProperty] private bool _homeSortDescending;
    [ObservableProperty] private string _homeViewMode = "table";
    [ObservableProperty] private string _homeDensity = "comfort";

    public ObservableCollection<LibraryEntry> HomeVisibleEntries { get; } = [];
    public ObservableCollection<HomeChip> HomeLoaderChips { get; } = new(new[]
    {
        new HomeChip("all", "全部"), new HomeChip("原版", "原版"), new HomeChip("Fabric", "Fabric"),
        new HomeChip("Forge", "Forge"), new HomeChip("NeoForge", "NeoForge"), new HomeChip("Quilt", "Quilt")
    });
    public ObservableCollection<HomeChip> HomeDensityChips { get; } = new(new[] { new HomeChip("comfort", "舒适"), new HomeChip("dense", "紧凑") });
    /// <summary>视图切换：图标按钮（ActionTable / ActionCards），不再用文字。</summary>
    public ObservableCollection<HomeChip> HomeViewChips { get; } = new(new[] { new HomeChip("table", "表格", "ActionTable"), new HomeChip("cards", "卡片", "ActionCards") });

    public bool HomeHasNoResults => HasInstances && HomeVisibleEntries.Count == 0;
    public bool HomeIsTableView => HomeViewMode == "table";
    public bool HomeIsCardsView => HomeViewMode == "cards";
    public double HomeRowHeight => HomeDensity == "dense" ? 36 : 44;
    public bool HomeSortNameActive => HomeSortKey == "name";
    public bool HomeSortLastActive => HomeSortKey == "last";
    public bool HomeSortSizeActive => HomeSortKey == "size";
    /// <summary>底部状态栏用的当前排序列文案（名称 / 上次游玩 / 占用 + 方向箭头）。</summary>
    public string HomeSortLabel => (HomeSortKey switch { "name" => "名称", "last" => "上次游玩", "size" => "占用", _ => HomeSortKey }) + (HomeSortDescending ? "↓" : "↑");
    public string HomeTableNote => $"当前筛选 {(HomeLoaderFilter == "all" ? "全部" : HomeLoaderFilter)}"
        + (HomeSearchText.Trim().Length > 0 ? $" · 搜索「{HomeSearchText.Trim()}」" : string.Empty)
        + $" · {HomeVisibleEntries.Count} 项";

    // ── 多选与批量操作 ─────────────────────────────────────────────────────
    private readonly HashSet<string> _homeCheckedIds = new(StringComparer.Ordinal);
    private string? _homeCheckAnchorId;
    public int HomeCheckedCount => _homeCheckedIds.Count;
    public bool HomeHasChecked => _homeCheckedIds.Count > 0;
    public bool HomeAllChecked => HomeVisibleEntries.Count > 0 && HomeVisibleEntries.All(e => e.IsHomeChecked);
    /// <summary>移动分组目标：真实分组 + 空串（未分组）。</summary>
    public IReadOnlyList<string> HomeGroupChoices => HomeEntries.Select(e => e.Group).Where(g => g.Length > 0)
        .Distinct(StringComparer.CurrentCulture).OrderBy(g => g, StringComparer.CurrentCulture).Prepend(string.Empty).ToArray();

    // ── 行内详情 ───────────────────────────────────────────────────────────
    [ObservableProperty] private bool _isHomeDetailOpen;

    // ── 动效规格（页面底部卡片，数值直接读 MotionTokens） ───────────────────
    // 卡片已按用户要求移除；这里只保留 token 速查，供文档与排查使用。
    public IReadOnlyList<HomeMotionSpecItem> HomeMotionSpec { get; } =
    [
        new("阶梯入场", $"MotionTokens.ContentEntrance {Ms(MotionTokens.ContentEntrance)}ms · StaggerStep {Ms(MotionTokens.StaggerStep)}ms · MotionEasing.Entrance", "translateY(8px → 0) + opacity"),
        new("行高亮块滑动", $"MotionTokens.RowHighlight {Ms(MotionTokens.RowHighlight)}ms · MotionEasing.Entrance", "TranslateTransform.Y（↑/↓ 选行）"),
        new("行内详情展开", $"MotionTokens.RowDetail {Ms(MotionTokens.RowDetail)}ms · MotionEasing.Entrance", "RevealPanel.Progress 0 → 1（空格）"),
        new("批量操作条", $"MotionTokens.BatchBar {Ms(MotionTokens.BatchBar)}ms · MotionEasing.Entrance", "RevealPanel 高度 0 → 48px + opacity"),
        new("密度切换", $"MotionTokens.Density {Ms(MotionTokens.Density)}ms（token 已备，布局动画按项目规则只留给侧栏）", "行高 44px ↔ 36px 瞬时落位"),
        new("表头排序箭头", $"MotionTokens.SortArrow {Ms(MotionTokens.SortArrow)}ms · MotionEasing.Entrance", "rotate(0 ↔ 180deg) + opacity"),
        new("启动按钮内填充", $"MotionTokens.LaunchFill {Ms(MotionTokens.LaunchFill)}ms · MotionEasing.Linear", "ScaleTransform.ScaleX(0 → 1)"),
        new("整卡进度条展开", $"MotionTokens.LaunchBarExpand {Ms(MotionTokens.LaunchBarExpand)}ms · MotionEasing.Entrance", "ScaleTransform.ScaleX(0 → 1)"),
        new("整卡进度条推进", $"MotionTokens.LaunchBarProgress {Ms(MotionTokens.LaunchBarProgress)}ms · MotionEasing.Entrance", "ScaleTransform.ScaleX(0 → 0.92 → 1)"),
        new("延迟折线生长", $"MotionTokens.Sparkline {Ms(MotionTokens.Sparkline)}ms · MotionEasing.Entrance", "环形缓冲新样本 → Control.Render 重绘"),
        new("延迟数字", $"MotionTokens.NumberRoll {Ms(MotionTokens.NumberRoll)}ms · MotionEasing.Entrance", "等宽数字，不做位移避免抖动"),
        new("行入场淡入", $"MotionTokens.RowFade {Ms(MotionTokens.RowFade)}ms · 错峰 {MotionTokens.RowStaggerMs}ms", "opacity 0 → 1")
    ];

    private static int Ms(TimeSpan value) => (int)value.TotalMilliseconds;

    private void InitializeHome()
    {
        SyncHomeChips();
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(IsInstanceSection) or nameof(IsDetailOpen) or nameof(IsExperienceOpen)
                or nameof(IsAppearanceOpen) or nameof(IsNetworkOpen) or nameof(IsMultiplayerOpen))
            {
                if ((e.PropertyName == nameof(IsInstanceSection) || IsDetailOpen || IsExperienceOpen || IsPreferencesOpen || IsMultiplayerOpen) && IsHomeSection)
                    IsHomeSection = false;
            }
            if (e.PropertyName is nameof(SelectedInstance) or nameof(SelectedGameName))
            {
                OnPropertyChanged(nameof(SelectedHomeEntry)); OnPropertyChanged(nameof(HomeSelectionText));
            }
            if (e.PropertyName == nameof(SelectedInstance))
            {
                SyncHomeRowStates(); NotifyHomeStage(); RefreshHomeLaunchState();
            }
            if (e.PropertyName is nameof(ActiveNetworkText) or nameof(DownloadSourceIndex)) OnPropertyChanged(nameof(HomeNetworkSummary));
            if (e.PropertyName == nameof(SelectedJava)) { OnPropertyChanged(nameof(HomeJavaSummary)); NotifyHomeStage(); }
            if (e.PropertyName == nameof(GameRoot)) OnPropertyChanged(nameof(HomeGameRootSummary));
            if (e.PropertyName is nameof(MemoryMb) or nameof(AutomaticMemory)) NotifyHomeStage();
            if (e.PropertyName is nameof(IsBusy) or nameof(IsSelectedGameStarting) or nameof(ProgressPercent)) RefreshHomeLaunchState();
        };
        Instances.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(AllInstancesLinkText)); OnPropertyChanged(nameof(HomeSelectionText)); };
        JavaOptions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HomeJavaSummary));

        // 启动链路的两处真实信号：进程已起（GameStarted）与进程退出（RunningGamesChanged）。
        var started = GameStarted;
        GameStarted = id => { started?.Invoke(id); Dispatcher.UIThread.Post(RefreshHomeLaunchState); };
        var running = RunningGamesChanged;
        RunningGamesChanged = () => { running?.Invoke(); Dispatcher.UIThread.Post(RefreshHomeLaunchState); };
    }

    private void RefreshHomeEntries()
    {
        HomeEntries.Clear();
        foreach (var entry in _allLibraryEntries.OrderByDescending(e => e.LastPlayed).ThenByDescending(e => e.Favorite).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            HomeEntries.Add(entry);
        OnPropertyChanged(nameof(RecentHomeEntries)); OnPropertyChanged(nameof(HomePreviewEntries));
        OnPropertyChanged(nameof(SelectedHomeEntry)); OnPropertyChanged(nameof(HomeLastPlayedText)); OnPropertyChanged(nameof(HomeSelectionText));
        RefreshHomeVisibleEntries();
        SyncHomeRowStates();
        NotifyHomeStage();
        RefreshHomeLaunchState();
        RefreshHomeEntrySizes();
    }

    // ── 实例占用：后台异步统计目录大小（带取消令牌 + 内存缓存），不阻塞 UI ──────
    // 缓存键 = 实例目录绝对路径，值 = (目录最后写入时间, 字节数)：
    // 目录时间没变就不重扫，避免每次刷新列表都把整棵实例目录走一遍。
    private readonly Dictionary<string, (DateTime Stamp, long Bytes)> _homeSizeCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _homeSizeScan;

    /// <summary>实例目录（GameRoot/instances/&lt;instanceId&gt;）；id 非法时返回 null，绝不拼到别处去。</summary>
    private static string? HomeEntryDirectory(string gameRoot, InstanceCard instance)
    {
        var id = instance.InstanceId;
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(['\\', '/', ':']) >= 0 || id is "." or "..") return null;
        return Path.Combine(gameRoot, "instances", id);
    }

    /// <summary>重新统计首页各实例的占用：命中缓存的立刻落值，其余丢到后台线程扫。</summary>
    public void RefreshHomeEntrySizes()
    {
        _homeSizeScan?.Cancel();
        _homeSizeScan?.Dispose();
        var cts = new CancellationTokenSource();
        _homeSizeScan = cts;
        var token = cts.Token;
        var root = GameRoot;
        var pending = new List<(string Id, string Path)>();
        foreach (var entry in HomeEntries)
        {
            if (HomeEntryDirectory(root, entry.Instance) is not { } path) continue;
            if (TryGetCachedHomeSize(path, out var bytes)) { entry.SizeBytes = bytes; continue; }
            pending.Add((entry.Instance.InstanceId, path));
        }
        if (pending.Count == 0) return;
        _ = Task.Run(() => ScanHomeEntrySizes(pending, token), token);
    }

    private bool TryGetCachedHomeSize(string path, out long bytes)
    {
        bytes = 0;
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists) return false;
            var stamp = info.LastWriteTimeUtc;
            lock (_homeSizeCache)
                if (_homeSizeCache.TryGetValue(path, out var cached) && cached.Stamp == stamp)
                {
                    bytes = cached.Bytes;
                    return true;
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return false;
    }

    private void ScanHomeEntrySizes(List<(string Id, string Path)> pending, CancellationToken token)
    {
        foreach (var (id, path) in pending)
        {
            if (token.IsCancellationRequested) return;
            var measured = TryMeasureDirectory(path, token, out var stamp);
            if (token.IsCancellationRequested) return;
            if (measured is not { } bytes) continue;
            lock (_homeSizeCache) _homeSizeCache[path] = (stamp, bytes);
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested) return;
                if (HomeEntries.FirstOrDefault(e => e.Instance.InstanceId == id) is not { } entry) return;
                entry.SizeBytes = bytes;
                // 占用列正按字节排序时，新数据到了要重新排一次。
                if (HomeSortKey == "size") RefreshHomeVisibleEntries();
            });
        }
    }

    /// <summary>递归求和目录内文件长度；目录不存在 / 读不了返回 null（界面继续显示「—」）。</summary>
    private static long? TryMeasureDirectory(string path, CancellationToken token, out DateTime stamp)
    {
        stamp = default;
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists) return null;
            stamp = info.LastWriteTimeUtc;
            long total = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                if (token.IsCancellationRequested) return null;
                try { total += new FileInfo(file).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private void NotifyHomeMultiplayer()
    {
        foreach (var property in new[] { nameof(HomeMultiplayerStateText), nameof(HomeMultiplayerStatusIcon), nameof(HomeLatencyText), nameof(HomeHasLatency), nameof(HomeLatencyHigh), nameof(HomeLatencyStatusIcon), nameof(HomeMultiplayerDotState), nameof(HomeLatencyDotState), nameof(HomeLatencyValue), nameof(HomeLatencyNumberText) })
            OnPropertyChanged(property);
    }

    private void NotifyHomeStage()
    {
        foreach (var property in new[] { nameof(HomeStageName), nameof(HomeStageVersionBadge), nameof(HomeStageLoaderBadge), nameof(HomeStageJavaBadge), nameof(HomeStageMemoryBadge), nameof(HomeStageIconKind), nameof(HomeStageCover), nameof(HomeStageHasCover), nameof(HomeStageCoverStretch) })
            OnPropertyChanged(property);
    }

    // ── 可见列表（搜索 + 筛选 + 排序） ─────────────────────────────────────
    private void RefreshHomeVisibleEntries()
    {
        var query = HomeSearchText.Trim();
        IEnumerable<LibraryEntry> list = HomeEntries;
        if (HomeLoaderFilter != "all")
            list = list.Where(e => HomeLoaderMatches(e.LoaderBadgeText, HomeLoaderFilter));
        if (query.Length > 0)
            list = list.Where(e => (e.Name + " " + e.VersionBadgeText + " " + e.LoaderBadgeText + " " + e.Meta + " " + e.Group)
                .Contains(query, StringComparison.OrdinalIgnoreCase));

        var descending = HomeSortDescending;
        list = HomeSortKey switch
        {
            "last" => descending ? list.OrderByDescending(e => e.LastPlayedKey) : list.OrderBy(e => e.LastPlayedKey),
            // 占用按真实字节数排；还没统计出来的（long.MinValue）升序排最前、降序排最后。
            "size" => descending ? list.OrderByDescending(e => e.SizeKey) : list.OrderBy(e => e.SizeKey),
            _ => descending
                ? list.OrderByDescending(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                : list.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
        };

        var array = list.ToArray();
        HomeVisibleEntries.Clear();
        foreach (var entry in array) HomeVisibleEntries.Add(entry);

        // 勾选以实例 id 为准：重建 LibraryEntry 后要重新落到新对象上。
        foreach (var entry in HomeEntries)
            entry.IsHomeChecked = _homeCheckedIds.Contains(entry.Instance.InstanceId);

        OnPropertyChanged(nameof(HomeHasNoResults));
        OnPropertyChanged(nameof(HomeTableNote));
        OnPropertyChanged(nameof(HomeGroupChoices));
        NotifyHomeChecked();
    }

    private static bool HomeLoaderMatches(string badge, string filter) =>
        filter == "原版" ? badge == "原版" : badge.StartsWith(filter, StringComparison.OrdinalIgnoreCase);

    private void SyncHomeChips()
    {
        foreach (var chip in HomeLoaderChips) chip.IsActive = chip.Key == HomeLoaderFilter;
        foreach (var chip in HomeDensityChips) chip.IsActive = chip.Key == HomeDensity;
        foreach (var chip in HomeViewChips) chip.IsActive = chip.Key == HomeViewMode;
        OnPropertyChanged(nameof(HomeRowHeight));
        OnPropertyChanged(nameof(HomeIsTableView));
        OnPropertyChanged(nameof(HomeIsCardsView));
        OnPropertyChanged(nameof(HomeSortNameActive));
        OnPropertyChanged(nameof(HomeSortLastActive));
        OnPropertyChanged(nameof(HomeSortSizeActive));
    }

    private void SyncHomeRowStates()
    {
        var current = SelectedHomeEntry;
        foreach (var entry in HomeEntries)
        {
            entry.IsHomeCurrent = ReferenceEquals(entry, current);
            entry.IsHomeExpanded = IsHomeDetailOpen && ReferenceEquals(entry, current);
        }
    }

    private void ReselectFirstVisibleHomeEntry()
    {
        if (HomeVisibleEntries.Count == 0) return;
        if (HomeVisibleEntries.Any(e => e.Instance.InstanceId == SelectedInstance?.InstanceId)) return;
        SelectHomeEntry(HomeVisibleEntries[0]);
    }

    partial void OnHomeSearchTextChanged(string value) { IsHomeDetailOpen = false; RefreshHomeVisibleEntries(); ReselectFirstVisibleHomeEntry(); }
    partial void OnHomeLoaderFilterChanged(string value) { SyncHomeChips(); IsHomeDetailOpen = false; RefreshHomeVisibleEntries(); ReselectFirstVisibleHomeEntry(); }
    partial void OnHomeSortKeyChanged(string value) { SyncHomeChips(); OnPropertyChanged(nameof(HomeSortLabel)); IsHomeDetailOpen = false; RefreshHomeVisibleEntries(); ReselectFirstVisibleHomeEntry(); }
    partial void OnHomeSortDescendingChanged(bool value) { OnPropertyChanged(nameof(HomeSortLabel)); IsHomeDetailOpen = false; RefreshHomeVisibleEntries(); ReselectFirstVisibleHomeEntry(); }
    partial void OnHomeViewModeChanged(string value) { SyncHomeChips(); }
    partial void OnHomeDensityChanged(string value) { SyncHomeChips(); }
    partial void OnIsHomeDetailOpenChanged(bool value) => SyncHomeRowStates();

    [RelayCommand] private void SetHomeLoaderFilter(string? key) { if (key is not null) HomeLoaderFilter = key; }
    [RelayCommand] private void SetHomeDensity(string? key) { if (key is not null) HomeDensity = key; }
    [RelayCommand] private void SetHomeViewMode(string? key) { if (key is not null) HomeViewMode = key; }
    [RelayCommand] private void ToggleHomeSort(string? key)
    {
        if (key is null) return;
        if (HomeSortKey == key) { HomeSortDescending = !HomeSortDescending; return; }
        HomeSortKey = key;
        // 上次游玩 / 占用 第一次点就是降序：升序在这里没有任何信息量。
        HomeSortDescending = key is "last" or "size";
    }
    [RelayCommand] private void ClearHomeFilters() { HomeSearchText = string.Empty; HomeLoaderFilter = "all"; }
    [RelayCommand] private void ClearHomeSearch() => HomeSearchText = string.Empty;

    // ── 选行 / 多选 ────────────────────────────────────────────────────────
    private void SetHomeChecked(LibraryEntry entry, bool value)
    {
        if (value) _homeCheckedIds.Add(entry.Instance.InstanceId); else _homeCheckedIds.Remove(entry.Instance.InstanceId);
        entry.IsHomeChecked = value;
        NotifyHomeChecked();
    }

    private void NotifyHomeChecked()
    {
        OnPropertyChanged(nameof(HomeCheckedCount));
        OnPropertyChanged(nameof(HomeHasChecked));
        OnPropertyChanged(nameof(HomeAllChecked));
    }

    [RelayCommand] private void SelectHomeRow(LibraryEntry? entry) { if (entry is not null) SelectHomeEntry(entry); }

    [RelayCommand] private void MoveHomeSelection(int delta)
    {
        var list = HomeVisibleEntries.ToArray();
        if (list.Length == 0) return;
        var index = Array.FindIndex(list, e => e.Instance.InstanceId == SelectedInstance?.InstanceId);
        index = index < 0 ? 0 : Math.Clamp(index + delta, 0, list.Length - 1);
        SelectHomeEntry(list[index]);
    }

    [RelayCommand] private void ToggleHomeCheck(LibraryEntry? entry)
    {
        if (entry is null) return;
        SetHomeChecked(entry, !entry.IsHomeChecked);
        _homeCheckAnchorId = entry.Instance.InstanceId;
    }

    [RelayCommand] private void RangeHomeCheck(LibraryEntry? entry)
    {
        if (entry is null) return;
        var list = HomeVisibleEntries.ToArray();
        var anchorId = _homeCheckAnchorId ?? SelectedInstance?.InstanceId ?? entry.Instance.InstanceId;
        var from = Array.FindIndex(list, e => e.Instance.InstanceId == anchorId);
        var to = Array.FindIndex(list, e => ReferenceEquals(e, entry));
        if (from < 0 || to < 0) { ToggleHomeCheck(entry); return; }
        var low = Math.Min(from, to);
        var high = Math.Max(from, to);
        for (var i = 0; i < list.Length; i++)
            if (i >= low && i <= high) SetHomeChecked(list[i], true);
        _homeCheckAnchorId = entry.Instance.InstanceId;
    }

    [RelayCommand] private void CheckAllHome()
    {
        foreach (var entry in HomeVisibleEntries) SetHomeChecked(entry, true);
        _homeCheckAnchorId = HomeVisibleEntries.LastOrDefault()?.Instance.InstanceId;
    }

    [RelayCommand] private void ClearHomeChecks()
    {
        _homeCheckedIds.Clear();
        _homeCheckAnchorId = null;
        foreach (var entry in HomeEntries) entry.IsHomeChecked = false;
        NotifyHomeChecked();
    }

    [RelayCommand] private void ToggleHomeCheckAll()
    {
        if (!HomeAllChecked)
        {
            CheckAllHome();
            return;
        }

        foreach (var entry in HomeVisibleEntries) SetHomeChecked(entry, false);
        _homeCheckAnchorId = null;
    }

    private LibraryEntry? FirstHomeChecked() => HomeVisibleEntries.FirstOrDefault(e => e.IsHomeChecked);

    [RelayCommand] private async Task LaunchHomeCurrentAsync()
    {
        if (SelectedHomeEntry is not { } entry) return;
        await QuickLaunchEntryCommand.ExecuteAsync(entry);
    }

    [RelayCommand] private void DeleteHomeCurrent()
    {
        if (SelectedHomeEntry is not { } entry) return;
        DeleteHomeEntryCommand.Execute(entry);
    }

    [RelayCommand] private void ToggleHomeDetail() => IsHomeDetailOpen = !IsHomeDetailOpen;

    // ── 批量操作条 ─────────────────────────────────────────────────────────
    // 现成命令都是单实例的：启动 / 导出 / 删除 只作用于第一个已选项，
    // 移动分组逐个复用 SaveGamePresentationCommand；「停用」没有对应业务能力。
    [RelayCommand] private async Task HomeBatchLaunchAsync()
    {
        if (FirstHomeChecked() is not { } entry) return;
        await QuickLaunchEntryCommand.ExecuteAsync(entry);
    }

    [RelayCommand] private async Task HomeBatchExportAsync()
    {
        if (FirstHomeChecked() is not { } entry) return;
        await ExportHomeEntryCommand.ExecuteAsync(entry);
    }

    [RelayCommand] private void HomeBatchDelete()
    {
        if (FirstHomeChecked() is not { } entry) return;
        DeleteHomeEntryCommand.Execute(entry);
    }

    [RelayCommand] private void HomeBatchGroup(string? group)
    {
        if (group is null) return;
        var targets = HomeVisibleEntries.Where(e => e.IsHomeChecked).ToArray();
        if (targets.Length == 0) return;
        var previous = SelectedInstance;
        foreach (var entry in targets)
        {
            if (!SelectHomeEntry(entry)) continue;
            GameGroupName = group;
            SaveGamePresentationCommand.Execute(null);
        }
        if (previous is not null) SelectedInstance = previous;
        ClearHomeChecks();
    }

    // ── 启动状态机 ─────────────────────────────────────────────────────────
    public bool IsInstanceRunning(InstanceCard instance)
    {
        lock (_running) return _running.ContainsKey(instance.VersionId);
    }

    private void RefreshHomeLaunchState()
    {
        var state = "idle";
        if (SelectedInstance is { } instance)
        {
            var running = IsInstanceRunning(instance);
            var starting = IsGameStarting(instance.InstanceId);
            state = running ? (starting ? "launching" : "running") : starting ? "preparing" : "idle";
        }

        foreach (var entry in HomeEntries) entry.IsHomeRunning = IsInstanceRunning(entry.Instance);
        if (!string.Equals(state, _homeLaunchState, StringComparison.Ordinal))
        {
            _homeLaunchState = state;
            if (state is "launching" or "running") { _homeRunStartedAt ??= DateTimeOffset.UtcNow; StartHomeRunTimer(); }
            else { _homeRunStartedAt = null; StopHomeRunTimer(); }
            foreach (var property in new[]
            {
                nameof(HomeLaunchState), nameof(HomeLaunchStateText), nameof(HomeLaunchStateDot), nameof(HomeLaunchIcon),
                nameof(HomeLaunchButtonText), nameof(HomeLaunchRunning), nameof(HomeLaunchBusy), nameof(HomeLaunchFillScale),
                nameof(HomeLaunchFillOpacity), nameof(HomeLaunchBarReveal), nameof(HomeLaunchBarOpacity), nameof(HomeLaunchBarScale)
            }) OnPropertyChanged(property);
        }
        UpdateHomeRunClock();
    }

    private void UpdateHomeRunClock()
    {
        var elapsed = _homeRunStartedAt is { } start ? DateTimeOffset.UtcNow - start : TimeSpan.Zero;
        var text = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        if (string.Equals(text, _homeRunClockText, StringComparison.Ordinal)) return;
        _homeRunClockText = text;
        OnPropertyChanged(nameof(HomeRunClockText));
        OnPropertyChanged(nameof(HomeLaunchButtonText));
    }

    private void StartHomeRunTimer()
    {
        if (_homeRunTimer is not null) return;
        _homeRunTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _homeRunTimer.Tick += (_, _) => UpdateHomeRunClock();
        _homeRunTimer.Start();
    }

    private void StopHomeRunTimer()
    {
        _homeRunTimer?.Stop();
        _homeRunTimer = null;
        _homeRunClockText = "00:00";
        OnPropertyChanged(nameof(HomeRunClockText));
    }

    partial void OnIsHomeSectionChanged(bool value) => NotifyWorkspaceNavigation();
    [RelayCommand] private void ShowHome()
    {
        BeforeMainNavigation?.Invoke(); IsInstanceSection = true; IsHomeSection = true; NotifyWorkspaceNavigation();
    }
    private bool SelectHomeEntry(LibraryEntry? entry)
    {
        var instance = Instances.FirstOrDefault(i => i.InstanceId == entry?.Instance.InstanceId);
        if (instance is null) return false;
        if (SelectedInstance?.InstanceId != instance.InstanceId) SelectedInstance = instance;
        return true;
    }
    [RelayCommand] private async Task QuickLaunchEntryAsync(LibraryEntry? entry)
    {
        if (IsBusy || !SelectHomeEntry(entry) || !LaunchCommand.CanExecute(null)) return;
        await LaunchCommand.ExecuteAsync(null);
    }
    [RelayCommand] private void OpenHomeEntryMods(LibraryEntry? entry) { if (SelectHomeEntry(entry)) OpenSelectedMods(); }
    [RelayCommand] private void OpenHomeEntryDirectory(LibraryEntry? entry) { if (SelectHomeEntry(entry)) OpenGameDirectoryCommand.Execute(null); }
    [RelayCommand] private async Task ExportHomeEntryAsync(LibraryEntry? entry)
    {
        if (SelectHomeEntry(entry) && ExportInstanceCommand.CanExecute(null)) await ExportInstanceCommand.ExecuteAsync(null);
    }
    [RelayCommand] private void CloneHomeEntry(LibraryEntry? entry) { if (SelectHomeEntry(entry)) OpenCloneEditorCommand.Execute(null); }
    [RelayCommand] private void DeleteHomeEntry(LibraryEntry? entry)
    {
        if (SelectHomeEntry(entry) && DeleteInstanceCommand.CanExecute(null)) DeleteInstanceCommand.Execute(null);
    }
    [RelayCommand] private void OpenSelectedMods()
    {
        if (SelectedInstance is not null) { OpenGame(SelectedHomeEntry); SelectDetailTabCommand.Execute("1"); }
        else { ShowDownloadsCommand.Execute(null); Download.SelectedCategory = Download.Categories.First(c => !c.IsSeparator && c.Category == Launcher.Domain.Content.DownloadCategory.Mod); }
    }
    [RelayCommand] private void OpenSelectedDiagnosticsOrLogs()
    {
        if (SelectedInstance is not null) { OpenGame(SelectedHomeEntry); SelectDetailTabCommand.Execute("4"); }
        else OpenLogsCommand.Execute(null);
    }
}
