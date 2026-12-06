using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.VisualTree;
using Launcher.App.ViewModels;
using Launcher.Desktop.Controls;

namespace Launcher.Desktop.Views;

public sealed partial class HomeView : UserControl
{
    private bool _entered;
    private bool _highlightAnimated;
    private bool _launchTransformsAnimated;
    private bool _updatingHighlight;
    private KeyModifiers _lastPointerModifiers;
    private CancellationTokenSource? _entrance;

    public HomeView()
    {
        InitializeComponent();
        // Button 自己会把 PointerPressed 标成已处理，实例处理器就收不到了；
        // 用隧道处理器在按下那一刻记下修饰键，供复选框的 Click 判定 Shift 区间。
        AddHandler(PointerPressedEvent, OnHomePointerTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        // KeyDown 在 Avalonia 里是 Tunnel|Bubble：窗口的 Escape 键绑定会在隧道阶段先吃掉事件，
        // 冒泡阶段的实例处理器收不到。这里用 handledEventsToo 的隧道处理器接管首页快捷键。
        AddHandler(KeyDownEvent, OnHomeKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        ApplyLaunchMotion();
        SizeChanged += (_, _) => UpdateLayoutMode();
        HomeRowsHost.LayoutUpdated += (_, _) => UpdateRowHighlight();
        // 订阅放在 Loaded / Unloaded 成对处理：切页时同一个 HomeView 会先卸载再加载，
        // 只在构造函数里订阅的话回来以后就再也收不到动效开关变化。
        Loaded += async (_, _) =>
        {
            MotionPreferences.Changed += OnMotionPreferenceChanged;
            _highlightAnimated = false;
            _launchTransformsAnimated = false;
            ApplyLaunchMotion();
            UpdateRowHighlight();
            if (_entered) return;
            _entered = true;
            _entrance = new CancellationTokenSource();
            var stages = new List<Control>
            {
                HomeHeroBanner, HomeBreadcrumbs, HomeCommandBar, HomeCurrentInstanceCard, HomeNetworkStatusCard,
                HomeInstancesCard, HomeShortcutsCard, HomeMotionSpecCard
            };
            await Motion.PlayStaggerSequenceAsync(stages, _entrance.Token);
        };
        Unloaded += (_, _) =>
        {
            MotionPreferences.Changed -= OnMotionPreferenceChanged;
            _entrance?.Cancel();
            _entrance?.Dispose();
            _entrance = null;
        };
    }

    private void UpdateLayoutMode() => Classes.Set("compact", Bounds.Width < 1000);

    private void OnMotionPreferenceChanged()
    {
        _highlightAnimated = false;
        _launchTransformsAnimated = false;
        ApplyLaunchMotion();
        UpdateRowHighlight();
    }

    /// <summary>
    /// 启动状态机的三条 ScaleTransform 过渡。XAML 里写死的话「关闭动画」清不掉，
    /// 所以这里按 MotionPreferences 装 / 拆，token 仍是唯一开关点。
    /// </summary>
    private void ApplyLaunchMotion()
    {
        var animated = MotionPreferences.Enabled;
        if (_launchTransformsAnimated == animated) return;
        _launchTransformsAnimated = animated;
        Transitions? Build(TimeSpan duration, Easing easing) => animated
            ? new Transitions { new DoubleTransition { Property = ScaleTransform.ScaleXProperty, Duration = duration, Easing = easing } }
            : null;
        if (HomeLaunchFill.RenderTransform is ScaleTransform fill) fill.Transitions = Build(MotionTokens.LaunchFill, MotionEasing.Linear);
        if (HomeLaunchBar.RenderTransform is ScaleTransform bar) bar.Transitions = Build(MotionTokens.LaunchBarExpand, MotionEasing.Entrance);
        if (HomeLaunchBarAccent.RenderTransform is ScaleTransform accent) accent.Transitions = Build(MotionTokens.LaunchBarProgress, MotionEasing.Entrance);
        if (HomeLaunchBarSuccess.RenderTransform is ScaleTransform success) success.Transitions = Build(MotionTokens.LaunchBarProgress, MotionEasing.Entrance);
    }

    /// <summary>
    /// 行高亮块：位置取当前行容器的真实偏移，位移只走 TranslateTransform.Y。
    /// 布局动画全项目只留给侧栏，所以这里不碰 Margin / Height 的动画。
    /// </summary>
    private void UpdateRowHighlight()
    {
        if (_updatingHighlight) return;
        _updatingHighlight = true;
        try
        {
            if (DataContext is not MainViewModel model || !model.HomeIsTableView || model.SelectedHomeEntry is not { } entry)
            {
                HomeRowHighlight.Opacity = 0;
                return;
            }
            var container = HomeInstancesList.ContainerFromItem(entry);
            if (container is null || container.TranslatePoint(default, HomeRowsHost) is not { } position)
            {
                HomeRowHighlight.Opacity = 0;
                return;
            }
            HomeRowHighlight.Height = model.HomeRowHeight;
            HomeRowHighlight.Opacity = 1;
            if (HomeRowHighlight.RenderTransform is not TranslateTransform transform)
            {
                transform = new TranslateTransform();
                HomeRowHighlight.RenderTransform = transform;
                _highlightAnimated = false;
            }
            var animated = MotionPreferences.Enabled;
            if (_highlightAnimated != animated)
            {
                _highlightAnimated = animated;
                transform.Transitions = animated
                    ? new Transitions
                    {
                        new DoubleTransition
                        {
                            Property = TranslateTransform.YProperty,
                            Duration = MotionTokens.RowHighlight,
                            Easing = MotionEasing.Entrance
                        }
                    }
                    : null;
            }
            transform.Y = position.Y;
        }
        finally { _updatingHighlight = false; }
    }

    /// <summary>命令面板打开时首页快捷键整体让位，避免两套键盘行为同时生效。</summary>
    private static bool IsPaletteOpen(Visual? source) =>
        source is not null && TopLevel.GetTopLevel(source) is { } top &&
        top.GetVisualDescendants().OfType<CommandPalette>().Any(p => p.IsOpen);

    private void OnHomeKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsPaletteOpen(this)) return;
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.PageUp or Key.PageDown)
        {
            if (e.Key == Key.PageUp) HomeScroll.PageUp(); else HomeScroll.PageDown();
            e.Handled = true;
            return;
        }
        if (DataContext is not MainViewModel model) return;
        // 文本框 / 下拉 / 滑块自己要用方向键与回车，不抢。
        if (e.Source is TextBox or ComboBox or Slider) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.A)
        {
            model.CheckAllHomeCommand.Execute(null);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.Down:
                model.MoveHomeSelectionCommand.Execute(1);
                e.Handled = true;
                break;
            case Key.Up:
                model.MoveHomeSelectionCommand.Execute(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                model.LaunchHomeCurrentCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Space:
                model.ToggleHomeDetailCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete:
                model.DeleteHomeCurrentCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                if (!model.HomeHasChecked) break;
                model.ClearHomeChecksCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>命令条上的 Ctrl K 提示：打开全局命令面板（页内搜索框仍可直接输入过滤表格）。</summary>
    private void OnCommandHintClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.GetVisualDescendants().OfType<CommandPalette>().FirstOrDefault() is { } palette) palette.Open();
    }

    private void OnHomeRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control row || row.DataContext is not LibraryEntry entry || DataContext is not MainViewModel model) return;
        // 行内按钮（复选、名称、操作）自己处理，行空白处才走选行。
        if (e.Source is Visual source && (source is Button || source.GetVisualAncestors().OfType<Button>().Any())) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            model.RangeHomeCheckCommand.Execute(entry);
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            model.ToggleHomeCheckCommand.Execute(entry);
            model.SelectHomeRowCommand.Execute(entry);
        }
        else
        {
            model.SelectHomeRowCommand.Execute(entry);
        }
        e.Handled = true;
    }

    private void OnHomePointerTunnel(object? sender, PointerPressedEventArgs e) => _lastPointerModifiers = e.KeyModifiers;

    private void OnHomeRowCheckClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LibraryEntry entry } || DataContext is not MainViewModel model) return;
        if (_lastPointerModifiers.HasFlag(KeyModifiers.Shift)) model.RangeHomeCheckCommand.Execute(entry);
        else model.ToggleHomeCheckCommand.Execute(entry);
    }

    private void OnHomeRowNameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LibraryEntry entry } || DataContext is not MainViewModel model) return;
        if (model.SelectedHomeEntry is { } current && ReferenceEquals(current, entry)) model.ToggleHomeDetailCommand.Execute(null);
        else model.SelectHomeRowCommand.Execute(entry);
    }

    private void OpenHomeGroupMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel model) return;
        var menu = new MenuFlyout();
        foreach (var group in model.HomeGroupChoices)
            menu.Items.Add(new MenuItem
            {
                Header = group.Length == 0 ? "未分组" : group,
                Command = model.HomeBatchGroupCommand,
                CommandParameter = group
            });
        FlyoutBase.SetAttachedFlyout(button, menu);
        menu.ShowAt(button);
    }

    private void OpenEntryMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LibraryEntry entry } button || DataContext is not MainViewModel model) return;
        var menu = new MenuFlyout();
        foreach (var (text, command) in new (string, System.Windows.Input.ICommand)[]
        {
            ("管理实例", model.OpenGameCommand), ("管理模组", model.OpenHomeEntryModsCommand),
            ("打开游戏目录", model.OpenHomeEntryDirectoryCommand), ("导出备份", model.ExportHomeEntryCommand),
            ("创建副本", model.CloneHomeEntryCommand), ("删除实例", model.DeleteHomeEntryCommand)
        }) menu.Items.Add(new MenuItem { Header = text, Command = command, CommandParameter = entry });
        FlyoutBase.SetAttachedFlyout(button, menu);
        menu.ShowAt(button);
    }
}
