using Launcher.Application.Abstractions;
using Launcher.Domain.Java;
using Launcher.Domain.Launch;
using Launcher.Domain.Versions;
using Launcher.Infrastructure.Processes;

namespace Launcher.CoreChecks;

internal static class JavaArgFileChecks
{
    private const string FakeToken = "FY01_SYNTHETIC_TOKEN";

    // Compile TestFixtures/ArgFileFixture.java with javac --release 8, then pass java, java8 and the class directory.
    public static async Task RunAsync(string[] args, Action<string, bool, string?> check)
    {
        var java = args[1];
        var java8 = args[2];
        var classes = Path.GetFullPath(args[3]);
        var root = Path.Combine(Path.GetTempPath(), "fy01-中文 路径-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var game = Path.Combine(root, "中文 游戏");
            Directory.CreateDirectory(game);
            var chineseClasses = Path.Combine(game, "classes");
            Directory.CreateDirectory(chineseClasses);
            File.Copy(Path.Combine(classes, "ArgFileFixture.class"), Path.Combine(chineseClasses, "ArgFileFixture.class"));

            var marker = "$" + "{auth_access_token}";
            LaunchPlan Plan(string executable, bool longCommand, string cwd, string classDir)
            {
                var version = new VersionJson
                {
                    Id = "fy01", MainClass = "ArgFileFixture",
                    Arguments = new()
                    {
                        Jvm = ["-Dfixture.token=" + marker, "-Dfixture.value=one two", "-cp", "$" + "{classpath}"],
                        Game = ["--accessToken", marker, "two words", "@literal", cwd],
                    },
                };
                var paths = new List<string> { classDir };
                if (longCommand)
                    paths.AddRange(Enumerable.Range(0, 900).Select(i => Path.Combine(cwd, "long-library-directory", $"fixture-{i}.jar")));
                var context = new LaunchContext("Fixture", "abcd", FakeToken, "msa", "fixture", "1", cwd, cwd, cwd,
                    Path.Combine(cwd, "client.jar"), 256, null, null, 0, 0, false);
                return LaunchPlanBuilder.Build(version, PlatformContext.Current, context, executable, new(paths, [], 0));
            }
            string[] ArgFiles() => Directory.GetFiles(root, "*.args.txt");
            async Task<string> ReadUntilReadyAsync(string log, IGameProcess process)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    string content = "";
                    while (!timeout.IsCancellationRequested)
                    {
                        if (File.Exists(log))
                        {
                            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var reader = new StreamReader(stream);
                            content = await reader.ReadToEndAsync(timeout.Token);
                            if (content.Contains("FIXTURE_READY", StringComparison.Ordinal) || process.HasExited)
                                return content;
                        }
                        await Task.Delay(40, timeout.Token);
                    }
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
                return "";
            }

            var launcher = new WinProcessLauncher();
            var longPlan = Plan(java, true, game, chineseClasses);
            var log = Path.Combine(root, "long.log");
            using (var process = launcher.Start(longPlan, log))
            {
                try
                {
                    var files = ArgFiles();
                    check("超长 classpath 使用一个参数文件", files.Length == 1, null);
                    check("参数文件不含 JVM 或游戏假令牌", files.Length == 1 &&
                        !System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(files[0])).Contains(FakeToken, StringComparison.Ordinal), null);
                    var output = await ReadUntilReadyAsync(log, process);
                    var ready = output.Contains("FIXTURE_READY", StringComparison.Ordinal);
                    check("中文 classpath 正常加载，主类收到完整 JVM 和游戏参数", ready, ready ? null : output);

                    var otherGame = Path.Combine(root, "parallel");
                    var otherPlan = Plan(java, true, otherGame, classes);
                    using var other = launcher.Start(otherPlan, log);
                    try
                    {
                        var both = ArgFiles();
                        check("相同日志路径的并行启动各自拥有参数文件", both.Length == 2, null);
                        File.WriteAllText(Path.Combine(game, "done"), "");
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await process.WaitForExitAsync(timeout.Token);
                        check("首个退出不会删除另一个进程的参数文件",
                            both.Length == 2 && ArgFiles().SequenceEqual(both.Except(files)), null);
                    }
                    finally
                    {
                        File.WriteAllText(Path.Combine(otherGame, "done"), "");
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        try { check("第二个进程正常退出", await other.WaitForExitAsync(timeout.Token) == 0, null); }
                        catch (OperationCanceledException) { other.Kill(); throw; }
                    }
                }
                finally
                {
                    File.WriteAllText(Path.Combine(game, "done"), "");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try { check("正常退出后参数文件清理", await process.WaitForExitAsync(timeout.Token) == 0 && ArgFiles().Length == 0, null); }
                    catch (OperationCanceledException) { process.Kill(); throw; }
                }
            }

            var failedPlan = longPlan with { JavaPath = Path.Combine(root, "missing-java.exe") };
            File.WriteAllText(Path.Combine(root, "unrelated.args.txt"), "keep");
            try
            {
                using var unexpected = new WinProcessLauncher(new ModernJavaLocator()).Start(failedPlan, Path.Combine(root, "failed.log"));
                check("进程创建失败并且清理自己的参数文件", false, "进程意外启动");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                check("进程创建失败并且保留其他启动文件", ArgFiles().Select(Path.GetFileName).SequenceEqual(["unrelated.args.txt"]), null);
            }

            foreach (var executable in new[] { java, java8 })
            {
                if (executable == "-") continue;
                var directPlan = Plan(executable, false, root, classes);
                File.WriteAllText(Path.Combine(root, "done"), "");
                using var process = launcher.Start(directPlan, Path.Combine(root, "short.log"));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { check("短命令及完整参数 " + executable, await process.WaitForExitAsync(timeout.Token) == 0 && ArgFiles().Length == 1, null); }
                catch (OperationCanceledException) { process.Kill(); throw; }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ModernJavaLocator : IJavaLocator
    {
        public Task<IReadOnlyList<JavaInstall>> DiscoverAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JavaInstall>>([]);
        public Task<JavaInstall?> ProbeAsync(string javaExePath, CancellationToken ct = default) =>
            Task.FromResult<JavaInstall?>(null);
    }
}
