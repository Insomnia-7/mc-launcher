namespace Launcher.Desktop;

/// <summary>Role-based motion timing, shared by shell, page host and content entrance.</summary>
public static class MotionTokens
{
    public static TimeSpan Hover => TimeSpan.FromMilliseconds(120);
    public static TimeSpan Pressed => TimeSpan.FromMilliseconds(85);
    public static TimeSpan Release => TimeSpan.FromMilliseconds(140);
    public static TimeSpan NavIndicator => TimeSpan.FromMilliseconds(170);
    public static TimeSpan Sidebar => TimeSpan.FromMilliseconds(200);
    public static TimeSpan TextFade => TimeSpan.FromMilliseconds(140);
    public static TimeSpan SidebarTextOut => Hover;
    public static TimeSpan SidebarTextDelay => TimeSpan.FromMilliseconds(80);
    public static TimeSpan PageSwitch => TimeSpan.FromMilliseconds(300);
    public static TimeSpan PageExit => TimeSpan.FromMilliseconds(110);
    public static TimeSpan ContentEntrance => TimeSpan.FromMilliseconds(220);
    public static TimeSpan StaggerStep => TimeSpan.FromMilliseconds(40);
    public static TimeSpan Dialog => TimeSpan.FromMilliseconds(170);
    public static TimeSpan DialogScrim => TimeSpan.FromMilliseconds(180);
    public static TimeSpan DialogExit => TimeSpan.FromMilliseconds(150);
    public static TimeSpan ToastExit => TimeSpan.FromMilliseconds(150);
    public static TimeSpan StartupLogoHold => TimeSpan.FromMilliseconds(650);
    public static TimeSpan StartupLogoExit => TimeSpan.FromMilliseconds(160);
    public static TimeSpan StartupPart => TimeSpan.FromMilliseconds(800);
    public const int StartupStaggerMs = 80;
    public static TimeSpan Tooltip => TimeSpan.FromMilliseconds(140);
    public const int TooltipDelayMs = 450;

    // ── 首页工作台（A+C 浅色版）新增角色 ────────────────────────────────
    // 数值对齐 fangyu-ui-demos/ac-light.html 的 CSS 变量，变量名保留以便对照移植。

    /// <summary>行高亮块滑动：--m-row 220ms。</summary>
    public static TimeSpan RowHighlight => TimeSpan.FromMilliseconds(220);
    /// <summary>行内详情展开：--m-detail 260ms。</summary>
    public static TimeSpan RowDetail => TimeSpan.FromMilliseconds(260);
    /// <summary>批量操作条滑入：--m-batch 220ms。</summary>
    public static TimeSpan BatchBar => TimeSpan.FromMilliseconds(220);
    /// <summary>密度切换（行高 44 ↔ 36）：--m-dens 220ms。</summary>
    public static TimeSpan Density => TimeSpan.FromMilliseconds(220);
    /// <summary>表头排序箭头旋转：--m-sort 220ms。</summary>
    public static TimeSpan SortArrow => TimeSpan.FromMilliseconds(220);
    /// <summary>启动按钮内填充：--dur-launch 900ms（线性）。</summary>
    public static TimeSpan LaunchFill => TimeSpan.FromMilliseconds(900);
    /// <summary>整卡进度条展开：--dur-expand 420ms。</summary>
    public static TimeSpan LaunchBarExpand => TimeSpan.FromMilliseconds(420);
    /// <summary>整卡进度条推进：--dur-bar 1200ms。</summary>
    public static TimeSpan LaunchBarProgress => TimeSpan.FromMilliseconds(1200);
    /// <summary>延迟折线生长：--dur-spark 600ms。</summary>
    public static TimeSpan Sparkline => TimeSpan.FromMilliseconds(600);
    /// <summary>延迟数字滚动：--dur-roll 220ms。</summary>
    public static TimeSpan NumberRoll => TimeSpan.FromMilliseconds(220);
    /// <summary>行入场淡入：--m-fade 160ms。</summary>
    public static TimeSpan RowFade => TimeSpan.FromMilliseconds(160);
    /// <summary>详情页标签指示条滑动：--m-tab 220ms。</summary>
    public static TimeSpan TabIndicator => TimeSpan.FromMilliseconds(220);
    /// <summary>详情页标签面板淡入上移：--dur-base 220ms。</summary>
    public static TimeSpan TabPanel => TimeSpan.FromMilliseconds(220);
    /// <summary>行入场错峰间隔：18ms。</summary>
    public const int RowStaggerMs = 18;

    // ── 全局命令面板（Ctrl K）──────────────────────────────────────────────

    /// <summary>面板入场：scale .96→1 + 上移 8px，--m-pal 220ms。</summary>
    public static TimeSpan Palette => TimeSpan.FromMilliseconds(220);
    /// <summary>遮罩淡入与背景模糊：--m-fade 160ms。</summary>
    public static TimeSpan PaletteScrim => TimeSpan.FromMilliseconds(160);
    /// <summary>面板与遮罩退场：与进场同族、退场永远更短。</summary>
    public static TimeSpan PaletteExit => TimeSpan.FromMilliseconds(150);
    /// <summary>遮罩背后的轻微模糊半径（--blur 6px）。</summary>
    public const double PaletteBlurRadius = 6;
}
