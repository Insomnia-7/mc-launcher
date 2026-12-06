using System.Diagnostics;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Launcher.Application.Abstractions;
using Launcher.Domain.Install;

namespace Launcher.Infrastructure.Loaders;

/// <summary>
/// NeoForge 安装：下载官方 installer jar → 预置 maven 输入 → <c>java -jar ... --installClient &lt;gameRoot&gt;</c>。
/// 结构照 <see cref="ForgeInstallerRunner"/>，差异只有三处：
/// ① installer 地址分新旧两套 maven 布局（1.20.1 的 NeoForge 走 <c>net/neoforged/forge</c>）；
/// ② 版本 id 从 <c>install_profile.json</c> 的 <c>version</c> 字段读，不自己拼；
/// ③ 预置范围按 profile 的 libraries + processors 坐标展开，而不是只补 <c>net.minecraft:client</c>。
/// </summary>
public sealed class NeoForgeInstallerRunner(
    IDownloader downloader,
    IJavaLocator javaLocator,
    TimeSpan? installTimeout = null,
    IDownloader? installerDownloader = null,
    Action<string>? warn = null) : INeoForgeInstaller
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(8);

    private const string NeoForgeMaven = "https://maven.neoforged.net/releases";

    public async Task<string> InstallAsync(
        string minecraftVersion,
        string neoForgeVersion,
        string gameRoot,
        IProgress<ModpackImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(minecraftVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(neoForgeVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameRoot);

        var legacyLayout = IsLegacyLayout(neoForgeVersion);
        var jarName = legacyLayout
            ? $"forge-{minecraftVersion}-{neoForgeVersion}-installer.jar"
            : $"neoforge-{neoForgeVersion}-installer.jar";

        // ① 已装过就不下：先用可推导的 id 探一遍（新版 neoforge-<ver>，1.20.1 旧布局 <mc>-forge-<ver>）
        foreach (var candidate in ExpectedVersionIds(minecraftVersion, neoForgeVersion, legacyLayout))
        {
            if (!InstallerArtifacts.HasVersionJson(VersionJsonPath(gameRoot, candidate), candidate)) continue;
            progress?.Report(ModpackImportProgress.Of($"NeoForge {neoForgeVersion} 已安装", 100, candidate));
            return candidate;
        }

        Directory.CreateDirectory(gameRoot);

        // ② installer jar
        var cacheDirectory = Path.Combine(gameRoot, ".cache", "neoforge-official");
        Directory.CreateDirectory(cacheDirectory);
        var jarPath = Path.Combine(cacheDirectory, jarName);

        var url = InstallerUrl(minecraftVersion, neoForgeVersion, legacyLayout, jarName);
        var pin = LoaderInstallerPins.Find(neoForgeVersion);
        var acquisition = await AcquireInstallerAsync(installerDownloader ?? downloader, url, jarName, cacheDirectory,
            neoForgeVersion, pin, LoaderMirror.Enabled, progress, ct).ConfigureAwait(false);
        if (acquisition.Warn is { Length: > 0 } mirrorWarning) warn?.Invoke(mirrorWarning);

        // ③ installer 自己声明版本 id（neoforge-21.4.123），不拼
        var profile = ReadInstallProfile(jarPath)
            ?? throw new InvalidOperationException($"NeoForge installer 里读不到 install_profile.json：{jarPath}");

        var versionId = string.IsNullOrWhiteSpace(profile.Version)
            ? LegacyVersionId(minecraftVersion, neoForgeVersion, legacyLayout)
            : profile.Version!;

        var versionJson = VersionJsonPath(gameRoot, versionId);
        if (InstallerArtifacts.HasVersionJson(versionJson, versionId))
        {
            progress?.Report(ModpackImportProgress.Of($"NeoForge {neoForgeVersion} 已安装", 100, versionId));
            return versionId;
        }

        // 记下盘上原有的产物：installer 跑挂或写坏时只清本次自己写出来的那份。
        var previousVersionJson = InstallerArtifacts.VersionJsonState.Capture(versionJson);

        // ④ 找 Java：MC ≥ 1.20.5 要 21，更早要 17；取满足条件的最低版本省内存
        var requiredJava = InstallerJavaRequirement.Read(gameRoot, minecraftVersion, RequiredJavaMajor(profile.MinecraftVersion ?? minecraftVersion));
        var javas = await javaLocator.DiscoverAsync(ct).ConfigureAwait(false);
        var java = javas.Where(j => j.MajorVersion >= requiredJava).OrderBy(j => j.MajorVersion).FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"没有找到 Java {requiredJava}+，NeoForge installer 需要它来打补丁（当前发现 {javas.Count} 个 Java）");

        // ⑤ installer 要求目标目录里存在 launcher_profiles.json
        EnsureLauncherProfile(gameRoot);

        // ⑥ 预置 installer 需要的 maven 产物：本机连不上 maven.neoforged.net，不预置就会卡死
        var seedFailures = await SeedInstallerInputsAsync(profile, gameRoot, progress, ct).ConfigureAwait(false);

        // ⑦ 跑 installer
        progress?.Report(ModpackImportProgress.Of(
            $"安装 NeoForge {neoForgeVersion}", 0, $"java {java.MajorVersion} · {java.ExecutablePath}"));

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
            throw new InvalidOperationException("NeoForge installer 启动失败");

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
            throw new TimeoutException(
                $"NeoForge installer 超过 {(installTimeout ?? DefaultTimeout).TotalMinutes:F0} 分钟未结束，已终止"
                + FormatSeedFailures(seedFailures));
        }

        catch (OperationCanceledException)
        {
            TryKill(process);
            InstallerArtifacts.RemoveFailedVersionJson(process, versionJson, previousVersionJson);
            throw;
        }

        if (process.ExitCode != 0)
        {
            var tail = Tail(output.ToString(), 20);

            InstallerArtifacts.RemoveFailedVersionJson(process, versionJson, previousVersionJson);

            throw new InvalidOperationException(
                $"NeoForge installer 失败（exit {process.ExitCode}）" + Environment.NewLine + tail
                + FormatSeedFailures(seedFailures));
        }

        InstallerArtifacts.CheckInstalledVersion("NeoForge", versionId, versionJson, previousVersionJson);
        progress?.Report(ModpackImportProgress.Of($"NeoForge {neoForgeVersion} 安装完成", 100, versionId));
        return versionId;
    }

    /// <summary>
    /// 把 installer 需要的 maven 产物按标准布局摆到 <c>&lt;gameRoot&gt;/libraries/</c>。
    /// 范围：<c>install_profile.libraries</c> + <c>version.json</c> 的运行时库（都带官方 sha1/size，
    /// 1.20.1-47.1.106 是 40 + 34 = 74 个）+ processors / data 里按坐标推导的输入。
    /// 全部经 <see cref="LoaderMirror"/> 预置：USTC 镜像优先、逐文件回落官方；失败返回给调用方决定是否致命。
    /// </summary>
    private async Task<List<string>> SeedInstallerInputsAsync(
        InstallProfile profile,
        string gameRoot,
        IProgress<ModpackImportProgress>? progress,
        CancellationToken ct)
    {
        var failures = new List<string>();

        // ① 必需库：预置不齐 installer 就得自己去被墙的 neoforged 拉，所以这里失败直接报可读错误。
        var required = LibraryFiles(profile);
        if (required.Count > 0)
        {
            progress?.Report(ModpackImportProgress.Of(
                "准备 NeoForge 安装输入", 0, $"{required.Count} 个带校验的 installer 依赖"));
            var result = await LoaderMirror.PrefetchAsync(downloader, gameRoot, required, progress,
                "准备 NeoForge 安装输入", ct).ConfigureAwait(false);
            if (result.Failures.Count > 0)
            {
                throw new InvalidOperationException(PrefetchFailureMessage("NeoForge", result, required.Count));
            }
        }

        // ② 按坐标推导的输入（processors / data）：可能本来就是 processor 自己产出的，
        //    404 不代表安装会失败，记下来等 installer 真失败时一起报。
        var derived = DerivedFiles(profile);
        if (derived.Count > 0)
        {
            progress?.Report(ModpackImportProgress.Of(
                "准备 NeoForge 安装输入", 0, $"{derived.Count} 个按坐标推导的 installer 依赖"));
            var result = await LoaderMirror.PrefetchAsync(downloader, gameRoot, derived, progress,
                "准备 NeoForge 安装输入", ct).ConfigureAwait(false);
            failures.AddRange(result.Failures);
        }

        return failures;
    }

    /// <summary>
    /// 预置失败时给用户看的一句话：保留「失败数/总数」计数，连续失败提前中止时说明还剩多少没试，
    /// 并给出关掉镜像直连官方的排障开关。测试断言这段文案（不联网）。
    /// </summary>
    internal static string PrefetchFailureMessage(string loader, MirrorPrefetchResult result, int total)
    {
        var text = $"{loader} 安装输入预置失败：{result.Failures.Count}/{total} 个库没能从镜像或官方下下来。";
        if (result.Aborted)
            text += Environment.NewLine
                + $"  连续 {LoaderMirror.MaxConsecutiveFailures} 个文件下载失败，已提前中止（剩余 {result.NotAttempted} 个未尝试）。";
        text += Environment.NewLine + "  例如：" + (result.Failures.FirstOrDefault() ?? "（无明细）");
        text += Environment.NewLine + "  可设置 MCLAUNCHER_LOADER_MIRROR=off 直连官方后重试，或检查网络设置里的代理。";
        return text;
    }

    /// <summary>
    /// installer 需要的、带官方校验的库：<c>install_profile.libraries</c> + <c>version.json</c> 的运行时库，
    /// 按 maven 路径去重。测试用它断言 1.20.1-47.1.106 恰好 74 项、每项带 sha1。
    /// </summary>
    internal static IReadOnlyList<MirrorFile> LibraryFiles(InstallProfile profile)
    {
        var files = new Dictionary<string, MirrorFile>(StringComparer.OrdinalIgnoreCase);

        void Add(ProfileLibrary library)
        {
            var path = library.Path;
            if (string.IsNullOrWhiteSpace(path) && !TryBuildMavenPath(library.Name, out path)) return;
            if (string.IsNullOrWhiteSpace(path)) return;
            files[path] = new MirrorFile(path, library.Url ?? $"{NeoForgeMaven}/{path}", library.Size, library.Sha1);
        }

        foreach (var library in profile.Libraries) Add(library);
        foreach (var library in profile.RuntimeLibraries) Add(library);
        return files.Values.ToArray();
    }

    /// <summary>processors / data 里按坐标推导出来的输入：没有 sha1，可能根本不存在。</summary>
    private static IReadOnlyList<MirrorFile> DerivedFiles(InstallProfile profile)
    {
        var files = new Dictionary<string, MirrorFile>(StringComparer.OrdinalIgnoreCase);

        void Add(string coordinate)
        {
            if (!TryBuildMavenPath(coordinate, out var path)) return;
            files[path] = new MirrorFile(path, $"{NeoForgeMaven}/{path}", 0, null);
        }

        foreach (var coordinate in profile.ProcessorCoordinates) Add(coordinate);
        foreach (var coordinate in profile.DataCoordinates)
        {
            if (IsMojangMappings(coordinate)) continue;   // MOJMAPS 由 installer 的 DOWNLOAD_MOJMAPS 从 Mojang 拉
            Add(coordinate);
        }

        return files.Values.ToArray();
    }

    /// <summary>
    /// installer jar 永远走官方字节：USTC 镜像那份是同版本不同 build（7,836,067 vs 官方 7,846,890），
    /// 换掉会让校验/可复现性都说不清。测试断言这里不会出现镜像 host。
    /// </summary>
    internal static string InstallerUrl(string minecraftVersion, string neoForgeVersion, bool legacyLayout, string jarName) =>
        legacyLayout
            ? $"{NeoForgeMaven}/net/neoforged/forge/{minecraftVersion}-{neoForgeVersion}/{jarName}"
            : $"{NeoForgeMaven}/net/neoforged/neoforge/{neoForgeVersion}/{jarName}";

    internal enum InstallerOrigin { Official, Mirror }

    /// <summary>installer 的取得方式；<see cref="Warn"/> 非空时调用方应记一条 warn（审计用）。</summary>
    internal sealed record InstallerAcquisition(InstallerOrigin Origin, string? Warn);

    /// <summary>
    /// 取 installer jar：**官方优先**（现有行为不变），官方失败后才在「已验证清单」允许时走镜像兜底，
    /// 并且必须过**双校验**（整包 sha1 ∈ 允许集合 且 jar 内 install_profile.json 的 sha1 等于钉住值）。
    /// 版本不在清单里 → 不静默降级，直接给「需要能访问 maven.neoforged.net 或配置代理」的可读错误。
    /// <c>MCLAUNCHER_LOADER_MIRROR=off</c> 时镜像路径整体关闭（调用方传 mirrorEnabled=false）。
    ///
    /// 复用缓存也过同一套校验：清单里的版本，缓存不通过就丢弃并重取；不在清单里的版本保持旧行为（信任缓存）。
    /// </summary>
    internal static async Task<InstallerAcquisition> AcquireInstallerAsync(
        IDownloader downloader, string officialUrl, string jarName, string cacheDirectory,
        string neoForgeVersion, LoaderInstallerPins.Pin? pin, bool mirrorEnabled,
        IProgress<ModpackImportProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(downloader);
        var jarPath = Path.Combine(cacheDirectory, jarName);

        // ⓪ 缓存复用：钉住的版本必须先过双校验（旧行为是直接信任缓存，等于只在下载时校验）。
        var cacheNote = (string?)null;
        if (TryAcceptCachedInstaller(jarPath, pin, out var rejected))
            return new InstallerAcquisition(InstallerOrigin.Official, null);
        cacheNote = rejected;

        try
        {
            await InstallerArtifacts.EnsureJarAsync(downloader, officialUrl, jarName, cacheDirectory,
                $"NeoForge {neoForgeVersion}", progress, ct).ConfigureAwait(false);
            return new InstallerAcquisition(InstallerOrigin.Official, cacheNote);
        }
        catch (Exception ex) when (ex is not OperationCanceledException &&
                                   !Launcher.Application.Diagnostics.DiskErrors.IsDiskFull(ex))
        {
            if (!mirrorEnabled || pin is null)
                throw new InvalidOperationException(WithNote(NoVerifiedMirrorMessage(neoForgeVersion, pin is null), cacheNote), ex);

            var candidates = LoaderMirror.Candidates(officialUrl, enabled: true);
            var reasons = new List<string>();
            var tempName = jarName + ".mirror";
            var tempPath = Path.Combine(cacheDirectory, tempName);

            // Candidates() = [USTC, bmclapi2, 官方]；官方那一条上面已经试过，这里只走镜像。
            foreach (var mirrorUrl in candidates.Take(Math.Max(0, candidates.Count - 1)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    progress?.Report(ModpackImportProgress.Of($"下载 NeoForge {neoForgeVersion} installer", 0, "镜像兜底"));
                    TryDelete(tempPath);
                    await downloader.DownloadAsync([new DownloadEntry(mirrorUrl, tempName, 0, null, DownloadKind.Library)],
                        cacheDirectory, null, ct).ConfigureAwait(false);

                    if (!MatchesPin(tempPath, pin, out var detail, out var usedSha1))
                    {
                        reasons.Add(detail);
                        TryDelete(tempPath);
                        continue;
                    }

                    TryDelete(jarPath);
                    File.Move(tempPath, jarPath, overwrite: true);
                    return new InstallerAcquisition(InstallerOrigin.Mirror,
                        WithNote(MirrorInstallerWarning(neoForgeVersion, usedSha1, pin), cacheNote));
                }
                catch (Exception mirrorError) when (mirrorError is not OperationCanceledException &&
                                                    !Launcher.Application.Diagnostics.DiskErrors.IsDiskFull(mirrorError))
                {
                    reasons.Add(mirrorError.Message);
                    TryDelete(tempPath);
                }
            }

            throw new InvalidOperationException(WithNote(PinnedMirrorRejectedMessage(neoForgeVersion, pin, reasons), cacheNote), ex);
        }
    }

    /// <summary>
    /// 缓存复用前的判定：没有缓存 / 缓存不像 installer → 不可用（去下载）；
    /// 版本不在钉住清单 → 信任缓存（旧行为，明确不校验）；
    /// 版本在清单 → 双校验，不通过就**删掉**缓存并给出说明（调用方继续走官方→镜像）。
    /// </summary>
    internal static bool TryAcceptCachedInstaller(string jarPath, LoaderInstallerPins.Pin? pin, out string? rejectedNote)
    {
        rejectedNote = null;
        if (!File.Exists(jarPath) || !InstallerArtifacts.IsInstallerJar(jarPath)) return false;
        if (pin is null) return true;

        if (MatchesPin(jarPath, pin, out var detail, out _)) return true;

        TryDelete(jarPath);
        rejectedNote = $"缓存里的 NeoForge installer 校验失败（{detail}），已丢弃并重新获取。";
        return false;
    }

    private static string? WithNote(string? message, string? note) =>
        note is null ? message : note + (message is null ? string.Empty : Environment.NewLine + message);

    /// <summary>
    /// 双校验：整包 sha1 必须 ∈ 允许集合，jar 内 <c>install_profile.json</c> 的 sha1 必须等于钉住值。
    /// 只解出这一个条目（限 4 MB），不把整包解到磁盘。
    /// </summary>
    internal static bool MatchesPin(string path, LoaderInstallerPins.Pin pin, out string detail, out string actualSha1)
    {
        detail = string.Empty;
        actualSha1 = string.Empty;
        if (!File.Exists(path)) { detail = "文件不存在"; return false; }

        try
        {
            actualSha1 = ComputeSha1Async(path).GetAwaiter().GetResult();
            if (!LoaderInstallerPins.Allows(pin, actualSha1))
            {
                detail = $"整包 sha1={actualSha1} 不在允许集合（期望 {string.Join(" 或 ", pin.AllowedSha1)}）";
                return false;
            }

            using var archive = ZipFile.OpenRead(path);
            if (archive.GetEntry("install_profile.json") is not { } entry)
            {
                detail = "jar 内没有 install_profile.json";
                return false;
            }
            if (entry.Length > 4 * 1024 * 1024)
            {
                detail = $"install_profile.json 过大（{entry.Length} B）";
                return false;
            }

            using var stream = entry.Open();
            var profileSha1 = Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(profileSha1, pin.InstallProfileSha1, StringComparison.OrdinalIgnoreCase))
            {
                detail = $"install_profile.json sha1={profileSha1}（期望 {pin.InstallProfileSha1}）";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            detail = "读取失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>版本不在清单 / 镜像关闭时给用户看的话（不含路径与账号）。</summary>
    internal static string NoVerifiedMirrorMessage(string neoForgeVersion, bool pinMissing) =>
        $"下载 NeoForge {neoForgeVersion} installer 失败：官方 maven.neoforged.net 不可达"
        + (pinMissing
            ? $"，且 {neoForgeVersion} 没有已验证的镜像安装器（钉住哈希清单里没有这一版）。"
            : "，镜像也不可用。")
        + "首次安装该版本需要能访问 maven.neoforged.net，或给启动器配置代理后重试。";

    /// <summary>镜像双校验失败时的话：带期望 sha1 与「镜像可能已更新」的提示。</summary>
    internal static string PinnedMirrorRejectedMessage(string neoForgeVersion, LoaderInstallerPins.Pin pin, IReadOnlyList<string> reasons) =>
        $"NeoForge {neoForgeVersion} installer 镜像校验失败：镜像内容与钉住的哈希不符（期望 sha1 {string.Join(" 或 ", pin.AllowedSha1)}；"
        + $"install_profile.json 期望 sha1 {pin.InstallProfileSha1}）。镜像可能已更新，需复核后再更新清单。"
        + (reasons.Count > 0 ? Environment.NewLine + "  明细：" + string.Join("；", reasons) : string.Empty);

    /// <summary>走镜像时记的 warn：带钉住 sha1 与版本差异说明；不写路径与账号。</summary>
    internal static string MirrorInstallerWarning(string neoForgeVersion, string usedSha1, LoaderInstallerPins.Pin pin)
    {
        var kind = string.Equals(usedSha1, pin.OfficialSha1, StringComparison.OrdinalIgnoreCase)
            ? "官方字节"
            : "已验证镜像 build（旧版安装器程序 3.0.20，install_profile/version 与官方逐字节一致）";
        return $"[loader-mirror] NeoForge {neoForgeVersion} installer 走镜像兜底：sha1 {usedSha1}（{kind}），"
            + $"已通过「钉住 sha1 + install_profile.json sha1 {pin.InstallProfileSha1}」双校验。";
    }

    private static async Task<string> ComputeSha1Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA1.HashDataAsync(stream).ConfigureAwait(false)).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>installer jar 里 <c>version.json</c> 的运行时库（和 install_profile 的 libraries 不重叠）。</summary>
    private static IReadOnlyList<ProfileLibrary> ReadVersionLibraries(ZipArchive archive)
    {
        var libraries = new List<ProfileLibrary>();
        try
        {
            if (archive.GetEntry("version.json") is not { } entry) return libraries;
            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);
            if (!document.RootElement.TryGetProperty("libraries", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
                return libraries;

            foreach (var library in nodes.EnumerateArray())
            {
                if (ReadString(library, "name") is not { Length: > 0 } name) continue;
                string? url = null;
                string? artifactPath = null;
                string? sha1 = null;
                long size = 0;
                if (library.TryGetProperty("downloads", out var downloads) &&
                    downloads.ValueKind == JsonValueKind.Object &&
                    downloads.TryGetProperty("artifact", out var artifact) &&
                    artifact.ValueKind == JsonValueKind.Object)
                {
                    url = ReadString(artifact, "url");
                    artifactPath = ReadString(artifact, "path");
                    sha1 = ReadString(artifact, "sha1");
                    if (artifact.TryGetProperty("size", out var sizeNode) && sizeNode.TryGetInt64(out var parsed)) size = parsed;
                }
                libraries.Add(new ProfileLibrary(name, url, size, sha1, artifactPath));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            // version.json 坏了就当没有：installer 自己会补
        }
        return libraries;
    }
    /// <summary>解析 installer 里的 <c>install_profile.json</c>。</summary>
    internal static InstallProfile? ReadInstallProfile(string installerJarPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(installerJarPath);
            var entry = archive.GetEntry("install_profile.json");
            if (entry is null) return null;

            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;

            string? version = ReadString(root, "version");
            string? minecraft = ReadString(root, "minecraft");

            var libraries = new List<ProfileLibrary>();
            if (root.TryGetProperty("libraries", out var libraryNodes) && libraryNodes.ValueKind == JsonValueKind.Array)
            {
                foreach (var library in libraryNodes.EnumerateArray())
                {
                    if (ReadString(library, "name") is not { Length: > 0 } name) continue;

                    string? url = null;
                    long size = 0;
                    string? sha1 = null;
                    string? artifactPath = null;
                    if (library.TryGetProperty("downloads", out var downloads) &&
                        downloads.ValueKind == JsonValueKind.Object &&
                        downloads.TryGetProperty("artifact", out var artifact) &&
                        artifact.ValueKind == JsonValueKind.Object)
                    {
                        url = ReadString(artifact, "url");
                        artifactPath = ReadString(artifact, "path");
                        if (artifact.TryGetProperty("size", out var sizeNode) && sizeNode.TryGetInt64(out var parsed))
                            size = parsed;
                        sha1 = ReadString(artifact, "sha1");
                    }

                    libraries.Add(new ProfileLibrary(name, url, size, sha1, artifactPath));
                }
            }

            // processors 的 jar / classpath / args 里出现的坐标：installer 起来后会按 classpath 解析，
            // 少一个就会去 maven.neoforged.net 拉（本机 21 秒超时）。
            var processorCoordinates = new List<string>();
            if (root.TryGetProperty("processors", out var processors) && processors.ValueKind == JsonValueKind.Array)
            {
                foreach (var processor in processors.EnumerateArray())
                {
                    if (ReadString(processor, "jar") is { Length: > 0 } processorJar)
                        processorCoordinates.Add(processorJar);

                    if (processor.TryGetProperty("classpath", out var classpath) && classpath.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in classpath.EnumerateArray())
                            if (item.GetString() is { Length: > 0 } coordinate)
                                processorCoordinates.Add(coordinate);
                    }

                    if (processor.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var arg in args.EnumerateArray())
                            if (arg.GetString() is { Length: > 0 } text && TryNormalizeCoordinate(text, out var coordinate))
                                processorCoordinates.Add(coordinate);
                    }
                }
            }

            var dataCoordinates = new List<string>();
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in data.EnumerateObject())
                {
                    if (ProcessorOutputKeys.Contains(property.Name)) continue;

                    foreach (var raw in ReadCoordinateCandidates(property.Value))
                        if (TryNormalizeCoordinate(raw, out var coordinate))
                            dataCoordinates.Add(coordinate);
                }
            }

            return new InstallProfile(version, minecraft, libraries, processorCoordinates, dataCoordinates, ReadVersionLibraries(archive));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>data</c> 里的值有三种写法：数组、<c>{"client": "...", "server": "..."}</c>、纯字符串。
    /// 这里把能拿到的字符串都摊平；是不是坐标由 <see cref="TryNormalizeCoordinate"/> 判。
    /// </summary>
    private static IEnumerable<string> ReadCoordinateCandidates(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    if (item.GetString() is { Length: > 0 } text)
                        yield return text;
                break;

            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                    if (property.Value.ValueKind == JsonValueKind.String &&
                        property.Value.GetString() is { Length: > 0 } value)
                        yield return value;
                break;

            case JsonValueKind.String:
                if (node.GetString() is { Length: > 0 } single)
                    yield return single;
                break;
        }
    }

    /// <summary>
    /// 坐标归一化：去掉 <c>[ ]</c> 包装、掐掉 <c>@ext</c> 以外的噪声，只留
    /// <c>group:artifact:version[:classifier][@ext]</c>。占位符（<c>{ROOT}</c>）、本地路径（<c>/data/...</c>）、
    /// 裸版本号（<c>1.21.4</c>）都会被拒。
    /// </summary>
    private static bool TryNormalizeCoordinate(string raw, out string coordinate)
    {
        coordinate = string.Empty;

        var text = raw.Trim();
        if (text.StartsWith('[') || text.EndsWith(']'))
            text = text.Trim('[', ']').Trim();

        if (text.Length == 0) return false;
        if (text.Contains('{') || text.Contains('/') || text.Contains(' ') || text.Contains('"') || text.Contains('\''))
            return false;

        var at = text.LastIndexOf('@');
        var ext = "jar";
        if (at >= 0)
        {
            ext = text[(at + 1)..];
            text = text[..at];
            if (ext.Length == 0) ext = "jar";
        }

        if (!ext.All(char.IsLetterOrDigit)) return false;

        var parts = text.Split(':');
        if (parts.Length is < 3 or > 4) return false;
        if (parts[0].Length == 0 || parts[1].Length == 0 || parts[2].Length == 0) return false;
        if (parts.Any(part => part.Any(char.IsWhiteSpace))) return false;

        // group 不一定带点：NeoForge installer 真的会要 commons-io / commons-beanutils /
        // commons-logging / commons-collections 这几个「无点」group。只要求它是合法 groupId
        // 且含字母，从而排除 1.21.4、20241203.161809 这类裸版本号。
        var group = parts[0];
        if (!group.Any(char.IsLetter)) return false;
        if (!group.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        if (!parts[1].All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        if (!parts[2].All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or '+')) return false;

        coordinate = at >= 0 ? $"{text}@{ext}" : text;
        return true;
    }

    /// <summary>坐标 → maven 相对路径（不带 <c>libraries/</c> 前缀）。</summary>
    private static bool TryBuildMavenPath(string? coordinate, out string mavenPath)
    {
        mavenPath = string.Empty;
        if (!TryNormalizeCoordinate(coordinate ?? string.Empty, out var normalized)) return false;

        var text = normalized;
        var ext = "jar";
        var at = text.LastIndexOf('@');
        if (at >= 0)
        {
            ext = text[(at + 1)..];
            text = text[..at];
        }

        var parts = text.Split(':');
        var group = parts[0];
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? parts[3] : null;
        if (classifier is { Length: 0 }) classifier = null;

        var fileName = classifier is null
            ? $"{artifact}-{version}.{ext}"
            : $"{artifact}-{version}-{classifier}.{ext}";

        mavenPath = $"{group.Replace('.', '/')}/{artifact}/{version}/{fileName}";
        return true;
    }

    /// <summary>MOJMAPS（<c>net.minecraft:client:*:mappings</c>）由 installer 自己从 Mojang 下，不预置。</summary>
    private static bool IsMojangMappings(string coordinate)
    {
        var text = coordinate;
        var at = text.LastIndexOf('@');
        if (at >= 0) text = text[..at];

        var parts = text.Split(':');
        return parts.Length >= 4 &&
               parts[0] == "net.minecraft" &&
               (parts[1] == "client" || parts[1] == "server") &&
               parts[3] == "mappings";
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    /// <summary>MC ≥ 1.20.5 要 Java 21，更早要 17。</summary>
    private static int RequiredJavaMajor(string minecraftVersion)
    {
        var parts = minecraftVersion.Split(['.', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        var major = parts.Length > 0 && int.TryParse(parts[0], out var parsedMajor) ? parsedMajor : 1;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var parsedMinor) ? parsedMinor : 0;
        var patch = parts.Length > 2 && int.TryParse(parts[2], out var parsedPatch) ? parsedPatch : 0;

        if (major > 1) return 21;
        if (minor > 20) return 21;
        return minor == 20 && patch >= 5 ? 21 : 17;
    }

    /// <summary>NeoForge 47.x 是 1.20.1 的旧布局（<c>net/neoforged/forge</c>），20.x / 21.x 走 <c>neoforge</c>。</summary>
    private static bool IsLegacyLayout(string neoForgeVersion)
    {
        var first = neoForgeVersion.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        return first.Length > 0 && int.TryParse(first[0], out var major) && major >= 40;
    }

    /// <summary>
    /// installer 没给 <c>version</c> 时自己拼的 id。旧布局必须跟真实产物同形
    /// （NeoForge 1.20.1 的版本 id 是 <c>1.20.1-forge-47.1.6</c>，跟 Forge 一样的 <c>&lt;mc&gt;-forge-&lt;ver&gt;</c>），
    /// 否则装成功也认不出来。
    /// </summary>
    private static string LegacyVersionId(string minecraftVersion, string neoForgeVersion, bool legacyLayout) =>
        legacyLayout ? $"{minecraftVersion}-forge-{neoForgeVersion}" : $"neoforge-{neoForgeVersion}";

    /// <summary>可推导的版本 id，用来在下载 7 MB 的 jar 之前判断「是不是已经装过」。</summary>
    private static IEnumerable<string> ExpectedVersionIds(string minecraftVersion, string neoForgeVersion, bool legacyLayout)
    {
        // 首选 installer 真会写出来的那个形状。
        yield return LegacyVersionId(minecraftVersion, neoForgeVersion, legacyLayout);

        // 旧布局再兜两个历史形状：早期实现猜的是 forge-<mc>-<ver>，
        // 也有安装器把 id 写成 neoforge-<ver>。命中哪个都算已装，避免白下 7 MB 的 jar 重跑一遍。
        if (legacyLayout)
        {
            yield return $"forge-{minecraftVersion}-{neoForgeVersion}";
            yield return $"neoforge-{neoForgeVersion}";
        }
        else
        {
            yield return $"forge-{minecraftVersion}-{neoForgeVersion}";
        }
    }

    private static string VersionJsonPath(string gameRoot, string versionId) =>
        Path.Combine(gameRoot, "versions", versionId, versionId + ".json");

    private static void EnsureLauncherProfile(string gameRoot)
    {
        var path = Path.Combine(gameRoot, "launcher_profiles.json");
        if (File.Exists(path)) return;

        // installer 只检查文件存在与 profiles 字段，最小骨架就够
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

    /// <summary>把 installer 输出尾部拼进异常消息；没有预置失败时返回空串。</summary>
    private static string FormatSeedFailures(IReadOnlyList<string> failures)
    {
        if (failures.Count == 0) return string.Empty;

        var preview = string.Join(Environment.NewLine, failures.Take(5).Select(message => "  " + message));
        return Environment.NewLine + $"预置失败的坐标（{failures.Count} 个）：" + Environment.NewLine + preview;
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

    /// <summary>
    /// installer 的 <c>install_profile.json</c> 里我们关心的那部分。
    /// <c>RuntimeLibraries</c> 来自同 jar 的 <c>version.json</c>（装完写进 versions/&lt;id&gt;/ 的运行时库）：
    /// 它和 install_profile 的 libraries 不重叠，1.20.1-47.1.106 是 40 + 34 = 74 个。
    /// </summary>
    internal sealed record InstallProfile(
        string? Version,
        string? MinecraftVersion,
        IReadOnlyList<ProfileLibrary> Libraries,
        IReadOnlyList<string> ProcessorCoordinates,
        IReadOnlyList<string> DataCoordinates,
        IReadOnlyList<ProfileLibrary> RuntimeLibraries);

    /// <summary>一条 <c>libraries[]</c>：坐标 + 下载器给的 url/sha1/size（可能缺）。</summary>
    internal sealed record ProfileLibrary(string Name, string? Url, long Size, string? Sha1, string? Path = null);

    /// <summary>
    /// <c>data</c> 里这些键是 processor 的产出或 installer 自己下载的，预置它们既下不到也会挡住 installer：
    /// <c>MAPPINGS</c>/<c>MERGED_MAPPINGS</c> 由 installertools 从 neoform zip 里抽/合并，
    /// <c>MOJMAPS</c> 由 DOWNLOAD_MOJMAPS 从 Mojang 拉，<c>MC_*</c> 与 <c>PATCHED</c> 是打补丁的中间产物。
    /// </summary>
    private static readonly HashSet<string> ProcessorOutputKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "MAPPINGS",
        "MERGED_MAPPINGS",
        "MOJMAPS",
        "MC_UNPACKED",
        "MC_SLIM",
        "MC_EXTRA",
        "MC_SRG",
        "PATCHED",
    };

}
