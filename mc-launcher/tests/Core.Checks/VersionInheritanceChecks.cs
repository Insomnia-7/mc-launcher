using System.Security.Cryptography;
using System.Text;
using Launcher.Application.Abstractions;
using Launcher.Application.Experience;
using Launcher.Application.Install;
using Launcher.Application.Launch;
using Launcher.Application.Versions;
using Launcher.Domain.Install;
using Launcher.Domain.Launch;
using Launcher.Domain.Versions;

internal static class VersionInheritanceChecks
{
    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fangyu-fy04-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fixture = new Fixture();
            var loader = new VersionLoader(fixture);
            var installer = new GameInstaller(fixture, fixture);
            var platform = PlatformContext.Current;
            var natives = new Library { Name = "example:native:1", Natives = new() { ["windows"] = "win-${arch}" },
                Downloads = new() { Classifiers = new() { ["win-64"] = new() { Path = "fixture/win64.jar", Url = "https://fixture.invalid/native" } } } };
            var legacy = new VersionJson { Id = "legacy", Libraries = [natives] };
            var win = new PlatformContext("windows","x86_64","10");
            check("旧版原生库按平台位数安装并从相同路径启动",
                InstallPlanner.Build(legacy,win).Entries.Single().RelativePath == Path.Combine("libraries","fixture","win64.jar") &&
                ClassPathBuilder.Build(legacy,win,"libraries","client.jar").NativeJars.Single() == Path.Combine("libraries","fixture","win64.jar") &&
                natives.NativeClassifier(win with { Arch = "x86" }) == "win-32", null);
            var libraries = Path.Combine(root, "libraries");
            const string vanilla = "1.20.1";
            const string fabric = "fabric-loader-0.16.0-1.20.1";
            const string forge = "1.20.1-forge-47.4.18";
            const string custom = "custom";
            var baseJar = Encoding.UTF8.GetBytes("base-client");
            var foreignJar = Encoding.UTF8.GetBytes("child-bytes");
            var customJar = Encoding.UTF8.GetBytes("explicit-client");
            const string baseUrl = "https://fixture.invalid/base.jar";
            const string foreignUrl = "https://fixture.invalid/child.jar";
            const string customUrl = "https://fixture.invalid/explicit.jar";

            VersionDownloads Downloads(string url, byte[] bytes)
            {
                fixture.Payloads[url] = bytes;
                return new() { Client = new() { Url = url, Size = bytes.Length, Sha1 = Convert.ToHexStringLower(SHA1.HashData(bytes)) } };
            }
            string Jar(string id) => Path.Combine(root, "versions", id, id + ".jar");
            void Write(string path, byte[] bytes)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, bytes);
            }
            void Store(VersionJson version)
            {
                fixture.Versions[version.Id] = version;
                ExperienceFiles.Write(Path.ChangeExtension(Jar(version.Id), ".json"), version);
            }
            LaunchContext Context(VersionJson version) => new(
                "fixture", "abcd", null, "legacy", "fixture", "1", root, Path.Combine(root, "assets"), libraries,
                Path.Combine(root, version.ClientJarRelativePath), 512, null, null, 0, 0, false);
            async Task<bool> PlanContainsAsync(VersionJson version, string expected)
            {
                var prep = await LaunchPreparer.PrepareAsync(version, platform, Context(version), root);
                var plan = LaunchPlanBuilder.Build(version, platform, prep.Context, "fixture-java", prep.ClassPath);
                return prep.ClassPath!.Entries.SequenceEqual([expected]) &&
                    plan.JvmArguments.SkipWhile(argument => argument != "-cp").Skip(1).FirstOrDefault() == expected;
            }
            async Task<bool> RejectAsync<T>(Func<Task> action) where T : Exception
            {
                try { await action(); return false; }
                catch (T) { return true; }
            }

            var inheritedDownloads = Downloads(baseUrl, baseJar);
            var childDownloads = Downloads(foreignUrl, foreignJar);
            Store(new VersionJson { Id = vanilla, MainClass = "net.minecraft.client.main.Main", Downloads = inheritedDownloads,
                JavaVersion = new() { MajorVersion = 17 }, Arguments = new() { Game = ["base"] } });
            Store(new VersionJson { Id = fabric, InheritsFrom = vanilla, MainClass = "net.fabricmc.loader.impl.launch.knot.KnotClient",
                Arguments = new() { Game = ["fabric"] } });
            Store(new VersionJson { Id = forge, InheritsFrom = vanilla, MainClass = "cpw.mods.bootstraplauncher.BootstrapLauncher" });
            Store(new VersionJson { Id = custom, InheritsFrom = fabric, Downloads = childDownloads, Arguments = new() { Game = ["custom"] } });
            Write(Jar(vanilla), baseJar);
            // A correctly sized but unrelated JAR makes a mistaken repair target destructive.
            Write(Jar(fabric), foreignJar);
            Write(Jar(custom), foreignJar);

            var a = await loader.LoadAsync(root, vanilla);
            check("原版使用自己的客户端", a.Id == vanilla && a.LauncherParentId is null &&
                await PlanContainsAsync(a, Jar(vanilla)) && (await installer.InspectAsync(a, root)).Files.Count == 0, null);

            var b = await loader.LoadAsync(root, fabric);
            check("单层 Fabric 继承使用原版客户端", b.LauncherParentId == vanilla && await PlanContainsAsync(b, Jar(vanilla)) &&
                (await installer.InspectAsync(b, root)).Files.Count == 0, null);

            var f = await loader.LoadAsync(root, forge);
            check("单层 Forge 继承保留原版客户端回退", f.LauncherParentId == vanilla && await PlanContainsAsync(f, Jar(vanilla)) &&
                (await installer.InspectAsync(f, root)).Files.Count == 0, null);

            var patched = Path.Combine(libraries, "net", "minecraftforge", "forge", "1.20.1-47.4.18", "forge-1.20.1-47.4.18-client.jar");
            Write(patched, foreignJar);
            check("Forge 已生成的补丁 JAR 仍优先启动", await PlanContainsAsync(f, patched), null);

            var c = await loader.LoadAsync(root, custom);
            check("三级继承保留有效主类、Java 版本和参数顺序", c.Id == custom && c.InheritsFrom is null &&
                c.MainClass == b.MainClass && c.JavaVersion?.MajorVersion == 17 &&
                c.Arguments!.Game.Select(argument => argument.Value).SequenceEqual(["base", "fabric", "custom"]), null);
            check("子级没有显式覆盖时沿用原版 JAR 与下载元数据", c.LauncherParentId == vanilla &&
                c.Downloads?.Client?.Url == baseUrl, null);
            check("三级继承的实际启动参数指向原版文件", await PlanContainsAsync(c, Jar(vanilla)), null);
            check("有效原版 JAR 不会触发覆盖父加载器或子级文件",
                (await installer.InspectAsync(c, root)).Files.Count == 0, null);

            File.Delete(Jar(vanilla));
            var preflight = await LaunchPreflight.CheckAsync(c, platform, Context(c));
            var repair = await installer.InspectAsync(c, root);
            check("缺失 JAR 时启动预检与修复计划指向同一个源文件", preflight.Gaps.Any(gap =>
                gap.Kind == PreflightGapKind.ClassPathJar && gap.Path == Jar(vanilla)) &&
                repair.Files.Count == 1 && repair.Files[0].Entry.Kind == DownloadKind.Client &&
                Path.GetFullPath(repair.Files[0].Path, root) == Jar(vanilla) && repair.Files[0].Entry.Url == baseUrl, null);
            var forgeRepair = await installer.InspectAsync(f, root);
            check("Forge 修复基础输入时不会把它当成生成的补丁 JAR",
                forgeRepair.Files.Count == 1 && Path.GetFullPath(forgeRepair.Files[0].Path, root) == Jar(vanilla), null);

            // Inspect before exercising RepairAsync, since this test intentionally checks that it never overwrites the other JARs.
            if (repair.Files.Count == 1 && Path.GetFullPath(repair.Files[0].Path, root) == Jar(vanilla))
            {
                await installer.RepairAsync(c, root);
                check("定向修复仅写入正确的原版客户端并保留其他已有 JAR",
                    fixture.Written.SequenceEqual([Jar(vanilla)]) && File.ReadAllBytes(Jar(vanilla)).SequenceEqual(baseJar) &&
                    new[] { Jar(fabric), Jar(custom), patched }.All(file => File.ReadAllBytes(file).SequenceEqual(foreignJar)), null);
            }
            else check("定向修复仅写入正确的原版客户端并保留其他已有 JAR", false, "错误修复目标");

            Store(new VersionJson { Id = "explicit", InheritsFrom = fabric, LauncherParentId = "explicit", Downloads = Downloads(customUrl, customJar) });
            var explicitVersion = await loader.LoadAsync(root, "explicit");
            var explicitRepair = await installer.InspectAsync(explicitVersion, root);
            check("显式自有来源同时使用自己的路径与下载描述", await PlanContainsAsync(explicitVersion, Jar("explicit")) &&
                explicitRepair.Files.SingleOrDefault()?.Entry is { Url: customUrl } explicitEntry &&
                Path.GetFullPath(explicitEntry.RelativePath, root) == Jar("explicit"), null);

            Store(new VersionJson { Id = "alias", InheritsFrom = fabric, LauncherParentId = "local-override" });
            var alias = await loader.LoadAsync(root, "alias");
            check("显式本地来源没有下载描述时不拿原版内容覆盖它", await PlanContainsAsync(alias, Jar("local-override")) &&
                (await installer.InspectAsync(alias, root)).Files.Count == 0, null);

            Write(Jar(vanilla), baseJar);
            Store(new VersionJson { Id = "same-source", InheritsFrom = fabric, LauncherParentId = vanilla, Downloads = childDownloads });
            var sameSource = await loader.LoadAsync(root, "same-source");
            check("再次指向原版时仍以原版的校验信息为准", sameSource.Downloads?.Client?.Url == baseUrl &&
                (await installer.InspectAsync(sameSource, root)).Files.Count == 0, null);

            Store(new VersionJson { Id = "explicit-child", InheritsFrom = "explicit" });
            var explicitChild = await loader.LoadAsync(root, "explicit-child");
            check("下一级继续继承显式选定的 JAR 和下载描述", explicitChild.LauncherParentId == "explicit" &&
                explicitChild.Downloads?.Client?.Url == customUrl && await PlanContainsAsync(explicitChild, Jar("explicit")), null);
            if (OperatingSystem.IsWindows())
            {
                Store(new VersionJson { Id = "case-only", InheritsFrom = "explicit", LauncherParentId = "EXPLICIT", Downloads = childDownloads });
                var caseOnly = await loader.LoadAsync(root, "case-only");
                check("Windows 路径仅大小写不同仍用同一存档的校验信息", caseOnly.Downloads?.Client?.Url == customUrl &&
                    string.Equals(Context(caseOnly).ClientJarPath, Jar("explicit"), StringComparison.OrdinalIgnoreCase), null);
            }

            Store(new VersionJson { Id = "missing", InheritsFrom = "unknown" });
            check("缺失本地元数据时仍可取消网络查询", await RejectAsync<OperationCanceledException>(() =>
                loader.LoadAsync(root, "absent-canceled", new CancellationToken(true))), null);
            check("不存在的父版本通过模拟元数据报错", await RejectAsync<FileNotFoundException>(() => loader.LoadAsync(root, "missing")), null);
            Store(new VersionJson { Id = "cycle-a", InheritsFrom = "cycle-b" });
            Store(new VersionJson { Id = "cycle-b", InheritsFrom = "cycle-a" });
            check("循环继承被拒绝", await RejectAsync<InvalidOperationException>(() => loader.LoadAsync(root, "cycle-a")), null);

            var resolved = await new VersionResolver(fixture).ResolveAsync(custom);
            check("元数据服务解析入口使用相同的 JAR 来源", resolved.LauncherParentId == vanilla &&
                resolved.Downloads?.Client?.Url == baseUrl, null);

            Store(b); // Fabric installer persists a merged profile without inheritsFrom.
            var localMergedParent = await loader.LoadAsync(root, custom);
            check("已有扁平化 Fabric 清单作为父级时仍定位原版 JAR",
                localMergedParent.LauncherParentId == vanilla && await PlanContainsAsync(localMergedParent, Jar(vanilla)) &&
                (await installer.InspectAsync(localMergedParent, root)).Files.Count == 0, null);
        }
        finally { ExperienceFiles.DeleteTree(root, Path.GetTempPath()); }
    }

    private sealed class Fixture : IVersionMetaClient, IDownloader
    {
        public Dictionary<string, VersionJson> Versions { get; } = new();
        public Dictionary<string, byte[]> Payloads { get; } = new();
        public List<string> Written { get; } = new();

        public Task<VersionJson> GetVersionAsync(string versionId, CancellationToken ct = default) =>
            ct.IsCancellationRequested ? Task.FromCanceled<VersionJson>(ct) : Versions.TryGetValue(versionId, out var version) ? Task.FromResult(version) : throw new FileNotFoundException(versionId);
        public Task<VersionManifest> GetManifestAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AssetIndex> GetAssetIndexAsync(AssetIndexRef reference, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<DownloadSummary> DownloadAsync(IReadOnlyList<DownloadEntry> entries, string rootDirectory,
            IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
        {
            foreach (var entry in entries)
            {
                var target = ExperienceFiles.Child(rootDirectory, entry.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, Payloads[entry.Url]);
                Written.Add(target);
            }
            return Task.FromResult(new DownloadSummary(entries.Count, entries.Count, 0, 0, TimeSpan.Zero));
        }
    }
}
