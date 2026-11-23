using System.Diagnostics;
using System.IO.Compression;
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

    private static bool IsInstallerJar(string path)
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

    public static void RemoveFailedVersionJson(Process process, string path)
    {
        // The installer can write the version JSON before its patch processors finish.
        if (!process.HasExited || process.ExitCode == 0) return;
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }
}
