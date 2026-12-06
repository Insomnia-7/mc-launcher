using System.IO.Compression;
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
    private const string NeoForge = "21.1.22";
    private const string NeoId = "neoforge-" + NeoForge;
    private static string VersionId(string root) => Path.GetFileName(root).StartsWith("neo-", StringComparison.Ordinal) ? NeoId : Id;
    private static string VersionJson(string root) => Path.Combine(root, "versions", VersionId(root), VersionId(root) + ".json");
    private static string Patch(string root) => Path.Combine(root, "patched-client.fixture");
    private static string Mode(string root) => Path.Combine(root, "installer-mode.fixture");
    private static string Ready(string root) => Path.Combine(root, "installer-ready.fixture");

    /// <summary>
    /// 是不是本夹具在充当 java installer。参数后面可能还跟 <c>--mirror &lt;url&gt;</c>（加载器镜像），
    /// 所以按 <c>--installClient</c> 的位置取目标目录，不要用固定长度的参数模式。
    /// </summary>
    public static bool IsInstaller(string[] args)
    {
        var index = Array.IndexOf(args, "--installClient");
        return index >= 0 && index + 1 < args.Length && File.Exists(Mode(args[index + 1]));
    }

    public static int RunInstaller(string root)
    {
        var mode = File.ReadAllText(Mode(root));
        if (mode == "prefetch" && !File.Exists(Path.Combine(root, "libraries", "test", "dependency.jar")))
            return 2;
        if (mode is "prefetch" or "prefetch-fail") mode = "complete";
        if (mode is "partial" or "complete" or "nonzero")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(VersionJson(root))!);
            File.WriteAllText(VersionJson(root), "{\"id\":\"" + VersionId(root) + "\"}");
        }
        if (mode == "bad-json")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(VersionJson(root))!);
            File.WriteAllText(VersionJson(root), "{");
            return 0;
        }
        // 「installer 说自己成功，但什么都没写」：拿来验「盘上原有的文件不是本次的，不能删」
        if (mode == "silent") return 0;
        if (mode == "nonzero") return 1;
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

            var prefetch = Path.Combine(root, "prefetch");
            Directory.CreateDirectory(prefetch);
            File.WriteAllText(Mode(prefetch), "prefetch");
            // 真实事故现场：盘上躺着一个长度不对的旧依赖（accesstransformers 70982 B ≠ 77756 B），
            // 预下载必须把它盖掉，而不是「文件在就跳过」。
            var cachedDependency = Path.Combine(prefetch, "libraries", "test", "dependency.jar");
            Directory.CreateDirectory(Path.GetDirectoryName(cachedDependency)!);
            File.WriteAllText(cachedDependency, "bad");
            check("Forge 安装进程启动前已下载带校验值的依赖",
                await runner.InstallAsync(Game, Forge, prefetch) == Id && File.Exists(Patch(prefetch)), null);
            check("盘上的坏依赖会被预下载覆盖",
                File.Exists(cachedDependency) && File.ReadAllText(cachedDependency) == "fixture",
                File.Exists(cachedDependency) ? new FileInfo(cachedDependency).Length + " B" : "文件不存在");

            // 预下载失败只是优化没生效，installer 自己还能下 —— 不能把整个导入判死。
            var prefetchFail = Path.Combine(root, "prefetch-fail");
            Directory.CreateDirectory(prefetchFail);
            File.WriteAllText(Mode(prefetchFail), "prefetch-fail");
            check("预下载失败不阻断安装，交给安装器自己下",
                await runner.InstallAsync(Game, Forge, prefetchFail) == Id
                && File.Exists(VersionJson(prefetchFail))
                && !File.Exists(Path.Combine(prefetchFail, "libraries", "test", "dependency.jar")), null);

            foreach (var isNeo in new[] { false, true })
            {
                var prefix = isNeo ? "neo-" : "forge-";
                var forge = new ForgeInstallerRunner(fixture, fixture, TimeSpan.FromSeconds(4));
                var neo = new NeoForgeInstallerRunner(fixture, fixture, TimeSpan.FromSeconds(4));
                Task<string> Install(string game, CancellationToken ct = default) =>
                    isNeo ? neo.InstallAsync(Game, NeoForge, game, ct: ct) : forge.InstallAsync(Game, Forge, game, ct: ct);
                var damaged = Path.Combine(root, prefix + "invalid");
                Directory.CreateDirectory(Path.GetDirectoryName(VersionJson(damaged))!);
                File.WriteAllText(VersionJson(damaged), """{"id":"another-version"}""");
                File.WriteAllText(Mode(damaged), "bad-json");
                string? invalidOutput = null;
                try { await Install(damaged); }
                catch (InvalidDataException ex) { invalidOutput = ex.Message; }
                check(prefix + " 无效缓存不能冒充已安装，损坏的新产物给出重试操作",
                    invalidOutput?.Contains("重试") == true && !File.Exists(VersionJson(damaged)), invalidOutput);
                File.WriteAllText(Mode(damaged), "complete");
                check(prefix + " 重试生成有效版本文件", await Install(damaged) == VersionId(damaged) && File.Exists(Patch(damaged)), null);

                // 盘上原有的、本次安装没动过的坏文件：报错让人重试，但别替用户删掉（可能是别的版本 id 的残骸）。
                var foreign = Path.Combine(root, prefix + "foreign");
                var foreignJson = VersionJson(foreign);
                Directory.CreateDirectory(Path.GetDirectoryName(foreignJson)!);
                File.WriteAllText(foreignJson, """{"id":"another-version"}""");
                var foreignBytes = File.ReadAllBytes(foreignJson);
                File.WriteAllText(Mode(foreign), "silent");
                string? foreignOutput = null;
                try { await Install(foreign); }
                catch (InvalidDataException ex) { foreignOutput = ex.Message; }
                check(prefix + " 没被本次安装动过的旧文件不删，只报错重试",
                    foreignOutput?.Contains("重试") == true && File.Exists(foreignJson) &&
                    File.ReadAllBytes(foreignJson).SequenceEqual(foreignBytes), foreignOutput);
                File.WriteAllText(Mode(foreign), "complete");
                check(prefix + " 保留旧文件后重试仍能装好",
                    await Install(foreign) == VersionId(foreign) && File.Exists(Patch(foreign)), null);

                // 已装好的版本文件正被别的句柄占着（杀软扫描 / 启动器自己在读）：不能判坏、不能重装、不能删。
                var busy = Path.Combine(root, prefix + "busy");
                Directory.CreateDirectory(Path.GetDirectoryName(VersionJson(busy))!);
                File.WriteAllText(VersionJson(busy), "{\"id\":\"" + VersionId(busy) + "\"}");
                File.WriteAllText(Mode(busy), "silent");
                string? busyId = null;
                Exception? busyFailure = null;
                using (new FileStream(VersionJson(busy), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    try { busyId = await Install(busy); }
                    catch (Exception ex) { busyFailure = ex; }
                }
                check(prefix + " 版本文件被占用时按已安装处理，不重装也不删",
                    busyFailure is null && busyId == VersionId(busy) && File.Exists(VersionJson(busy)),
                    busyFailure is null ? busyId : busyFailure.GetType().Name + ": " + busyFailure.Message);

                if (isNeo)
                {
                    // NeoForge 1.20.1 的 47.x 是旧布局：maven 落在 net.neoforged:forge，版本 id 与 Forge 同形
                    // <mc>-forge-<ver>（见 ClassPathBuilder 里 NeoForge 1.20.1 的等价布局）。
                    // 必须在下载 7 MB installer 之前就认出「已经装过」。
                    var legacy = Path.Combine(root, "neo-legacy");
                    var legacyId = "1.20.1-forge-47.1.6";
                    var legacyJson = Path.Combine(legacy, "versions", legacyId, legacyId + ".json");
                    Directory.CreateDirectory(Path.GetDirectoryName(legacyJson)!);
                    File.WriteAllText(legacyJson, "{\"id\":\"" + legacyId + "\"}");
                    File.WriteAllText(Mode(legacy), "silent");
                    string? legacyFound = null;
                    Exception? legacyFailure = null;
                    try { legacyFound = await neo.InstallAsync("1.20.1", "47.1.6", legacy); }
                    catch (Exception ex) { legacyFailure = ex; }
                    check("NeoForge 1.20.1 旧布局 <mc>-forge-<ver> 已装即返回，不再下 installer",
                        legacyFailure is null && legacyFound == legacyId &&
                        !Directory.Exists(Path.Combine(legacy, ".cache")) && !File.Exists(Patch(legacy)),
                        legacyFailure is null ? legacyFound : legacyFailure.GetType().Name + ": " + legacyFailure.Message);
                }
                foreach (var mode in new[] { "early", "partial", "nonzero" })
                {
                    var game = Path.Combine(root, prefix + mode);
                    Directory.CreateDirectory(game);
                    File.WriteAllText(Mode(game), mode);
                    var cache = Path.Combine(game, ".cache", isNeo ? "neoforge-official" : "forge-official");
                    Directory.CreateDirectory(cache);
                    var jarName = isNeo ? $"neoforge-{NeoForge}-installer.jar" : $"forge-{Game}-{Forge}-installer.jar";
                    File.WriteAllText(Path.Combine(cache, jarName), "damaged fixture");
                    using var stop = new CancellationTokenSource();
                    var execution = Install(game, stop.Token);
                    if (mode == "early")
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        while (!File.Exists(Ready(game)) && !execution.IsCompleted)
                            await Task.Delay(20, deadline.Token);
                        stop.Cancel();
                    }

                    Exception? failure = null;
                    try { await execution; }
                    catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or InvalidOperationException)
                    { failure = ex; }
                    check(prefix + mode + " 保留正确失败语义，且不登记半成品",
                        !File.Exists(VersionJson(game)) && (mode switch
                        {
                            "early" => failure is OperationCanceledException,
                            "partial" => failure is TimeoutException,
                            _ => failure is InvalidOperationException
                        }), failure?.Message);
                    File.WriteAllText(Mode(game), "complete");
                    check(prefix + mode + " 重试执行安装并恢复完整产物", await Install(game) == VersionId(game) &&
                        File.Exists(VersionJson(game)) && File.Exists(Patch(game)), null);
                }
            }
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
            var game = File.Exists(Mode(rootDirectory)) ? rootDirectory : Path.GetFullPath(Path.Combine(rootDirectory, "..", ".."));
            if (File.ReadAllText(Mode(game)) == "download")
            {
                File.WriteAllText(Ready(game), "ready");
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            foreach (var entry in entries)
            {
                if (entry.RelativePath.EndsWith("-installer.jar", StringComparison.Ordinal))
                {
                    using var archive = ZipFile.Open(Path.Combine(rootDirectory, entry.RelativePath), ZipArchiveMode.Create);
                    using (var manifest = new StreamWriter(archive.CreateEntry("META-INF/MANIFEST.MF").Open()))
                        manifest.WriteLine("Manifest-Version: 1.0");
                    using var profile = new StreamWriter(archive.CreateEntry("install_profile.json").Open());
                    profile.Write(Path.GetFileName(game) is "prefetch" or "prefetch-fail"
                        ? """{"libraries":[{"downloads":{"artifact":{"path":"test/dependency.jar","url":"https://maven.minecraftforge.net/test/dependency.jar","sha1":"0000000000000000000000000000000000000000","size":7}}}]}"""
                        : "{\"version\":\"" + VersionId(game) + "\"}");
                }
                else
                {
                    if (entry.Sha1 != new string('0', 40) || entry.Size != 7)
                        throw new InvalidOperationException("fixture 下载未收到依赖校验值");
                    if (Path.GetFileName(game) == "prefetch-fail")
                        throw new IOException("fixture 预下载失败");
                    var target = Path.Combine(rootDirectory, entry.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllText(target, "fixture");
                }
            }
            return new(entries.Count, entries.Count, 0, 0, TimeSpan.Zero);
        }
    }
}
