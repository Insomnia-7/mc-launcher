using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Launcher.Desktop;

internal sealed class StartupLogoWindow : Window
{
    internal StackPanel Mark {get;}
    private readonly Bitmap _icon;
    public StartupLogoWindow()
    {
        Width=240;Height=180;CanResize=false;ShowInTaskbar=false;
        WindowDecorations=WindowDecorations.None;WindowStartupLocation=WindowStartupLocation.CenterScreen;
        TransparencyLevelHint=[WindowTransparencyLevel.Transparent];
        Background=Brushes.Transparent;TransparencyBackgroundFallback=Brushes.Transparent;
        using var image=AssetLoader.Open(new Uri("avares://MCLauncher.Desktop/Assets/Brand/fangyu-splash.png"));
        _icon=new Bitmap(image);
        Mark=new StackPanel{Spacing=14,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        Mark.Children.Add(new Image{Source=_icon,Width=76,Height=76});Content=Mark;
        Closed+=(_,_)=>_icon.Dispose();
    }

    internal static void BeforeMainWindow(IClassicDesktopStyleApplicationLifetime desktop, Func<MainWindow> createMain)
    {
        var splash = new StartupLogoWindow();
        desktop.MainWindow = splash;
        var loading = new CancellationTokenSource();
        MainWindow? main = null;
        var openingMain = false;
        splash.Closed += (_, _) =>
        {
            loading.Cancel();
            if (!openingMain) main?.Close();
        };
        splash.Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            var token = loading.Token;
            try
            {
                token.ThrowIfCancellationRequested();
                // The logo stays visible while the UI thread constructs the main window.
                var hold = Task.Delay(MotionPreferences.Enabled ? MotionTokens.StartupLogoHold : TimeSpan.Zero, token);
                main = createMain();
                await Task.WhenAll(main.PrepareStartupContentAsync(token), hold);
                token.ThrowIfCancellationRequested();
                if (MotionPreferences.Enabled && splash.ActualTransparencyLevel == WindowTransparencyLevel.Transparent)
                    await Motion.AnimateOpacity(splash.Mark, 1, 0, MotionTokens.StartupLogoExit, new Avalonia.Animation.Easings.CubicEaseOut(), token);
                token.ThrowIfCancellationRequested();
                openingMain = true;
                main.PrepareStartupEntrance();
                desktop.MainWindow = main;
                main.Show();
                splash.Close();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { loading.Dispose(); }
        }, DispatcherPriority.Loaded);
    }
}
