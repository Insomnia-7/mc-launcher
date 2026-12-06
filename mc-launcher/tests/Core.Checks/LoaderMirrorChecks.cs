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
