using System.Security.Cryptography;
using Launcher.Application.Diagnostics;
using Launcher.Application.Experience;
using Launcher.Application.Install;
using Launcher.Application.Operations;

namespace Launcher.Application.Instances;

public sealed record ExternalGameImportPreview(string Version, string Destination, IReadOnlyList<string> Worlds, long Bytes, long? AvailableBytes)
{
    public void EnsureSpace()
    {
        if (AvailableBytes is { } free && free < Bytes)
            throw new IOException($"目标磁盘空间不足。预计需要 {DiskSpaceProbe.Megabytes(Bytes)}，当前可用 {DiskSpaceProbe.Megabytes(free)}。请选择其他空文件夹。");
    }
}

public sealed record ExternalGameCopyProgress(string File, int Percent);

/// <summary>Copy a reviewed external layout into an empty library. Never writes into the source.</summary>
public static class ExternalGameImport
{
    private static readonly HashSet<string> ExcludedRuntimeEntries = new(["versions", "assets", "libraries", "instances", ".cache", "PCL", "HMCL", "natives"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ExcludedAccountFiles = new(["launcher_profiles.json", "launcher_accounts.json", "accounts.json", "account.json"], StringComparer.OrdinalIgnoreCase);
    private sealed record ImportFile(string Source, string Relative, long Length);

    public static ExternalGameImportPreview Preview(string source, string version, string runtime, string destination, CancellationToken ct = default) =>
        Plan(source, version, runtime, destination, ct).Preview;

    private static (ExternalGameImportPreview Preview, List<ImportFile> Files) Plan(string source, string version, string runtime, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        source = Path.GetFullPath(source); runtime = Path.GetFullPath(runtime); destination = Path.GetFullPath(destination);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = source.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!GameLibraryDiscovery.Versions(source).Contains(version)) throw new InvalidDataException("版本清单不可用。");
        if (!runtime.Equals(source, comparison) && !runtime.StartsWith(prefix, comparison)) throw new InvalidDataException("运行目录必须位于来源游戏库内。");
        if (!Directory.Exists(runtime)) throw new DirectoryNotFoundException("原运行目录不存在。");
        if (destination.Equals(source, comparison) || destination.StartsWith(prefix, comparison) || source.StartsWith(destination.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("来源与目标必须是互不包含的目录。");
        ExperienceFiles.RejectLinks(source); ExperienceFiles.RejectLinks(runtime); ExperienceFiles.RejectLinks(destination);
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any()) throw new IOException("请选择空文件夹，避免覆盖已有游戏。");
        var files = new List<ImportFile>();
        void Add(string file, string relative)
        {
            ct.ThrowIfCancellationRequested();
            files.Add(new ImportFile(file, relative, new FileInfo(file).Length));
        }
        foreach (var name in new[] { "versions", "assets", "libraries" })
        {
            var directory = Path.Combine(source, name);
            foreach (var file in ExperienceFiles.Files(directory)) Add(file, Path.Combine(name, Path.GetRelativePath(directory, file)));
        }
        var game = Path.Combine("instances", version, ".minecraft");
        foreach (var entry in Directory.EnumerateFileSystemEntries(runtime))
        {
            ct.ThrowIfCancellationRequested();
            ExperienceFiles.RejectLinks(entry);
            var name = Path.GetFileName(entry);
            if (ExcludedRuntimeEntries.Contains(name)) continue;
            if (Directory.Exists(entry))
            {
                foreach (var file in ExperienceFiles.Files(entry)) Add(file, Path.Combine(game, name, Path.GetRelativePath(entry, file)));
            }
            else if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && !ExcludedAccountFiles.Contains(name))
                Add(entry, Path.Combine(game, name));
        }
        return (new ExternalGameImportPreview(version, destination, FindWorlds(runtime), files.Sum(file => file.Length), DiskSpaceProbe.FreeBytes(destination)), files);
    }

    public static string[] FindWorlds(string runtime)
    {
        var saves = Path.Combine(runtime, "saves");
        if (!Directory.Exists(saves) || (File.GetAttributes(saves) & FileAttributes.ReparsePoint) != 0) return [];
        return Directory.EnumerateDirectories(saves).Where(path =>
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && File.Exists(Path.Combine(path, "level.dat")) &&
                (File.GetAttributes(Path.Combine(path, "level.dat")) & FileAttributes.ReparsePoint) == 0)
            .Select(Path.GetFileName).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static async Task CopyAsync(string source, string version, string runtime, string destination, IProgress<ExternalGameCopyProgress>? progress = null, CancellationToken ct = default)
    {
        var (preview, files) = Plan(source, version, runtime, destination, ct);
        destination = preview.Destination;
        preview.EnsureSpace();
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destination);
        var stage = ExperienceFiles.Child(destination, ".fangyu-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var moved = new List<string>();
        try
        {
            Directory.CreateDirectory(Path.Combine(stage, "instances", version, ".minecraft"));
            long copied = 0;
            var percent = -1;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                await CopyFileAsync(file.Source, ExperienceFiles.Child(stage, file.Relative), ct, bytes =>
                {
                    copied += bytes;
                    var next = preview.Bytes == 0 ? 0 : Math.Clamp((int)(99d * copied / preview.Bytes), 0, 99);
                    if (percent == next) return;
                    percent = next;
                    progress?.Report(new ExternalGameCopyProgress(file.Relative, percent));
                });
            }
            // 共享依赖留在 versions/ 里，但不作为可启动实例登记：只留用户选中的那一个。
            // 按目录枚举而不是按 Versions() 过滤——清单损坏的版本目录同样会被 InstanceRegistry 补成虚拟条目，
            // 那种目录连解析都过不去，更不该出现在实例列表里。
            var sharedVersions = Path.Combine(stage, "versions");
            if (Directory.Exists(sharedVersions))
                foreach (var directory in Directory.EnumerateDirectories(sharedVersions))
                {
                    ct.ThrowIfCancellationRequested();
                    ExperienceFiles.RejectLinks(directory);
                    var sharedVersion = Path.GetFileName(directory);
                    if (string.Equals(sharedVersion, version, StringComparison.OrdinalIgnoreCase)) continue;
                    InstanceRegistry.HideVersion(stage, sharedVersion);
                }
            new InstanceMetadata(version, null, "本地复制导入", null, version, DateTimeOffset.UtcNow.ToString("o"), version, false).Write(stage, version);
            InstanceRegistry.LoadOrMigrate(stage);
            ct.ThrowIfCancellationRequested();
            foreach (var dir in Directory.GetDirectories(stage))
            {
                var target = Path.Combine(destination, Path.GetFileName(dir));
                ExperienceFiles.RejectLinks(target); Directory.Move(dir, target); moved.Add(target);
            }
            DurableExecution.Current?.MarkCommitted();
        }
        catch
        {
            foreach (var dir in moved) ExperienceFiles.DeleteTree(dir, destination);
            throw;
        }
        finally { ExperienceFiles.DeleteTree(stage, destination); }
    }
    public static async Task CopyTreeAsync(string source, string target, IProgress<string>? progress, CancellationToken ct)
    {
        ExperienceFiles.RejectLinks(source); ExperienceFiles.RejectLinks(target); Directory.CreateDirectory(target);
        foreach (var file in ExperienceFiles.Files(source))
        {
            ct.ThrowIfCancellationRequested(); var relative = Path.GetRelativePath(source, file);
            progress?.Report(relative);
            await CopyFileAsync(file, ExperienceFiles.Child(target, relative), ct);
        }
    }
    internal static async Task CopyFileAsync(string source, string target, CancellationToken ct, Action<int>? progress = null)
    {
        ExperienceFiles.RejectLinks(source); ExperienceFiles.RejectLinks(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using (var input = File.OpenRead(source))
        await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
        {
            if (progress is null) await input.CopyToAsync(output, ct);
            else
            {
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    while (await input.ReadAsync(buffer, ct) is var read && read > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        progress(read);
                    }
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
            }
        }
        await using var original = File.OpenRead(source); await using var copy = File.OpenRead(target);
        var originalHash = await SHA256.HashDataAsync(original, ct);
        var copyHash = await SHA256.HashDataAsync(copy, ct);
        if (!originalHash.SequenceEqual(copyHash)) throw new IOException("复制校验失败：" + Path.GetFileName(source));
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }
}
