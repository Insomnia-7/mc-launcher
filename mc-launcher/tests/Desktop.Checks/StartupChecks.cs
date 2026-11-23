using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App;
using Launcher.App.ViewModels;
using Launcher.Desktop;
using Microsoft.Extensions.DependencyInjection;

internal static class StartupChecks
{
    public static int Start(string root)
    {
        Environment.SetEnvironmentVariable("MCLAUNCHER_HOME",Path.Combine(root,"data"));
        Environment.SetEnvironmentVariable("MCLAUNCHER_GAME_ROOT",Path.Combine(root,"game"));
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();AppPaths.EnsureCreated();
        using var services=LauncherServices.Create();var model=services.GetRequiredService<MainViewModel>();
        model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="smooth");
        using var stop=new CancellationTokenSource();var passed=0;var exit=1;
        void Check(string name,bool ok){if(!ok)throw new InvalidOperationException(name);passed++;Console.WriteLine("PASS "+name);}
        var splash=new StartupLogoWindow();splash.Show();
        Dispatcher.UIThread.Post(async ()=>
        {
            MainWindow? main=null;
            try
            {
                await Task.Delay(200);
                Check("启动标识使用原生透明窗口",splash.ActualTransparencyLevel==WindowTransparencyLevel.Transparent&&splash.Background==Brushes.Transparent&&splash.TransparencyBackgroundFallback==Brushes.Transparent);
                Check("透明启动标识没有边框与任务栏项目",splash.WindowDecorations==WindowDecorations.None&&!splash.ShowInTaskbar);
                Check("启动标识仅显示图标，不包含方隅文字",splash.Mark.Children.Count==1&&splash.Mark.Children[0] is Image);
                using(var image=new RenderTargetBitmap(new PixelSize(240,180),new Vector(96,96))){image.Render(splash);image.Save(Path.Combine(root,"startup-logo-transparent.png"),PngBitmapEncoderOptions.Default);}
                main=new MainWindow{DataContext=model,Width=1280,Height=820};main.PrepareStartupEntrance();
                var navNames=new[]{"HomeNav","LibraryNav","RustNav","MultiplayerNav","NetworkNav","DiscoverNav","TaskCenterEntry","SettingsEntry"};
                var nav=navNames.Select(name=>main.FindControl<Button>(name)!).ToArray();
                Check("主窗口展示前已准备八个导航入场",nav.Length==8&&nav.All(x=>x.Opacity==0));
                main.Show();splash.Close();await Task.Delay(350);
                Check("主界面背景仍为原生实色",main.ActualTransparencyLevel==WindowTransparencyLevel.None&&main.Background is ISolidColorBrush{Color.A:255});
                Check("导航项目由上至下错开进入",nav[0].Opacity>nav[4].Opacity&&nav[4].Opacity>=nav[6].Opacity);
                await main.StartupEntranceCompletion;await Task.Delay(50);
                Check("入场结束后八个导航完全显示可点击",nav.All(x=>x.Opacity==1&&x.IsHitTestVisible));
                Check("所有入场位移均已释放",!main.IsStartupEntranceActive&&nav.All(x=>(x.RenderTransform?.Value.M31??0)==0));
                using(var image=new RenderTargetBitmap(new PixelSize(1280,820),new Vector(96,96))){image.Render(main);image.Save(Path.Combine(root,"startup-main-complete.png"),PngBitmapEncoderOptions.Default);}
                Check("窗口固定为浅色，标题栏和窗口图标已加载",
                    main.ActualThemeVariant == ThemeVariant.Light && main.Icon is not null &&
                    main.FindControl<Image>("TitleAppIcon")?.Source is not null);
                var background = main.FindControl<Image>("WindowBackground")!;
                var hero = main.GetVisualDescendants().OfType<Border>().Single(control => control.Name == "HomeHeroBanner");
                Check("窗口背景图已加载并等比铺满", background.Source is Bitmap &&
                    background.Stretch == Stretch.UniformToFill && !background.IsHitTestVisible);
                Check("首页横幅透明且不包含独立图片", hero.Background is ISolidColorBrush { Color.A: 0 } &&
                    !hero.GetVisualDescendants().OfType<Image>().Any());
                Check("首页顶部栏和导航栏透出同一张背景",
                    Grid.GetRowSpan(background) == 3 && Grid.GetColumnSpan(background) == 2 &&
                    main.FindControl<Border>("WindowHeader")?.Background is ISolidColorBrush { Color.A: < 255 } &&
                    main.FindControl<Border>("SidebarPanel")?.Background is ISolidColorBrush { Color.A: < 255 });
                main.Width = 1660;
                main.Height = 1060;
                await Task.Delay(150);
                var shell = main.FindControl<LayoutTransformControl>("ShellScale")!;
                Check("放大窗口时文字、图标和按钮统一放大",
                    shell.LayoutTransform is ScaleTransform { ScaleX: > 1, ScaleY: > 1 });
                var largeSize = new PixelSize((int)main.Bounds.Width,(int)main.Bounds.Height);
                using(var image=new RenderTargetBitmap(largeSize,new Vector(96,96)))
                {
                    image.Render(main);
                    image.Save(Path.Combine(root,"startup-main-large.png"),PngBitmapEncoderOptions.Default);
                }
                foreach (var (tag, width, height, dpi) in new[] { ("2K", 2048, 1152, 120), ("4K", 2560, 1440, 144) })
                {
                    main.Width = width;
                    main.Height = height;
                    await Task.Delay(160);
                    using var image = new RenderTargetBitmap(
                        new PixelSize((int)(main.Bounds.Width * dpi / 96), (int)(main.Bounds.Height * dpi / 96)),
                        new Vector(dpi, dpi));
                    image.Render(main);
                    image.Save(Path.Combine(root,$"home-{tag}.png"),PngBitmapEncoderOptions.Default);
                }
                main.Width = 1280;
                main.Height = 820;
                await Task.Delay(160);
                var backgroundBounds = background.Bounds;
                model.ShowInstancesCommand.Execute(null);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var pageHost = main.FindControl<Launcher.Desktop.Controls.AnimatedContentHost>("PageHost")!;
                pageHost.FinishTransition();
                await Task.Delay(100);
                Check("切到游戏实例后，全窗背景仍透过内容、顶部栏和导航栏可见",
                    model.IsLibraryPage && pageHost.GetVisualDescendants().OfType<Launcher.Desktop.Views.LibraryView>().Any() &&
                    background.IsVisible && background.Bounds == backgroundBounds &&
                    main.FindControl<Border>("PageBackgroundTint") is { IsVisible: true, Background: ISolidColorBrush { Color.A: < 255 } } &&
                    main.FindControl<Border>("WindowHeader")?.Background is ISolidColorBrush { Color.A: < 255 } &&
                    main.FindControl<Border>("SidebarPanel")?.Background is ISolidColorBrush { Color.A: < 255 });
                using (var image = new RenderTargetBitmap(new PixelSize(1280, 820), new Vector(96, 96)))
                {
                    image.Render(main);
                    image.Save(Path.Combine(root, "global-background-library.png"), PngBitmapEncoderOptions.Default);
                }
                model.ShowHomeCommand.Execute(null);
                await Task.Delay(450);
                Check("返回首页时复用同一背景且位置不偏移", background.IsVisible && background.Bounds == backgroundBounds);
                var wallpaperPath = Path.Combine(root, "custom-wallpaper.png");
                using (var source = AssetLoader.Open(new Uri("avares://MCLauncher.Desktop/Assets/Scenery/home-survival-banner-v1.png")))
                using (var file = File.Create(wallpaperPath))
                    await source.CopyToAsync(file);
                await model.ImportAppearanceWallpaperAsync(wallpaperPath);
                model.WallpaperOpacity = 0.35;
                var wallpaper = main.FindControl<Image>("CustomWindowBackground")!;
                Check("设置中的壁纸与强度应用到整窗", wallpaper.IsVisible &&
                    ReferenceEquals(wallpaper.Source, model.WallpaperImage) && wallpaper.Opacity == 0.35 &&
                    Grid.GetRowSpan(wallpaper) == 3 && Grid.GetColumnSpan(wallpaper) == 2);
                model.ShowInstancesCommand.Execute(null);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Check("切换页面后沿用自定义壁纸", model.IsLibraryPage && wallpaper.IsVisible);
                await model.LoadAppearanceWallpaperAsync();
                Check("重新加载已保存壁纸后整窗仍显示", wallpaper.IsVisible && ReferenceEquals(wallpaper.Source, model.WallpaperImage));
                model.RemoveWallpaperCommand.Execute(null);
                Check("恢复默认后继续显示内置全局背景", !wallpaper.IsVisible && background.IsVisible);
                model.ShowHomeCommand.Execute(null);
                Check("联机默认关闭", !model.IsMultiplayerEnabled);
                model.EnableMultiplayerCommand.Execute(null);
                Check("明确选择后可启用联机", model.IsMultiplayerEnabled);
                model.DisableMultiplayerCommand.Execute(null);
                Check("空闲时可关闭联机", !model.IsMultiplayerEnabled);
                main.Close();
                foreach(var reason in new[]{"关闭动画","改变尺寸","最小化","切换页面"})
                {
                    model.ShowHomeCommand.Execute(null);model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="smooth");
                    main=new MainWindow{DataContext=model,Width=1280,Height=820};main.PrepareStartupEntrance();main.Show();await Task.Delay(150);
                    if(reason=="关闭动画")model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="off");
                    else if(reason=="改变尺寸")main.Width=1100;
                    else if(reason=="最小化")main.WindowState=WindowState.Minimized;
                    else model.ShowInstancesCommand.Execute(null);
                    await Task.Delay(150);
                    Check(reason+"时取消入场并恢复可见",!main.IsStartupEntranceActive&&navNames.Select(name=>main.FindControl<Button>(name)!).All(x=>x.Opacity==1&&x.IsHitTestVisible));main.Close();
                }
                model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="off");
                main=new MainWindow{DataContext=model};main.PrepareStartupEntrance();Check("关闭动画时跳过入场准备",!main.IsStartupEntranceActive);main.Close();
                await StartupReadinessChecks.Run(root,Check);
                File.WriteAllText(Path.Combine(root,"startup-native.json"),JsonSerializer.Serialize(new{passed,scope="Current Windows: transparent icon without wordmark, staggered entry, opaque main, interruption, delayed profile and texture, ready first frame, navigation geometry, cancellation and timeout. Synthetic account only."},new JsonSerializerOptions{WriteIndented=true}));
                Console.WriteLine($"{passed} native startup checks passed");exit=0;
            }
            catch(Exception e){Console.Error.WriteLine(e);}
            finally{main?.Close();splash.Close();stop.Cancel();}
        });
        Dispatcher.UIThread.MainLoop(stop.Token);return exit;
    }
}
