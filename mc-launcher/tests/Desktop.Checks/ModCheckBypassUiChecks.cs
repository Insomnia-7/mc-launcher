using System.IO.Compression;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Launcher.App;
using Launcher.App.ViewModels;
using Launcher.Application.Diagnostics;
using Microsoft.Extensions.Logging;

/// <summary>
/// 启动前模组检查的「仍然启动（跳过启动前检查）」逃生口：
/// 默认仍拦截、必须有 IsError 才出现、点了只跳过模组结论、安全预检与崩溃诊断照常。
/// </summary>
internal static class ModCheckBypassUiChecks
{
    public static void Run(MainViewModel model, Window window, Action<int> pump, Action<string, bool> check, string root, TestLauncher launch, CapturingLogger<MainViewModel> logger)
    {
        void Wait(Task task) { while (!task.IsCompleted) pump(10); task.GetAwaiter().GetResult(); pump(120); }
        void Until(Func<bool> condition, int milliseconds = 3000)
        {
            var deadline = Environment.TickCount64 + milliseconds;
            while (!condition() && Environment.TickCount64 < deadline) pump(20);
        }

        var instance = model.Instances.First(i => i.VersionId == "1.21");
        var mods = Path.Combine(model.GameRoot, "instances", instance.InstanceId, ".minecraft", "mods");
        Directory.CreateDirectory(mods);
        WriteMod(Path.Combine(mods, "alpha.jar"), "dupmod");
        WriteMod(Path.Combine(mods, "beta.jar"), "dupmod");
        WriteMod(Path.Combine(mods, "gamma.jar"), "gamma", ("missinglib", "*"));
        model.SelectedInstance = model.Instances.First(i => i.VersionId == "1.21");
        pump(120);

        check("没有拦截时逃生口不出现", !model.ShowsModCheckBypass && !model.ForceLaunchSkippingModCheckCommand.CanExecute(null));

        var starts = launch.Starts;
        Wait(model.LaunchCommand.ExecuteAsync(null));
        check("有 IsError 时默认启动被拦", launch.Starts == starts && !model.IsSelectedGameStarting && model.StatusText.Contains("已拦住"));
        check("拦截后列出问题并打开日志与诊断页", model.InspectionIssues.Any(i => i.IsError) && model.IsDetailOpen && model.DetailTab == 4);
        var blockingCount = model.InspectionIssues.Count(issue => issue.IsError);
        check("逃生口这时才出现且可点", model.ShowsModCheckBypass && model.ForceLaunchSkippingModCheckCommand.CanExecute(null));
        check("逃生口文案写明问题数量与后果", blockingCount == 2 && model.ModCheckBypassConsequence.Contains("2 个问题") && model.ModCheckBypassConsequence.Contains("崩溃"));
        check("逃生口声明只跳过模组结论", model.ModCheckBypassScope.Contains("单实例") && model.ModCheckBypassScope.Contains("Java") && model.ModCheckBypassScope.Contains("目录可写") && model.ModCheckBypassScope.Contains("崩溃诊断"));
        var escape = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "ForceLaunchSkippingModCheckButton");
        check("逃生口是普通按钮，不是主按钮或默认按钮",
            escape is { IsEffectivelyVisible: true, IsDefault: false } candidate && !candidate.Classes.Contains("primary") && candidate.Command == model.ForceLaunchSkippingModCheckCommand);

        logger.Messages.Clear();
        starts = launch.Starts;
        Wait(model.ForceLaunchSkippingModCheckCommand.ExecuteAsync(null));
        check("点逃生口后启动流程继续到进程启动", launch.Starts == starts + 1 && launch.Plan is not null);
        Until(() => !model.IsSelectedGameStarting);
        check("跳过之后拦截状态清空、逃生口消失", !model.ShowsModCheckBypass && !model.ForceLaunchSkippingModCheckCommand.CanExecute(null));
        check("跳过时写一条带数量与类别的日志", logger.Messages.Any(message => message.Contains("2 条问题") && message.Contains("重复模组：dupmod") && message.Contains("缺少前置：missinglib")));

        File.Delete(Path.Combine(mods, "beta.jar"));
        File.Delete(Path.Combine(mods, "gamma.jar"));
        Wait(model.InspectInstanceCommand.ExecuteAsync(null));
        check("没有 IsError 时逃生口完全不出现", model.InspectionIssues.All(issue => !issue.IsError) && !model.ShowsModCheckBypass && !model.ForceLaunchSkippingModCheckCommand.CanExecute(null));
        starts = launch.Starts;
        Wait(model.LaunchCommand.ExecuteAsync(null));
        Until(() => !model.IsSelectedGameStarting);
        check("没有 IsError 时正常启动，不经过逃生口", launch.Starts == starts + 1);

        WriteMod(Path.Combine(mods, "beta.jar"), "dupmod");
        pump(200);
        var beforeBlocked = launch.Starts;
        Wait(model.LaunchCommand.ExecuteAsync(null));
        check("改回冲突后再次被拦、逃生口重新出现", model.ShowsModCheckBypass && launch.Starts == beforeBlocked);

        // 安全预检（版本文件）置为失败后，点逃生口也必须被拦住，并照常记录崩溃诊断。
        var versionJson = Path.Combine(model.GameRoot, "versions", "1.21", "1.21.json");
        var versionJsonBackup = File.ReadAllText(versionJson);
        File.Delete(versionJson);
        starts = launch.Starts;
        Wait(model.ForceLaunchSkippingModCheckCommand.ExecuteAsync(null));
        pump(400);
        check("点逃生口也绕不过版本文件与预检", launch.Starts == starts && model.StatusText.Contains("找不到版本文件"));
        check("被安全预检拦住时崩溃诊断照常落盘", CrashDiagnostic.Read(AppPaths.DataDirectory)?.Kind == CrashDiagnosticKind.GamePreflight);
        File.WriteAllText(versionJson, versionJsonBackup);
    }

    /// <summary>写一个只有 fabric.mod.json 的最小 mod jar：同 id 的两份完整文件会被检查器判成 IsError。</summary>
    private static void WriteMod(string path, string id, params (string Id, string Constraint)[] depends)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var stream = archive.CreateEntry("fabric.mod.json").Open();
        if (depends.Length == 0)
        {
            JsonSerializer.Serialize(stream, new { schemaVersion = 1, id, version = "1.0.0" });
            return;
        }
        JsonSerializer.Serialize(stream, new
        {
            schemaVersion = 1,
            id,
            version = "1.0.0",
            depends = depends.ToDictionary(dependency => dependency.Id, dependency => dependency.Constraint),
        });
    }
}

/// <summary>捕获 ILogger&lt;T&gt; 输出，用来断言「跳过时写了一条带数量与类别的日志」。</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Messages.Add(formatter(state, exception));
}
