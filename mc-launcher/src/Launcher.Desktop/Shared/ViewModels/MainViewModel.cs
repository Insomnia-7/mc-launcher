using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Application.Abstractions;
using Launcher.Application.Accounts;
using Launcher.Application.Auth;
using Launcher.Application.Diagnostics;
using Launcher.Application.Export;
using Launcher.Application.Java;
using Launcher.Application.Install;
using Launcher.Application.Instances;
using Launcher.Application.Launch;
using Launcher.Application.Mods;
using Launcher.Application.Settings;
using Launcher.Application.Update;
using Launcher.Application.Versions;
using Launcher.Domain.Content;
using Launcher.Domain.Java;
using Launcher.Domain.Launch;
using Launcher.Domain.Loaders;
using Launcher.Domain.Versions;
using Launcher.Infrastructure;
using Launcher.Infrastructure.Http;
using Launcher.Infrastructure.Update;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private const string DefaultVersion = "1.21.4";

    private readonly ILogger<MainViewModel> _logger;
    private readonly GameInstaller _installer;
    private readonly ModpackInstaller _modpackInstaller;
    private readonly IModpackSourceFactory _modpackFactory;
    private readonly IJavaLocator _javaLocator;
    private readonly IProcessLauncher _processLauncher;
    private readonly VersionLoader _versionLoader;
    private readonly IMicrosoftAuthService _auth;
    private readonly IJavaProvisioner _javaProvisioner;
    private readonly DownloadSourceProvider _downloadSource;
    private readonly IUpdateClient _updateClient;
    private readonly ISecretProtector? _secretProtector;
    private readonly ISkinService _skins;
    private readonly ModUpdateInstaller _modUpdateInstaller;
    private readonly ModUpdateService _modUpdates;
    private readonly InstanceExportService _exportService;
    private AccountLibrary? _library;

    /// <summary>正在运行的版本（versionId → pid）。同一个版本不允许同时开两份：日志、natives 会互相踩。</summary>
    private readonly Dictionary<string, int> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 运行中的游戏进程句柄（instanceId → IGameProcess），与 <see cref="_running"/> 用同一把锁保护。
    /// 只为「停止」按钮保留：状态机仍然只认 _running / RunningGamesChanged，这里不改任何启动或退出行为。
    /// </summary>
    private readonly Dictionary<string, IGameProcess> _runningProcesses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前耗时命令的取消源。只在「真正干活」期间存在，命令返回前一定清掉，别让它活过命令生命周期。</summary>
    private CancellationTokenSource? _runningCts;

    private readonly IResourcePresentationClient _resourcePresentation;

    public MainViewModel(
        ILogger<MainViewModel> logger,
        ILogger<DownloadViewModel> downloadLogger,
        GameInstaller installer,
        ModpackInstaller modpackInstaller,
        IModpackSourceFactory modpackFactory,
        IJavaLocator javaLocator,
        IProcessLauncher processLauncher,
        IModrinthClient modrinth,
        ICurseForgeClient curseForge,
        ModInstallService modInstallService,
        CurseForgeInstallService curseForgeInstallService,
        ModpackDownloadService modpackDownloadService,
        IVersionMetaClient meta,
        VersionLoader versionLoader,
        IMicrosoftAuthService auth,
        IJavaProvisioner javaProvisioner,
        DownloadSourceProvider downloadSource,
        IUpdateClient updateClient,
        ISecretProtector? secretProtector,
        ModUpdateService modUpdates,
        InstanceExportService exportService,
        ModUpdateInstaller modUpdateInstaller,
        ISkinService skins,
        ILoaderMetaClient loaderMeta, LoaderInstaller loaderInstaller,
        IForgeInstaller forgeInstaller, INeoForgeInstaller neoForgeInstaller, IResourcePresentationClient presentation)
    {
        _logger = logger;
        _resourcePresentation = presentation;
        _secretProtector = secretProtector;
        _modUpdateInstaller = modUpdateInstaller;
        _skins = skins;
        _modUpdates = modUpdates;
        _exportService = exportService;
        _installer = installer;
        _modpackInstaller = modpackInstaller;
        _modpackFactory = modpackFactory;
        _javaLocator = javaLocator;
        _processLauncher = processLauncher;
        _versionLoader = versionLoader;
        _auth = auth;
        _javaProvisioner = javaProvisioner;
        _downloadSource = downloadSource;
        _updateClient = updateClient;
        // 直接写 backing field：初始化不该触发"写回 settings.json"
        _downloadSourceIndex = (int)downloadSource.Current;
        var bootWatch = Stopwatch.StartNew();
        _library = AccountLibrary.Load(AppPaths.DataDirectory, _secretProtector);
        _account = _library.Selected;
        _offlineName = _library.OfflineIdentity.Name;
        var msAccounts = bootWatch.ElapsedMilliseconds;

        bootWatch.Restart();
        GameRoot = AppPaths.GameRoot;
        GameRootProblem = AppPaths.IsGameRootConfirmed ? (Directory.Exists(GameRoot) ? Launcher.Application.Diagnostics.GameRootProbe.Describe(GameRoot) ?? string.Empty : "游戏目录暂不可用，请重新定位。") : "下载前请先选择游戏保存位置。";
        GameRootNotice = AppPaths.GameRootFallbackNotice ?? string.Empty;
        var msGameRoot = bootWatch.ElapsedMilliseconds;

        bootWatch.Restart();
        Download = new DownloadViewModel(
            modrinth, curseForge, modInstallService, curseForgeInstallService, modpackDownloadService,
            installer, meta, downloadLogger,
            () => GameRoot,
            () => SelectedInstance?.InstanceId,
            loaderMeta, loaderInstaller, forgeInstaller, neoForgeInstaller, javaProvisioner, presentation);
        var msDownloadVm = bootWatch.ElapsedMilliseconds;

        Download.InstancesChanged += RefreshInstances;
        Download.IsInstalledResourceStarting=IsGameStarting;
        Download.LaunchInstalledResource=async id=>
        {
            RefreshInstances();
            if(Instances.FirstOrDefault(i=>i.InstanceId==id) is not {} installed){Download.RefreshInstalledResource();Download.Status="实例已移除，请重新安装。";return;}
            SelectedInstance=installed;
            if(LaunchCommand.CanExecute(null))await LaunchCommand.ExecuteAsync(null);
        };
        Download.PropertyChanged+=(_,e)=> {if(e.PropertyName==nameof(DownloadViewModel.IsBusy)) DeleteInstanceCommand.NotifyCanExecuteChanged();};

        StatusText = HasGameRootProblem ? GameRootProblem
            : HasGameRootNotice ? GameRootNotice.Split('\n')[0]
            : "就绪";
        bootWatch.Restart();
        InitializeAppearance();
        var msAppearance = bootWatch.ElapsedMilliseconds;
        _versionMeta=meta;
        bootWatch.Restart();
        RefreshAccountChoices(selectCurrent: true);
        var msAccountChoices = bootWatch.ElapsedMilliseconds;
        bootWatch.Restart();
        RefreshInstances();
        var msInstances = bootWatch.ElapsedMilliseconds;
        if (AppPaths.DataRootFallbackNotice is { } dataRootNotice) StatusText = dataRootNotice;
        _logger.LogInformation("主视图初始化完成：{Count} 个版本，游戏目录 {GameRoot}", Instances.Count, GameRoot);
        _logger.LogInformation("[desktop boot] 构造分段 账号{Accounts} 目录{GameRoot} 下载VM{DownloadVm} 外观{Appearance} 账号列表{Choices} 实例{Instances} ms",
            msAccounts, msGameRoot, msDownloadVm, msAppearance, msAccountChoices, msInstances);
    }

    /// <summary>
    /// 首帧之后才做的事：Java 全盘扫描、更新检查。
    /// 这些都不影响窗口长什么样，但 Java 扫描要几百毫秒，摆在构造函数里会直接拖慢冷启动。
    /// 由 App 在 window.Show() 之后调用（不要挪回构造函数）。
    /// </summary>
    public void StartBackgroundWork(bool checkUpdates = true, bool refreshSkin = true)
    {
        _ = LoadJavaOptionsAsync();
        if (checkUpdates) _ = DelayedUpdateCheckAsync();
        if (refreshSkin) _ = RefreshSkinAsync();
    }

    public string GameRoot { get; private set; }

    private static bool IsExternalGameRoot(string root, bool allowExistingVersions = false) =>
        (Directory.Exists(Path.Combine(root, "saves")) ||
         Directory.Exists(Path.Combine(root, "mods")) ||
         (!allowExistingVersions && Directory.Exists(Path.Combine(root, "versions")))) &&
        !GameLibraryDiscovery.IsFangyuLibrary(root);

    /// <summary>
    /// 换一个游戏目录：先探能不能用，能用才落盘并重读实例列表。
    /// 返回 false 时 error 里是给用户看的中文原因。
    /// </summary>
    public bool TryUseGameRoot(string? path, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path)) { error = "没有选择目录。"; return false; }

        string full;
        try { full = Path.GetFullPath(path!); }
        catch (Exception ex) when (Launcher.Application.Diagnostics.GameRootProbe.IsExpected(ex)) { error = ErrorText.Describe(ex); return false; }
        var current = AppPaths.IsGameRootConfirmed && string.Equals(full, GameRoot,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (IsExternalGameRoot(full, allowExistingVersions: current))
        { error = "这是外部游戏库，请先核对原运行目录并复制导入。"; return false; }
        var problem = Launcher.Application.Diagnostics.GameRootProbe.Describe(path);
        if (problem is not null) { error = problem; return false; }

        if (!AppPaths.TrySetGameRoot(full))
        { error = "无法保存游戏目录。请检查写入权限；环境变量指定的位置需要在外部修改。"; return false; }
        GameRoot = full;
        var marker = Path.Combine(full, ".fangyu-library");
        try
        {
            if (!File.Exists(marker))
            {
                using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write);
                file.Write("1"u8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "无法写入游戏库标识");
        }

        GameRootProblem = string.Empty;
        GameRootNotice = string.Empty;
        OnPropertyChanged(nameof(GameRoot));
        RefreshInstances();
        Download.RefreshTarget();
        StatusText = Instances.Count == 0
            ? $"游戏目录已切换到 {full}，这里还没有版本，去「安装向导」或「下载」装一个。"
            : $"游戏目录已切换到 {full} · {Instances.Count} 个版本";
        _logger.LogInformation("游戏目录切换为 {GameRoot}：{Count} 个版本", full, Instances.Count);
        return true;
    }

    /// <summary>
    /// 重新探一次当前游戏目录。盘符消失、U 盘拔掉、目录被删这类变化只在运行时才发现，
    /// 所以在真正要写文件之前（启动/安装）都先问一遍，别等下载到一半才报 IO 错。
    /// </summary>
    public bool RefreshGameRootHealth()
    {
        if (!AppPaths.IsGameRootConfirmed) { StatusText = GameRootProblem = "下载前请先选择游戏保存位置。"; return false; }
        if (!Directory.Exists(GameRoot)) { StatusText = GameRootProblem = "游戏目录暂不可用，请重新连接磁盘或选择目录；未创建其他游戏库。"; return false; }
        if (IsExternalGameRoot(GameRoot, allowExistingVersions: true))
        { StatusText = GameRootProblem = "当前为外部游戏库，请在存储页核对原运行目录并复制导入，保留存档和模组。"; return false; }
        var problem = Launcher.Application.Diagnostics.GameRootProbe.Describe(GameRoot);
        GameRootProblem = problem ?? string.Empty;
        if (problem is null) return true;

        StatusText = problem;
        _logger.LogWarning("游戏目录不可用：{GameRoot}", GameRoot);
        return false;
    }

    [RelayCommand]
    private Task ChooseGameRootAsync() => PickGameRootAsync();

    internal Func<string, string?, Task<string?>> GameFolderPicker { get; set; } = PlatformUi.PickFolderAsync;

    private async Task<bool> PickGameRootAsync()
    {
        if (IsBusy || Download.IsBusy) { Download.Status = StatusText = "请先完成或暂停当前操作。"; return false; }
        try
        {
            var folder = await GameFolderPicker("选择游戏目录（切换位置不会搬移旧文件）",
                Directory.Exists(GameRoot) ? GameRoot : AppPaths.DataDirectory);
            if (folder is null) { Download.Status = "已取消选择游戏目录。"; return false; }
            if (IsExternalGameRoot(folder))
            {
                Download.Status = StatusText = "检测到外部游戏库，请在设置的存储页查找并复制导入，保留原有存档和模组。";
                return false;
            }

            Download.Status = "请确认游戏保存位置。";
            if (!await ConfirmGameRootAsync(folder))
            {
                Download.Status = "已取消切换游戏目录。";
                return false;
            }
            if (IsBusy || Download.IsBusy) { Download.Status = StatusText = "请先完成或暂停当前操作。"; return false; }
            if (!TryUseGameRoot(folder, out var failure))
            {
                Download.Status = StatusText = DiagnosisText = failure ?? "无法使用此目录。";
                return false;
            }
            Download.Status = "已选择游戏目录：" + GameRoot;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "选择或保存游戏目录失败");
            Download.Status = StatusText = "选择或保存游戏目录失败：" + ErrorText.Describe(ex);
            return false;
        }
    }

    private Task<bool> ConfirmGameRootAsync(string folder)
    {
        var confirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AskConfirm("切换游戏目录", "立即保存此位置；旧目录和其中的文件保持原状。", folder + (Launcher.Application.Diagnostics.DiskSpaceProbe.FreeBytes(folder) is {} free ? $"\n可用空间：{free/1073741824d:F1} GB" : ""), "使用此目录",
            () => confirmed.TrySetResult(true), onCancel: () => confirmed.TrySetResult(false));
        return confirmed.Task;
    }

    // ── 自更新 ───────────────────────────────────────────────────────────
    // 检查放在首帧之后（DelayedUpdateCheckAsync 先等 2 秒），避免和 Java 扫描抢启动时间。

    [ObservableProperty]
    private string _updateText = string.Empty;

    [ObservableProperty]
    private bool _hasUpdate;

    [ObservableProperty]
    private bool _isUpdating;

    private UpdateManifest? _pendingUpdate;
    private string? _pendingUpdateLocation;
    private CancellationTokenSource? _launcherUpdateCts;
    [ObservableProperty] private bool _isCheckingLauncherUpdate;
    [ObservableProperty] private bool _launcherUpdateFailed;
    [ObservableProperty] private string _launcherUpdateNotes = "";
    [ObservableProperty] private string _launcherUpdateVersion = "";
    [ObservableProperty] private string _launcherUpdateSize = "";
    [ObservableProperty] private string _launcherUpdateCheckedAt = "尚未检查";

    /// <summary>手动「检查更新」用；正常情况下开机 2 秒后自动跑一次。</summary>
    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        if(IsCheckingLauncherUpdate || IsUpdating) return;
        IsCheckingLauncherUpdate = true; LauncherUpdateFailed = false; UpdateText = "正在检查启动器更新…";
        try
        {
            var location = UpdateSettings.ReadUrl(AppPaths.DataDirectory) ?? DefaultUpdateLocation;
            var result = await _updateClient.CheckAsync(BuildInfo.Version, location).ConfigureAwait(true);
            LauncherUpdateCheckedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

            if (result.Manifest is { } manifest)
            {
                _pendingUpdate = manifest;
                _pendingUpdateLocation = result.Location;
                LauncherUpdateNotes = manifest.Notes ?? "此版本未提供更新说明。";
                LauncherUpdateVersion = manifest.Version;
                LauncherUpdateSize = $"{manifest.TotalBytes / 1048576d:F1} MB";
                UpdateText = $"发现新版本 {manifest.Version}（当前 {BuildInfo.Version}）";
                HasUpdate = true;
                _logger.LogInformation("发现新版本 {Version}", manifest.Version);
                return;
            }

            _pendingUpdate = null;
            HasUpdate = false;
            LauncherUpdateNotes = ""; LauncherUpdateVersion = ""; LauncherUpdateSize = "";
            LauncherUpdateFailed = result.Failed;
            UpdateText = result.Reason ?? "已完成更新检查。";
        }
        catch (Exception ex)
        {
            _pendingUpdate = null; HasUpdate = false; LauncherUpdateFailed = true;
            LauncherUpdateNotes = ""; LauncherUpdateVersion = ""; LauncherUpdateSize = "";
            UpdateText = "暂时无法检查更新：" + ErrorText.Describe(ex);
            _logger.LogWarning(ex, "检查更新失败");
        }
        finally { IsCheckingLauncherUpdate = false; }
    }

    /// <summary>下载新版本 → 交给 mclupd 替换文件 → 主程序退出，让 updater 重启它。</summary>
    [RelayCommand]
    private async Task ApplyUpdateAsync()
    {
        if(IsBusy || Download.IsBusy || IsModBusy) { StatusText = UpdateText = "请先完成或暂停当前任务，再更新启动器。"; return; }
        lock(_running) if(_running.Count > 0) { StatusText = UpdateText = "请先关闭正在运行的游戏，再更新启动器。"; return; }
        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "更新启动器");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        if (_pendingUpdate is not { } manifest || IsUpdating)
            return;

        IsUpdating = true; IsBusy = true; LauncherUpdateFailed = false;
        _launcherUpdateCts?.Dispose(); _launcherUpdateCts = new CancellationTokenSource();
        var updateOperation = _launcherUpdateCts;
        try
        {
            var updater = LaunchSelfUpdater is null ? FindUpdater() ?? throw new FileNotFoundException("找不到更新器，安装包可能不完整，请重新下载启动器。") : null;
            if(LaunchSelfUpdater is not null) SingleFileUpdate.ValidateManifest(manifest);
            var target = UpdateTargetDirectory?.Invoke() ?? AppContext.BaseDirectory;
            var progress = new Progress<UpdateProgress>(report =>
            {
                if(!IsUpdating || _launcherUpdateCts != updateOperation || updateOperation.IsCancellationRequested) return;
                ProgressPercent = report.Percent;
                StatusText = UpdateText = $"{report.Stage} {report.Percent:F0}% {report.Detail}";
            });

            var staging = await _updateClient.StageAsync(
                manifest,
                _pendingUpdateLocation,
                target,
                AppPaths.DataDirectory,
                progress, _launcherUpdateCts.Token).ConfigureAwait(true);

            if(LaunchSelfUpdater is not null)
            {
                await LaunchSelfUpdater(staging, target, _launcherUpdateCts.Token);
                StatusText = UpdateText = "更新已就绪，正在重启…";
                PlatformUi.Shutdown();
                return;
            }

            StatusText = $"更新已就绪（{staging.DownloadedFiles} 个文件），正在重启…";
            _logger.LogInformation("更新暂存完成：{Directory}", staging.Directory);

            var startInfo = new ProcessStartInfo(updater!)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(updater)!,
            };
            startInfo.ArgumentList.Add("--staging");
            startInfo.ArgumentList.Add(staging.Directory);
            startInfo.ArgumentList.Add("--target");
            startInfo.ArgumentList.Add(target);
            startInfo.ArgumentList.Add("--restart");
            startInfo.ArgumentList.Add(manifest.EntryOrDefault(Path.GetFileName(Environment.ProcessPath) ?? "方隅.exe"));
            startInfo.ArgumentList.Add("--wait-pid");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());

            Process.Start(startInfo);
            PlatformUi.Shutdown();
        }
        catch (Exception ex)
        {
            LauncherUpdateFailed = ex is not OperationCanceledException;
            _logger.LogError(ex, "应用更新失败");
            StatusText = UpdateText = ex is OperationCanceledException ? "已取消下载，旧版保持不变；可以重新尝试更新。" : "更新失败：" + ErrorText.Describe(ex);
            if (BlockedAppGuidance.TryFor(ex) is { } blocked)
            {
                DiagnosisText = blocked.ToDisplayText();
                StatusText = "更新失败：" + blocked.Title;
            }

        }
        finally { IsUpdating = false; IsBusy = false; ProgressPercent = 0; }
    }

    [RelayCommand] private void CancelLauncherUpdate() => _launcherUpdateCts?.Cancel();

    private async Task DelayedUpdateCheckAsync()
    {
        // 首帧之后再上网：1.5 秒足够让窗口显示完，也不至于让用户等太久
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        if(ShouldCheckLauncherUpdates?.Invoke() == false) return;
        await CheckUpdateAsync();
    }

    /// <summary>单文件版从内嵌资源提取更新器；普通构建继续查找安装目录中的更新器。</summary>
    private static string? FindUpdater()
    {
        // 单文件版优先使用随主程序发布的更新器，避免旧目录残留抢先被使用。
        using var embedded = typeof(MainViewModel).Assembly.GetManifestResourceStream("Launcher.Updater.mclupd.exe");
        if (embedded is not null)
            return Launcher.Infrastructure.Update.EmbeddedUpdater.Extract(embedded, AppPaths.CacheDirectory);

        var baseDirectory = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDirectory, "updater", "mclupd.exe"),
                     Path.Combine(baseDirectory, "mclupd.exe"),
                 })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>右侧主区域的下载中心（内嵌，不弹窗）。</summary>
    public DownloadViewModel Download { get; }

    [ObservableProperty]
    private bool _isInstanceSection = true;

    public bool IsDownloadSection => !IsInstanceSection;

    [RelayCommand]
    private void ShowInstances()
    {
        BeforeMainNavigation?.Invoke();
        IsInstanceSection = true;
    }

    [RelayCommand]
    private void ShowDownloads()
    {
        BeforeMainNavigation?.Invoke();
        IsInstanceSection = false;
        Download.RefreshTarget();
        var scheduled=false;
        ScheduleResourceLoad(ref scheduled);
        if(!scheduled) _ = Download.EnsureLoadedAsync();
    }

    partial void ScheduleResourceLoad(ref bool scheduled);

    partial void OnIsInstanceSectionChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDownloadSection));
    }

    public ObservableCollection<InstanceCard> Instances { get; } = [];

    [ObservableProperty]
    private InstanceCard? _selectedInstance;

    // ---------- 版本设置 ----------

    public ObservableCollection<JavaOption> JavaOptions { get; } = [];

    [ObservableProperty]
    private JavaOption? _selectedJava;

    [ObservableProperty]
    private int _memoryMb = 4096;
    [ObservableProperty] private bool _automaticMemory = true;
    partial void OnAutomaticMemoryChanged(bool value) { if(value)MemoryMb=InstanceSettings.AdaptiveMemoryMb(); }
    partial void OnMemoryMbChanged(int value) { if(AutomaticMemory&&value!=InstanceSettings.AdaptiveMemoryMb())AutomaticMemory=false; }

    /// <summary>JVM 档位下拉的选中下标：0 默认 / 1 快速 / 2 兼容（对应 <see cref="JvmPreset"/>）。</summary>
    [ObservableProperty]
    private int _jvmPresetIndex;

    /// <summary>下载源下拉：0 官方直连 / 1 BMCLAPI 镜像。</summary>
    public IReadOnlyList<string> DownloadSources { get; } =
        ["官方（Mojang / Fabric）", "镜像（BMCLAPI，国内加速）"];

    [ObservableProperty]
    private int _downloadSourceIndex;

    /// <summary>
    /// 切源立刻写 settings.json 并让 provider 丢掉缓存，所以不用等重启，
    /// 下一批下载就走新源。初始化时改的是 backing field，不会触发这里。
    /// </summary>
    partial void OnDownloadSourceIndexChanged(int value)
    {
        var source = value == 1 ? DownloadSource.Bmclapi : DownloadSource.Official;
        try
        {
            DownloadSourceStore.Write(source, AppPaths.DataDirectory);
            _downloadSource.Invalidate();
            SettingsHint = source == DownloadSource.Bmclapi
                ? "下载源：镜像（下一批下载生效）"
                : "下载源：官方（下一批下载生效）";
            StatusText = source == DownloadSource.Bmclapi ? "已切换到 BMCLAPI 镜像" : "已切换到官方源";
        }
        catch (Exception ex)
        {
            SettingsHint = "切换下载源失败：" + ErrorText.Describe(ex);
        }
    }

    [ObservableProperty]
    private string _extraJvmArgs = string.Empty;

    [ObservableProperty]
    private string _extraGameArgs = string.Empty;

    [ObservableProperty]
    private int _windowWidth = 1280;

    [ObservableProperty]
    private int _windowHeight = 720;

    [ObservableProperty]
    private bool _isSettingsOpen;

    [ObservableProperty]
    private string _settingsHint = string.Empty;

    /// <summary>启动失败时的诊断结论（含建议与日志路径），空串表示没有失败。</summary>
    [ObservableProperty]
    private string _diagnosisText = string.Empty;

    public bool HasDiagnosis => DiagnosisText.Length > 0;

    partial void OnDiagnosisTextChanged(string value) => OnPropertyChanged(nameof(HasDiagnosis));

    /// <summary>把诊断结论连同版本、游戏目录、时间拼成一份可粘贴的报告。剪贴板经常被别的进程占用，失败要能说清原因。</summary>
    [RelayCommand]
    private async Task CopyDiagnosisAsync()
    {
        var report =
            $"{DiagnosisText}\n\n" +
            $"启动器：{BuildInfo.Name} {BuildInfo.Version}\n" +
            $"游戏目录：{GameRoot}\n" +
            $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}";

        try
        {
            await PlatformUi.CopyTextAsync(report);
            StatusText = "诊断信息已复制到剪贴板";
        }
        catch (Exception ex)
        {
            StatusText = "复制失败：" + ErrorText.Describe(ex);
        }
    }

    // ── 通用确认气泡：删除版本、清理磁盘都走这里，不再弹系统 MessageBox ──

    [ObservableProperty] private bool _isConfirmOpen;
    [ObservableProperty] private string _confirmTitle = string.Empty;
    [ObservableProperty] private string _confirmMessage = string.Empty;
    [ObservableProperty] private string _confirmDetail = string.Empty;
    [ObservableProperty] private string _confirmOkText = "确定";
    [ObservableProperty] private bool _confirmOffersJavaCleanup;
    [ObservableProperty] private bool _confirmDeleteManagedJava;
    [ObservableProperty] private string _confirmJavaCleanupText = string.Empty;

    private Action? _confirmAction, _cancelAction;
    [ObservableProperty] private bool _confirmShowCancel = true;

    /// <summary>确认按钮是不是「删除」这类不可挽回的动作——是的话按钮画成红底白字。</summary>
    [ObservableProperty] private bool _confirmIsDanger;

    public bool HasConfirmDetail => ConfirmDetail.Length > 0;

    partial void OnConfirmDetailChanged(string value) => OnPropertyChanged(nameof(HasConfirmDetail));

    private void AskConfirm(string title, string message, string detail, string okText, Action? action = null, bool showCancel = true, bool danger = false, Action? onCancel = null)
    {
        ConfirmOffersJavaCleanup=false;
        ConfirmDeleteManagedJava=false;
        ConfirmTitle = title;
        ConfirmMessage = message;
        ConfirmDetail = detail;
        ConfirmOkText = okText;
        ConfirmShowCancel = showCancel;
        ConfirmIsDanger = danger;
        _cancelAction?.Invoke();
        _cancelAction = onCancel;
        _confirmAction = action;
        IsConfirmOpen = true;
        _logger.LogInformation("确认气泡：{Title}，IsConfirmOpen={Open}，Detail 长度 {Length}",
            title, IsConfirmOpen, detail.Length);
    }

    [RelayCommand]
    private void ConfirmOk()
    {
        IsConfirmOpen = false;
        _cancelAction = null;
        var action = _confirmAction;
        _confirmAction = null;
        action?.Invoke();
    }

    [RelayCommand]
    private void ConfirmCancel()
    {
        var cancel = _cancelAction;
        _cancelAction = null;
        cancel?.Invoke();
        IsConfirmOpen = false;
        _confirmAction = null;
    }

    /// <summary>「被拦截了？」：把 SmartScreen / Defender 的处置步骤摊开给用户看。</summary>
    [RelayCommand]
    private void ShowBlockedHelp()
    {
        var guidance = BlockedAppGuidance.Generic;
        AskConfirm(guidance.Title, guidance.Summary, guidance.ToStepsText(), "知道了", showCancel: false);
    }

    partial void OnSelectedInstanceChanged(InstanceCard? value)
    {
        LoadSettings(value?.InstanceId);
        OpenGameDirectoryCommand.NotifyCanExecuteChanged();
        OpenInstanceFolderCommand.NotifyCanExecuteChanged();
        DeleteInstanceCommand.NotifyCanExecuteChanged();
        ExportInstanceCommand.NotifyCanExecuteChanged();
        CheckModUpdatesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanStopGame));
        _ = RefreshModsAsync();
    }

    private void LoadSettings(string? instanceId)
    {
        if (instanceId is null)
        {
            SettingsHint = string.Empty;
            return;
        }

        var settings = InstanceSettings.Load(GameRoot, instanceId);
        MemoryMb = settings.MemoryMb;
        AutomaticMemory = settings.AutomaticMemory;
        JvmPresetIndex = (int)settings.JvmPreset;
        ExtraJvmArgs = settings.ExtraJvmArgs ?? string.Empty;
        ExtraGameArgs = settings.ExtraGameArgs ?? string.Empty;
        WindowWidth = settings.WindowWidth;
        WindowHeight = settings.WindowHeight;

        SelectedJava =
            JavaOptions.FirstOrDefault(o => o.ExecutablePath is not null
                && string.Equals(o.ExecutablePath, settings.JavaPath, StringComparison.OrdinalIgnoreCase))
            ?? JavaOptions.FirstOrDefault();

        SettingsHint = settings.JavaPath is null ? "Java：自动（按版本要求挑最高的）" : "Java：已指定";
    }

    // ── 本地模组管理 ─────────────────────────────────────────────────────
    // 只读扫描 + 上游更新检查。真正的「更新」是删掉旧文件再调 ModInstallService，
    // 所以必须先让用户确认（旧文件可能在整合包里带中文前缀）。

    /// <summary>界面用的模组行；ToString 给 UIA / 无障碍读。</summary>
    public sealed record ModRow(
        string FileName, string Title, string Meta, bool Enabled, string? ModId, string FullPath)
    {
        public string StateText => Enabled ? "启用" : "已停用";
        public override string ToString() => $"{Title} {Meta}（{StateText}）";
    }

    /// <summary>界面用的更新候选行。</summary>
    public sealed record ModUpdateRow(
        string ModId, string FileName, string Title, string VersionText, string Source, ModUpdateCandidate Candidate)
    {
        public override string ToString() => $"{Title} {VersionText}（{Source}）";
    }

    public ObservableCollection<ModRow> InstalledMods { get; } = [];
    public ObservableCollection<ModUpdateRow> ModUpdates { get; } = [];
    private int _modScanRevision;

    [ObservableProperty]
    private string _modSummary = "先选一个版本";

    [ObservableProperty]
    private string _modWarnings = string.Empty;

    [ObservableProperty]
    private bool _hasModWarnings;

    [ObservableProperty]
    private bool _isModBusy;

    [RelayCommand]
    private async Task RefreshModsAsync()
    {
        var revision=Interlocked.Increment(ref _modScanRevision);
        var root=GameRoot;
        ModUpdates.Clear();
        InstalledMods.Clear();
        ModWarnings = string.Empty;
        HasModWarnings = false;

        if (SelectedInstance is not { } instance)
        {
            ModSummary = "先选一个版本";
            return;
        }

        try
        {
            var modsDirectory = Path.Combine(root, "instances", instance.InstanceId, ".minecraft", "mods");
            var scan = await Task.Run(() => InstalledModScanner.Scan(modsDirectory)).ConfigureAwait(true);
            if(revision!=_modScanRevision||GameRoot!=root||SelectedInstance?.InstanceId!=instance.InstanceId)return;
            foreach (var mod in scan.Mods)
            {
                InstalledMods.Add(new ModRow(
                    mod.FileName,
                    mod.Name ?? Path.GetFileNameWithoutExtension(mod.FileName),
                    BuildModMeta(mod),
                    mod.Enabled,
                    mod.ModId,
                    mod.FullPath));
            }

            ModSummary = scan.Mods.Count == 0
                ? "这个版本还没有模组（把 .jar 拖进窗口也能装）"
                : $"{scan.Mods.Count} 个模组 · 启用 {scan.EnabledCount} / 停用 {scan.DisabledCount} · 共 {scan.TotalMegabytes:N1} MB";

            if (scan.DuplicateModIdCount > 0)
            {
                ModWarnings = $"有 {scan.DuplicateModIdCount} 个 modId 装了两份：{string.Join("、", scan.DuplicateModIds.Take(4))}"
                    + " —— 进游戏前建议只留一个，否则 Forge 会报 duplicate mod。";
                HasModWarnings = true;
            }
        }
        catch (Exception ex)
        {
            ModSummary = "读取模组失败：" + ErrorText.Describe(ex);
        }
    }

    private static string BuildModMeta(InstalledMod mod)
    {
        var version = string.IsNullOrWhiteSpace(mod.Version) ? null : mod.Version;
        var loader = string.IsNullOrWhiteSpace(mod.LoaderKind) ? null : mod.LoaderKind;
        var size = mod.Bytes >= 1024 * 1024
            ? $"{mod.Bytes / 1024d / 1024d:N1} MB"
            : $"{mod.Bytes / 1024d:N0} KB";
        var parts = new[] { version, loader, size }.Where(p => p is not null);
        return string.Join(" · ", parts);
    }

    [RelayCommand]
    private async Task CheckModUpdatesAsync()
    {
        if (SelectedInstance is not { } instance || IsModBusy || IsBusy || Download.IsBusy) return;
        var root=GameRoot;

        IsModBusy = true;
        StatusText = "正在检查模组更新…";
        try
        {
            var progress = new Progress<ModInstallProgress>(p =>
                StatusText = $"{p.Stage} {p.Percent:N0}%{(p.Detail is null ? string.Empty : " · " + p.Detail)}");
            var report = await _modUpdates.CheckAsync(root, instance.InstanceId, progress: progress,
                ct: _runningCts?.Token ?? CancellationToken.None, channel:ModUpdateReleaseChannel).ConfigureAwait(true);
            if(GameRoot!=root||SelectedInstance?.InstanceId!=instance.InstanceId)return;

            ModUpdates.Clear();
            foreach (var candidate in report.Updates.Where(c=>IsModUpdateAllowed?.Invoke(c)??true))
            {
                ModUpdates.Add(new ModUpdateRow(
                    candidate.ModId,
                    candidate.FileName,
                    Path.GetFileNameWithoutExtension(candidate.FileName),
                    $"{candidate.CurrentVersion ?? "?"} → {candidate.LatestVersion ?? "?"}",
                    candidate.Source == ModUpdateCandidate.SourceCurseForge ? "CurseForge" : "Modrinth",
                    candidate));
            }

            StatusText = report.UpdateCount == 0
                ? $"已检查 {report.CheckedCount} 个模组，都是最新（{report.FailedCount} 个查不到上游）"
                : $"发现 {report.UpdateCount} 个可更新（检查 {report.CheckedCount} 个，{report.FailedCount} 个查不到）";
        }
        catch (Exception ex)
        {
            StatusText = "检查模组更新失败：" + ErrorText.Describe(ex);
        }
        finally
        {
            IsModBusy = false;
        }
    }

    [RelayCommand]
    private void UpdateMod(ModUpdateRow? row)
    {
        if (row is null || SelectedInstance is not { } instance) return;
        if(PreviewModUpdate is not null){_ = PreviewModUpdate(row);return;}

        AskConfirm(
            "更新模组",
            $"把「{row.Title}」从 {row.Candidate.CurrentVersion ?? "当前版本"} 换到 {row.Candidate.LatestVersion ?? "最新版"}？",
            $"会先准备并校验新版与缺失前置，再替换 {row.FileName}。下载失败不会删除旧文件。\n"
            + "如果这个模组是整合包自带的，更新后可能和整合包其他模组对不上版本，更新前会保存实例快照，出问题可在「历史与预设」中恢复。",
            "更新",
            () => _ = ApplyModUpdateAsync(instance, row));
    }

    private async Task ApplyModUpdateAsync(InstanceCard instance, ModUpdateRow row)
    {
        if(PersistentModUpdate is not null){await PersistentModUpdate(instance.InstanceId,row.Candidate);return;}
        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "更新模组");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        if (IsBusy) { StatusText = "还有别的任务在跑，等它结束"; return; }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        _runningCts = cts;
            ShowsNetworkFix = false;
        IsBusy = true;
        try
        {
            var progress = new Progress<ModInstallProgress>(p =>
                StatusText = $"{p.Stage} {p.Percent:N0}%{(p.Detail is null ? string.Empty : " · " + p.Detail)}");
            if(BeforeModUpdate is not null)await BeforeModUpdate(instance.InstanceId,row.Title,cts.Token);
            var report = await _modUpdateInstaller.UpdateAsync(
                GameRoot, instance.InstanceId, row.Candidate, progress, cts.Token).ConfigureAwait(true);

            StatusText = $"「{row.Title}」更新完成：{Path.GetFileName(report.FileName)}（{report.FileBytes / 1024d / 1024d:N1} MB）";
            await RefreshModsAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (IsCancellation(ex))
        {
            StatusText = "已取消";
        }
        catch (Exception ex)
        {
            StatusText = "更新模组失败：" + ErrorText.Describe(ex);
        }
        finally
        {
            _runningCts = null;
            IsBusy = false;
        }
    }

    // ── 导出备份 ────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task ExportInstanceAsync()
    {
        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "导出备份");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        if (IsBusy || Download.IsBusy) { StatusText = "请等待当前任务结束后再导出"; return; }
        if (SelectedInstance is not { } instance)
        {
            StatusText = "先选一个版本";
            return;
        }

        var exportPath = await PlatformUi.SaveFileAsync("导出版本备份", "Zip 压缩包 (*.zip)|*.zip",
            $"{SanitizeFileName(instance.DisplayName)}-{DateTime.Now:yyyyMMdd}.zip");
        if (exportPath is null) return;

        using var cts = new CancellationTokenSource();
        _runningCts = cts;
            ShowsNetworkFix = false;
        IsBusy = true;
        try
        {
            var progress = new Progress<string>(text => StatusText = text);
            var report = await _exportService.ExportAsync(
                GameRoot, instance.InstanceId, exportPath, progress: progress,
                ct: cts.Token).ConfigureAwait(true);
            StatusText = report.ToSummary();
        }
        catch (Exception ex) when (IsCancellation(ex))
        {
            StatusText = "已取消";
        }
        catch (Exception ex)
        {
            StatusText = "导出失败：" + ErrorText.Describe(ex);
        }
        finally
        {
            if (ReferenceEquals(_runningCts, cts)) _runningCts = null;
            IsBusy = false;
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "instance" : cleaned;
    }

    [RelayCommand]
    private async Task LoadJavaOptionsAsync()
    {
        try
        {
            var javas = await _javaLocator.DiscoverAsync(CancellationToken.None).ConfigureAwait(true);
            JavaOptions.Clear();
            JavaOptions.Add(JavaOption.Auto);
            foreach (var java in javas.OrderByDescending(j => j.MajorVersion))
                JavaOptions.Add(new JavaOption($"Java {java.MajorVersion}", java.ExecutablePath, java.MajorVersion));

            LoadSettings(SelectedInstance?.InstanceId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "扫描 Java 失败");
        }
    }

    [RelayCommand]
    private void SaveSettings()
    {
        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "保存实例设置");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        if (SelectedInstance is not { } instance)
        {
            SettingsHint = "先选一个版本";
            return;
        }

        var settings = new InstanceSettings(
            MemoryMb: MemoryMb,
            AutomaticMemory: AutomaticMemory,
            JavaPath: SelectedJava?.ExecutablePath,
            JvmPreset: (JvmPreset)JvmPresetIndex,
            ExtraJvmArgs: ExtraJvmArgs,
            ExtraGameArgs: ExtraGameArgs,
            WindowWidth: WindowWidth,
            WindowHeight: WindowHeight).Normalized();

        try
        {
            settings.Save(GameRoot, instance.InstanceId);
            MemoryMb = settings.MemoryMb;
            SettingsHint = $"已保存 · {settings.MemoryMb} MB · {(settings.JavaPath is null ? "Java 自动" : "Java 指定")}";
            StatusText = $"版本 {instance.DisplayName} 的设置已保存";
        }
        catch (Exception ex)
        {
            SettingsHint = "保存失败：" + ErrorText.Describe(ex);
        }
    }

    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>
    /// 底栏是否显示状态行：默认的「就绪」不算信息，隐藏后界面更简洁；
    /// 安装进度、删除失败等真实提示仍会显示。
    /// </summary>
    public bool HasStatusText => StatusText.Length > 0 && StatusText is not ("就绪" or "Ready");

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(HasStatusText));

    /// <summary>游戏目录不可用时的中文说明（空字符串表示正常）。</summary>
    [ObservableProperty]
    private string _gameRootProblem = string.Empty;

    public bool HasGameRootProblem => GameRootProblem.Length > 0;

    /// <summary>上次记住的游戏目录失效、已经回退到默认目录时的一句说明（不影响使用）。</summary>
    [ObservableProperty]
    private string _gameRootNotice = string.Empty;

    public bool HasGameRootNotice => GameRootNotice.Length > 0;

    partial void OnGameRootNoticeChanged(string value)
    {
        OnPropertyChanged(nameof(HasGameRootNotice));
        OnPropertyChanged(nameof(EmptyStateHint));
    }

    partial void OnGameRootProblemChanged(string value)
    {
        OnPropertyChanged(nameof(HasGameRootProblem));
        OnPropertyChanged(nameof(EmptyStateHint));
    }

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>有任务在跑时才显示「取消」按钮。</summary>
    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private double _progressPercent;

    // ── 正版账号 ─────────────────────────────────────────────────────────
    [ObservableProperty] private MicrosoftAccount? _account;
    [ObservableProperty] private string _loginCode = string.Empty;
    [ObservableProperty] private string _loginHint = string.Empty;
    [ObservableProperty] private bool _isLoggingIn;

    // ── 头像 ─────────────────────────────────────────────────────────────
    // 皮肤只用于显示：取不到就用首字母占位，任何失败都不影响登录与启动。
    [ObservableProperty] private object? _skinHead;

    public bool HasSkinHead => SkinHead is not null;

    public string AccountInitial
    {
        get
        {
            var name = Account?.Name ?? _library?.OfflineIdentity.Name ?? "?";
            name = name.Trim();
            return name.Length > 0 ? name[..1].ToUpperInvariant() : "?";
        }
    }

    partial void OnSkinHeadChanged(object? value) => OnPropertyChanged(nameof(HasSkinHead));

    public Task LoadStartupAvatarAsync(CancellationToken ct) => RefreshSkinAsync(ct);

    private async Task RefreshSkinAsync(CancellationToken ct = default)
    {
        var account = Account;
        if (account is null) { SkinHead = null; return; }
        try
        {
            var result = await Task.Run(() => _skins.FetchAsync(account.Uuid, account.Name, ct), ct).ConfigureAwait(true);
            var url = result.Skin?.SkinUrl;
            _logger.LogInformation("皮肤：ok={Ok} reason={Reason} url={Url}", result.IsSuccess, result.Reason, url ?? "(空)");
            var head = string.IsNullOrWhiteSpace(url) ? null : await LoadHeadAsync(url, ct).ConfigureAwait(true);
            if (Account == account && !ct.IsCancellationRequested) SkinHead = head;
            else if (head is IDisposable disposable) disposable.Dispose();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The startup budget expired or the logo was closed; keep a usable fallback.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "取皮肤失败");
            if (Account == account) SkinHead = null;
        }
    }

    // 用启动器自己的 HttpClient 取纹理：BitmapImage 的 UriSource 走系统代理，代理不可用时会静默失败
    private static readonly HttpClient SkinHttpClient =
        HttpClientFactory.Create("MCLauncher-Skin/1.0", TimeSpan.FromSeconds(20));

    /// <summary>皮肤图是 64x64，头部在 (8,8) 的 8x8 方块；后台解码后冻结，避免跨线程访问。</summary>
    private Task<object?> LoadHeadAsync(string url, CancellationToken ct = default) => Task.Run<object?>(async () =>
    {
        try
        {
            var bytes = await SkinHttpClient.GetByteArrayAsync(url, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return PlatformUi.DecodeSkinHead(bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "皮肤图解码失败：{Url}", url);
            return null;
        }
    });

    public string AccountText =>        Account is null
            ? $"离线 · {_library?.OfflineIdentity.Name ?? "Developer"}"
            : $"{Account.Name}（正版）";

    public string AccountDetail => Account is null
        ? "没登录正版账号，用离线身份进游戏，进不了需要正版验证的服务器"
        : $"正版账号 · 令牌{(Account.NeedsRefresh ? "即将过期，启动时自动续期" : "有效")}";

    public bool HasAccount => Account is not null;

    /// <summary>离线用户名，直接绑在界面输入框上；失焦时写盘并重算 UUID。</summary>
    [ObservableProperty] private string _offlineName = "Developer";

    partial void OnOfflineNameChanged(string value)
    {
        if (_library is null) return;
        if (!OfflineIdentityFactory.IsValidName(value))
        { ReportAccountStatus("离线用户名只能 3–16 位字母、数字或下划线"); return; }
        if (CommitAccounts(library => library.SetOfflineName(value), "离线用户名已保存"))
        {
            OnPropertyChanged(nameof(AccountText));
        }
    }

    partial void OnAccountChanged(MicrosoftAccount? value)
    {
        OnPropertyChanged(nameof(AccountText));
        OnPropertyChanged(nameof(AccountDetail));
        OnPropertyChanged(nameof(HasAccount));
        OnPropertyChanged(nameof(AccountInitial));
        _ = RefreshSkinAsync();
    }

    partial void OnIsLoggingInChanged(bool value)
    {
        LaunchCommand.NotifyCanExecuteChanged();
        NotifyAccountActions();
    }

    private bool CanLogin() => CanManageAccounts && PlatformUi.CanStoreSecrets(_secretProtector);

    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanLogin))]
    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        if (!CanLogin()) return;

        IsLoggingIn = true;
        LoginCode = string.Empty;
        LoginHint = string.Empty;

        try
        {
            ReportAccountStatus("正在申请登录代码…");
            var session = await _auth.StartDeviceCodeAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            LoginCode = session.UserCode;
            await CopyToClipboardAsync(session.UserCode);
            LoginHint = $"已在浏览器打开 {session.VerificationUri}，代码 {session.UserCode} 已复制到剪贴板，粘贴进去即可";
            OpenInBrowser(session.VerificationUri);
            ReportAccountStatus("等待你在浏览器里完成授权，可点击「取消登录」。");

            var progress = new Progress<string>(message => LoginHint = message);
            var account = await _auth.WaitForLoginAsync(session, progress, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (!SaveSignedInAccount(account)) return;

            LoginCode = string.Empty;
            LoginHint = string.Empty;
            StatusText = $"已登录：{account.Name}";
            _logger.LogInformation("微软登录成功：{Account}", account);
        }
        catch (OperationCanceledException)
        {
            ReportAccountStatus("已取消登录，原有身份保持不变");
            LoginCode = string.Empty;
            LoginHint = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "微软登录失败");
            ReportAccountStatus("登录失败：" + ErrorText.Describe(ex));
            LoginCode = string.Empty;
            LoginHint = string.Empty;
        }
        finally
        {
            LoginCode = string.Empty; LoginHint = string.Empty;
            IsLoggingIn = false;
        }
    }

    /// <summary>用系统默认浏览器打开链接；失败只记日志，不打断登录流程。</summary>
    private void OpenInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开浏览器失败：{Url}", url);
        }
    }

    /// <summary>把设备码放进剪贴板，省得用户手抄。</summary>
    private async Task CopyToClipboardAsync(string text)
    {
        try
        {
            await PlatformUi.CopyTextAsync(text);
        }
        catch (Exception ex)
        {
            // 剪贴板被别的程序占着是常事，不值得让登录停下来
            _logger.LogDebug(ex, "写剪贴板失败");
        }
    }

    /// <summary>Refresh only the selected identity; failure never silently changes the player identity.</summary>
    private async Task<MicrosoftAccount?> EnsureFreshAccountAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Account is not { } current) return null;
        if (!current.NeedsRefresh) return current;
        try
        {
            StatusText = "正在验证当前正版账号…";
            var fresh = await _auth.RefreshAsync(current, ct);
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(fresh.Uuid, current.Uuid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("续期返回的身份与当前账号不一致");
            if (!CommitAccounts(library => library.AddOrUpdate(fresh), "账号验证完成"))
                throw new InvalidOperationException("无法保存续期后的登录信息，请检查数据目录后重试");
            return fresh;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning("正版账号验证失败：{ErrorType}", ex.GetType().Name);
            throw new InvalidOperationException("正版账号验证失败，请重新登录，或在账号管理中主动选择离线身份。", ex);
        }
    }
    public string EmptyStateHint =>
        HasGameRootProblem
            ? GameRootProblem
            : Instances.Count == 0
            ? (HasGameRootNotice
                ? GameRootNotice + "\n还没有版本。\n点击左下角「安装向导」一键准备，或前往「下载」选择版本。"
                : "还没有版本。\n点击左下角「安装向导」一键准备，或前往「下载」选择版本。")
            : "「启动游戏」使用上方显示的身份启动当前版本；\n"
              + "左侧「下载」里可以装模组、整合包、资源包、数据包与光影包；\n"
              + "下面的「版本设置」能改内存、Java 和额外参数，保存后写进这个版本的 settings.json。";

    partial void OnIsBusyChanged(bool value)
    {
        InstallCommand.NotifyCanExecuteChanged();
        ImportModpackCommand.NotifyCanExecuteChanged();
        DeleteInstanceCommand.NotifyCanExecuteChanged();
        LaunchCommand.NotifyCanExecuteChanged();
        CanCancel = value;
        NotifyAccountActions();
    }

    /// <summary>
    /// 取消当前耗时任务。这里只发信号：收尾（IsBusy、进度条、_runningCts）都交给命令自己的 finally，
    /// 免得按钮把状态提前放掉、命令还在跑。
    /// </summary>
    [RelayCommand]
    private void Cancel()
    {
        if(CancelPersistentTask?.Invoke()==true){StatusText="正在取消并清理…";return;}
        if (_runningCts is not { } cts || cts.IsCancellationRequested) return;

        try
        {
            cts.Cancel();
            StatusText = "正在取消…";
            _logger.LogInformation("用户请求取消当前任务");
        }
        catch (Exception ex)
        {
            // 命令恰好在这一瞬间收尾并释放了 cts，或者某个注册回调自己抛了；都不该让 UI 线程挂掉
            _logger.LogWarning(ex, "取消信号发出失败");
        }
    }

    /// <summary>取消常被 HttpClient / Task.WhenAll 包一层 AggregateException，剥到内层再判断。</summary>
    private static bool IsCancellation(Exception? ex) => ex switch
    {
        null => false,
        OperationCanceledException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsCancellation),
        _ => IsCancellation(ex.InnerException),
    };

    private bool CanInstall() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "安装游戏");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        IsBusy = true;
        ProgressPercent = 0;
        StatusText = $"开始安装 {DefaultVersion}…";

        // 取消源在真正开始干活时才建：放命令入口会被并行命令相互覆盖
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        _runningCts = cts;
            ShowsNetworkFix = false;

        try
        {
            var progress = new Progress<DownloadProgress>(p =>
            {
                ProgressPercent = p.Percent;
                StatusText = $"{p.Percent:F0}%  {p.CompletedBytes / 1024.0 / 1024.0:F1} MB  {p.CurrentFile}";
            });

            var report = await _installer.InstallAsync(DefaultVersion, GameRoot, includeAssets: true, progress, cts.Token);
            _logger.LogInformation("安装完成：{Report}", report);
            StatusText = "安装完成：" + report;
            RefreshInstances();
        }
        catch (Exception ex) when (IsCancellation(ex))
        {
            _logger.LogInformation(ex, "安装已取消");
            StatusText = "已取消";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "安装失败");
            StatusText = DescribeFailure("安装失败：", ex);
        }
        finally
        {
            if (ReferenceEquals(_runningCts, cts)) _runningCts = null;
            IsBusy = false;
            ProgressPercent = 0;
        }
    }

    private readonly HashSet<string> _startingGames=[];
    /// <summary>
    /// 用户显式点过「仍然启动（跳过启动前检查）」之后的一次性放行条。
    /// 每次启动取走一次，绝不长期免检；只放行模组兼容性结论，其它启动前提照常检查。
    /// </summary>
    private readonly ModCheckBypass _modCheckBypass = new();
    public bool IsGameStarting(string id)=>_startingGames.Contains(id);
    public bool IsSelectedGameStarting=>SelectedInstance is {} instance&&IsGameStarting(instance.InstanceId);
    partial void LaunchingGamesChanged();
    private void SetGameStarting(string id,bool starting)
    {
        if(starting)_startingGames.Add(id);else _startingGames.Remove(id);
        OnPropertyChanged(nameof(IsSelectedGameStarting));LaunchCommand.NotifyCanExecuteChanged();
        Download.RefreshInstalledResource();LaunchingGamesChanged();
    }
    private bool CanLaunch() => !IsBusy && !IsLoggingIn && SelectedInstance is not null&&!IsSelectedGameStarting;

    /// <summary>取走一次「跳过模组检查」放行条；没有申请过就返回 false（默认仍然拦截）。</summary>
    private bool ConsumeModCheckBypass() => _modCheckBypass.Consume();

    /// <summary>当前选中实例是否有我们手里握着句柄的运行中进程（「停止」按钮的可见性）。</summary>
    public bool CanStopGame
    {
        get
        {
            if (SelectedInstance is not { } instance) return false;
            lock (_running) return _runningProcesses.ContainsKey(instance.InstanceId);
        }
    }

    [RelayCommand]
    private async Task StopGameAsync()
    {
        if (SelectedInstance is not { } instance) return;
        IGameProcess? process;
        lock (_running) _runningProcesses.TryGetValue(instance.InstanceId, out process);
        if (process is null) return;

        bool IsSameGameRunning()
        {
            lock (_running)
            {
                return _runningProcesses.TryGetValue(instance.InstanceId, out var current)
                    && ReferenceEquals(current, process) && !process.HasExited;
            }
        }

        try
        {
            if (!IsSameGameRunning()) return;
            if (process.TryRequestClose())
            {
                StatusText = $"已请求「{instance.DisplayName}」正常退出，正在等待保存…";
                var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (IsSameGameRunning() && DateTimeOffset.UtcNow < deadline)
                    await Task.Delay(200);
            }

            if (!IsSameGameRunning() || IsConfirmOpen) return;
            AskConfirm("强制结束游戏？", $"「{instance.DisplayName}」尚未退出。",
                "强制结束可能丢失尚未保存的游戏进度。你也可以取消并回到游戏内保存退出。",
                "强制结束", () =>
                {
                    try
                    {
                        if (!IsSameGameRunning()) return;
                        process.Kill();
                        StatusText = $"正在强制结束「{instance.DisplayName}」…";
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
                    {
                        ReportStopGameFailure(ex);
                    }
                }, danger: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            ReportStopGameFailure(ex);
        }
    }

    private void ReportStopGameFailure(Exception exception)
    {
        _logger.LogWarning(exception, "停止游戏进程失败");
        StatusText = "停止游戏失败：" + ErrorText.Describe(exception);
    }

    private Launcher.Domain.Launch.ServerAddress? _launchServer;
    public async Task LaunchIntoServerAsync(Launcher.Domain.Launch.ServerAddress address)
    {
        if(!CanLaunch())return;
        address=Launcher.Domain.Launch.ServerAddress.Parse(address.Endpoint);
        _launchServer=address;
        try{await LaunchAsync();}finally{_launchServer=null;}
    }

    [RelayCommand(CanExecute = nameof(CanLaunch))]
    private async Task LaunchAsync()
    {
        if (!CanLaunch()) return;
        // 放行条只吃一次：取走之后本次启动就按「用户显式申请过跳过模组检查」处理，
        // 失败重试时会重新检查（默认仍拦截）。
        var skipModCompatibility = ConsumeModCheckBypass();
        var multiplayerTarget=_launchServer;
        if (!RefreshGameRootHealth()) return;
        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "准备游戏启动");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        if (SelectedInstance is not { } instance) return;

        // 同一版本已经开着就拦住：再启一份会抢 logs/latest.log 和 natives 目录
        lock (_running)
        {
            if (_running.TryGetValue(instance.VersionId, out var runningPid))
            {
                StatusText = $"「{instance.DisplayName}」已经在运行（pid {runningPid}），先关掉再启动";
                return;
            }
        }

        DiagnosisText = string.Empty;
        SetGameStarting(instance.InstanceId,true);
        var processStarted=false;
        IsBusy = true;

        // 启动链路上的每一步（续期、读版本、找 Java、下载 Java、体检）都吃同一个 token
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        _runningCts = cts;
            ShowsNetworkFix = false;

        try
        {
            var versionPath = Path.Combine(GameRoot, "versions", instance.VersionId, instance.VersionId + ".json");
            if (!File.Exists(versionPath))
            {
                StatusText = $"找不到版本文件：{versionPath}";
                CrashDiagnostic.Record(AppPaths.DataDirectory, CrashDiagnosticKind.GamePreflight);
                return;
            }

            if (BeforeLaunchChecks is not null && !await BeforeLaunchChecks(instance.InstanceId, skipModCompatibility, cts.Token)) return;
            if (PrepareSharedSettings is not null) await PrepareSharedSettings(instance.InstanceId, cts.Token);

            // Forge / NeoForge 的版本 json 只有增量，必须沿 inheritsFrom 合并出完整的
            // mainClass / libraries / arguments，否则 classpath 是空的，java 只会报「找不到主类」
            // 令牌快过期就先换新的；续期失败会回 null，本次按离线身份走
            var account = await EnsureFreshAccountAsync(cts.Token);

            var version = await _versionLoader.LoadAsync(GameRoot, instance.VersionId, cts.Token);

            var settings = InstanceSettings.Load(GameRoot, instance.InstanceId).Normalized();
            var required = version.JavaVersion?.MajorVersion ?? 8;
            var javas = await _javaLocator.DiscoverAsync(cts.Token);

            // 用户在版本设置里钉死的 Java 优先；找不到就退回按版本要求自动挑
            JavaInstall? java = null;
            if (settings.JavaPath is { Length: > 0 } pinned)
            {
                java = javas.FirstOrDefault(j =>
                        string.Equals(j.ExecutablePath, pinned, StringComparison.OrdinalIgnoreCase))
                    ?? await _javaLocator.ProbeAsync(pinned, cts.Token);
            }

            java ??= javas.Where(j => j.MajorVersion >= required).OrderBy(j => j.MajorVersion).FirstOrDefault();

            if (java is null)
            {
                // 本机一个合用的都没有，直接按大版本装一份到数据目录（Adoptium JRE）
                StatusText = $"本机没有 Java {required}+（找到 {javas.Count} 个），正在自动下载…";
                var javaProgress = new Progress<JavaProvisionProgress>(p =>
                {
                    ProgressPercent = p.Percent;
                    StatusText = $"安装 Java {required}：{p.Stage}" + (p.Detail is null ? string.Empty : $" · {p.Detail}");
                });

                java = await _javaProvisioner.EnsureAsync(required, AppPaths.DataDirectory, javaProgress, cts.Token);
                StatusText = $"Java 就绪：{java.ExecutablePath}";
                ProgressPercent = 0;
            }

            if(PrepareAppearance is not null)await PrepareAppearance(instance.InstanceId,account is not null,cts.Token);
            var context = new LaunchContext(
                PlayerName: account?.Name ?? (_library?.OfflineIdentity.Name ?? "Developer"),
                Uuid: account?.Uuid ?? (_library?.OfflineIdentity.Uuid ?? LaunchContext.OfflineUuid("Developer")),
                AccessToken: account?.AccessToken,
                UserType: account is null ? "legacy" : "msa",
                LauncherName: BuildInfo.Name,
                LauncherVersion: BuildInfo.Version,
                GameDirectory: Path.Combine(GameRoot, "instances", instance.InstanceId, ".minecraft"),
                AssetsRoot: Path.Combine(GameRoot, "assets"),
                LibrariesRoot: Path.Combine(GameRoot, "libraries"),
                ClientJarPath: Path.Combine(GameRoot, version.ClientJarRelativePath),
                MemoryMb: settings.MemoryMb,
                JvmPreset: settings.JvmPreset,
                ExtraJvmArgs: settings.ExtraJvmArgs,
                ExtraGameArgs: settings.ExtraGameArgs,
                WindowWidth: settings.WindowWidth,
                WindowHeight: settings.WindowHeight,
                FullScreen: settings.FullScreen,
                MultiplayerServer: multiplayerTarget);

            // 先把 classpath 算好、natives 解到稳定目录（同指纹直接复用），
            // 再拿这份「准备好的上下文」去体检与拼参数，三处用的目录必须一致。
            var prep = await LaunchPreparer.PrepareAsync(version, PlatformContext.Current, context, GameRoot, cts.Token);
            var prepared = prep.Context;

            // 启动前体检：缺库 / 缺 natives / 缺资源索引时，先给一句人话，
            // 比让 java 抛一屏 ClassNotFoundException 强。
            var preflight = await LaunchPreflight.CheckAsync(version, PlatformContext.Current, prepared, cts.Token, prep.ClassPath);
            if (!preflight.IsReady)
            {
                StatusText = preflight.Summary();
                DiagnosisText = "缺少启动必需的文件\n\n" + preflight.Describe();
                CrashDiagnostic.Record(AppPaths.DataDirectory, CrashDiagnosticKind.GamePreflight);
                return;
            }

            var plan = LaunchPlanBuilder.Build(version, PlatformContext.Current, prepared, java.ExecutablePath, prep.ClassPath);

            // 游戏目录不可写时，Minecraft 会在 log4j 初始化阶段就崩（写不了 logs/latest.log），
            // 提前探测比让用户看崩溃报告强。
            if (!await IsDirectoryWritableAsync(context.GameDirectory))
            {
                StatusText = $"游戏目录不可写：{context.GameDirectory}";
                CrashDiagnostic.Record(AppPaths.DataDirectory, CrashDiagnosticKind.GameDirectory);
                return;
            }

            var logPath = Path.Combine(GameRoot, "logs", $"{version.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.log");

            var tempRoot = Path.Combine(GameRoot, ".tmp");
            Directory.CreateDirectory(tempRoot);

            var process = _processLauncher.Start(plan, logPath, new Dictionary<string, string>
            {
                ["TEMP"] = tempRoot,
                ["TMP"] = tempRoot,
                ["TMPDIR"] = tempRoot,
            });

            StatusText = $"正在启动游戏（pid {process.Id}）· Java {java.MajorVersion} · 日志 {logPath}";
            _logger.LogInformation("启动 {Version}，pid={Pid}，java={Java}", version.Id, process.Id, java.ExecutablePath);

            lock (_running)
            {
                _running[version.Id] = process.Id;
                _runningProcesses[instance.InstanceId] = process;
            }
            GameStarted?.Invoke(instance.InstanceId);
            OnPropertyChanged(nameof(CanStopGame));

            processStarted=true;
            _ = WatchStartupAsync(process, logPath, version.Id, GameRoot, instance.InstanceId);
        }
        catch (Exception ex) when (IsCancellation(ex))
        {
            // 取消不等于失败：清掉诊断气泡，别让用户以为启动器判断出毛病了
            _logger.LogInformation(ex, "启动已取消");
            StatusText = "已取消";
            DiagnosisText = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启动失败");
            CrashDiagnostic.Record(AppPaths.DataDirectory, CrashDiagnosticKind.GameStartException, ex.HResult);
            StatusText = DescribeFailure("启动失败：", ex);
            // 被 SmartScreen / 杀软拦住时给可操作的步骤，而不是把系统错误码丢给用户
            if (BlockedAppGuidance.TryFor(ex) is { } blocked)
            {
                DiagnosisText = blocked.ToDisplayText();
                StatusText = "启动失败：" + blocked.Title;
            }
        }
        finally
        {
            if (ReferenceEquals(_runningCts, cts)) _runningCts = null;
            IsBusy = false;
            if(!processStarted)SetGameStarting(instance.InstanceId,false);
        }
    }

    /// <summary>探一下目录能不能写：Minecraft 写不了 logs/latest.log 会直接崩在 log4j 初始化。</summary>
    private static async Task<bool> IsDirectoryWritableAsync(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// 等待真实游戏窗口，并记录最终退出码；后台进程存在不等于可见窗口已打开。
    /// </summary>
    private async Task WatchStartupAsync(IGameProcess process, string logPath, string versionId, string gameRoot, string instanceId)
    {
        try
        {
            await WatchStartupCoreAsync(process, logPath,instanceId);
        }
        finally
        {
            // 进程退出（正常 / 崩溃 / 我们主动杀）都要把占位放掉，否则这个版本再也起不来
            lock (_running)
            {
                if (_running.TryGetValue(versionId, out var pid) && pid == process.Id)
                    _running.Remove(versionId);
                if (_runningProcesses.TryGetValue(instanceId, out var running) && ReferenceEquals(running, process))
                    _runningProcesses.Remove(instanceId);
            }
            await PlatformUi.RunOnUiAsync(()=>{SetGameStarting(instanceId,false);OnPropertyChanged(nameof(CanStopGame));});
            RunningGamesChanged?.Invoke();
            try { if(process.HasExited)GameExited?.Invoke(gameRoot,instanceId); } catch(Exception ex) { _logger.LogWarning(ex,"退出后刷新游戏设置未完成"); }
            process.Dispose();
        }
    }

    private async Task WatchStartupCoreAsync(IGameProcess process, string logPath,string instanceId)
    {
        var windowShown=false;
        int exitCode;
        try
        {
            while (!process.HasExited&&!windowShown)
            {
                if(!windowShown&&process.TryShowWindow())
                {
                    windowShown=true;
                    await PlatformUi.RunOnUiAsync(()=>{SetGameStarting(instanceId,false);StatusText="游戏窗口已打开 · 日志："+logPath;});
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }
            exitCode=await process.WaitForExitAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,"读取游戏进程退出结果失败");
            return;
        }

        // 崩溃结论都在日志尾部，认出来比让用户自己翻两千行 stack trace 有用
        // 只记类别和数字退出码：日志路径、令牌、JVM 参数都不落进 crash.log。
        if (exitCode != 0 || !windowShown)
            CrashDiagnostic.Record(AppPaths.DataDirectory, CrashDiagnosticKind.GameExit, exitCode);
        var diagnosis = exitCode==0?null:StartupDiagnostics.Analyze(logPath);

        await PlatformUi.RunOnUiAsync(() =>
        {
            if (diagnosis is null)
            {
                StatusText=exitCode==0
                    ?$"游戏已退出（退出码 0） · 日志：{logPath}"
                    :$"游戏退出（退出码 {exitCode}） · 看日志：{logPath}";
                DiagnosisText=windowShown?string.Empty:$"游戏进程已退出，尚未确认可见游戏窗口。退出码：{exitCode}。\n日志：{logPath}";
                return;
            }

            _logger.LogWarning("启动失败：{Summary} | {Advice}", diagnosis.Summary, diagnosis.Advice);
            StatusText = "启动失败：" + diagnosis.Summary;
            DiagnosisText = $"{diagnosis.Summary}\n建议：{diagnosis.Advice}\n日志：{logPath}";
        });
    }

    private bool CanOpenFolder() => SelectedInstance is not null;

    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private void OpenGameDirectory()
    {
        if (SelectedInstance is not { } instance) return;
        if (ResolveInstancePath(instance, "instances") is not { } path) return;
        OpenInExplorer(Path.Combine(path, ".minecraft"));
    }

    [RelayCommand]
    private void OpenLogs() => OpenInExplorer(Path.Combine(GameRoot, "logs"));

    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private void OpenInstanceFolder()
    {
        if (SelectedInstance is not { } instance) return;
        if (ResolveInstancePath(instance, "instances") is not { } path) return;
        OpenInExplorer(path);
    }

    private bool CanDeleteInstance()=>SelectedInstance is not null&&!IsBusy&&!Download.IsBusy;
    [RelayCommand(CanExecute = nameof(CanDeleteInstance))]
    private void DeleteInstance()
    {
        if (SelectedInstance is not { } instance) return;
        if (ResolveInstancePath(instance, "instances") is not { } instancePath) return;
        if (ResolveInstancePath(instance, "versions") is not { } versionPath) return;

        ManagedJavaRuntime? managedJava=null;
        try { managedJava=ManagedJavaCleanup.ForInstance(AppPaths.DataDirectory,GameRoot,instance.InstanceId,instance.VersionId); }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or JsonException){_logger.LogWarning(ex,"无法确定可清理的 Java");}
        var root=GameRoot;

        AskConfirm(
            $"删除「{instance.DisplayName}」？",
            "mods、config、存档都会一起删掉，删完找不回来。共享的 libraries 和 assets 会保留。",
            instancePath + Environment.NewLine + versionPath,
            "删除",
            () => {if(GameRoot==root)DeleteInstanceCore(instance, instancePath, versionPath,ConfirmDeleteManagedJava?managedJava:null);},
            danger: true);
        ConfirmOffersJavaCleanup=managedJava is not null;
        ConfirmJavaCleanupText=managedJava is null?string.Empty:$"同时删除自动下载的 Java {managedJava.Major}（其他实例仍需使用时保留）";
    }

    private void DeleteInstanceCore(InstanceCard instance, string instancePath, string versionPath,ManagedJavaRuntime? managedJava=null)
    {
        if(!CanDeleteInstance()) {StatusText="当前任务结束后再删除版本。";return;}

        if (HasPendingInstanceTasks?.Invoke(GameRoot, instance.InstanceId) == true)
        {
            StatusText = $"「{instance.DisplayName}」还有未完成的下载/安装任务，请先到「下载任务」处理后再删除。";
            return;
        }

        // 删除前检查：目标版本正在运行时拒绝删除（大纲 4.3-4），
        // 否则 Windows 上文件被进程占用，删到一半失败还留下半删状态。
        lock (_running)
        {
            if (_running.TryGetValue(instance.VersionId, out var runningPid))
            {
                StatusText = $"「{instance.DisplayName}」正在运行（pid {runningPid}），请先退出游戏再删除。";
                return;
            }
        }

        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "删除实例");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        try
        {
            var result = InstanceDeletion.Delete(GameRoot, instance.InstanceId, instance.VersionId);
            var stillUsed = result.VersionRetained;

            StatusText = stillUsed
                ? $"已删除版本 {instance.DisplayName}（版本文件仍被其他实例或加载器依赖，已保留）"
                : $"已删除版本 {instance.DisplayName}";
            if(result.CleanupWarning is {} warning)StatusText+=" · "+warning;
            _logger.LogInformation("删除版本 {InstanceId}（version {VersionId}，共用={Shared}）",
                instance.InstanceId, instance.VersionId, stillUsed);
            if(managedJava is not null)
                try { StatusText+=" · "+ManagedJavaCleanup.RemoveIfUnused(AppPaths.DataDirectory,GameRoot,managedJava,ManagedJavaIsRunning); }
                catch(Exception javaEx)when(javaEx is IOException or UnauthorizedAccessException or JsonException)
                {StatusText+=" · Java 清理未完成："+ErrorText.Describe(javaEx);}

            // 删除已经成功：桌面端界面收尾（关详情/提示/清理偏好）单独容错，
            // 它抛异常不能把业务结果改写成「删除失败」，也不能跳过列表刷新（大纲 4.6）。
            try { InstanceDeleted?.Invoke(instance.InstanceId, instance.DisplayName, stillUsed); }
            catch (Exception uiEx) { _logger.LogWarning(uiEx, "删除成功后的界面收尾失败（不影响删除结果）"); }
            RefreshInstances();
        }
        catch (Exception ex)
        {
            // 失败：留在详情页，状态栏给可读原因；不跳转、不显示成功提示。
            _logger.LogError(ex, "删除版本失败");
            StatusText = "删除失败：" + ErrorText.Describe(ex);
        }
    }

    private bool ManagedJavaIsRunning(string directory)
    {
        lock(_running)if(_running.Count>0)return true;
        foreach(var name in new[]{"java","javaw"})
            foreach(var process in Process.GetProcessesByName(name))
                using(process)
                    try
                    {
                        if(process.MainModule?.FileName is {} file&&file.StartsWith(directory+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return true;
                    }
                    catch(Exception ex)when(ex is System.ComponentModel.Win32Exception or InvalidOperationException){return true;}
        return false;
    }


    /// <summary>
    /// 把 id 拼到 gameRoot 下的某个子目录。instances 用实例 id，versions 用版本 id
    /// （同一个版本目录可能被多个实例共用，两者不一定相同）。id 来自目录名，正常不含分隔符；
    /// 真含了就当非法输入拒掉，免得删错地方。
    /// </summary>
    private string? ResolveInstancePath(InstanceCard instance, string category)
    {
        var id = string.Equals(category, "versions", StringComparison.OrdinalIgnoreCase)
            ? instance.VersionId
            : instance.InstanceId;

        if (id.IndexOfAny(['\\', '/', ':']) >= 0 || id is "." or "..")
        {
            StatusText = $"版本 id 非法：{id}";
            return null;
        }

        return Path.Combine(GameRoot, category, id);
    }

    private static void OpenInExplorer(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 打不开资源管理器不影响启动器本身，用户能自己去找
        }
    }

    private bool CanImportModpack() => !IsBusy;

    /// <summary>导入整合包（.mrpack / .zip）：原版 → 加载器 → 清单文件 → overrides。Modrinth 与 CurseForge 两种格式都认。</summary>
    [RelayCommand(CanExecute = nameof(CanImportModpack))]
    private async Task ImportModpackAsync()
    {
        var path = await PlatformUi.PickFileAsync("选择整合包", "整合包 (*.mrpack;*.zip)|*.mrpack;*.zip|所有文件 (*.*)|*.*");
        if (path is not null) await ImportModpackFileAsync(path);
    }

    /// <summary>导入 MultiMC / Prism 实例文件夹：它不是一个压缩包，而是一整个实例目录（含 mmc-pack.json）。</summary>
    [RelayCommand(CanExecute = nameof(CanImportModpack))]
    private async Task ImportFolderAsync()
    {
        var path = await PlatformUi.PickFolderAsync("选择 MultiMC / Prism 实例文件夹");
        if (path is not null) await ImportModpackFileAsync(path);
    }

    /// <summary>按路径导入整合包：菜单、对话框、拖拽三个入口最后都落到这里。</summary>
    public async Task ImportModpackFileAsync(string path)
    {
        if(PersistentImport is not null){await PersistentImport(path);return;}
        // 新一轮操作开始就先撤掉上一次的网络提示，哪怕这次连参数检查都没过
        ShowsNetworkFix = false;

        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "导入整合包");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        if (IsBusy)
        {
            StatusText = "有任务在跑，等它结束再导入";
            return;
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            StatusText = $"找不到文件：{path}";
            return;
        }

        // 目录 = MultiMC / Prism 实例（里面要有 mmc-pack.json），只有文件才看扩展名
        if (File.Exists(path))
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is not (".zip" or ".mrpack"))
            {
                StatusText = $"不支持的格式：{extension}（整合包应该是 .zip 或 .mrpack）";
                return;
            }
        }

        IsBusy = true;
        ProgressPercent = 0;
        StatusText = $"正在打开整合包：{Path.GetFileName(path)}";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        _runningCts = cts;
            ShowsNetworkFix = false;

        try
        {
            await using var source = _modpackFactory.Open(path);
            var pack = source.Pack;

            _logger.LogInformation(
                "整合包 {Name} {Version}：MC {Mc} · 来源 {Source}",
                pack.Name, pack.VersionId, pack.MinecraftVersion ?? "-", pack.SourceLabel);

            var progress = new Progress<ModpackImportProgress>(p =>
            {
                if(cts.IsCancellationRequested||!ReferenceEquals(_runningCts,cts)) return;
                ProgressPercent = p.Percent;
                StatusText = string.IsNullOrEmpty(p.Detail) ? p.Stage : $"{p.Stage} · {p.Detail}";
            });

            var report = await _modpackInstaller.ImportAsync(source, GameRoot, progress, cts.Token);

            _logger.LogInformation("整合包导入完成：{Report}", report);
            StatusText = $"「{report.PackName}」导入完成 · {report.InstanceId} · 下载 {report.DownloadedFiles} / 跳过 {report.SkippedFiles} · overrides {report.OverrideFiles} 个";

            // 部分成功：文件少了几个，游戏可能起不来，把清单直接摊在状态栏上
            if (report.MissingCount > 0)
                StatusText += $" · 还差 {report.MissingCount} 个文件：{report.MissingSummary}";

            RefreshInstances();
            SelectedInstance = Instances.FirstOrDefault(i => i.InstanceId == report.InstanceId) ?? Instances.FirstOrDefault();
        }
        catch (Exception ex) when (IsCancellation(ex))
        {
            _logger.LogInformation(ex, "整合包导入已取消");
            StatusText=ex is ModpackImportCanceledException canceled?canceled.Message:ex.Message.Contains("临时文件无法清理")?ex.Message:"已取消";
            RefreshInstances();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "整合包导入失败");
            StatusText = DescribeFailure("整合包导入失败：", ex);
        }
        finally
        {
            if (ReferenceEquals(_runningCts, cts)) _runningCts = null;
            IsBusy = false;
            ProgressPercent = 0;
        }
    }

    /// <summary>拖 .jar 进窗口 = 装进当前版本的 mods。资源包 / 光影包请走下载页。</summary>
    public async Task DropJarAsync(string jarPath)
    {
        using var operation = Launcher.Application.Operations.GameOperationCoordinator.Shared.TryEnter(GameRoot, "导入模组");
        if (operation is null) { StatusText = Launcher.Application.Operations.GameOperationCoordinator.Shared.BusyMessage(GameRoot); return; }
        if (SelectedInstance is not { } instance)
        {
            StatusText = "先选一个版本，再把 .jar 拖进来";
            return;
        }

        if (IsBusy)
        {
            StatusText = "有任务在跑，等它结束再拖";
            return;
        }

        try
        {
            var modsDirectory = Path.Combine(GameRoot, "instances", instance.InstanceId, ".minecraft", "mods");
            Directory.CreateDirectory(modsDirectory);

            var fileName = Path.GetFileName(jarPath);
            var destination = Path.Combine(modsDirectory, fileName);
            if (File.Exists(destination))
            {
                StatusText = $"「{fileName}」已经在这个版本里了，跳过";
                return;
            }

            await Task.Run(() => File.Copy(jarPath, destination, overwrite: false));
            _logger.LogInformation("拖入模组 {File} → {Instance}", fileName, instance.InstanceId);
            StatusText = $"已把 {fileName} 放进「{instance.DisplayName}」的 mods";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "拖入模组失败：{File}", jarPath);
            StatusText = "拖入失败：" + ErrorText.Describe(ex);
        }
    }

    private static string? DetectInstanceLoader(JsonElement version)
    {
        var names = new List<string>();
        if (version.TryGetProperty("libraries",out var libraries) && libraries.ValueKind == JsonValueKind.Array)
            foreach (var library in libraries.EnumerateArray())
                if (library.TryGetProperty("name",out var name) && name.ValueKind == JsonValueKind.String) names.Add(name.GetString()!);
        bool Has(string prefix) => names.Any(n=>n.StartsWith(prefix,StringComparison.OrdinalIgnoreCase));
        if (Has("net.neoforged:neoforge:") || Has("net.neoforged.fancymodloader:loader:")) return "NeoForge";
        if (Has("org.quiltmc:quilt-loader:")) return "Quilt";
        if (Has("net.fabricmc:fabric-loader:")) return "Fabric";
        if (Has("net.minecraftforge:forge:") || Has("net.minecraftforge:fmlloader:")) return "Forge";
        if (Has("optifine:OptiFine:")) return "OptiFine";
        if (version.TryGetProperty("mainClass",out var main) && main.ValueKind == JsonValueKind.String)
        {
            if (main.GetString()!.Contains("org.quiltmc",StringComparison.OrdinalIgnoreCase)) return "Quilt";
            if (main.GetString()!.Contains("net.fabricmc",StringComparison.OrdinalIgnoreCase)) return "Fabric";
        }
        return null;
    }

    private void RefreshInstances()
    {
        // 重建列表会换掉版本对象，尽量把用户原来的选择留住
        var previousId = SelectedInstance?.InstanceId;
        Instances.Clear();
        if (!AppPaths.IsGameRootConfirmed || !Directory.Exists(GameRoot)) return;
        try { ManagedJavaCleanup.RememberLibrary(AppPaths.DataDirectory,GameRoot); }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){_logger.LogWarning(ex,"记录 Java 共享游戏库失败");}

        // 实例列表以 instances/index.json 为准（旧数据 LoadOrMigrate 会顺手补建）。
        // 注意：实例目录名不一定等于版本目录名——同一个加载器版本可以被多个整合包共用
        // （fabric-loader-0.20.1-1.21.4 与 fabric-loader-0.20.1-1.21.4-2 共用一份 versions）。
        // 游戏目录本身不可用时（路径被同名文件占住、只读盘、父目录不存在又建不出来），
        // 这里不能抛——启动器会连窗口都起不来。改成把原因留在界面上，列表留空。
        InstanceRegistry registry;
        try
        {
            registry = InstanceRegistry.Load(GameRoot);
        }
        catch (Exception ex) when (Launcher.Application.Diagnostics.GameRootProbe.IsExpected(ex))
        {
            GameRootProblem = Launcher.Application.Diagnostics.GameRootProbe.Describe(GameRoot)
                ?? $"游戏目录不可用：{Launcher.Application.Diagnostics.ErrorText.Describe(ex)}";
            StatusText = GameRootProblem;
            _logger.LogWarning(ex, "读取实例列表失败：游戏目录 {GameRoot}", GameRoot);
            OnPropertyChanged(nameof(EmptyStateHint));
            return;
        }

        foreach (var registration in registry.Instances)
        {
            var id = registration.Id;
            var versionId = registration.VersionId;

            // 版本文件没了（用户手删过 versions）就先不列，免得点启动直接报错
            if (!File.Exists(Path.Combine(GameRoot, "versions", versionId, versionId + ".json")))
            {
                _logger.LogWarning("实例 {Instance} 指向的版本 {Version} 不存在，已跳过", id, versionId);
                continue;
            }

            var jarVersion = versionId;
            string? detectedLoader = null;
            try
            {
                using var stream = File.OpenRead(Path.Combine(GameRoot, "versions", versionId, versionId + ".json"));
                using var document = JsonDocument.Parse(stream);
                detectedLoader = DetectInstanceLoader(document.RootElement);
                if (document.RootElement.TryGetProperty("x-launcher-parent", out var parent))
                    jarVersion = parent.GetString() ?? versionId;
                else if (document.RootElement.TryGetProperty("inheritsFrom", out var inherits))
                    jarVersion = inherits.GetString() ?? versionId;
            }
            catch (JsonException)
            {
                // 损坏的版本文件先列出来，别让它把界面搞挂
            }

            var metadata = InstanceMetadata.TryRead(GameRoot, id);
            var parsed = VersionIdParser.Parse(versionId, jarVersion == versionId ? null : jarVersion);

            string title;
            string subtitle;
            if (metadata is not null)
            {
                // 整合包：第一行包名 + 包版本，第二行加载器 + 游戏本体版本
                title = metadata.ToDisplayTitle(id);
                subtitle = metadata.ToDisplaySubtitle() ?? parsed.GameVersion;
            }
            else if (parsed.IsLoader)
            {
                // 加载器版本：第一行加载器 + 版本，第二行游戏本体版本
                title = parsed.Title(versionId);
                subtitle = parsed.GameVersion;
            }
            else
            {
                title = versionId;
                subtitle = "原版";
            }

            Instances.Add(new InstanceCard(id, versionId, title, subtitle, jarVersion, metadata?.IsModpack==true) { LoaderName = detectedLoader ?? metadata?.Loader ?? parsed.Loader });
        }

        // 选择优先级：上次选的 → 整合包（有 instance.json 的）→ 第一个
        SelectedInstance =
            Instances.FirstOrDefault(i => i.InstanceId == previousId) ??
            Instances.FirstOrDefault(i => i.IsModpack) ??
            Instances.FirstOrDefault();
    }
}

public sealed class InstanceCard(
    string instanceId,
    string versionId,
    string displayName,
    string subtitle,
    string baseVersion,
    bool isModpack)
{
    /// <summary>实例目录名（instances/&lt;InstanceId&gt;）。整合包可能带 -2 后缀。</summary>
    public string InstanceId { get; } = instanceId;

    /// <summary>版本目录名（versions/&lt;VersionId&gt;）。多个实例可以共用同一个。</summary>
    public string VersionId { get; } = versionId;

    public string? LoaderName { get; init; }
    public string BaseVersion { get; } = baseVersion;
    public string DisplayName { get; } = displayName;
    public string Subtitle { get; } = subtitle;
    public bool IsLoader { get; } = baseVersion != versionId;
    public bool IsModpack { get; } = isModpack;

    /// <summary>给 UI 自动化 / 屏幕阅读器用的可读名字（默认会念成类型名）。</summary>
    public override string ToString() => DisplayName;
}

/// <summary>版本设置里的 Java 下拉项；<see cref="Auto"/> 表示按版本要求自动挑。</summary>
public sealed record JavaOption(string Title, string? ExecutablePath, int MajorVersion)
{
    public static readonly JavaOption Auto = new("自动选择", null, 0);

    public override string ToString() => Title;
}
