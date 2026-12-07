using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.ViewModels;

namespace Launcher.Desktop.Controls;

/// <summary>
/// 全局命令面板：Ctrl K 打开，模糊搜索实例与命令，↑/↓ 移动、Enter 执行、Esc 关闭。
/// 遮罩与面板外壳沿用 <see cref="AnimatedDialog"/> 的做法：退场播完才卸载，反向打断交给版本号。
/// </summary>
public sealed partial class CommandPalette : UserControl
{
    private readonly List<PaletteCommand> _items = [];
    private readonly List<ListBoxItem> _rows = [];
    private readonly List<Border> _surfaces = [];
    private CancellationTokenSource? _transition;
    private Control? _previousFocus;
    private int _version;

    public CommandPalette()
    {
        InitializeComponent();
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        // 面板打开时焦点在输入框里，KeyDown 会先路过这里；用隧道 + handledEventsToo 抢在窗口键绑定之前处理。
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        PaletteInput.TextChanged += (_, _) => Refresh();
        MotionPreferences.Changed += OnMotionPreferenceChanged;
    }

    /// <summary>面板当前是否打开。</summary>
    public bool IsOpen { get; private set; }

    /// <summary>打开 / 关闭时通知外壳（遮罩背景模糊、Esc 键绑定让位）。</summary>
    public event Action<bool>? IsOpenChanged;

    /// <summary>当前过滤后的结果条数。</summary>
    public int ResultCount => _items.Count;

    /// <summary>当前选中项在扁平结果列表里的下标（跨分组连续），无结果时为 -1。</summary>
    public int SelectedIndex { get; private set; } = -1;

    /// <summary>当前过滤后的结果，按 实例 → 命令 → 页面 分组排列。</summary>
    public IReadOnlyList<PaletteCommand> Results => _items;

    /// <summary>命令面板输入框。</summary>
    public TextBox Input => PaletteInput;

    public void Open(string? prefill = null)
    {
        if (IsOpen) return;
        IsOpen = true;
        CancelTransition();
        _previousFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        PaletteInput.Text = prefill ?? string.Empty;
        Refresh();
        IsVisible = true;
        IsOpenChanged?.Invoke(true);
        if (!MotionPreferences.Enabled) Settle();
        else
        {
            PalettePanel.Transitions = null;
            PaletteScrim.Transitions = null;
            PalettePanel.Opacity = 0;
            PalettePanel.RenderTransform = TransformOperations.Parse("scale(0.96) translate(0px,8px)");
            PaletteScrim.Opacity = 0;
            var version = _version;
            // 首帧可能带上布局与字体初始化，等 Loaded 再起表。
            Dispatcher.UIThread.Post(() => { if (version == _version && IsOpen) Animate(); }, DispatcherPriority.Loaded);
        }
        // 面板刚显示时模板可能还没应用（不可见控件不参与布局），所以分三次尝试把焦点放进输入框。
        PaletteInput.Focus();
        Dispatcher.UIThread.Post(() => { if (IsOpen) PaletteInput.Focus(); }, DispatcherPriority.Loaded);
        Dispatcher.UIThread.Post(() => { if (IsOpen) PaletteInput.Focus(); }, DispatcherPriority.Background);
    }

    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        IsOpenChanged?.Invoke(false);
        CancelTransition();
        if (!MotionPreferences.Enabled) { Settle(); return; }
        Animate();
    }

    public void Toggle() { if (IsOpen) Close(); else Open(); }

    /// <summary>把选中项移动 delta 格，跨分组连续并首尾循环。</summary>
    public void Move(int delta)
    {
        if (_items.Count == 0) return;
        var next = SelectedIndex < 0 ? 0 : (SelectedIndex + delta + _items.Count) % _items.Count;
        Select(next);
    }

    /// <summary>执行当前选中项：先关面板，再跑现成命令。</summary>
    public void ExecuteSelected()
    {
        if (SelectedIndex < 0 || SelectedIndex >= _items.Count) return;
        if (DataContext is not MainViewModel model) return;
        var item = _items[SelectedIndex];
        Close();
        item.Prepare?.Invoke(model);
        var command = item.Command(model);
        var parameter = item.Parameter?.Invoke(model);
        if (command.CanExecute(parameter)) command.Execute(parameter);
    }

    private void Select(int index)
    {
        if (index < 0 || index >= _items.Count || index == SelectedIndex) return;
        SelectedIndex = index;
        ApplySelection();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsOpen) return;
        switch (e.Key)
        {
            case Key.Down: Move(1); e.Handled = true; break;
            case Key.Up: Move(-1); e.Handled = true; break;
            case Key.Enter: ExecuteSelected(); e.Handled = true; break;
            case Key.Escape: Close(); e.Handled = true; break;
        }
    }

    private void OnScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsOpen) return;
        Close();
        e.Handled = true;
    }

    private void OnMotionPreferenceChanged()
    {
        if (MotionPreferences.Enabled) return;
        CancelTransition();
        Settle();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        MotionPreferences.Changed -= OnMotionPreferenceChanged;
        CancelTransition();
        base.OnDetachedFromVisualTree(e);
    }

    private void CancelTransition()
    {
        ++_version;
        _transition?.Cancel();
        _transition?.Dispose();
        _transition = null;
    }

    private void Animate()
    {
        if (!MotionPreferences.Enabled) { Settle(); return; }
        var duration = IsOpen ? MotionTokens.Palette : MotionTokens.PaletteExit;
        PalettePanel.Transitions =
        [
            new DoubleTransition { Property = OpacityProperty, Duration = duration, Easing = MotionEasing.For(IsOpen) },
            new TransformOperationsTransition { Property = RenderTransformProperty, Duration = duration, Easing = MotionEasing.For(IsOpen) },
        ];
        PaletteScrim.Transitions =
        [
            new DoubleTransition { Property = OpacityProperty, Duration = IsOpen ? MotionTokens.PaletteScrim : MotionTokens.PaletteExit, Easing = MotionEasing.For(IsOpen) },
        ];
        PaletteScrim.Opacity = IsOpen ? 1 : 0;
        PalettePanel.Opacity = IsOpen ? 1 : 0;
        PalettePanel.RenderTransform = IsOpen ? TransformOperations.Identity : TransformOperations.Parse("scale(0.96) translate(0px,8px)");
        _transition = new CancellationTokenSource();
        _ = CompleteAsync(_version, duration, _transition.Token);
    }

    private async Task CompleteAsync(int version, TimeSpan duration, CancellationToken token)
    {
        try { await Task.Delay(duration, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (version != _version) return;
        Settle();
        _transition?.Dispose();
        _transition = null;
    }

    private void Settle()
    {
        PalettePanel.Transitions = null;
        PaletteScrim.Transitions = null;
        PalettePanel.Opacity = 1;
        PalettePanel.RenderTransform = TransformOperations.Identity;
        PaletteScrim.Opacity = 1;
        if (IsOpen) return;
        IsVisible = false;
        _items.Clear();
        _rows.Clear();
        _surfaces.Clear();
        PaletteList.Children.Clear();
        PaletteEmpty.IsVisible = false;
        PaletteCount.Text = "0 项";
        SelectedIndex = -1;
        RestoreFocus();
    }

    private void RestoreFocus()
    {
        var focus = _previousFocus;
        _previousFocus = null;
        if (focus is not { IsEffectivelyVisible: true }) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        // 还有别的模态层开着时不抢焦点（与 AnimatedDialog 同一套判定）。
        if (top.GetVisualDescendants().OfType<AnimatedDialog>().Any(d => d.IsOpen) &&
            !focus.GetVisualAncestors().OfType<AnimatedDialog>().Any(d => d.IsOpen)) return;
        focus.Focus();
    }

    private void Refresh()
    {
        _items.Clear();
        _rows.Clear();
        _surfaces.Clear();
        PaletteList.Children.Clear();
        if (DataContext is MainViewModel model)
        {
            var tokens = (PaletteInput.Text ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var scored = new List<(PaletteCommand Command, int Score)>();
            foreach (var command in PaletteCommands.Build(model))
            {
                var score = PaletteMatcher.ScoreAll(command.Haystack, tokens);
                if (score >= 0) scored.Add((command, score));
            }
            // 组内按命中分降序（OrderByDescending 稳定，空查询时保持注册表原序）。
            foreach (var group in PaletteCommands.GroupOrder)
                foreach (var entry in scored.Where(s => s.Command.Group == group).OrderByDescending(s => s.Score))
                    _items.Add(entry.Command);
        }
        BuildRows();
        PaletteEmpty.IsVisible = _items.Count == 0;
        PaletteCount.Text = _items.Count + " 项";
        SelectedIndex = _items.Count > 0 ? 0 : -1;
        ApplySelection();
    }

    private void BuildRows()
    {
        string? group = null;
        foreach (var command in _items)
        {
            if (command.Group != group)
            {
                group = command.Group;
                PaletteList.Children.Add(new TextBlock { Text = group, Classes = { "palette-group" } });
            }
            var index = _rows.Count;
            var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
            var icon = new UiIcon { Kind = command.Icon, Classes = { "palette-icon" } };
            var name = new TextBlock { Text = command.Name, Classes = { "palette-name" } };
            var hint = new TextBlock { Text = command.Hint, Classes = { "palette-hint" } };
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(hint, 2);
            content.Children.Add(icon);
            content.Children.Add(name);
            content.Children.Add(hint);
            var overlay = new Grid();
            overlay.Children.Add(new Border { Classes = { "palette-bar" } });
            overlay.Children.Add(content);
            var surface = new Border { Classes = { "palette-row" }, Child = overlay };
            var row = new ListBoxItem
            {
                Content = surface,
                Classes = { "palette-item" },
                Focusable = false,
            };
            AutomationProperties.SetName(row, command.Name);
            AutomationProperties.SetPositionInSet(row, index + 1);
            AutomationProperties.SetSizeOfSet(row, _items.Count);
            row.PointerEntered += (_, _) => Select(index);
            row.PointerMoved += (_, _) => Select(index);
            row.AddHandler(PointerPressedEvent, (_, e) => { Select(index); ExecuteSelected(); e.Handled = true; },
                RoutingStrategies.Bubble, handledEventsToo: true);
            _rows.Add(row);
            _surfaces.Add(surface);
            PaletteList.Children.Add(row);
        }
    }

    private void ApplySelection()
    {
        for (var i = 0; i < _rows.Count; i++)
        {
            var selected = i == SelectedIndex;
            _rows[i].IsSelected = selected;
            _surfaces[i].Classes.Set("sel", selected);
            AutomationProperties.SetItemStatus(_surfaces[i], selected ? "已选中" : string.Empty);
            if (selected) _rows[i].BringIntoView();
        }
    }
}
