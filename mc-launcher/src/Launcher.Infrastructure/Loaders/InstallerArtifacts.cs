using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Launcher.Application.Abstractions;
using Launcher.Domain.Install;

namespace Launcher.Infrastructure.Loaders;

internal static class InstallerArtifacts
{
    public static async Task EnsureJarAsync(IDownloader downloader, string url, string jarName,
        string cacheDirectory, string loader, IProgress<ModpackImportProgress>? progress, CancellationToken ct)
    {
        var jarPath = Path.Combine(cacheDirectory, jarName);
        if (IsInstallerJar(jarPath)) return;
        File.Delete(jarPath);

        progress?.Report(ModpackImportProgress.Of($"下载 {loader} installer", 0, url));
        await downloader.DownloadAsync([new DownloadEntry(url, jarName, 0, null, DownloadKind.Library)],
            cacheDirectory, null, ct).ConfigureAwait(false);

        if (IsInstallerJar(jarPath)) return;
        File.Delete(jarPath);
        throw new InvalidDataException($"{loader} installer 下载内容无效：{jarPath}");
    }

    /// <summary>盘上这份是不是一个「看起来像 installer」的 jar（MANIFEST + install_profile.json）。缓存复用判定要用。</summary>
    internal static bool IsInstallerJar(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var archive = ZipFile.OpenRead(path);
            if (archive.GetEntry("META-INF/MANIFEST.MF") is null ||
                archive.GetEntry("install_profile.json") is not { } profile) return false;
            using var stream = profile.Open();
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// 盘上这份版本描述文件是不是 <paramref name="versionId"/> 的可用安装。
    /// 老实现只看 <see cref="File.Exists(string)"/>，所以 installer 半途写下的空 JSON、或者别的版本 id
    /// 留下的残骸都能冒充「已安装」，装完直接起不来。
    /// </summary>
    public static bool HasVersionJson(string path, string versionId)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = File.OpenRead(path);
            using var json = JsonDocument.Parse(stream);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                id.GetString() == versionId;
        }
        // 存在性检查和打开之间被删掉：确实没有可用文件
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        // 内容不是 JSON：确实是坏的，允许重装覆盖
        catch (JsonException) { return false; }
        // 被别的进程占着读（杀软扫描、启动器自己正在读）：解析不了不等于坏。
        // 按「盘上有就算已安装」处理，保住老 File.Exists 的语义 ——
        // 绝不能因为读不到就把它当坏文件删掉。
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// 安装前的版本描述文件快照：是否存在 + 内容指纹。
    /// 用来区分「本次安装自己写坏的文件」和「盘上原本就有的别人的文件」——只有前者可以删。
    /// </summary>
    public readonly record struct VersionJsonState(bool Exists, string? Fingerprint)
    {
        /// <summary>取快照。文件在但读不出来时 <see cref="Fingerprint"/> 为 null：调用方据此不敢删。</summary>
        public static VersionJsonState Capture(string path)
        {
            try
            {
                if (!File.Exists(path)) return new VersionJsonState(false, null);
                using var stream = File.OpenRead(path);
                return new VersionJsonState(true, Convert.ToHexString(SHA256.HashData(stream)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new VersionJsonState(true, null);
            }
        }

        /// <summary>这份文件是不是本次安装写出来的（安装前不存在，或内容已被改写）。</summary>
        public bool ProducedByThisAttempt(VersionJsonState after) =>
            after.Exists && (!Exists ||
                (Fingerprint is { } before && after.Fingerprint is { } current && current != before));
    }

    /// <summary>
    /// installer 退出码是 0 但产物不可用（没写、写坏、写成别的版本 id）时给一句能照着做的错误，
    /// 并且只清掉本次安装自己写出来的那份坏文件：盘上原有的、这次没动过的文件留着不动。
    /// </summary>
    public static void CheckInstalledVersion(string loader, string versionId, string path, VersionJsonState before)
    {
        if (HasVersionJson(path, versionId)) return;

        var after = VersionJsonState.Capture(path);
        if (before.ProducedByThisAttempt(after)) TryDelete(path);

        var leftover = after.Exists && !before.ProducedByThisAttempt(after)
            ? $"（盘上原有的 {Path.GetFileName(path)} 不是本次安装写的，已原样保留）"
            : string.Empty;
        throw new InvalidDataException(
            $"{loader} 安装器已退出，但未生成可用的版本描述文件 {versionId}.json。请重试安装。{leftover}");
    }

    /// <summary>
    /// installer 失败时清掉它写下的半成品。同样只清本次写的：失败前就在盘上的文件不是我们的。
    /// </summary>
    public static void RemoveFailedVersionJson(Process process, string path, VersionJsonState before)
    {
        // The installer can write the version JSON before its patch processors finish.
        if (!process.HasExited || process.ExitCode == 0) return;
        if (!File.Exists(path)) return;

        // 安装前就存在且内容没变 = 别人的文件（也说明 installer 根本没写到它），不动。
        var after = VersionJsonState.Capture(path);
        if (before.ProducedByThisAttempt(after)) TryDelete(path);
    }

    private static void TryDelete(string path)
    {
        // 删不掉（被占用 / 权限）不该盖掉调用方正在抛的那条更有用的错误。
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
