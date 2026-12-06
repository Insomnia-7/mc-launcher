using System.Windows.Input;
using Launcher.App.ViewModels;

namespace Launcher.Desktop.Controls;

/// <summary>
/// 命令面板的一条命令。命令一律接现有 RelayCommand（由 <see cref="PaletteCommands"/> 的显式列表给出），
/// 不做反射扫描——单文件发布会被裁剪，扫出来的命令在发布包里会凭空消失。
/// </summary>
/// <param name="Group">分组标题：实例 / 命令 / 页面。</param>
/// <param name="Name">显示名，也是匹配的主字段。</param>
/// <param name="Hint">右侧灰字提示。</param>
/// <param name="Keywords">额外匹配词（英文别名等）。</param>
/// <param name="Icon">UiIcon 图标名。</param>
/// <param name="Command">从当前 ViewModel 取现成命令。</param>
/// <param name="Parameter">命令参数（实例条目用）。</param>
/// <param name="Prepare">执行前的准备（只用于没有 LibraryEntry 的兜底实例）。</param>
public sealed record PaletteCommand(
    string Group,
    string Name,
    string Hint,
    string Keywords,
    string Icon,
    Func<MainViewModel, ICommand> Command,
    Func<MainViewModel, object?>? Parameter = null,
    Action<MainViewModel>? Prepare = null)
{
    /// <summary>匹配用的整串文本。</summary>
    public string Haystack => $"{Name} {Hint} {Keywords} {Group}";
}

/// <summary>命令面板的显式注册表：静态列表 + 每实例两条动态条目。</summary>
public static class PaletteCommands
{
    public const string GroupInstances = "实例";
    public const string GroupCommands = "命令";
    public const string GroupPages = "页面";

    /// <summary>展示顺序固定为 实例 → 命令 → 页面。</summary>
    public static readonly string[] GroupOrder = [GroupInstances, GroupCommands, GroupPages];

    /// <summary>静态注册表：页面 7 条 + 操作 7 条，全部接现成 RelayCommand，不含任何写盘命令。</summary>
    public static readonly IReadOnlyList<PaletteCommand> Registry =
    [
        // ── 页面 ────────────────────────────────────────────────────────────
        new(GroupPages, "主页", "Ctrl+1", "home 主页 首页", "NavHome", m => m.ShowHomeCommand),
        new(GroupPages, "游戏实例", "Ctrl+2", "instances library 游戏实例 游戏库", "NavVersions", m => m.ShowInstancesCommand),
        new(GroupPages, "联机大厅", "Ctrl+3", "multiplayer 联机 大厅 房间", "NavPeople", m => m.OpenMultiplayerCommand),
        new(GroupPages, "网络与连接", "网络与代理", "network 网络 连接 代理", "NetworkWifi", m => m.OpenNetworkCommand),
        new(GroupPages, "发现资源", "Ctrl+4", "discover resources 发现资源 模组", "ActionFolder", m => m.ShowDownloadsCommand),
        new(GroupPages, "下载进度", "Ctrl+J", "downloads 下载进度 任务", "NavDownload", m => m.OpenTaskCenterCommand),
        new(GroupPages, "设置", "Ctrl+,", "settings 设置 外观 动效", "NavGear", m => m.OpenAppearanceCommand),
        // ── 操作 ────────────────────────────────────────────────────────────
        new(GroupCommands, "新建实例", "向导", "new create 新建实例", "ActionPlus", m => m.CreateInstanceCommand),
        new(GroupCommands, "导入整合包", ".mrpack / .zip", "import modpack 导入整合包", "ActionImport", m => m.ImportModpackCommand),
        new(GroupCommands, "导入文件夹", "本地目录", "import folder 导入文件夹", "ActionFolder", m => m.ImportFolderCommand),
        new(GroupCommands, "打开游戏目录", "当前实例", "folder directory 打开游戏目录", "ActionFolder", m => m.OpenGameDirectoryCommand),
        new(GroupCommands, "查看日志", "latest.log", "log logs 查看日志", "ActionLogs", m => m.OpenLogsCommand),
        new(GroupCommands, "自动检测游戏目录", "扫描本机", "auto detect 自动检测 游戏目录 扫描", "ActionSearch", m => m.AutoDetectGameRootCommand),
        new(GroupCommands, "打开任务中心", "任务队列", "task center 打开任务中心 队列", "NavBell", m => m.OpenTaskCenterCommand),
    ];

    /// <summary>当前模型可见的全部命令：静态注册表 + 每个实例的「启动 / 查看详情」。</summary>
    public static IReadOnlyList<PaletteCommand> Build(MainViewModel model) =>
        Registry.Concat(InstanceCommands(model)).ToArray();

    private static IEnumerable<PaletteCommand> InstanceCommands(MainViewModel model)
    {
        // 首页条目与游戏库条目是同一批 LibraryEntry；两者都空时退回 Instances 原始卡片。
        var entries = model.HomeEntries.Count > 0 ? model.HomeEntries.ToArray() : model.LibraryEntries.ToArray();
        if (entries.Length > 0)
        {
            foreach (var entry in entries)
            {
                var target = entry;
                var hint = target.VersionBadgeText + " · " + target.LoaderBadgeText;
                yield return new(GroupInstances, "启动 " + target.Name, hint,
                    "launch run start 启动 实例 " + target.Name, "ActionPlay",
                    m => m.QuickLaunchEntryCommand, _ => target);
                yield return new(GroupInstances, "查看详情 " + target.Name, hint,
                    "detail 详情 概览 实例 " + target.Name, "NavVersions",
                    m => m.OpenGameCommand, _ => target);
            }
            yield break;
        }

        foreach (var instance in model.Instances)
        {
            var target = instance;
            var hint = target.BaseVersion + (target.LoaderName is { Length: > 0 } loader ? " · " + loader : string.Empty);
            yield return new(GroupInstances, "启动 " + target.DisplayName, hint,
                "launch run start 启动 实例 " + target.DisplayName, "ActionPlay",
                m => m.LaunchCommand, _ => null, m => m.SelectedInstance = target);
            yield return new(GroupInstances, "查看详情 " + target.DisplayName, hint,
                "detail 详情 概览 实例 " + target.DisplayName, "NavVersions",
                m => m.OpenGameCommand, _ => null, m => m.SelectedInstance = target);
        }
    }
}
