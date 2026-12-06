using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Appearance;
using Launcher.Application.Settings;
using Launcher.Desktop;
using BitmapSource = Avalonia.Media.Imaging.Bitmap;

namespace Launcher.App.ViewModels;

public sealed record MotionChoice(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed record ThemeModeChoice(ThemeMode Mode, string Name)
{
    public override string ToString() => Name;
}

public sealed record ThemeChoice(string Id, ThemeDefinition Definition)
{
    public string Name => Definition.Name;
    public override string ToString() => Name;
    public IBrush PanelBrush => Pick("PanelBrush");
    public IBrush CardBrush => Pick("CardBrush");
    public IBrush LineBrush => Pick("LineBrush");
    private IBrush Pick(string key) => new SolidColorBrush(Color.Parse(ThemeCatalog.Resolve(Definition)[key]));
    public IBrush Swatch => new SolidColorBrush(Color.Parse(ThemeCatalog.Resolve(Definition)["BgBrush"]));
    public IBrush Accent => new SolidColorBrush(Color.Parse(ThemeCatalog.Resolve(Definition)["AccentBrush"]));
}

public sealed partial class MainViewModel
{
    private AppearanceManager _appearance = null!;
    private AppearanceSettings _appearanceSettings = new();
    private DispatcherTimer? _appearanceSaveTimer;
    private bool _readingAppearance;
    private bool _syncingThemeSelection;
    private int _wallpaperRevision;

    public IReadOnlyList<MotionChoice> MotionChoices { get; } =
    [
        new("smooth", "流畅动画"),
        new("system", "跟随系统"),
        new("off", "减少动画")
    ];

    public IReadOnlyList<ThemeModeChoice> ThemeModeChoices { get; } =
    [
        new(ThemeMode.Dark, "深色模式"),
        new(ThemeMode.Light, "浅色模式"),
        new(ThemeMode.System, "跟随系统")
    ];

    [ObservableProperty] private MotionChoice? _selectedMotion;
    public ObservableCollection<ThemeChoice> ThemeChoices { get; } = [];
    [ObservableProperty] private ThemeChoice? _selectedTheme;
    [ObservableProperty] private ThemeMode _currentThemeMode = ThemeMode.Dark;
    [ObservableProperty] private bool _isAppearanceOpen;
    [ObservableProperty] private string _appearanceHint = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomWallpaper))]
    private BitmapSource? _wallpaperImage;
    [ObservableProperty] private double _wallpaperOpacity = 0.55;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditAppearance))]
    private bool _isWallpaperBusy;

    public bool CanEditAppearance => !IsWallpaperBusy;
    public bool HasCustomWallpaper => WallpaperImage is not null;
    public bool IsDarkModeSelected => CurrentThemeMode == ThemeMode.Dark;
    public bool IsLightModeSelected => CurrentThemeMode == ThemeMode.Light;
    public bool IsSystemModeSelected => CurrentThemeMode == ThemeMode.System;

    public string ThemeModeLabel => CurrentThemeMode switch
    {
        ThemeMode.Light => "浅色",
        ThemeMode.System => "跟随系统",
        _ => "深色"
    };

    public string ThemeModeTooltip => $"当前主题：{ThemeModeLabel}（点击切换 深色 / 浅色 / 跟随系统）";

    // Sun / Moon / Monitor-Auto简洁线性几何路径
    public Geometry ThemeModeIconGeometry { get; private set; } =
        Geometry.Parse("M 12.5,3 A 5.5,5.5 0 1 0 13,13.5 A 6.5,6.5 0 1 1 12.5,3 Z");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSidebarExpanded))]
    [NotifyPropertyChangedFor(nameof(SidebarWidth))]
    private bool _isSidebarCollapsed;

    /// <summary>交错入场：关掉后页面模块同时入场。写入 appearance.json。</summary>
    [ObservableProperty] private bool _staggerEntrance = true;

    /// <summary>启动后最小化：实例进入运行中后把启动器窗口最小化（仅 Windows 生效）。</summary>
    [ObservableProperty] private bool _minimizeAfterLaunch;

    public bool IsSidebarExpanded
    {
        get => !IsSidebarCollapsed;
        set => IsSidebarCollapsed = !value;
    }

    public double SidebarWidth => IsSidebarCollapsed ? 64 : 216;

    private void InitializeAppearance()
    {
        _readingAppearance = true;
        _appearance = new(AppPaths.DataDirectory, Avalonia.Application.Current!.Resources);
        _appearance.SystemThemeChanged += OnSystemThemeChanged;
        InitializeDesktopShell();

        _appearanceSettings = _appearance.Read();
        foreach (var preset in DesktopThemes.Choices)
            ThemeChoices.Add(new(preset.Id, preset.Definition));
        var migrated = _appearanceSettings.ThemeId != DesktopThemes.LightId ||
            _appearanceSettings.ThemeMode != "light" || _appearanceSettings.CustomTheme is not null;
        _appearanceSettings = _appearanceSettings with { ThemeId = DesktopThemes.LightId, ThemeMode = "light", CustomTheme = null };

        WallpaperOpacity = _appearanceSettings.WallpaperOpacity;
        IsSidebarCollapsed = _appearanceSettings.SidebarCollapsed;
        SelectedMotion = MotionChoices.FirstOrDefault(m => m.Id == _appearanceSettings.MotionMode) ?? MotionChoices[0];
        MotionPreferences.Mode = _appearanceSettings.MotionMode;
        StaggerEntrance = _appearanceSettings.Stagger;
        MinimizeAfterLaunch = _appearanceSettings.MinimizeAfterLaunch;
        MotionPreferences.Stagger = _appearanceSettings.Stagger;
        // 启动链路的两处真实信号之一：进程已起（GameStarted）。最小化只挂在这一处，不动共享的启动逻辑。
        var started = GameStarted;
        GameStarted = id => { started?.Invoke(id); TryMinimizeAfterLaunch(); };

        CurrentThemeMode = ThemeMode.Light;
        ApplyCurrentThemeMode(animate: false);

        _readingAppearance = false;
        if (migrated) TrySaveAppearance();
    }

    private void OnSystemThemeChanged()
    {
        if (CurrentThemeMode == ThemeMode.System)
            ApplyCurrentThemeMode(animate: true);
    }

    private void ApplyCurrentThemeMode(bool animate)
    {
        var useLight = CurrentThemeMode switch
        {
            ThemeMode.Light => true,
            ThemeMode.Dark => false,
            _ => _appearance.IsSystemLight()
        };

        var targetId = useLight ? DesktopThemes.LightId : DesktopThemes.DarkId;
        var choice = ThemeChoices.FirstOrDefault(t => t.Id == targetId) ?? ThemeChoices[0];

        _syncingThemeSelection = true;
        SelectedTheme = choice;
        _syncingThemeSelection = false;

        _appearance.Apply(choice.Definition, animate);
        ThemeModeIconGeometry = CurrentThemeMode switch
        {
            ThemeMode.Light => Geometry.Parse("M 8,3.5 A 4.5,4.5 0 1 0 8,12.5 A 4.5,4.5 0 1 0 8,3.5 Z M 8,1 V 2.2 M 8,13.8 V 15 M 1,8 H 2.2 M 13.8,8 H 15 M 3.1,3.1 L 4,4 M 12,12 L 12.9,12.9 M 12.9,3.1 L 12,4 M 4,12 L 3.1,12.9"),
            ThemeMode.System => Geometry.Parse("M 2,3 H 14 V 11 H 2 Z M 5.5,13.5 H 10.5 M 8,11 V 13.5"),
            _ => Geometry.Parse("M 11.8,2.6 A 5.4,5.4 0 1 0 13.4,11.6 A 4.6,4.6 0 0 1 11.8,2.6 Z")
        };

        foreach (var prop in new[]
        {
            nameof(IsLightTheme),
            nameof(IsDarkModeSelected),
            nameof(IsLightModeSelected),
            nameof(IsSystemModeSelected),
            nameof(ThemeModeLabel),
            nameof(ThemeModeTooltip),
            nameof(ThemeModeIconGeometry)
        })
        {
            OnPropertyChanged(prop);
        }
    }

    public void SetThemeMode(ThemeMode mode)
    {
        if (mode != ThemeMode.Light || CurrentThemeMode == mode && !_readingAppearance) return;
        CurrentThemeMode = mode;
        var modeKey = mode switch
        {
            ThemeMode.Light => "light",
            ThemeMode.System => "system",
            _ => "dark"
        };
        var useLight = mode switch
        {
            ThemeMode.Light => true,
            ThemeMode.Dark => false,
            _ => _appearance.IsSystemLight()
        };
        _appearanceSettings = _appearanceSettings with
        {
            ThemeMode = modeKey,
            ThemeId = useLight ? DesktopThemes.LightId : DesktopThemes.DarkId,
            CustomTheme = null
        };
        ApplyCurrentThemeMode(animate: !_readingAppearance);
        if (!_readingAppearance) SaveAppearance();
    }

    [RelayCommand]
    private void SelectThemeMode(string? mode)
    {
        var parsed = mode?.ToLowerInvariant() switch
        {
            "light" => ThemeMode.Light,
            "system" => ThemeMode.System,
            _ => ThemeMode.Dark
        };
        SetThemeMode(parsed);
    }

    [RelayCommand]
    private void CycleThemeMode()
    {
        var next = CurrentThemeMode switch
        {
            ThemeMode.Dark => ThemeMode.Light,
            ThemeMode.Light => ThemeMode.System,
            _ => ThemeMode.Dark
        };
        SetThemeMode(next);
    }

    public async Task LoadAppearanceWallpaperAsync()
    {
        var revision = ++_wallpaperRevision;
        try
        {
            var image = await _appearance.LoadWallpaperAsync(_appearanceSettings);
            if (revision == _wallpaperRevision)
            {
                var previous = WallpaperImage;
                WallpaperImage = image;
                previous?.Dispose();
            }
            else image?.Dispose();
        }
        catch (Exception) { AppearanceHint = "壁纸暂时无法读取，可以重新导入。"; }
    }

    partial void OnSelectedThemeChanged(ThemeChoice? value)
    {
        if (_readingAppearance || _syncingThemeSelection || value is null) return;
        try
        {
            var mode = value.Id == DesktopThemes.LightId ? ThemeMode.Light : ThemeMode.Dark;
            SetThemeMode(mode);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "切换主题失败：{Theme}", value.Id);
            AppearanceHint = "切换主题失败：" + ex.Message;
        }
    }

    partial void OnSelectedMotionChanged(MotionChoice? value)
    {
        if (_readingAppearance || value is null) return;
        MotionPreferences.Mode = value.Id;
        _appearanceSettings = _appearanceSettings with { MotionMode = value.Id };
        SaveAppearance();
    }

    partial void OnWallpaperOpacityChanged(double value)
    {
        if (_readingAppearance) return;
        _appearanceSettings = _appearanceSettings with { WallpaperOpacity = value };
        _appearanceSaveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => SaveAppearance());
        _appearanceSaveTimer.Stop();
        _appearanceSaveTimer.Start();
    }

    partial void OnIsSidebarCollapsedChanged(bool value)
    {
        if (_readingAppearance) return;
        _appearanceSettings = _appearanceSettings with { SidebarCollapsed = value };
        SaveAppearance();
    }

    partial void OnStaggerEntranceChanged(bool value)
    {
        MotionPreferences.Stagger = value;
        if (_readingAppearance) return;
        _appearanceSettings = _appearanceSettings with { Stagger = value };
        SaveAppearance();
    }

    partial void OnMinimizeAfterLaunchChanged(bool value)
    {
        if (_readingAppearance) return;
        _appearanceSettings = _appearanceSettings with { MinimizeAfterLaunch = value };
        SaveAppearance();
    }

    /// <summary>启动后最小化：只在 Windows 上生效，其它平台保持忽略（不改变窗口状态）。</summary>
    private void TryMinimizeAfterLaunch()
    {
        if (!_appearanceSettings.MinimizeAfterLaunch || !OperatingSystem.IsWindows()) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (PlatformUi.Window is { } window && window.WindowState != WindowState.Minimized)
                window.WindowState = WindowState.Minimized;
        });
    }

    /// <summary>恢复默认外观：写回 <see cref="AppearanceSettings"/> 默认值并立即应用，先弹窗确认。</summary>
    [RelayCommand]
    private void ResetAppearance()
    {
        if (IsWallpaperBusy) return;
        AskConfirm(
            "恢复默认外观",
            "把外观与动效设置写回默认值，并立即生效。",
            "壁纸、动画模式、侧栏折叠、交错入场与启动后最小化都会回到默认；主题保持浅色。",
            "恢复默认",
            ApplyAppearanceDefaults,
            danger: true);
    }

    private void ApplyAppearanceDefaults()
    {
        var previousWallpaper = _appearanceSettings.WallpaperFile;
        // 主题仍锁在浅色：默认记录里的 ThemeId/ThemeMode 是历史值，直接套用会切回深色。
        var defaults = new AppearanceSettings() with { ThemeId = DesktopThemes.LightId, ThemeMode = "light", CustomTheme = null };
        _readingAppearance = true;
        try
        {
            _appearanceSettings = defaults;
            WallpaperOpacity = defaults.WallpaperOpacity;
            IsSidebarCollapsed = defaults.SidebarCollapsed;
            SelectedMotion = MotionChoices.FirstOrDefault(m => m.Id == defaults.MotionMode) ?? MotionChoices[0];
            StaggerEntrance = defaults.Stagger;
            MinimizeAfterLaunch = defaults.MinimizeAfterLaunch;
            CurrentThemeMode = ThemeMode.Light;
            ApplyCurrentThemeMode(animate: false);
            MotionPreferences.Mode = defaults.MotionMode;
            MotionPreferences.Stagger = defaults.Stagger;
            ++_wallpaperRevision;
            var oldImage = WallpaperImage;
            WallpaperImage = null;
            oldImage?.Dispose();
            _appearance.DeleteWallpaper(previousWallpaper);
        }
        finally { _readingAppearance = false; }
        if (TrySaveAppearance()) AppearanceHint = "已恢复默认外观设置，下次打开会自动恢复。";
    }

    [RelayCommand] private void OpenAppearance() { ShowsStorage=false; ShowsLauncherUpdates=false; ShowsSettingsSync=false; IsAppearanceOpen = true; }

    partial void OnIsAppearanceOpenChanged(bool value)
    {
        if (value) { IsNetworkOpen = false; IsExperienceOpen = false; IsAccountsOpen = false; }
        OnPropertyChanged(nameof(IsPreferencesOpen));
    }

    [RelayCommand] private void CloseAppearance() { if (IsWallpaperBusy) return; if (TrySaveAppearance()) IsAppearanceOpen = false; }
    [RelayCommand] private void SaveAppearance() => TrySaveAppearance();

    public void FlushAppearance()
    {
        if (_appearanceSaveTimer?.IsEnabled is true) TrySaveAppearance();
        _appearance?.Dispose();
    }

    private bool TrySaveAppearance()
    {
        _appearanceSaveTimer?.Stop();
        try
        {
            AppearanceStore.Write(AppPaths.DataDirectory, _appearanceSettings);
            AppearanceHint = "外观已保存，下次打开会自动恢复。";
            return true;
        }
        catch (Exception)
        {
            AppearanceHint = "外观保存失败，请检查数据目录权限或磁盘空间；当前预览仍可使用。";
            return false;
        }
    }

    public async Task ImportAppearanceWallpaperAsync(string path)
    {
        if (IsWallpaperBusy) return;
        IsWallpaperBusy = true;
        AppearanceHint = "正在准备壁纸…";
        ++_wallpaperRevision;
        try
        {
            var imported = await _appearance.ImportWallpaperAsync(path, _appearanceSettings);
            _appearanceSettings = imported.Settings;
            var oldImage = WallpaperImage;
            WallpaperImage = imported.Image;
            oldImage?.Dispose();
            AppearanceHint = "壁纸已导入，调整下方强度可改变显示效果。";
        }
        finally { IsWallpaperBusy = false; }
    }

    [RelayCommand]
    private async Task ImportWallpaperAsync()
    {
        var path = await PlatformUi.PickFileAsync("导入壁纸", "图片 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp");
        if (path is null) return;
        try { await ImportAppearanceWallpaperAsync(path); }
        catch (Exception) { AppearanceHint = "壁纸导入失败，请选择 24 MB 以内的有效图片；原壁纸已保留。"; }
    }

    [RelayCommand]
    private void RemoveWallpaper()
    {
        if (IsWallpaperBusy) return;
        var previous = _appearanceSettings.WallpaperFile;
        var next = _appearanceSettings with { WallpaperFile = null };
        try
        {
            AppearanceStore.Write(AppPaths.DataDirectory, next);
            _appearanceSettings = next;
            ++_wallpaperRevision;
            var oldImage = WallpaperImage;
            WallpaperImage = null;
            oldImage?.Dispose();
            _appearance.DeleteWallpaper(previous);
            AppearanceHint = "已恢复主题背景。";
        }
        catch (Exception) { AppearanceHint = "移除壁纸失败，原设置已保留。"; }
    }

    [RelayCommand]
    private void CloseTopOverlay()
    {
        if (IsConfirmOpen) ConfirmCancelCommand.Execute(null);
        else if (IsAccountsOpen) CloseAccountsCommand.Execute(null);
        else if (IsAppearanceOpen) CloseAppearanceCommand.Execute(null);
        else if (IsNetworkOpen) CloseNetworkCommand.Execute(null);
        else if (IsExperienceOpen) CloseExperienceCommand.Execute(null);
        else if (IsModPreviewOpen) CloseModPreview();
        else if (IsCloneEditorOpen) CloseCloneEditor();
        else if (IsDetailOpen) ShowInstances();
    }
}
