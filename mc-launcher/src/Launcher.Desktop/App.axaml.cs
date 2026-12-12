using Launcher.App;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Launcher.App.ViewModels;
using Launcher.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Launcher.Desktop;

public sealed partial class App : Avalonia.Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private ServiceProvider? _services;
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var boot = Stopwatch.StartNew();
            _mutex = new Mutex(false, OperatingSystem.IsWindows() ? @"Local\MCLauncher.SingleInstance" : "MCLauncher.SingleInstance");
            try { _ownsMutex = _mutex.WaitOne(TimeSpan.Zero); }
            catch (AbandonedMutexException) { _ownsMutex = true; }
            // 已有实例在跑：安静退出。这里不能调 desktop.Shutdown() —— 框架之后仍会进入已经关掉的
            // 消息循环，表现为 0xE0434352 崩溃（事件日志：Dispatcher shut down）。
            // 无头检查与多开调试用 FANGYU_ALLOW_MULTI_INSTANCE=1 跳过这层。
            if (!_ownsMutex && Environment.GetEnvironmentVariable("FANGYU_ALLOW_MULTI_INSTANCE") != "1")
            {
                _mutex.Dispose();
                Environment.Exit(0);
            }

            AppPaths.EnsureCreated();
            // FlClash/M3 式按压反馈：类级注册一次，之后所有 Button 都带水波纹。
            Launcher.Desktop.Controls.Ripple.Install();
            Log.Logger = new LoggerConfiguration().MinimumLevel.Information()
                .WriteTo.File(Path.Combine(AppPaths.LogsDirectory, "desktop-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7)
                .CreateLogger();
            _services = LauncherServices.Create();
            Log.Information("[desktop boot] 数据目录 {Directory}", AppPaths.DataDirectory);
            Log.Information("[desktop boot] DI 容器 {Ms} ms", boot.ElapsedMilliseconds);
            var model = _services.GetRequiredService<MainViewModel>();
            Log.Information("[desktop boot] 主视图模型 {Ms} ms", boot.ElapsedMilliseconds);
            var preparedBehindLogo = OperatingSystem.IsWindows();
            MainWindow CreateMainWindow()
            {
                var window = new MainWindow { DataContext = model };
                PlatformUi.Window = window;
                Log.Information("[desktop boot] 窗口构造 {Ms} ms", boot.ElapsedMilliseconds);
                // 分段观测：窗口显示 → 首帧提交 → 入场动画完成。用来拆开 bench 里那 1.6 s 的黑箱。
                window.Opened += (_, _) =>
                {
                    Log.Information("[desktop boot] 窗口已显示 {Ms} ms", boot.ElapsedMilliseconds);
                    Dispatcher.UIThread.Post(
                        () => Log.Information("[desktop boot] 首帧提交 {Ms} ms", boot.ElapsedMilliseconds),
                        DispatcherPriority.Render);
                };
                window.Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
                {
                    await window.StartupEntranceCompletion;
                    if(!window.IsVisible)return;
                    Log.Information("[desktop boot] 界面就绪 {Ms} ms", boot.ElapsedMilliseconds);
                    Launcher.Application.Update.SingleFileUpdate.AcknowledgeStartup(AppPaths.DataDirectory);
                    // Java scans and update checks stay behind the completed entrance animation.
                    if(Environment.GetEnvironmentVariable("FANGYU_SMOKE_TEST")=="1")
                        DispatcherTimer.RunOnce(()=>desktop.Shutdown(),TimeSpan.FromSeconds(2));
                    else
                    {
                        model.PromptForPreviousCrash();
                        model.StartBackgroundWork(checkUpdates: true, refreshSkin: !preparedBehindLogo);
                    }
                    if (!preparedBehindLogo) await model.LoadAppearanceWallpaperAsync();
                }, DispatcherPriority.Background);
                return window;
            }
            desktop.Exit += (_, _) =>
            {
                model.FlushAppearance();
                model.Multiplayer?.Dispose();
                model.WallpaperImage?.Dispose();
                _services?.Dispose();
                Log.CloseAndFlush();
                if (_ownsMutex) { _mutex?.ReleaseMutex(); _ownsMutex = false; }
                _mutex?.Dispose();
                PlatformUi.Window = null;
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Program.RecordUnhandledException(e.ExceptionObject as Exception);
                Log.Fatal(e.ExceptionObject as Exception, "未处理异常");
            };
            if (preparedBehindLogo) StartupLogoWindow.BeforeMainWindow(desktop, CreateMainWindow);
            else desktop.MainWindow = CreateMainWindow();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
