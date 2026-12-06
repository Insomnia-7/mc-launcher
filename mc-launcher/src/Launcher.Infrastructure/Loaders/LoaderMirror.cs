using System.Security.Cryptography;
using Launcher.Application.Abstractions;
using Launcher.Domain.Install;

namespace Launcher.Infrastructure.Loaders;

/// <summary>一条待预置的 maven 文件：官方 URL + 校验信息。</summary>
public sealed record MirrorFile(string MavenPath, string OfficialUrl, long Size, string? Sha1);

/// <summary>预置结果：成功/跳过/失败明细。失败不抛异常，由调用方决定是不是致命。</summary>
/// <param name="Aborted">连续失败达到阈值、提前中止（剩余文件没再尝试）。</param>
/// <param name="NotAttempted">提前中止时没试过的文件数。</param>
public sealed record MirrorPrefetchResult(int Seeded, int Skipped, IReadOnlyList<string> Failures,
    bool Aborted = false, int NotAttempted = 0)
{
    public int Total => Seeded + Skipped + Failures.Count + NotAttempted;
}

/// <summary>
/// 加载器 maven 的国内镜像：USTC BMCLAPI 优先、bmclapi2 备用、官方兜底，逐文件回落 + sha1 校验。
///
/// 背景（t17 侦察 + t18 spike）：maven.neoforged.net 在本机 DNS 被投毒、TCP 黑洞，直连必失败；
/// 三个加载器 maven（forge / neoforged / fabric）的产物在 <c>unicom.mirrors.ustc.edu.cn/bmclapi/</c>
/// 上都能按官方路径取到且字节一致，所以安装器与预置下载都优先走它。
///
/// 两个必须记住的坑：
/// 1) 镜像对 <c>Java/&lt;ver&gt;</c> 与短 <c>Mozilla</c> 的 UA 会返回 403 或挑战页，我们自己的 UA 才放行；
/// 2) bmclapi2 的 <c>/maven/</c> 只是 302 到 USTC，多一跳且有更紧的速率限制（X-RateLimit-Limit-short: 10），
///    所以只当备用。
/// </summary>
public static class LoaderMirror
{
    /// <summary>我们自己的 UA：镜像拒绝 Java/Mozilla 形态的 UA，这里用启动器标识。</summary>
    public const string UserAgent = "MCLauncher-LoaderMirror/1.0";

    public const string UstcBase = "https://unicom.mirrors.ustc.edu.cn/bmclapi/";
    public const string BmclapiBase = "https://bmclapi2.bangbang93.com/maven/";

    /// <summary>镜像基址，按优先级排列（不含官方）。</summary>
    public static readonly IReadOnlyList<string> Bases = [UstcBase, BmclapiBase];

    /// <summary>串行预置时每条之间的间隔：镜像按出口 IP 限流，250ms 足够跑满带宽又不触发 429。</summary>
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// 连续多少个文件下载失败就判定「网络整体不可用」并提前中止。默认 5：
    /// 单个文件要依次试 USTC / bmclapi2 / 官方，3 次重试 × TCP 超时最坏 ~60s，
    /// 5 个连续失败 ≈ 5 分钟就能给用户结论，而不是把 74 个文件挨个试到一小时。
    /// </summary>
    public static int MaxConsecutiveFailures { get; set; } = 5;

    /// <summary>关闭开关：环境变量 <c>MCLAUNCHER_LOADER_MIRROR=off/0/false/no</c> 时只打官方地址（排障用）。</summary>
    public const string EnvironmentVariable = "MCLAUNCHER_LOADER_MIRROR";

    public static bool Enabled => !IsDisabled(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public static bool IsDisabled(string? value) =>
        value?.Trim().ToLowerInvariant() is "off" or "0" or "false" or "no";

    /// <summary>
    /// 镜像会 403 或给挑战页的 UA 形态：HttpURLConnection 默认的 <c>Java/&lt;ver&gt;</c>、短 <c>Mozilla</c>、
    /// <c>Wget</c>、空 UA。我们的下载走共享 HttpClient（UA = BuildInfo 名/版本），不在这个集合里。
    /// </summary>
    public static bool IsForbiddenUserAgent(string? userAgent) =>
        string.IsNullOrWhiteSpace(userAgent) ||
        userAgent.StartsWith("Java", StringComparison.OrdinalIgnoreCase) ||
        userAgent.StartsWith("Mozilla", StringComparison.OrdinalIgnoreCase) ||
        userAgent.StartsWith("Wget", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 隔离场景（测试、独立预置）用的客户端：强制带上我们的 UA，避开镜像对 Java/Mozilla UA 的拦截。
    /// 生产路径复用共享 HttpClient（UA 由 BuildInfo 决定），两者都是自家标识。
    /// </summary>
    public static HttpClient CreateHttpClient(HttpMessageHandler? handler = null)
    {
        var client = handler is null
            ? Http.HttpClientFactory.Create(UserAgent, TimeSpan.FromSeconds(100))
            : new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(100) };
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    /// <summary>隔离场景用的下载器：并发 1（镜像按出口 IP 限流，串行最稳）。</summary>
    public static Http.HttpDownloader CreateDownloader(HttpMessageHandler? handler = null) =>
        new(CreateHttpClient(handler), new Http.DownloadOptions(MaxConcurrency: 1));

    /// <summary>三个加载器 maven 的官方基址；命中就把后面的相对路径接到镜像基址上。</summary>
    private static readonly string[] LoaderMavens =
    [
        "https://maven.minecraftforge.net/",
        "https://maven.neoforged.net/releases/",
        "https://maven.fabricmc.net/",
    ];

    /// <summary>官方 URL → 镜像相对路径；不是加载器 maven（例如 Mojang 的 libraries CDN）返回 null。</summary>
    public static string? MirrorPath(string officialUrl)
    {
        ArgumentNullException.ThrowIfNull(officialUrl);
        foreach (var baseUrl in LoaderMavens)
            if (officialUrl.StartsWith(baseUrl, StringComparison.OrdinalIgnoreCase))
                return officialUrl[baseUrl.Length..];
        return null;
    }

    /// <summary>
    /// 一条官方 URL 的候选顺序：USTC → bmclapi2 → 官方。
    /// 镜像关掉、或不是加载器 maven 时只剩官方。
    /// </summary>
    public static IReadOnlyList<string> Candidates(string officialUrl, bool? enabled = null)
    {
        var path = MirrorPath(officialUrl);
        if (path is null || !(enabled ?? Enabled)) return [officialUrl];
        return [UstcBase + path, BmclapiBase + path, officialUrl];
    }

    /// <summary>
    /// 把一条 maven 文件变成带回落链的下载项：Url=USTC，FallbackUrl=bmclapi2，AlternateUrls=[官方]。
    /// 下载器按这个顺序逐条试（含 sha1 校验失败），单个文件坏掉不会拖死整批。
    /// </summary>
    public static DownloadEntry Entry(MirrorFile file, bool? enabled = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        var candidates = Candidates(file.OfficialUrl, enabled);
        var relative = Path.Combine("libraries", file.MavenPath.Replace('/', Path.DirectorySeparatorChar));
        if (candidates.Count == 1)
            return new DownloadEntry(candidates[0], relative, file.Size, file.Sha1, DownloadKind.Library);
        return new DownloadEntry(candidates[0], relative, file.Size, file.Sha1, DownloadKind.Library, candidates[1])
        {
            AlternateUrls = [candidates[^1]],
        };
    }

    /// <summary>
    /// 串行预置：逐个文件走一遍候选链，已存在且 sha1 匹配的直接跳过。
    /// 并发固定为 1（每轮只发一个 DownloadAsync），文件之间按 <see cref="Interval"/> 间隔。
    ///
    /// 连续失败保护：网络整体不可用时（镜像全挂 + 官方也被墙），每个文件都要走完
    /// 「3 次重试 × TCP 超时」，74 个文件能把用户卡近一小时。所以连续
    /// <see cref="MaxConsecutiveFailures"/> 个文件失败就提前中止；只要中间成功一次（含跳过）就清零。
    /// 偶发单文件失败不会触发。
    /// </summary>
    public static async Task<MirrorPrefetchResult> PrefetchAsync(
        IDownloader downloader,
        string gameRoot,
        IReadOnlyList<MirrorFile> files,
        IProgress<ModpackImportProgress>? progress = null,
        string stage = "预置加载器依赖",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(downloader);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameRoot);
        ArgumentNullException.ThrowIfNull(files);

        var enabled = Enabled;
        var seeded = 0;
        var skipped = 0;
        var failures = new List<string>();
        var consecutiveFailures = 0;

        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            var target = Path.Combine(gameRoot, "libraries", file.MavenPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(target) && await MatchesAsync(target, file.Sha1, ct).ConfigureAwait(false))
            {
                skipped++;
                consecutiveFailures = 0;
                continue;
            }

            progress?.Report(ModpackImportProgress.Of(stage, files.Count == 0 ? 0 : i * 100.0 / files.Count, file.MavenPath));
            try
            {
                await downloader.DownloadAsync([Entry(file, enabled)], gameRoot, null, ct).ConfigureAwait(false);
                seeded++;
                consecutiveFailures = 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单个文件失败只记录，交给调用方判断是否致命（installer 可能自己能补下）
                failures.Add($"{file.MavenPath}：{ex.Message}");
                consecutiveFailures++;
                if (consecutiveFailures >= MaxConsecutiveFailures)
                {
                    var notAttempted = files.Count - i - 1;
                    return new MirrorPrefetchResult(seeded, skipped, failures, Aborted: true, NotAttempted: notAttempted);
                }
            }

            if (Interval > TimeSpan.Zero) await Task.Delay(Interval, ct).ConfigureAwait(false);
        }

        return new MirrorPrefetchResult(seeded, skipped, failures);
    }

    private static async Task<bool> MatchesAsync(string path, string? sha1, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sha1)) return true;
        try
        {
            await using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false));
            return string.Equals(actual, sha1, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
