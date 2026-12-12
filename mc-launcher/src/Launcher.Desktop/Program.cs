using Avalonia;
using Launcher.App;
using Launcher.Application.Diagnostics;

namespace Launcher.Desktop;
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.FirstOrDefault() == "--launcher-update")
        { Environment.ExitCode = Launcher.Application.Update.LauncherUpdateRunner.RunAsync(args[1..]).GetAwaiter().GetResult(); return; }
        try
        {
            if (OperatingSystem.IsWindows()) WindowsNativeLibraries.Load();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            RecordUnhandledException(ex);
            throw;
        }
    }

    /// <summary>
    /// 只落盘固定类别、时间和数字错误码；异常消息本身可能带令牌或绝对路径，不写进产物。
    /// </summary>
    internal static void RecordUnhandledException(Exception? exception)
    {
        try { CrashDiagnostic.Record(AppPaths.DataDirectory, CrashDiagnosticKind.LauncherException, exception?.HResult); }
        catch (TypeInitializationException) { } // 原始异常可能就是 AppPaths 初始化失败本身。
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
