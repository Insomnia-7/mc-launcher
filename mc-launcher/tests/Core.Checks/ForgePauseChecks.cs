using Launcher.Application.Abstractions;
using Launcher.Application.Operations;
using Launcher.Domain.Install;
using Launcher.Domain.Java;
using Launcher.Infrastructure.Loaders;

internal static class ForgePauseChecks
{
    private const string Game = "1.21.1";
    private const string Forge = "52.1.21";
    private const string Id = Game + "-forge-" + Forge;
    private static string VersionJson(string root) => Path.Combine(root, "versions", Id, Id + ".json");
    private static string Patch(string root) => Path.Combine(root, "patched-client.fixture");
    private static string Mode(string root) => Path.Combine(root, "installer-mode.fixture");
    private static string Ready(string root) => Path.Combine(root, "installer-ready.fixture");

    public static bool IsInstaller(string[] args) =>
        args is ["-jar", _, "--installClient", var root] && File.Exists(Mode(root));

    public static int RunInstaller(string root)
    {
        var mode = File.ReadAllText(Mode(root));
        if (mode is "partial" or "complete")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(VersionJson(root))!);
            File.WriteAllText(VersionJson(root), "{\"id\":\"" + Id + "\"}");
        }
        if (mode == "complete")
        {
            File.WriteAllText(Patch(root), "patch complete");
            return 0;
        }
        if (mode == "directory") Directory.CreateDirectory(Path.GetDirectoryName(VersionJson(root))!);
        File.WriteAllText(Ready(root), "ready");
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 1;
    }

    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fangyu-forge-pause-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var fixture = new Fixture();
        var runner = new ForgeInstallerRunner(fixture, fixture, TimeSpan.FromSeconds(20));
        try
        {
            foreach (var (mode, pause) in new[] { ("download", true), ("early", true), ("directory", true), ("partial", true), ("partial", false) })
            {
                var game = Path.Combine(root, mode + "-" + pause);
                Directory.CreateDirectory(game);
                File.WriteAllText(Mode(game), mode);
                var data = Path.Combine(game, "data");
                var tasks = new PersistentTasks(data)
                {
                    Execute = async (request, _, ct) => await runner.InstallAsync(Game, Forge, request.GameRoot, ct: ct),
                };
                DurableTaskRecord Add() => tasks.Add(new("version", Id, game, null, []));
                var current = Add();
                var running = tasks.RunAsync(current.Id);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                while (!File.Exists(Ready(game)) && !running.IsCompleted) await Task.Delay(20, deadline.Token);
                if (pause) tasks.Pause(current.Id); else tasks.Cancel(current.Id);
                await running.WaitAsync(deadline.Token);
                var saved = new PersistentTasks(data).List().Single();
                check($"{mode}: {(pause ? "暂停" : "取消")}持久化并释放活动槽",
                    saved.State == (pause ? DurableTaskState.Paused : DurableTaskState.Canceled) && tasks.ActiveId is null,
                    saved.Detail);
                check($"{mode}: 未完成的版本 JSON 不会被复用", !File.Exists(VersionJson(game)), null);
                if (!pause)
                {
                    tasks.Cancel(current.Id);
                    check("重复清理保持已取消状态", tasks.List().Single().IsHistory, null);
                    current = Add();
                }
                File.WriteAllText(Mode(game), "complete");
                await tasks.RunAsync(current.Id).WaitAsync(TimeSpan.FromSeconds(12));
                var finished = tasks.List().Single(task => task.Id == current.Id);
                check($"{mode}: {(pause ? "恢复" : "重新安装")}后完整输出并正常完成",
                    finished.State == DurableTaskState.Completed && File.Exists(VersionJson(game)) &&
                    File.Exists(Patch(game)) && File.ReadAllText(Patch(game)) == "patch complete", finished.Detail);
            }
            var normal = Path.Combine(root, "normal");
            Directory.CreateDirectory(normal);
            File.WriteAllText(Mode(normal), "complete");
            check("正常 Forge 安装成功", await runner.InstallAsync(Game, Forge, normal) == Id &&
                File.ReadAllText(Patch(normal)) == "patch complete", null);
            var manifest = File.ReadAllBytes(VersionJson(normal));
            File.WriteAllText(Mode(normal), "partial");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { await runner.InstallAsync(Game, Forge, normal, ct: canceled.Token); }
            catch (OperationCanceledException) { }
            check("已完成的有效 JSON 和补丁保留", manifest.SequenceEqual(File.ReadAllBytes(VersionJson(normal))) &&
                File.ReadAllText(Patch(normal)) == "patch complete", null);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class Fixture : IJavaLocator, IDownloader
    {
        public Task<IReadOnlyList<JavaInstall>> DiscoverAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<JavaInstall>>(
            [new(Environment.ProcessPath!, 21, "21", "fixture", "x64")]);

        public Task<JavaInstall?> ProbeAsync(string javaExePath, CancellationToken ct) => throw new NotSupportedException();

        public async Task<DownloadSummary> DownloadAsync(IReadOnlyList<DownloadEntry> entries, string rootDirectory,
            IProgress<DownloadProgress>? progress, CancellationToken ct)
        {
            var game = Path.GetFullPath(Path.Combine(rootDirectory, "..", ".."));
            if (File.ReadAllText(Mode(game)) == "download")
            {
                File.WriteAllText(Ready(game), "ready");
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            foreach (var entry in entries)
                File.WriteAllText(Path.Combine(rootDirectory, entry.RelativePath), "fixture");
            return new(entries.Count, entries.Count, 0, 0, TimeSpan.Zero);
        }
    }
}
