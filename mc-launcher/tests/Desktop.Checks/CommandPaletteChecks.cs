using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Launcher.App.ViewModels;
using Launcher.Desktop;
using Launcher.Desktop.Controls;

internal static class CommandPaletteChecks
{
    public static void Run(MainViewModel model, MainWindow window, Action<int> pump, Action<string, bool> check,
        Action<string, bool> capture, string root)
    {
        T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
        void Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None, PhysicalKey physical = default)
        {
            window.KeyPress(key, modifiers, physical, null);
            window.KeyRelease(key, modifiers, physical, null);
            pump(60);
        }
        void CtrlK() => Press(Key.K, RawInputModifiers.Control, PhysicalKey.K);
        void Click(Control control)
        {
            control.BringIntoView();
            pump(120);
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
                        ?? throw new InvalidOperationException("控件不在窗口里");
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            pump(25);
            window.MouseUp(point, MouseButton.Left);
            pump(120);
        }
        void Hover(Control control)
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
                        ?? throw new InvalidOperationException("控件不在窗口里");
            window.MouseMove(point);
            pump(60);
        }
        ListBoxItem[] Rows() => Find<CommandPalette>("CommandPalette").GetVisualDescendants().OfType<ListBoxItem>().ToArray();
        bool Selected(ListBoxItem row) => row.IsSelected && row.GetVisualDescendants().OfType<Border>().First().Classes.Contains("sel");
        string[] GroupHeaders() => Find<StackPanel>("PaletteList").GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("palette-group")).Select(t => t.Text ?? string.Empty).ToArray();

        var palette = Find<CommandPalette>("CommandPalette");
        var expected = PaletteCommands.Registry.Count + 2 * model.HomeEntries.Count;

        var settings = Find<Button>("SettingsEntry");
        check("入场时尚未显示的导航不会误触", window.IsStartupEntranceActive && !settings.IsHitTestVisible);
        // A slow headless render can consume the entire transition before Press returns.
        // Observe the live state, including the frame where navigation becomes clickable.
        var observedEntrance = false;
        void ObserveEntrance(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == Visual.OpacityProperty || args.Property == InputElement.IsHitTestVisibleProperty)
                observedEntrance |= window.IsStartupEntranceActive && settings.IsHitTestVisible && settings.Opacity < 1;
        }
        settings.PropertyChanged += ObserveEntrance;
        try { CtrlK(); }
        finally { settings.PropertyChanged -= ObserveEntrance; }
        check("入场期间 Ctrl K 立即打开面板并提前启动剩余控件", palette.IsOpen && observedEntrance);
        Press(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
        pump(250);
        Click(Find<Button>("LibraryNav"));
        check("动画期间点击导航可切页且清理入场状态", model.IsLibraryPage && !window.IsStartupEntranceActive);
        MotionPreferences.Mode = "off";
        model.ShowHomeCommand.Execute(null);
        pump(100);

        // ── 注册表 ──────────────────────────────────────────────────────────
        check("命令注册表是显式静态列表且全部接现成 RelayCommand",
            PaletteCommands.Registry.Count == 14 && PaletteCommands.Registry.All(c => c.Command(model) is { } command &&
                command.GetType().Name.Contains("RelayCommand", StringComparison.Ordinal)));
        check("注册表覆盖七个页面与七条操作",
            PaletteCommands.Registry.Count(c => c.Group == PaletteCommands.GroupPages) == 7 &&
            PaletteCommands.Registry.Count(c => c.Group == PaletteCommands.GroupCommands) == 7);
        check("注册表不含主题切换命令",
            PaletteCommands.Registry.All(c => !c.Name.Contains("主题") && !c.Keywords.Contains("theme", StringComparison.OrdinalIgnoreCase)));
        check("首页实例数据可用", model.HomeEntries.Count == 12 && model.HomeEntries[0].Name.Length > 0);

        // ── 默认状态 ────────────────────────────────────────────────────────
        check("面板默认关闭且不占用浮层", !palette.IsOpen && !palette.IsVisible && !model.HasOverlay);

        // ── Ctrl K 打开 ─────────────────────────────────────────────────────
        CtrlK();
        // 面板此前不可见，模板要到第一次布局才应用，所以内部控件在打开之后才取。
        var input = Find<TextBox>("PaletteInput");
        var scrim = Find<Border>("PaletteScrim");
        var panel = Find<Border>("PalettePanel");
        check("Ctrl K 打开命令面板且遮罩可见", palette.IsOpen && palette.IsVisible && scrim.IsEffectivelyVisible && scrim.Opacity == 1);
        check("打开时焦点落在命令面板输入框", input.IsFocused);
        check("空输入时列出全部命令与实例条目", palette.ResultCount == expected && Find<TextBlock>("PaletteCount").Text == expected + " 项");
        check("结果按 实例 / 命令 / 页面 分组", GroupHeaders().SequenceEqual(new[] { "实例", "命令", "页面" }));
        check("每个实例各有一条启动与一条查看详情",
            palette.Results.Count(r => r.Group == PaletteCommands.GroupInstances) == 2 * model.HomeEntries.Count &&
            palette.Results.Any(r => r.Name == "启动 " + model.HomeEntries[0].Name) &&
            palette.Results.Any(r => r.Name == "查看详情 " + model.HomeEntries[0].Name));
        var panelOrigin = panel.TranslatePoint(default, palette)!.Value;
        check("面板宽 560 且水平居中、垂直偏上",
            Math.Abs(panel.Bounds.Width - 560) < 1 &&
            Math.Abs(panelOrigin.X - (palette.Bounds.Width - 560) / 2) < 2 &&
            panelOrigin.Y > 0 && panelOrigin.Y < palette.Bounds.Height / 3);
        check("面板打开时背后的内容带轻微模糊", Find<Grid>("PageContent").Effect is BlurEffect { Radius: > 0 });
        capture("command-palette-open", true);

        // ── 模糊筛选 ────────────────────────────────────────────────────────
        var instanceName = model.HomeEntries[0].Name;
        input.Text = instanceName;
        pump(60);
        check("输入真实实例名后结果收窄",
            palette.ResultCount > 0 && palette.ResultCount < expected && palette.Results.Any(r => r.Name == "启动 " + instanceName));
        capture("command-palette-filtered", true);
        input.Text = "日志";
        pump(60);
        check("输入命令名后结果收窄到该命令",
            palette.ResultCount > 0 && palette.ResultCount < expected && palette.Results.Any(r => r.Name == "查看日志"));
        input.Text = "zzz-没有这个命令";
        pump(60);
        check("无结果时显示空状态文案",
            palette.ResultCount == 0 && Find<TextBlock>("PaletteEmpty").IsVisible && palette.SelectedIndex == -1);
        input.Text = string.Empty;
        pump(60);
        check("清空输入恢复全部结果", palette.ResultCount == expected && !Find<TextBlock>("PaletteEmpty").IsVisible);

        // ── 键盘选中 ────────────────────────────────────────────────────────
        var rows = Rows();
        check("默认选中第一项", palette.SelectedIndex == 0 && rows.Length == expected && Selected(rows[0]));
        Press(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown);
        check("↓ 把选中项下移一格", palette.SelectedIndex == 1 && Selected(rows[1]) && !Selected(rows[0]));
        Press(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp);
        check("↑ 把选中项上移一格", palette.SelectedIndex == 0 && Selected(rows[0]) && !Selected(rows[1]));
        var instanceCount = palette.Results.Count(r => r.Group == PaletteCommands.GroupInstances);
        for (var i = 0; i < instanceCount; i++) Press(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown);
        check("键盘选中跨分组连续移动到命令组",
            palette.SelectedIndex == instanceCount && palette.Results[palette.SelectedIndex].Group == PaletteCommands.GroupCommands);
        Press(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp);
        check("键盘选中可退回上一分组的最后一项",
            palette.SelectedIndex == instanceCount - 1 && palette.Results[palette.SelectedIndex].Group == PaletteCommands.GroupInstances);

        // ── 鼠标与键盘同步 ──────────────────────────────────────────────────
        // 选中项会 BringIntoView，先用键盘回到第一项把列表滚回顶部，再悬停第四行。
        while (palette.SelectedIndex > 0) Press(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp);
        check("键盘可一直回到第一项", palette.SelectedIndex == 0 && Selected(rows[0]));
        Hover(rows[3]);
        check("鼠标悬停与键盘选中同步", palette.SelectedIndex == 3 && Selected(rows[3]));
        Press(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown);
        check("悬停后继续用键盘移动选中", palette.SelectedIndex == 4 && Selected(rows[4]));

        // ── 焦点归还 ────────────────────────────────────────────────────────
        Press(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
        check("Esc 关闭命令面板", !palette.IsOpen && !palette.IsVisible && !scrim.IsEffectivelyVisible);
        var nav = Find<Button>("HomeNav");
        nav.Focus();
        pump(60);
        CtrlK();
        check("再次打开时焦点进入输入框", palette.IsOpen && input.IsFocused);
        Press(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
        check("关闭后焦点归还到打开前的元素", !palette.IsOpen && nav.IsFocused);

        // ── Ctrl K 再按一次关闭 ─────────────────────────────────────────────
        CtrlK();
        check("Ctrl K 再次打开", palette.IsOpen);
        CtrlK();
        check("Ctrl K 再按一次关闭面板", !palette.IsOpen && !palette.IsVisible);

        // ── Enter 执行 ──────────────────────────────────────────────────────
        CtrlK();
        pump(60);
        input.Text = "设置";
        pump(60);
        check("筛选后选中设置命令", palette.ResultCount > 0 && palette.Results[palette.SelectedIndex].Name == "设置");
        Press(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter);
        check("Enter 执行设置命令并真的打开设置", !palette.IsOpen && model.IsAppearanceOpen);
        pump(200);

        // ── Esc 只关面板，不吞掉顶层弹层 ───────────────────────────────────
        CtrlK();
        check("设置打开时仍可唤起面板", palette.IsOpen && model.IsAppearanceOpen);
        Press(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
        check("面板打开时 Esc 只关面板", !palette.IsOpen && model.IsAppearanceOpen);
        Press(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
        check("面板关闭后 Esc 重新交给顶层弹层", !model.IsAppearanceOpen);
        pump(200);

        // ── 关闭后无残留 ────────────────────────────────────────────────────
        check("关闭后无残留遮罩且 HasOverlay 状态正确",
            !palette.IsVisible && !model.HasOverlay && window.GetVisualDescendants().OfType<CommandPalette>().All(p => !p.IsVisible) &&
            Find<ContentControl>("OverlayHost").IsHitTestVisible == false && Find<Grid>("PageContent").Effect is null);

        // ── 首页命令条提示 ──────────────────────────────────────────────────
        model.ShowHomeCommand.Execute(null);
        pump(260);
        Click(Find<Button>("HomeCommandHint"));
        check("点击首页 Ctrl K 提示打开命令面板", palette.IsOpen && input.IsFocused);
        Press(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
        check("提示打开的面板可用 Esc 关闭", !palette.IsOpen);

        // ── 手写模糊匹配 ────────────────────────────────────────────────────
        check("模糊匹配子串命中优先且大小写不敏感",
            PaletteMatcher.Score("查看日志 latest.log", "LOG") > PaletteMatcher.Score("查看日志 latest.log", "日l") &&
            PaletteMatcher.Score("New Instance", "new") == PaletteMatcher.Score("New Instance", "NEW"));
        check("模糊匹配连续命中得分更高",
            PaletteMatcher.Score("abXcXd", "abc") > PaletteMatcher.Score("abXcXd", "acd") &&
            PaletteMatcher.Score("abcXX", "abc") > PaletteMatcher.Score("aXbXc", "abc") &&
            PaletteMatcher.Score("abcdef", "zz") < 0);
        check("模糊匹配多词必须全部命中",
            PaletteMatcher.ScoreAll("启动 1.21.1 Fabric", ["启动", "fabric"]) > 0 &&
            PaletteMatcher.ScoreAll("启动 1.21.1 Fabric", ["启动", "forge"]) < 0);

        // ── 动效路径（默认测试环境是「关闭动画」）───────────────────────────
        MotionPreferences.Mode = "smooth";
        try
        {
            CtrlK();
            pump(420);
            check("开启动画时面板入场后落到 scale 1 与不透明度 1",
                palette.IsOpen && panel.Opacity == 1 && panel.RenderTransform is null or { Value.IsIdentity: true });
            capture("command-palette-animated", true);
            Press(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            pump(420);
            check("开启动画时退场播完才卸载面板", !palette.IsOpen && !palette.IsVisible);
        }
        finally { MotionPreferences.Mode = "off"; pump(60); }
    }
}
