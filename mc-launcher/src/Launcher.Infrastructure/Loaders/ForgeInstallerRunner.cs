using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Launcher.Application.Abstractions;
using Launcher.Application.Install;
using Launcher.Domain.Install;
using Launcher.Domain.Versions;

namespace Launcher.Infrastructure.Loaders;

/// <summary>
/// Forge 安装：下载官方 installer jar，跑 <c>java -jar ... --installClient &lt;gameRoot&gt;</c>。
/// installer 自己解包、跑 processors、写 versions/&lt;id&gt;/ 和 libraries/，我们只负责喂 Java 和验产物。
/// 这条路绕开了 install_profile.json 手工实现的复杂度，代价是装的时候没有细粒度进度。
/// </summary>
public sealed class ForgeInstallerRunner(
    IDownloader downloader,
    IJavaLocator javaLocator,
    TimeSpan? installTimeout = null,
    IDownloader? installerDownloader = null) : IForgeInstaller
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(8);

    public async Task<string> InstallAsync(
        string minecraftVersion,
        string forgeVersion,
        string gameRoot,
        IProgress<ModpackImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var versionId = $"{minecraftVersion}-forge-{forgeVersion}";
        var versionJson = Path.Combine(gameRoot, "versions", versionId, versionId + ".json");

        if (InstallerArtifacts.HasVersionJson(versionJson, versionId))
        {
            progress?.Report(ModpackImportProgress.Of($"Forge {forgeVersion} 已安装", 100, versionId));
            return versionId;
        }

        // 记下盘上原有的产物：后面 installer 跑挂或写坏时，只清本次自己写出来的那份，
        // 不动旧布局（如 1.12.2-forge1.12.2-…）或别的版本 id 留下的文件。
        var previousVersionJson = InstallerArtifacts.VersionJsonState.Capture(versionJson);

        Directory.CreateDirectory(gameRoot);

        // ① installer jar
        var cacheDirectory = Path.Combine(gameRoot, ".cache", "forge-official");
        Directory.CreateDirectory(cacheDirectory);
        var jarName = $"forge-{minecraftVersion}-{forgeVersion}-installer.jar";
        var jarPath = Path.Combine(cacheDirectory, jarName);

        var url = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{minecraftVersion}-{forgeVersion}/{jarName}";
        await InstallerArtifacts.EnsureJarAsync(installerDownloader ?? downloader, url, jarName,
            cacheDirectory, $"Forge {forgeVersion}", progress, ct).ConfigureAwait(false);

        // ② 找 Java：1.20.1 的 Forge 需要 17+，取满足条件的最低版本省内存
        var javas = await javaLocator.DiscoverAsync(ct).ConfigureAwait(false);
        var requiredJava = InstallerJavaRequirement.Read(gameRoot, minecraftVersion, 17);
        var java = javas.Where(j => j.MajorVersion >= requiredJava).OrderBy(j => j.MajorVersion).FirstOrDefault()
            ?? throw new InvalidOperationException($"没有找到 Java {requiredJava}+，Forge installer 需要它来打补丁");

        // ②.5 Forge installer 要求目标目录里存在 launcher_profiles.json，否则直接报
        //     "There is no minecraft launcher profile ... you need to run the launcher first!"
        EnsureLauncherProfile(gameRoot);

        // ②.6 installer 的 processors 要读 net.minecraft:client:<mavenVersion> 的 client.jar 与 mappings。
        //     这两样不在本地时，installer 会去极慢的 forge maven 拉（实测 25 秒超时都不通），
        //     表现就是"卡住不动、日志只剩十行"。我们自己按 maven 布局摆好，
        //     installer 全部命中本地缓存，45 秒左右就能跑完。
        await SeedInstallerInputsAsync(minecraftVersion, jarPath, gameRoot, progress, ct).ConfigureAwait(false);

        // 预下载只是「绕开又慢又不稳的 forge maven」的优化，不是安装前提：installer 自己也会校验 sha1 并补下。
        // 这里失败只降级成告警，否则镜像抽一次风就会把整个整合包导入判死。
        string? prefetchFailure = null;
        try
        {
            await DownloadInstallerLibrariesAsync(jarPath, gameRoot, forgeVersion, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException &&
                                   !Launcher.Application.Diagnostics.DiskErrors.IsDiskFull(ex))
        {
            var detail = ex is AggregateException aggregate
                ? $"{aggregate.InnerExceptions.Count} 个文件失败：{aggregate.InnerExceptions[0].Message}"
                : ex.Message;
            detail = detail.ReplaceLineEndings("；");
            prefetchFailure = detail.Length > 200 ? detail[..200] + "…" : detail;
            progress?.Report(ModpackImportProgress.Of($"安装 Forge {forgeVersion}", 0,
                $"依赖预下载失败，交给官方安装器自行下载：{prefetchFailure}"));
        }

        // ③ 跑 installer
        progress?.Report(ModpackImportProgress.Of($"安装 Forge {forgeVersion}", 0,
            $"官方安装器正在处理补丁和剩余依赖 · Java {java.MajorVersion}"));
        ct.ThrowIfCancellationRequested();

        var output = new StringBuilder();
        var startInfo = new ProcessStartInfo
        {
            FileName = java.ExecutablePath,
            WorkingDirectory = cacheDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("-jar");
        startInfo.ArgumentList.Add(jarPath);
        startInfo.ArgumentList.Add("--installClient");
        startInfo.ArgumentList.Add(Path.GetFullPath(gameRoot));
        // 镜像：installer 会先走它、失败再回落官方（t17/t18 实测 mirror-first + fallback）。
        // 镜像关掉（MCLAUNCHER_LOADER_MIRROR=off）时不传，保持原行为。
        if (LoaderMirror.Enabled)
        {
            startInfo.ArgumentList.Add("--mirror");
            startInfo.ArgumentList.Add(LoaderMirror.UstcBase);
        }

        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is { Length: > 0 } line) lock (output) output.AppendLine(line);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { Length: > 0 } line) lock (output) output.AppendLine(line);
        };

        if (!process.Start())
            throw new InvalidOperationException("Forge installer 启动失败");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(installTimeout ?? DefaultTimeout);

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            InstallerArtifacts.RemoveFailedVersionJson(process, versionJson, previousVersionJson);
            string tail;
            lock (output) tail = Tail(output.ToString(), 12);
            throw new TimeoutException(
                $"Forge installer 超过 {(installTimeout ?? DefaultTimeout).TotalMinutes:F0} 分钟未结束，已终止"
                + Environment.NewLine + tail);
        }

        catch (OperationCanceledException)
        {
            TryKill(process);
            InstallerArtifacts.RemoveFailedVersionJson(process, versionJson, previousVersionJson);
            throw;
        }

        if (process.ExitCode != 0)
        {
            InstallerArtifacts.RemoveFailedVersionJson(process, versionJson, previousVersionJson);
            var tail = Tail(output.ToString(), 20);
            throw new InvalidOperationException(
                $"Forge installer 失败（exit {process.ExitCode}）"
                + (prefetchFailure is null ? string.Empty : Environment.NewLine + "预下载同样没成功：" + prefetchFailure)
                + Environment.NewLine + tail);
        }

        InstallerArtifacts.CheckInstalledVersion("Forge", versionId, versionJson, previousVersionJson);
        progress?.Report(ModpackImportProgress.Of($"Forge {forgeVersion} 安装完成", 100, versionId));
        return versionId;
    }

    private async Task DownloadInstallerLibrariesAsync(string jarPath, string gameRoot, string forgeVersion,
        IProgress<ModpackImportProgress>? progress, CancellationToken ct)
    {
        var files = new Dictionary<string, MirrorFile>(StringComparer.OrdinalIgnoreCase);
        using (var archive = ZipFile.OpenRead(jarPath))
        {
            foreach (var name in new[] { "install_profile.json", "version.json" })
            {
                if (archive.GetEntry(name) is not { } entry) continue;
                using var stream = entry.Open();
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (!document.RootElement.TryGetProperty("libraries", out var libraries) ||
                    libraries.ValueKind != JsonValueKind.Array) continue;
                foreach (var library in libraries.EnumerateArray())
                {
                    var artifact = library.Deserialize<Library>()?.Downloads?.Artifact;
                    // Forge 自带或由处理器生成的库没有下载地址，仍交给官方安装器处理。
                    if (artifact is not { Path.Length: > 0, Sha1.Length: 40 } ||
                        !Uri.TryCreate(artifact.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                        continue;
                    if (Path.IsPathRooted(artifact.Path))
                        throw new InvalidDataException($"Forge 依赖路径必须是相对路径：{artifact.Path}");
                    files.TryAdd(artifact.Path, new MirrorFile(artifact.Path, artifact.Url, artifact.Size, artifact.Sha1));
                }
            }
        }

        if (files.Count == 0) return;
        var stage = $"下载 Forge {forgeVersion} 依赖";
        progress?.Report(ModpackImportProgress.Of(stage, 0, $"{files.Count} 个文件"));
        var result = await LoaderMirror.PrefetchAsync(downloader, gameRoot, files.Values.ToArray(), progress, stage, ct)
            .ConfigureAwait(false);
        if (result.Failures.Count > 0)
        {
            // 预下载只是优化：installer 自己还会补下，这里抛给调用方降级成告警。
            var detail = $"{result.Failures.Count}/{files.Count} 个依赖没预置成功：{result.Failures[0]}";
            if (result.Aborted)
                detail += $"（连续 {LoaderMirror.MaxConsecutiveFailures} 个失败已提前中止，剩余 {result.NotAttempted} 个未尝试）";
            throw new IOException(detail);
        }
    }

    /// <summary>
    /// 把 installer 需要的 <c>net.minecraft:client</c> 输入提前摆到 maven 布局里：client.jar 从本地
    /// <c>versions/&lt;mc&gt;/&lt;mc&gt;.jar</c> 复制（省 23 MB 下载），mappings 从版本 json 的
    /// <c>downloads.client_mappings</c> 下（约 8 MB）。拿不到就静默跳过，让 installer 自己想办法。
    /// </summary>
    private async Task SeedInstallerInputsAsync(
        string minecraftVersion,
        string installerJarPath,
        string gameRoot,
        IProgress<ModpackImportProgress>? progress,
        CancellationToken ct)
    {
        var mavenVersion = ReadMojmapsVersion(installerJarPath);
        if (mavenVersion is null) return;

        var clientDirectory = Path.Combine(gameRoot, "libraries", "net", "minecraft", "client", mavenVersion);
        Directory.CreateDirectory(clientDirectory);

        var jarTarget = Path.Combine(clientDirectory, $"client-{mavenVersion}.jar");
        if (!File.Exists(jarTarget))
        {
            var localClient = Path.Combine(gameRoot, "versions", minecraftVersion, minecraftVersion + ".jar");
            if (File.Exists(localClient))
            {
                progress?.Report(ModpackImportProgress.Of("准备 Forge 安装输入", 0, $"复制 {minecraftVersion}.jar"));
                File.Copy(localClient, jarTarget, overwrite: true);
            }
        }

        var mappingsTarget = Path.Combine(clientDirectory, $"client-{mavenVersion}-mappings.txt");
        if (File.Exists(mappingsTarget)) return;

        var mappings = await ReadClientMappingsAsync(minecraftVersion, gameRoot, ct).ConfigureAwait(false);
        if (mappings is null) return;

        progress?.Report(ModpackImportProgress.Of("准备 Forge 安装输入", 0, "下载 client mappings"));

        var relative = string.Join(Path.DirectorySeparatorChar,
            "libraries", "net", "minecraft", "client", mavenVersion,
            $"client-{mavenVersion}-mappings.txt");

        // 同样是优化项：拿不到 mappings 就让 installer 自己去官方源拉，别把导入挡在这里。
        try
        {
            await downloader.DownloadAsync(
                    [new DownloadEntry(mappings.Value.Url, relative, mappings.Value.Size, mappings.Value.Sha1, DownloadKind.Library)],
                    gameRoot,
                    null,
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException &&
                                   !Launcher.Application.Diagnostics.DiskErrors.IsDiskFull(ex))
        {
            progress?.Report(ModpackImportProgress.Of("准备 Forge 安装输入", 0,
                "client mappings 下载失败，交给安装器自行处理"));
        }
    }

    /// <summary>installer 的 <c>install_profile.json</c> 里 MOJMAPS 写着 client 的 maven 版本。</summary>
    private static string? ReadMojmapsVersion(string installerJarPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(installerJarPath);
            var entry = archive.GetEntry("install_profile.json");
            if (entry is null) return null;

            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);

            if (!document.RootElement.TryGetProperty("data", out var data)) return null;

            // MOJMAPS / MC_UNPACKED / MC_SLIM 都指向同一个 net.minecraft:client:<ver> 坐标，
            // 任取一个能解析出来的就够（不同 Forge 版本里这几个键未必齐全）。
            foreach (var key in new[] { "MOJMAPS", "MC_UNPACKED", "MC_SLIM" })
            {
                if (!data.TryGetProperty(key, out var node)) continue;

                // "net.minecraft:client:1.20.1-20230612.114412:mappings@txt"
                var coordinate = ReadClientCoordinate(node);
                if (coordinate is null) continue;

                var parts = coordinate.Trim().Trim('[', ']').Split(':');
                if (parts.Length >= 4 && parts[0] == "net.minecraft" && parts[1] == "client") return parts[2];
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return null;   // installer 里没有 profile 或格式怪，交给 installer 自己处理
        }
    }

    /// <summary>
    /// <c>data</c> 里的值有三种写法：数组、<c>{"client": "...", "server": "..."}</c>、纯字符串。
    /// 1.20.1 的 Forge 用的是第二种。
    /// </summary>
    private static string? ReadClientCoordinate(JsonElement node) => node.ValueKind switch
    {
        JsonValueKind.Array when node.GetArrayLength() > 0 => node[0].GetString(),
        JsonValueKind.Object when node.TryGetProperty("client", out var client) && client.ValueKind == JsonValueKind.String
            => client.GetString(),
        JsonValueKind.String => node.GetString(),
        _ => null,
    };

    private static async Task<(string Url, long Size, string? Sha1)?> ReadClientMappingsAsync(
        string minecraftVersion,
        string gameRoot,
        CancellationToken ct)
    {
        var versionJson = Path.Combine(gameRoot, "versions", minecraftVersion, minecraftVersion + ".json");
        if (!File.Exists(versionJson)) return null;

        try
        {
            await using var stream = File.OpenRead(versionJson);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty("downloads", out var downloads)) return null;
            if (!downloads.TryGetProperty("client_mappings", out var mappings)) return null;

            var url = mappings.TryGetProperty("url", out var u) ? u.GetString() : null;
            var sha1 = mappings.TryGetProperty("sha1", out var s) ? s.GetString() : null;
            var size = mappings.TryGetProperty("size", out var z) ? z.GetInt64() : 0;

            return url is { Length: > 0 } ? (url, size, sha1) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    private static void EnsureLauncherProfile(string gameRoot)
    {
        var path = Path.Combine(gameRoot, "launcher_profiles.json");
        if (File.Exists(path)) return;

        // Forge installer 只检查文件存在与 profiles 字段，最小骨架就够
        const string minimal = """
            {
              "profiles": {},
              "settings": {},
              "version": 3
            }
            """;

        Directory.CreateDirectory(gameRoot);
        File.WriteAllText(path, minimal, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); }
        }
        catch
        {
            // 已经退了就算了
        }
    }

    private static string Tail(string text, int lines)
    {
        var all = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(Environment.NewLine, all.TakeLast(lines));
    }
}
