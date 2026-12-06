using System.Text.Json;

namespace Launcher.Application.Diagnostics;

public enum CrashDiagnosticKind
{
    LauncherException,
    GamePreflight,
    GameDirectory,
    GameStartException,
    GameExit
}

public sealed record CrashDiagnostic(CrashDiagnosticKind Kind, DateTimeOffset OccurredAt, int? Code)
{
    private const string FileName = "crash.log";
    private static readonly object Gate = new();

    public string Describe()
    {
        var summary = Kind switch
        {
            CrashDiagnosticKind.LauncherException => "启动器发生未捕获异常",
            CrashDiagnosticKind.GamePreflight => "游戏启动前检查未通过",
            CrashDiagnosticKind.GameDirectory => "游戏目录不可写",
            CrashDiagnosticKind.GameStartException => "准备或创建游戏进程失败",
            CrashDiagnosticKind.GameExit => "游戏进程异常退出或未确认显示窗口",
            _ => "发生启动异常"
        };
        return $"事件：{summary}\n时间：{OccurredAt:O}" + (Code is { } code ? $"\n错误码：{code}" : "");
    }

    public static void Record(string dataDirectory, CrashDiagnosticKind kind, int? code = null)
    {
        lock (Gate)
        {
            var path = Path.Combine(dataDirectory, FileName);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(dataDirectory);
                File.WriteAllText(temporary, JsonSerializer.Serialize(new CrashDiagnostic(kind, DateTimeOffset.UtcNow, code)));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public static CrashDiagnostic? Read(string dataDirectory)
    {
        lock (Gate)
        {
            try
            {
                using var stream = File.OpenRead(Path.Combine(dataDirectory, FileName));
                if (stream.Length > 4096) return null;
                var diagnostic = JsonSerializer.Deserialize<CrashDiagnostic>(stream);
                return diagnostic is { OccurredAt: var date } && date != default && Enum.IsDefined(diagnostic.Kind)
                    ? diagnostic : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }
    }

    public static void Acknowledge(string dataDirectory, CrashDiagnostic diagnostic)
    {
        lock (Gate)
        {
            try
            {
                if (Read(dataDirectory) == diagnostic) File.Delete(Path.Combine(dataDirectory, FileName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
