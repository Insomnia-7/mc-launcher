using System.Text;
using System.Text.Json;
using Launcher.Application.Experience;

namespace Launcher.App.ViewModels;

/// <summary>Tracks the last successful read so a missing or unreadable registry cannot be mistaken for an empty one.</summary>
internal sealed class HorizonRegistry<T>(string path) where T : class
{
    private static readonly JsonSerializerOptions ReadOptions = new(ExperienceFiles.Json)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private byte[]? _saved;
    public string? Error { get; private set; }
    public bool Loaded { get; private set; }

    public T[]? Load()
    {
        try
        {
            var bytes = ReadFile();
            var entries = bytes is null ? [] : JsonSerializer.Deserialize<T[]>(
                StrictUtf8.GetString(bytes).TrimStart('\uFEFF'), ReadOptions);
            if (entries is null || entries.Any(entry => entry is null))
                throw new JsonException("清单应为由有效条目组成的 JSON 数组。");

            _saved = bytes;
            Loaded = true;
            Error = null;
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException)
        {
            MarkUnreadable(ex.Message);
            return null;
        }
    }

    public void EnsureCurrent()
    {
        if (!Loaded) throw new InvalidOperationException(Error);

        byte[]? current;
        try { current = ReadFile(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MarkUnreadable(ex.Message);
            throw new IOException(Error, ex);
        }

        if ((_saved is null) == (current is null) && _saved.AsSpan().SequenceEqual(current.AsSpan()))
            return;

        MarkUnreadable("清单自上次读取后已发生变化。");
        throw new IOException(Error);
    }

    public void Save(T[] entries)
    {
        EnsureCurrent();
        ExperienceFiles.Write(path, entries);
        _saved = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries, ExperienceFiles.Json));
    }

    private byte[]? ReadFile()
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void MarkUnreadable(string reason)
    {
        Loaded = false;
        Error = $"Rust 清单 {Path.GetFileName(path)} 已停止写入：{reason} 修复文件后，请重新进入 Rust 版或点击扫描。";
    }
}
