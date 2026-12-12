using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Launcher.Application.Experience;

namespace Launcher.Desktop;

// Keep the original EXE as the running process and the updater's target.
// Only native dependencies need files on disk, shared across launcher versions.
internal static class WindowsNativeLibraries
{
    internal static void Load()
    {
        var assembly = typeof(WindowsNativeLibraries).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("Fangyu.Native.", StringComparison.Ordinal)).ToArray();
        if (resources.Length == 0) return; // Unpackaged development build.

        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Fangyu", "native");
        using var mutex = new Mutex(false, @"Local\Fangyu.NativeLibraries");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(30))) throw new IOException("等待原生库初始化超时。");
        }
        catch (AbandonedMutexException) { /* Recover a previous interrupted write below. */ }
        try
        {
            foreach (var resource in resources)
            {
                using var data = assembly.GetManifestResourceStream(resource)!;
                var name = resource["Fangyu.Native.".Length..];
                InstallAndLoad(cache, name, data);
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static void InstallAndLoad(string cache, string name, Stream data)
    {
        // The resource begins with the SHA-256 of the original DLL. Only unpack cache misses.
        var digest = new byte[SHA256.HashSizeInBytes];
        data.ReadExactly(digest);
        var root = Path.Combine(cache, Path.GetFileNameWithoutExtension(name));
        var directory = Path.Combine(root, Convert.ToHexString(digest));
        var path = Path.Combine(directory, name);
        ExperienceFiles.RejectLinks(path);
        Directory.CreateDirectory(directory);
        if (!Matches(path, digest))
        {
            using var unpacked = new BrotliStream(data, CompressionMode.Decompress);
            var temp = path + ".partial";
            File.Delete(temp);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                unpacked.CopyTo(output);
            if (!Matches(temp, digest)) throw new IOException($"原生库校验失败：{name}");
            File.Move(temp, path, overwrite: true);
        }
        NativeLibrary.Load(path);

        // Delete only our own obsolete DLLs. Windows keeps in-use images locked.
        try
        {
            foreach (var old in Directory.EnumerateDirectories(root))
            {
                var id = Path.GetFileName(old);
                if (old == directory || id.Length != 64 || !id.All(char.IsAsciiHexDigit) ||
                    File.GetAttributes(old).HasFlag(FileAttributes.ReparsePoint)) continue;
                File.Delete(Path.Combine(old, name));
                File.Delete(Path.Combine(old, name + ".partial"));
                Directory.Delete(old, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool Matches(string path, byte[] digest)
    {
        if (!File.Exists(path)) return false;
        using var input = File.OpenRead(path);
        return SHA256.HashData(input).AsSpan().SequenceEqual(digest);
    }
}
