using System.ComponentModel;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Animation;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Launcher.App.ViewModels;
using Launcher.Desktop.Controls;
using Launcher.Desktop.Views;
using Launcher.Desktop.Views.Dev;

namespace Launcher.Desktop;

public sealed partial class MainWindow : Window
{
    /// <summary>侧边栏四态（设计大纲 §3.2 B-1）。</summary>
    private enum SidebarState { Expanded, Compact, Minimal, Overlay }

    private readonly HomeView _home = new();
    private LibraryView? _library;
    private DiscoverView? _discover;
    private DialogLayers? _dialogs;
    private ExperienceView? _experience;
    private PreferencesView? _preferences;
    private NetworkView? _network;
    private HorizonView? _horizon;
    private GameDetailView? _detail;
    private MultiplayerView? _multiplayer;
    private UiShowcaseView? _showcase;
    private KeyBinding? _showcaseShortcut;
    private MainViewModel? _model;
    private bool _closingAfterPause;
    private SidebarState _sidebarState = SidebarState.Expanded;
    private bool _overlaySidebarOpen;
    private bool _captionSwapping;

    public MainWindow()
    {
        InitializeComponent();
        SidebarPanel.PropertyChanged += (_, e) => { if (e.Property == WidthProperty) UpdateSidebarColumn(); };
        // Windows supports extended native hit-testing, including drag and snap layouts.
        // Other desktops keep their native frame until their platform builds are verified.
        if (OperatingSystem.IsWindows())
        {
            ExtendClientAreaToDecorationsHint=true;
            ExtendClientAreaTitleBarHeightHint=52;
            WindowDecorations=WindowDecorations.BorderOnly;
        }
        else
        {
            CaptionButtons.IsVisible=false;
            TitleDragArea.IsVisible=false;
        }
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) { UpdateCaption(); if(WindowState==WindowState.Minimized){PageHost.FinishTransition();FinishStartupEntrance();} }
            if (e.Property == ActualTransparencyLevelProperty) UpdateShellMaterialState();
        };
        UpdateCaption();
        UpdateShellMaterialPreference();
        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= ModelChanged;
            _showcase?.Dispose();_showcase=null;
            if(_showcaseShortcut is not null)KeyBindings.Remove(_showcaseShortcut);
            _showcaseShortcut=null;
            _model = DataContext as MainViewModel;
            if(_model?.IsDevShowcaseEnabled==true)
            {
                _showcaseShortcut=new KeyBinding{Gesture=KeyGesture.Parse("Ctrl+Shift+D"),Command=_model.OpenShowcaseCommand};
                KeyBindings.Add(_showcaseShortcut);
            }
            if (_library is not null) _library.DataContext = _model;
            _home.DataContext = _model;
            if (_discover is not null) _discover.DataContext=_model;
            if (_dialogs is not null) _dialogs.DataContext=_model;
            if (_experience is not null) _experience.DataContext=_model;
            if (_preferences is not null) _preferences.DataContext=_model;
            if (_horizon is not null) _horizon.DataContext=_model;
            if (_network is not null) _network.DataContext=_model;
            if (_detail is not null) _detail.DataContext=_model;
            if (_multiplayer is not null) _multiplayer.DataContext=_model;
            if (_model is not null) _model.PropertyChanged += ModelChanged;
            UpdatePage();
            UpdateOverlay();
            UpdateShellMaterialPreference();
            Dispatcher.UIThread.Post(() => { UpdateSidebar(userInitiated: false); UpdateNavIndicator(animate: false); }, DispatcherPriority.Loaded);
        };
        MotionPreferences.Changed += UpdateMotion;
        UpdateMotion();
        // 侧栏宽度过渡期间、窗口缩放、DPI 变化时 NavList 的 Bounds 每帧都变：
        // 用 LayoutUpdated 持续落位（与 DiscoverView 的 SelectionHighlight 同一做法），
        // 避免只在属性变化当帧按旧 Bounds 算一次就卡住。
        NavListLayoutUpdated();
        SizeChanged += (_, _) =>
        {
            if(_startupStarted)FinishStartupEntrance();
            var scale = Math.Clamp(Math.Min(Bounds.Width / 1280, Bounds.Height / 820), 0.9, 1.6);
            ShellScale.LayoutTransform = new ScaleTransform(scale, scale);
            if (OperatingSystem.IsWindows()) ExtendClientAreaTitleBarHeightHint = 52 * scale;
            Classes.Set("compact-page", Bounds.Width / scale < 1100);
            PageHost.FinishTransition(); UpdatePage(); UpdateSidebar(userInitiated: false);
        };
        Activated += (_, _) => Classes.Set("inactive", false);
        Deactivated += (_, _) => Classes.Set("inactive", true);
        Opened += (_,_) =>
        {
            Dispatcher.UIThread.Post(() => UpdateNavIndicator(animate: false), DispatcherPriority.Loaded);
        };
        Closing += async (_,e)=>
        {
            if(_model?.Multiplayer?.HasSession==true){e.Cancel=true;_model.ConfirmMultiplayerClose(Close);return;}
            if(!_closingAfterPause&&_model?.HasActivePersistentTask==true){e.Cancel=true;await _model.PauseTasksForShutdownAsync();_closingAfterPause=true;Close();}
        };
        Closed += (_, _) =>
        {
            FinishStartupEntrance();
            _model?.CancelHorizonCommand.Execute(null);
            if (_model is not null) _model.PropertyChanged -= ModelChanged;
            MotionPreferences.Changed -= UpdateMotion;
            _model?.Toasts.Dispose();
            _showcase?.Dispose();
            PageHost.FinishTransition();
            _sidebarCts?.Cancel(); _sidebarCts?.Dispose(); _sidebarCts = null;
        };
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(this, true);
        // Ctrl K 全局打开命令面板；面板打开时 Esc 只关面板。
        // 用隧道 + handledEventsToo：窗口自身的 Escape 键绑定可能先在隧道阶段吃掉事件。
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        CommandPalette.IsOpenChanged += OnPaletteOpenChanged;
    }

    private KeyBinding? _escapeBinding;
    private BlurEffect? _backdropBlur;

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.K)
        {
            CommandPalette.Toggle();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && CommandPalette.IsOpen)
        {
            CommandPalette.Close();
            e.Handled = true;
        }
    }

    /// <summary>
    /// 面板开关时的外壳配合：面板打开期间把窗口上的 Escape 键绑定摘掉（否则 Esc 会连带触发
    /// CloseTopOverlayCommand，把底下的弹层一起关掉），并给面板背后的内容加一层轻微模糊。
    /// </summary>
    private void OnPaletteOpenChanged(bool open)
    {
        if (open)
        {
            if (_escapeBinding is null)
            {
                _escapeBinding = KeyBindings.FirstOrDefault(b => b.Gesture is { Key: Key.Escape, KeyModifiers: KeyModifiers.None });
                if (_escapeBinding is not null) KeyBindings.Remove(_escapeBinding);
            }
        }
        else if (_escapeBinding is not null)
        {
            KeyBindings.Add(_escapeBinding);
            _escapeBinding = null;
        }
        ApplyBackdropBlur(open);
    }

    private void ApplyBackdropBlur(bool open)
    {
        Visual[] targets = [PageContent, SidebarPanel];
        if (open)
        {
            _backdropBlur ??= new BlurEffect { Radius = 0 };
            if (MotionPreferences.Enabled)
                _backdropBlur.Transitions =
                [
                    new DoubleTransition { Property = BlurEffect.RadiusProperty, Duration = MotionTokens.PaletteScrim, Easing = MotionEasing.Entrance },
                ];
            else _backdropBlur.Transitions = null;
            foreach (var target in targets) target.Effect = _backdropBlur;
            _backdropBlur.Radius = MotionTokens.PaletteBlurRadius;
            return;
        }
        if (_backdropBlur is not { } blur) return;
        if (!MotionPreferences.Enabled)
        {
            foreach (var target in targets) target.Effect = null;
            _backdropBlur = null;
            return;
        }
        blur.Radius = 0;
        ClearBackdropAsync(blur, targets);
    }

    private async void ClearBackdropAsync(BlurEffect blur, Visual[] targets)
    {
        try { await Task.Delay(MotionTokens.PaletteScrim); }
        catch (TaskCanceledException) { }
        if (!ReferenceEquals(_backdropBlur, blur) || blur.Radius > 0) return;
        foreach (var target in targets) target.Effect = null;
        _backdropBlur = null;
    }


    private void MinimizeWindow(object? sender,RoutedEventArgs e) => WindowState=WindowState.Minimized;
    private void ToggleMaximizeWindow(object? sender,RoutedEventArgs e) => WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;
    private void CloseWindow(object? sender,RoutedEventArgs e) => Close();

    /// <summary>最大化 / 还原：圆角与内边距瞬时切换，只有图标做 167ms 交叉淡入（大纲 A-2 A-6/A-7）。</summary>
    private async void UpdateCaption()
    {
        var maximized=WindowState==WindowState.Maximized;
        Classes.Set("maximized", maximized);
        var data=maximized?"M 4,2 L 12,2 12,10 M 2,4 L 10,4 10,12 2,12 Z":"M 2,2 L 12,2 12,12 2,12 Z";
        var label=maximized?"还原窗口":"最大化";
        ToolTip.SetTip(MaximizeButton,label);
        AutomationProperties.SetName(MaximizeButton,label);
        if (MaximizeGlyph.Data?.ToString()==data) return;
        if (!MotionPreferences.Enabled || !IsLoaded || _captionSwapping) { MaximizeGlyph.Data=Geometry.Parse(data); return; }
        _captionSwapping=true;
        try
        {
            await Motion.AnimateOpacity(MaximizeGlyph, 1, 0, MotionTiming.FasterMs, MotionEasing.Exit, CancellationToken.None);
            MaximizeGlyph.Data=Geometry.Parse(data);
            await Motion.AnimateOpacity(MaximizeGlyph, 0, 1, MotionTiming.FastMs, MotionEasing.Entrance, CancellationToken.None);
        }
        finally
        {
            // A second state change can arrive while the icon is fading.
            MaximizeGlyph.Data=Geometry.Parse(WindowState==WindowState.Maximized
                ? "M 4,2 L 12,2 12,10 M 2,4 L 10,4 10,12 2,12 Z" : "M 2,2 L 12,2 12,12 2,12 Z");
            MaximizeGlyph.Opacity=1; _captionSwapping=false;
        }
    }

    private void UpdateMotion()
    {
        if(!MotionPreferences.Enabled)FinishStartupEntrance();
        Classes.Set("reduced-motion", !MotionPreferences.Enabled);
        if (IsLoaded && _model is not null) { UpdateSidebar(userInitiated: false); UpdateNavIndicator(animate: false); }
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(MainViewModel.ShellPage)&&_model?.ShellPage!="home")FinishStartupEntrance();
        // ShellPage 一次导航会发多条中间通知（先关旧页再开新页），
        // 指示条只在值稳定后落位，避免被中间态（如 "" 空页）闪隐藏。
        if (e.PropertyName == nameof(MainViewModel.HasCustomWallpaper)) UpdateShellMaterialPreference();
        if (e.PropertyName == nameof(MainViewModel.HasOverlay)) UpdateOverlay();
        if (e.PropertyName == nameof(MainViewModel.IsSidebarCollapsed) || e.PropertyName == nameof(MainViewModel.ShellPage))
        {
            var pageRevision = ++_pageRevision;
            Dispatcher.UIThread.Post(() => { if (pageRevision == _pageRevision) UpdatePage(); }, DispatcherPriority.Background);
            if (e.PropertyName == nameof(MainViewModel.ShellPage) && _overlaySidebarOpen && _sidebarState == SidebarState.Overlay)
            {
                _overlaySidebarOpen = false;
                UpdateSidebar(userInitiated: false);
            }
            if (e.PropertyName == nameof(MainViewModel.IsSidebarCollapsed)) UpdateSidebar(userInitiated: true);
            // 一次导航会发多条中间通知（连关 5 个 bool + 广播 ShellPage），
            // 用递增 revision 只让最后一次 Post 生效，避免多个 Animation 互相取消。
            var revision = ++_navIndicatorRevision;
            Dispatcher.UIThread.Post(() => { if (revision == _navIndicatorRevision) UpdateNavIndicator(); }, DispatcherPriority.Background);
        }
    }

    private int _pageRevision;

    private void UpdatePage()
    {
        if (_model is null) return;
        Control page = _model.ShellPage switch
        {
            "showcase" when _model.IsDevShowcaseEnabled => _showcase ??= new UiShowcaseView {DataContext=new UiShowcaseViewModel(_model)},
            "home" => _home,
            "discover" => _discover ??= new DiscoverView { DataContext = _model },
            "experience" => _experience ??= new ExperienceView { DataContext = _model },
            "settings" => _preferences ??= new PreferencesView { DataContext = _model },
            "network" => _network ??= new NetworkView { DataContext = _model },
            "horizon" => _horizon ??= new HorizonView { DataContext = _model },
            "detail" => _detail ??= new GameDetailView { DataContext = _model },
            "multiplayer" => _multiplayer ??= new MultiplayerView { DataContext = _model },
            _ => _library ??= new LibraryView { DataContext = _model }
        };
        PageHost.SetPage(page,_model.IsHomePage?default:Bounds.Width<1100?new Thickness(20,20,20,16):new Thickness(32,24,32,20));
    }

    private void UpdateOverlay()
    {
        if (_model?.HasOverlay == true && _dialogs is null)
        {
            _dialogs=new DialogLayers { DataContext=_model };
            _dialogs.VisibilityChanged+=UpdateOverlay;
            OverlayHost.Content=_dialogs;
        }
        OverlayHost.IsHitTestVisible=_model?.HasOverlay == true || _dialogs?.HasVisibleDialogs == true;
    }

    private void OnDragOver(object? sender, DragEventArgs e) => e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (_model is null) return;
        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray() ?? [];
        foreach (var path in paths)
        {
            if (path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) await _model.DropJarAsync(path);
            else { await _model.ImportModpackFileAsync(path); break; }
        }
    }
}
