using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.Application.Abstractions;
using Launcher.Domain.Install;
using Launcher.Infrastructure.Http;
using Launcher.Infrastructure.Loaders;

/// <summary>
/// 加载器 maven 镜像（LoaderMirror）的离线检查：候选顺序、逐文件回落、UA、sha1 不符、关闭开关、
/// NeoForge 预置清单与 installer URL 不被镜像化。
/// 全部用假 HttpMessageHandler，不联网。
/// </summary>
internal static class LoaderMirrorChecks
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("loader-mirror-fixture-payload");
    private static readonly string PayloadSha1 = Convert.ToHexString(SHA1.HashData(Payload)).ToLowerInvariant();
    private const string NeoForgeLib = "https://maven.neoforged.net/releases/net/neoforged/fancymodloader/core/47.2.2/core-47.2.2.jar";

    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fangyu-loader-mirror-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var savedInterval = LoaderMirror.Interval;
        LoaderMirror.Interval = TimeSpan.Zero;   // 离线测试不必等 250ms 间隔
        try
        {
            await CandidatesAsync(check, root);
            await FallbackAsync(check, root);
            await Sha1MismatchAsync(check, root);
            await DisabledAsync(check, root);
            await UserAgentAsync(check, root);
            await AbortAsync(check, root);
            await InstallerMirrorAsync(check, root);
            await InstallerCacheAsync(check, root);
            ProfileFixtures(check, root);
            InstallerUrlStaysOfficial(check);
        }
        finally
        {
            LoaderMirror.Interval = savedInterval;
            Launcher.Application.Install.LongPath.DeleteDirectory(root);
        }
    }

    /// <summary>候选顺序：USTC → bmclapi2 → 官方；非加载器 maven 只留官方。</summary>
    private static Task CandidatesAsync(Action<string, bool, string?> check, string root)
    {
        var path = "net/neoforged/fancymodloader/core/47.2.2/core-47.2.2.jar";
        var candidates = LoaderMirror.Candidates(NeoForgeLib, enabled: true);
        check("镜像候选顺序是 USTC → bmclapi2 → 官方",
            candidates.Count == 3 &&
            candidates[0] == LoaderMirror.UstcBase + path &&
            candidates[1] == LoaderMirror.BmclapiBase + path &&
            candidates[2] == NeoForgeLib,
            string.Join(" | ", candidates));

        var forge = LoaderMirror.Candidates("https://maven.minecraftforge.net/net/minecraftforge/asm/9.6/asm-9.6.jar", enabled: true);
        var fabric = LoaderMirror.Candidates("https://maven.fabricmc.net/net/fabricmc/fabric-loader/0.14.22/fabric-loader-0.14.22.jar", enabled: true);
        check("forge / fabric 官方 host 也走同一条镜像链",
            forge[0].StartsWith(LoaderMirror.UstcBase, StringComparison.Ordinal) &&
            fabric[0].StartsWith(LoaderMirror.UstcBase, StringComparison.Ordinal), null);

        var mojang = LoaderMirror.Candidates("https://libraries.minecraft.net/com/google/guava/guava/31.1-jre/guava-31.1-jre.jar", enabled: true);
        check("Mojang 的 libraries CDN 不接镜像（只打官方）",
            mojang.Count == 1 && mojang[0].StartsWith("https://libraries.minecraft.net/", StringComparison.Ordinal), null);
        _ = root;
        return Task.CompletedTask;
    }

    /// <summary>404 → 403 → 官方 200：请求序列与最终文件都要对。</summary>
    private static async Task FallbackAsync(Action<string, bool, string?> check, string root)
    {
        var handler = new Recorder((request, index) => request.RequestUri!.Host switch
        {
            "unicom.mirrors.ustc.edu.cn" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "bmclapi2.bangbang93.com" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => Ok(Payload),
        });
        var file = new MirrorFile("net/neoforged/fancymodloader/core/47.2.2/core-47.2.2.jar", NeoForgeLib, Payload.Length, PayloadSha1);
        var dir = Dir(root, "fallback");
        await new HttpDownloader(new HttpClient(handler)).DownloadAsync([LoaderMirror.Entry(file, enabled: true)], dir);

        var distinct = handler.Requests.Distinct(StringComparer.Ordinal).ToArray();
        var target = Path.Combine(dir, "libraries", "net", "neoforged", "fancymodloader", "core", "47.2.2", "core-47.2.2.jar");
        check("镜像 404 → 403 时逐级回落到官方并落盘",
            distinct.Length == 3 &&
            distinct[0].StartsWith(LoaderMirror.UstcBase, StringComparison.Ordinal) &&
            distinct[1].StartsWith(LoaderMirror.BmclapiBase, StringComparison.Ordinal) &&
            distinct[2] == NeoForgeLib &&
            File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(Payload),
            string.Join(" → ", distinct.Select(Short)));
    }

    /// <summary>sha1 不符也算失败，必须继续回落。</summary>
    private static async Task Sha1MismatchAsync(Action<string, bool, string?> check, string root)
    {
        var wrong = Encoding.UTF8.GetBytes("wrong-bytes-from-mirror");
        var file = new MirrorFile("net/neoforged/fancymodloader/core/47.2.2/core-47.2.2.jar", NeoForgeLib, Payload.Length, PayloadSha1);
        var target = Path.Combine("libraries", "net", "neoforged", "fancymodloader", "core", "47.2.2", "core-47.2.2.jar");

        // ① 只有第一跳坏：应当切到 bmclapi2 就成功，不必打到官方
        var first = new Recorder((request, _) => request.RequestUri!.Host == "unicom.mirrors.ustc.edu.cn" ? Ok(wrong) : Ok(Payload));
        var dirA = Dir(root, "sha1-a");
        await new HttpDownloader(new HttpClient(first)).DownloadAsync([LoaderMirror.Entry(file, enabled: true)], dirA);
        check("镜像字节 sha1 不符时切到下一个候选（不认坏字节）",
            first.Requests.Count >= 2 &&
            first.Requests[1].StartsWith(LoaderMirror.BmclapiBase, StringComparison.Ordinal) &&
            File.Exists(Path.Combine(dirA, target)) && File.ReadAllBytes(Path.Combine(dirA, target)).SequenceEqual(Payload),
            string.Join(" → ", first.Requests.Distinct().Select(Short)));

        // ② 两个镜像都坏：必须回落到官方
        var both = new Recorder((request, _) => request.RequestUri!.Host is "unicom.mirrors.ustc.edu.cn" or "bmclapi2.bangbang93.com" ? Ok(wrong) : Ok(Payload));
        var dirB = Dir(root, "sha1-b");
        await new HttpDownloader(new HttpClient(both)).DownloadAsync([LoaderMirror.Entry(file, enabled: true)], dirB);
        check("两个镜像 sha1 都不符时回落到官方并落盘",
            both.Requests.Contains(NeoForgeLib) &&
            File.Exists(Path.Combine(dirB, target)) && File.ReadAllBytes(Path.Combine(dirB, target)).SequenceEqual(Payload),
            string.Join(" → ", both.Requests.Distinct().Select(Short)));
    }

    /// <summary>关闭镜像：只打官方 URL，且不再有备用地址。</summary>
    private static async Task DisabledAsync(Action<string, bool, string?> check, string root)
    {
        var handler = new Recorder((_, _) => Ok(Payload));
        var file = new MirrorFile("net/neoforged/fancymodloader/core/47.2.2/core-47.2.2.jar", NeoForgeLib, Payload.Length, PayloadSha1);
        var entry = LoaderMirror.Entry(file, enabled: false);
        var dir = Dir(root, "disabled");
        await new HttpDownloader(new HttpClient(handler)).DownloadAsync([entry], dir);

        check("镜像关闭时只打官方地址",
            handler.Requests.Count == 1 && handler.Requests[0] == NeoForgeLib &&
            entry.FallbackUrl is null && entry.AlternateUrls.Count == 0,
            string.Join(" | ", handler.Requests.Select(Short)));
        check("关闭开关识别 off/0/false/no",
            LoaderMirror.IsDisabled("off") && LoaderMirror.IsDisabled(" OFF ") && LoaderMirror.IsDisabled("0") &&
            LoaderMirror.IsDisabled("false") && LoaderMirror.IsDisabled("no") && !LoaderMirror.IsDisabled("on") &&
            !LoaderMirror.IsDisabled(null), null);
    }

    /// <summary>UA 必须是我们自己的标识，不能是 Java/Mozilla 形态（镜像会 403 或返回挑战页）。</summary>
    private static async Task UserAgentAsync(Action<string, bool, string?> check, string root)
    {
        var handler = new Recorder((_, _) => Ok(Payload));
        var file = new MirrorFile("net/neoforged/fancymodloader/core/47.2.2/core-47.2.2.jar", NeoForgeLib, Payload.Length, PayloadSha1);
        await LoaderMirror.CreateDownloader(handler).DownloadAsync([LoaderMirror.Entry(file, enabled: true)], Dir(root, "ua"));
        var agent = handler.Agents.FirstOrDefault() ?? "";
        check("请求 UA 用启动器标识，不是 Java/Mozilla 形态",
            agent.StartsWith("MCLauncher-LoaderMirror/", StringComparison.Ordinal) &&
            !LoaderMirror.IsForbiddenUserAgent(agent),
            agent);
        check("UA 拦截规则覆盖 Java / Mozilla / Wget / 空",
            LoaderMirror.IsForbiddenUserAgent("Java/17.0.7") &&
            LoaderMirror.IsForbiddenUserAgent("Mozilla/5.0 (Windows NT 10.0)") &&
            LoaderMirror.IsForbiddenUserAgent("Wget/1.21.4") &&
            LoaderMirror.IsForbiddenUserAgent("") &&
            !LoaderMirror.IsForbiddenUserAgent(LoaderMirror.UserAgent), LoaderMirror.UserAgent);
    }

    /// <summary>
    /// 连续失败保护：网络整体不可用时要在远小于 74×3 的请求数内给结论，而不是把每个文件都试一遍。
    /// 同时验证：偶发失败（成功夹在中间）不会误判成整体不可用。
    /// </summary>
    private static async Task AbortAsync(Action<string, bool, string?> check, string root)
    {
        var files = Enumerable.Range(0, 74)
            .Select(i => new MirrorFile($"fixture/f/{i}/f-{i}.jar",
                $"https://maven.neoforged.net/releases/fixture/f/{i}/f-{i}.jar", Payload.Length, PayloadSha1))
            .ToArray();

        // ① 全挂：应在 5 个连续失败后中止，错误文案带计数与关闭镜像的提示
        var dead = new Recorder((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        var result = await LoaderMirror.PrefetchAsync(LoaderMirror.CreateDownloader(dead), Dir(root, "abort"), files);
        var message = NeoForgeInstallerRunner.PrefetchFailureMessage("NeoForge", result, files.Length);
        var touched = dead.Requests.Select(FileIndex).Where(i => i >= 0).Distinct().Order().ToArray();
        check("全部失败时连续 5 个就中止，请求数远小于 74×3",
            result.Aborted && result.Failures.Count == LoaderMirror.MaxConsecutiveFailures &&
            result.NotAttempted == files.Length - LoaderMirror.MaxConsecutiveFailures &&
            dead.Requests.Count < 74 * 3 / 2,
            $"aborted={result.Aborted} failures={result.Failures.Count} notAttempted={result.NotAttempted} requests={dead.Requests.Count}");
        check("中止后没有再对剩余文件发请求",
            touched.SequenceEqual(Enumerable.Range(0, LoaderMirror.MaxConsecutiveFailures)),
            string.Join(",", touched));
        check("错误文案带 N/74 计数、提前中止说明与关闭镜像提示",
            message.Contains($"5/{files.Length} 个库") &&
            message.Contains("已提前中止") && message.Contains("MCLAUNCHER_LOADER_MIRROR=off"),
            message.ReplaceLineEndings(" ⏎ "));

        // ② 失败—成功—失败交替：连续计数被重置，不应中止
        var mixed = new Recorder((request, _) =>
        {
            var index = FileIndex(request.RequestUri!.ToString());
            return index >= 0 && index % 2 == 0 ? new HttpResponseMessage(HttpStatusCode.NotFound) : Ok(Payload);
        });
        var alternating = files.Take(10).ToArray();
        var mixedResult = await LoaderMirror.PrefetchAsync(LoaderMirror.CreateDownloader(mixed), Dir(root, "alternate"), alternating);
        check("失败—成功交替时不中止，成功的照常落盘",
            !mixedResult.Aborted && mixedResult.Seeded == 5 && mixedResult.Failures.Count == 5,
            $"aborted={mixedResult.Aborted} seeded={mixedResult.Seeded} failures={mixedResult.Failures.Count} requests={mixed.Requests.Count}");
        Console.WriteLine($"[info] 连续失败中止：requests={dead.Requests.Count} failures={result.Failures.Count} notAttempted={result.NotAttempted}；交替：seeded={mixedResult.Seeded} failures={mixedResult.Failures.Count} requests={mixed.Requests.Count}");
    }

    /// <summary>从 URL 里取夹具文件序号（fixture/f/&lt;i&gt;/f-&lt;i&gt;.jar）；认不出返回 -1。</summary>
    private static int FileIndex(string url)
    {
        var match = System.Text.RegularExpressions.Regex.Match(url, @"fixture/f/(\d+)/");
        return match.Success && int.TryParse(match.Groups[1].Value, out var index) ? index : -1;
    }
    /// <summary>NeoForge 预置清单：profile 40 + version.json 34 = 74，每项带 sha1、指向加载器 maven。</summary>
    private static void ProfileFixtures(Action<string, bool, string?> check, string root)
    {
        var jar = Path.Combine(root, "neoforge-installer-fixture.jar");
        using (var zip = ZipFile.Open(jar, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "install_profile.json", ProfileJson(40, "profile"));
            WriteEntry(zip, "version.json", ProfileJson(34, "runtime"));
        }

        var profile = NeoForgeInstallerRunner.ReadInstallProfile(jar);
        if (profile is null) { check("NeoForge 安装输入夹具可解析", false, jar); return; }
        var files = NeoForgeInstallerRunner.LibraryFiles(profile);
        check("NeoForge 预置清单 = profile 40 + version.json 34 = 74 项",
            files.Count == 74 && profile.Libraries.Count == 40 && profile.RuntimeLibraries.Count == 34,
            $"{files.Count}（profile={profile.Libraries.Count} runtime={profile.RuntimeLibraries.Count}）");
        check("预置清单每项都带 sha1 且落在加载器 maven 上",
            files.All(f => !string.IsNullOrWhiteSpace(f.Sha1) && LoaderMirror.MirrorPath(f.OfficialUrl) is not null),
            string.Join(" | ", files.Take(2).Select(f => f.OfficialUrl)));
        check("预置项的镜像 URL 都指向镜像基址",
            files.All(f => LoaderMirror.Candidates(f.OfficialUrl, enabled: true)[0].StartsWith(LoaderMirror.UstcBase, StringComparison.Ordinal)), null);
    }

    /// <summary>installer jar 必须仍是官方 host（镜像那份是同版本不同 build）。</summary>
    private static void InstallerUrlStaysOfficial(Action<string, bool, string?> check)
    {
        var legacy = NeoForgeInstallerRunner.InstallerUrl("1.20.1", "47.1.106", legacyLayout: true, "forge-1.20.1-47.1.106-installer.jar");
        var modern = NeoForgeInstallerRunner.InstallerUrl("1.21.1", "21.1.22", legacyLayout: false, "neoforge-21.1.22-installer.jar");
        check("NeoForge installer jar 仍走官方 host，不被镜像化",
            legacy.StartsWith("https://maven.neoforged.net/releases/", StringComparison.Ordinal) &&
            modern.StartsWith("https://maven.neoforged.net/releases/", StringComparison.Ordinal) &&
            !legacy.Contains("unicom", StringComparison.OrdinalIgnoreCase) &&
            !legacy.Contains("bmclapi", StringComparison.OrdinalIgnoreCase) &&
            !modern.Contains("bmclapi", StringComparison.OrdinalIgnoreCase),
            legacy);
    }

    /// <summary>
    /// installer jar 的取得顺序：官方优先，失败才走「已验证清单」的镜像兜底（双校验）。
    /// 六种情况都不联网：官方成功 / 镜像通过 / 整包 sha1 不符 / profile 不符 / 无清单 / 镜像关闭。
    /// </summary>
    private static async Task InstallerMirrorAsync(Action<string, bool, string?> check, string root)
    {
        var officialUrl = "https://maven.neoforged.net/releases/net/neoforged/forge/1.20.1-47.1.106/forge-1.20.1-47.1.106-installer.jar";
        const string jarName = "test-installer.jar";
        var profileJson = """{"version":"1.20.1-forge-47.1.106","minecraft":"1.20.1","libraries":[]}""";
        var jar = InstallerJar(profileJson);
        var pin = new LoaderInstallerPins.Pin("1.20.1-47.1.106", Sha1(Encoding.UTF8.GetBytes("official-build-3.0.24-not-this-fixture")), [Sha1(jar)], Sha1(Encoding.UTF8.GetBytes(profileJson)), "test fixture");

        // ① 官方成功 → 完全不碰镜像
        var officialOnly = new Recorder((_, _) => Ok(jar));
        var okDir = Dir(root, "installer-official");
        var okResult = await NeoForgeInstallerRunner.AcquireInstallerAsync(new HttpDownloader(new HttpClient(officialOnly)),
            officialUrl, jarName, okDir, pin.VersionId, pin, mirrorEnabled: true, null, CancellationToken.None);
        check("官方 installer 可用时不触碰镜像",
            okResult.Origin == NeoForgeInstallerRunner.InstallerOrigin.Official && okResult.Warn is null &&
            officialOnly.Requests.All(u => !u.Contains("unicom", StringComparison.OrdinalIgnoreCase) && !u.Contains("bmclapi", StringComparison.OrdinalIgnoreCase)),
            string.Join(" | ", officialOnly.Requests.Select(Short)));

        // ② 官方失败 + 镜像双校验通过 → 用镜像并产生 warn
        var fallback = new Recorder((request, _) => IsOfficial(request.RequestUri!.Host) ? new HttpResponseMessage(HttpStatusCode.NotFound) : Ok(jar));
        var mirrorDir = Dir(root, "installer-mirror");
        var mirrorResult = await NeoForgeInstallerRunner.AcquireInstallerAsync(new HttpDownloader(new HttpClient(fallback)),
            officialUrl, jarName, mirrorDir, pin.VersionId, pin, mirrorEnabled: true, null, CancellationToken.None);
        var landed = Path.Combine(mirrorDir, jarName);
        check("官方失败时用镜像 installer，并产生审计 warn",
            mirrorResult.Origin == NeoForgeInstallerRunner.InstallerOrigin.Mirror &&
            mirrorResult.Warn?.Contains(Sha1(jar), StringComparison.OrdinalIgnoreCase) == true &&
            mirrorResult.Warn.Contains("3.0.20", StringComparison.Ordinal) &&
            File.Exists(landed) && Sha1(File.ReadAllBytes(landed)) == Sha1(jar),
            mirrorResult.Warn);

        // ③ 镜像整包 sha1 不符 → 拒绝，错误里带期望 sha1 与「镜像可能已更新」
        var wrongBytes = new Recorder((request, _) => IsOfficial(request.RequestUri!.Host) ? new HttpResponseMessage(HttpStatusCode.NotFound) : Ok(Encoding.UTF8.GetBytes("not-the-pinned-installer")));
        var rejectMessage = await CaptureAsync(() => NeoForgeInstallerRunner.AcquireInstallerAsync(
            new HttpDownloader(new HttpClient(wrongBytes)), officialUrl, jarName, Dir(root, "installer-bad-sha1"), pin.VersionId, pin, true, null, CancellationToken.None));
        check("镜像整包 sha1 不符时拒绝，错误带期望 sha1 与更新提示",
            rejectMessage.Contains(pin.AllowedSha1[0], StringComparison.OrdinalIgnoreCase) &&
            rejectMessage.Contains("镜像可能已更新", StringComparison.Ordinal),
            rejectMessage.ReplaceLineEndings(" ⏎ "));

        // ④ 整包 sha1 对但 install_profile.json 不符 → 拒绝
        var wrongProfilePin = pin with { InstallProfileSha1 = Sha1(Encoding.UTF8.GetBytes("{}")) };
        var profileReject = await CaptureAsync(() => NeoForgeInstallerRunner.AcquireInstallerAsync(
            new HttpDownloader(new HttpClient(fallback)), officialUrl, jarName, Dir(root, "installer-bad-profile"), pin.VersionId, wrongProfilePin, true, null, CancellationToken.None));
        check("整包对但 install_profile.json 不符时拒绝",
            profileReject.Contains(wrongProfilePin.InstallProfileSha1, StringComparison.OrdinalIgnoreCase) &&
            profileReject.Contains("install_profile.json", StringComparison.Ordinal),
            profileReject.ReplaceLineEndings(" ⏎ "));

        // ⑤ 版本不在清单 → 不走镜像，报「需要代理」
        var noPin = new Recorder((request, _) => IsOfficial(request.RequestUri!.Host) ? new HttpResponseMessage(HttpStatusCode.NotFound) : Ok(jar));
        var noPinMessage = await CaptureAsync(() => NeoForgeInstallerRunner.AcquireInstallerAsync(
            new HttpDownloader(new HttpClient(noPin)), officialUrl, jarName, Dir(root, "installer-no-pin"), "9.9.9", null, true, null, CancellationToken.None));
        check("版本不在已验证清单时不尝试镜像，报需要代理",
            noPinMessage.Contains("maven.neoforged.net", StringComparison.Ordinal) &&
            noPinMessage.Contains("代理", StringComparison.Ordinal) &&
            noPin.Requests.All(u => !u.Contains("unicom", StringComparison.OrdinalIgnoreCase) && !u.Contains("bmclapi", StringComparison.OrdinalIgnoreCase)),
            noPinMessage.ReplaceLineEndings(" ⏎ "));

        // ⑥ MIRROR=off → 任何情况都不尝试镜像
        var disabled = new Recorder((request, _) => IsOfficial(request.RequestUri!.Host) ? new HttpResponseMessage(HttpStatusCode.NotFound) : Ok(jar));
        var disabledMessage = await CaptureAsync(() => NeoForgeInstallerRunner.AcquireInstallerAsync(
            new HttpDownloader(new HttpClient(disabled)), officialUrl, jarName, Dir(root, "installer-disabled"), pin.VersionId, pin, mirrorEnabled: false, null, CancellationToken.None));
        check("镜像关闭时即使有清单也不尝试镜像",
            disabledMessage.Contains("maven.neoforged.net", StringComparison.Ordinal) &&
            disabled.Requests.All(u => !u.Contains("unicom", StringComparison.OrdinalIgnoreCase) && !u.Contains("bmclapi", StringComparison.OrdinalIgnoreCase)),
            disabledMessage.ReplaceLineEndings(" ⏎ "));
    }

    private static bool IsOfficial(string host) => host is "maven.neoforged.net";

    /// <summary>跑一次并取异常文案（不抛给调用方）。</summary>
    private static async Task<string> CaptureAsync(Func<Task<NeoForgeInstallerRunner.InstallerAcquisition>> action)
    {
        try { await action(); return string.Empty; }
        catch (Exception ex) { return ex.Message + (ex.InnerException is { } inner ? " ⏎ 原因：" + inner.Message : ""); }
    }

    /// <summary>
    /// 缓存复用也要过钉住校验：正确 → 复用且不下载；被换字节 → 丢弃重取；profile 被篡改 → 丢弃重取；
    /// 版本不在清单 → 保持旧行为（信任缓存）。
    /// </summary>
    private static async Task InstallerCacheAsync(Action<string, bool, string?> check, string root)
    {
        var officialUrl = "https://maven.neoforged.net/releases/net/neoforged/forge/1.20.1-47.1.106/forge-1.20.1-47.1.106-installer.jar";
        const string jarName = "test-installer.jar";
        var profileJson = """{"version":"1.20.1-forge-47.1.106","minecraft":"1.20.1","libraries":[]}""";
        var good = InstallerJar(profileJson);
        var other = InstallerJar(profileJson, marker: "tampered");
        var otherProfile = InstallerJar(profileJson + " ");
        var pin = new LoaderInstallerPins.Pin("1.20.1-47.1.106", Sha1(Encoding.UTF8.GetBytes("official-3.0.24")),
            [Sha1(good), Sha1(otherProfile)], Sha1(Encoding.UTF8.GetBytes(profileJson)), "cache fixture");

        async Task<NeoForgeInstallerRunner.InstallerAcquisition> Run(string name, Recorder recorder, LoaderInstallerPins.Pin? pinUsed)
        {
            var dir = Dir(root, name);
            Directory.CreateDirectory(dir);
            return await NeoForgeInstallerRunner.AcquireInstallerAsync(new HttpDownloader(new HttpClient(recorder)),
                officialUrl, jarName, dir, "1.20.1-47.1.106", pinUsed, mirrorEnabled: true, null, CancellationToken.None);
        }

        // ① 缓存内容正确 → 复用，不触发任何请求
        var okDir = Dir(root, "cache-ok");
        Directory.CreateDirectory(okDir);
        File.WriteAllBytes(Path.Combine(okDir, jarName), good);
        var okRecorder = new Recorder((_, _) => Ok(good));
        var okResult = await Run("cache-ok", okRecorder, pin);
        check("缓存里的 installer 校验通过时直接复用，不重新下载",
            okResult.Origin == NeoForgeInstallerRunner.InstallerOrigin.Official && okResult.Warn is null &&
            okRecorder.Requests.Count == 0 && File.ReadAllBytes(Path.Combine(okDir, jarName)).SequenceEqual(good),
            $"requests={okRecorder.Requests.Count} warn={okResult.Warn}");

        // ② 缓存被换成不同字节 → 丢弃 + 重新获取（官方这次给正确的那份）
        var badDir = Dir(root, "cache-bad");
        Directory.CreateDirectory(badDir);
        File.WriteAllBytes(Path.Combine(badDir, jarName), other);
        var badRecorder = new Recorder((_, _) => Ok(good));
        var badResult = await Run("cache-bad", badRecorder, pin);
        check("缓存整包字节不对时丢弃并重新获取",
            badResult.Origin == NeoForgeInstallerRunner.InstallerOrigin.Official &&
            badResult.Warn?.Contains("已丢弃", StringComparison.Ordinal) == true &&
            badRecorder.Requests.Count == 1 &&
            File.ReadAllBytes(Path.Combine(badDir, jarName)).SequenceEqual(good),
            badResult.Warn);

        // ③ 整包在允许集合里但 install_profile.json 被篡改 → 丢弃 + 重新获取
        var tamperedDir = Dir(root, "cache-profile");
        Directory.CreateDirectory(tamperedDir);
        File.WriteAllBytes(Path.Combine(tamperedDir, jarName), otherProfile);
        var tamperedRecorder = new Recorder((_, _) => Ok(good));
        var tamperedResult = await Run("cache-profile", tamperedRecorder, pin);
        check("缓存 install_profile.json 被篡改时丢弃并重新获取",
            tamperedResult.Origin == NeoForgeInstallerRunner.InstallerOrigin.Official &&
            tamperedResult.Warn?.Contains("install_profile.json", StringComparison.Ordinal) == true &&
            tamperedRecorder.Requests.Count == 1 &&
            File.ReadAllBytes(Path.Combine(tamperedDir, jarName)).SequenceEqual(good),
            tamperedResult.Warn);

        // ④ 版本不在清单 → 保持旧行为（信任缓存，不校验、不下载）
        var unpinnedDir = Dir(root, "cache-unpinned");
        Directory.CreateDirectory(unpinnedDir);
        File.WriteAllBytes(Path.Combine(unpinnedDir, jarName), other);
        var unpinnedRecorder = new Recorder((_, _) => Ok(good));
        var unpinnedResult = await Run("cache-unpinned", unpinnedRecorder, null);
        check("版本不在钉住清单时保持旧行为（信任缓存，不校验）",
            unpinnedResult.Origin == NeoForgeInstallerRunner.InstallerOrigin.Official &&
            unpinnedResult.Warn is null && unpinnedRecorder.Requests.Count == 0 &&
            File.ReadAllBytes(Path.Combine(unpinnedDir, jarName)).SequenceEqual(other),
            $"requests={unpinnedRecorder.Requests.Count}");
    }

    /// <summary>造一个最小 installer jar：MANIFEST + install_profile.json（可选加一个不同内容的条目改整包哈希）。</summary>
    private static byte[] InstallerJar(string profileJson, string? marker = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = new StreamWriter(zip.CreateEntry("META-INF/MANIFEST.MF").Open()))
                manifest.Write("Manifest-Version: 1.0\n");
            using (var profile = new StreamWriter(zip.CreateEntry("install_profile.json").Open()))
                profile.Write(profileJson);
            if (marker is not null)
            {
                using var extra = new StreamWriter(zip.CreateEntry("marker.txt").Open());
                extra.Write(marker);
            }
        }
        return buffer.ToArray();
    }

    private static string Sha1(byte[] bytes) => Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();

    private static string ProfileJson(int count, string prefix) => JsonSerializer.Serialize(new
    {
        version = "1.20.1-forge-47.1.106",
        minecraft = "1.20.1",
        libraries = Enumerable.Range(0, count).Select(i => new
        {
            name = $"fixture:{prefix}:{i}",
            downloads = new
            {
                artifact = new
                {
                    path = $"fixture/{prefix}/{i}/{prefix}-{i}.jar",
                    url = $"https://maven.neoforged.net/releases/fixture/{prefix}/{i}/{prefix}-{i}.jar",
                    sha1 = new string((char)('a' + i % 6), 40),
                    size = 1024 + i,
                },
            },
        }),
    });

    private static void WriteEntry(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(text);
    }

    private static HttpResponseMessage Ok(byte[] payload)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        response.Content.Headers.ContentLength = payload.Length;
        return response;
    }

    private static string Dir(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Short(string url)
    {
        var trimmed = url.Replace("https://", "", StringComparison.Ordinal);
        return trimmed.Length <= 46 ? trimmed : trimmed[..46] + "…";
    }

    /// <summary>记录请求序列与 UA；按 host 给应答。</summary>
    private sealed class Recorder(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _index;
        public List<string> Requests { get; } = [];
        public List<string> Agents { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.ToString());
            Agents.Add(request.Headers.UserAgent.ToString());
            return Task.FromResult(respond(request, _index++));
        }
    }
}
