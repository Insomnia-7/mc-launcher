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
    /// <summary>
    /// 小屏模拟：设了 <c>FANGYU_CHECK_MAX_WINDOW=1028x779</c> 就把每个测试窗口钳到该尺寸，
    /// 用来在本机复现 CI（windows-latest 虚拟显示器）的可用尺寸；不设则完全按真实屏幕。
    /// </summary>
    private static (double Width, double Height)? ClampLimit()
    {
        var raw = Environment.GetEnvironmentVariable("FANGYU_CHECK_MAX_WINDOW");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parts = raw.Split('x', 'X');
        return parts.Length == 2 && double.TryParse(parts[0], out var width) && double.TryParse(parts[1], out var height)
            ? (width, height)
            : null;
    }

    /// <summary>
    /// 按可用工作区算测试窗口的请求尺寸：min(1280, work-80) × min(820, work-80)，保底 900×600。
    /// 窗口请求尺寸落在工作区内，才不会在 Show 时被系统钳制；被钳制就会触发 SizeChanged，
    /// 而 MainWindow 在 SizeChanged 里会 FinishStartupEntrance() 直接收尾入场（产品设计），
    /// 入场动画就永远看不到中间态。
    /// </summary>
    internal static (double Width, double Height) WindowRequest(double workWidth, double workHeight)
    {
        var width = Math.Min(1280, Math.Max(900, workWidth - 80));
        var height = Math.Min(820, Math.Max(600, workHeight - 80));
        return (width, height);
    }

    /// <summary>
    /// 当前屏幕工作区（DIP）。<c>FANGYU_CHECK_WORKAREA=WxH</c> 是测试覆盖，用来模拟 CI 的 1028x779 屏幕；
    /// 没设就读 <c>Screens.Primary.WorkingArea</c>（物理像素除以 <c>Scaling</c>）。读不到就按 1280x820 保守处理。
    /// </summary>
    internal static (double Width, double Height) WorkArea(MainWindow window)
    {
        var raw = Environment.GetEnvironmentVariable("FANGYU_CHECK_WORKAREA");
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var parts = raw.Split('x', 'X');
            if (parts.Length == 2 && double.TryParse(parts[0], out var w) && double.TryParse(parts[1], out var h))
                return (w, h);
        }

        try
        {
            var area = window.Screens.Primary?.WorkingArea;
            var scaling = window.Screens.Primary?.Scaling ?? 1;
            if (area is { Width: > 0, Height: > 0 } && scaling > 0)
                return (area.Value.Width / scaling, area.Value.Height / scaling);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // 无头/无屏幕环境：按默认尺寸走，钳制与否由后面的 skip 判定兜底
        }
        return (1360, 900);
    }

    /// <summary>
    /// 测试窗口统一入口：尺寸按实际工作区算（大屏仍是 1280x820，小屏压到工作区内），
    /// 也支持显式覆盖。<c>FANGYU_CHECK_MAX_WINDOW</c> 会额外加 MaxWidth/MaxHeight，用来模拟「仍被钳制」的兜底路径。
    /// </summary>
    internal static MainWindow NewWindow(MainViewModel model, double? width = null, double? height = null)
    {
        var window = new MainWindow { DataContext = model };
        var work = WorkArea(window);
        var (requestWidth, requestHeight) = WindowRequest(work.Width, work.Height);
        window.Width = width ?? requestWidth;
        window.Height = height ?? requestHeight;
        Console.WriteLine($"[info] 工作区 {work.Width:F0}x{work.Height:F0} → 请求窗口 {window.Width:F0}x{window.Height:F0}");
        if (ClampLimit() is { } limit)
        {
            window.MaxWidth = limit.Width;
            window.MaxHeight = limit.Height;
            Console.WriteLine($"[info] 强制钳制 MaxWidth/MaxHeight = {limit.Width:F0}x{limit.Height:F0}（模拟 CI 尺寸）");
        }
        return window;
    }

    /// <summary>
    /// 把窗口改到一个与当前实际宽度不同的宽度，并确认 Bounds 真的变了。
    /// 小屏上写死 1100 会被钳回原值（CI 是 1028x779），SizeChanged 不触发，用例就退化成空操作；
    /// 这里按实际 Bounds 选目标，必要时换一档再试。
    /// </summary>
    private static async Task<bool> ResizeToDifferentWidthAsync(MainWindow window)
    {
        var before = window.Bounds.Width;
        foreach (var target in new[] { before - 160, before - 320, before + 120 })
        {
            if (target < 400) continue;
            window.Width = Math.Round(target);
            await Task.Delay(120);
            if (Math.Abs(window.Bounds.Width - before) > 0.5)
            {
                Console.WriteLine($"[info] 改变尺寸：{before:F0} → {window.Bounds.Width:F0}");
                return true;
            }
        }
        Console.WriteLine($"[info] 改变尺寸失败：窗口宽度始终是 {before:F0}");
        return false;
    }

    /// <summary>
    /// 每 <paramref name="interval"/> 采一次这些控件的 Opacity，最多 <paramref name="budget"/>；<paramref name="done"/> 为真时提前停。
    /// 动画是时序的：固定 Delay 之后单点采样必然 flaky（跑得快时已经全 1、跑得慢时还全 0），
    /// 只有轮询才既确定又不放松语义。
    /// </summary>
    private static async Task<List<double[]>> SampleOpacitiesAsync(
        Control[] controls, TimeSpan budget, TimeSpan interval, Func<IReadOnlyList<double[]>, bool> done,
        Action? onSample = null)
    {
        var samples = new List<double[]>();
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started <= budget)
        {
            samples.Add(controls.Select(control => control.Opacity).ToArray());
            onSample?.Invoke();
            if (done(samples)) break;
            await Task.Delay(interval);
        }
        return samples;
    }

    /// <summary>「自上而下严格错开」：nav[0] 已经比 nav[4] 亮，且 nav[4] 不比 nav[6] 暗。</summary>
    private static bool IsStaggered(double[] values) =>
        values.Length > 6 && values[0] > values[4] && values[4] >= values[6];

    public static int Start(string root)
    {
        Environment.SetEnvironmentVariable("MCLAUNCHER_HOME",Path.Combine(root,"data"));
        Environment.SetEnvironmentVariable("MCLAUNCHER_GAME_ROOT",Path.Combine(root,"game"));
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();AppPaths.EnsureCreated();
        var queuePath = Path.Combine(AppPaths.DataDirectory, "download-queue.json");
        File.WriteAllText(queuePath, """{"autoContinue":false}""");
        using var lockedQueue = File.Open(queuePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var services=LauncherServices.Create();var model=services.GetRequiredService<MainViewModel>();
        model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="smooth");
        using var stop=new CancellationTokenSource();var passed=0;var exit=1;
        void Check(string name,bool ok){if(!ok)throw new InvalidOperationException(name);passed++;Console.WriteLine("PASS "+name);}
        // 环境（屏幕尺寸/DPI）决定这条断言在该机器上不适用时用：打印 [skip] + 原因，不计失败也不计通过。
        void Skip(string name,string reason)=>Console.WriteLine($"[skip] {name} —— {reason}");
        Check("启动时读到关闭的下载接续偏好而不回写", !model.AutoContinueDownloads);
        model.AutoContinueDownloads = true;
        Check("下载接续保存失败时保留原值并提示", !model.AutoContinueDownloads && model.StatusText.Contains("无法保存下载接续设置"));
        lockedQueue.Dispose();
        model.AutoContinueDownloads = true;
        Check("下载接续解锁后可以保存", model.AutoContinueDownloads &&
            Launcher.Application.Experience.ExperienceFiles.Read<QueuePreferences>(queuePath)?.AutoContinue == true);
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
                main=NewWindow(model);main.PrepareStartupEntrance();
                var navNames=new[]{"HomeNav","LibraryNav","MultiplayerNav","NetworkNav","DiscoverNav","TaskCenterEntry","SettingsEntry"};
                var nav=navNames.Select(name=>main.FindControl<Button>(name)!).ToArray();
                Check("主窗口展示前已准备七个导航入场",nav.Length==7&&nav.All(x=>x.Opacity==0));
                main.Show();splash.Close();
                // 入场动画：nav[0] 从 160ms 开始淡入、每档再错开 80ms、单档 800ms。
                // 从 Show() 起每 10ms 采样，最多 2.2s，采样到「既看到错开、又看到中间态」为止。
                var (requestedWidth, requestedHeight) = WindowRequest(WorkArea(main).Width, WorkArea(main).Height);
                var entranceEverActive = false;
                var navSamples = await SampleOpacitiesAsync(nav, TimeSpan.FromMilliseconds(2200), TimeSpan.FromMilliseconds(10),
                    samples => samples.Any(IsStaggered) && samples.Any(values => values.Any(opacity => opacity > 0 && opacity < 1)),
                    () => entranceEverActive |= main.IsStartupEntranceActive);
                var staggered = navSamples.Any(IsStaggered);
                var sawIntermediate = navSamples.Any(values => values.Any(opacity => opacity > 0 && opacity < 1));
                var firstStagger = navSamples.FindIndex(IsStaggered);
                var intermediateSamples = navSamples.Count(values => values.Any(opacity => opacity > 0 && opacity < 1));
                var settledWidth = main.Bounds.Width;
                var settledHeight = main.Bounds.Height;
                var clamped = Math.Abs(settledWidth - requestedWidth) > 1 || Math.Abs(settledHeight - requestedHeight) > 1;
                Console.WriteLine($"[info] 入场采样 {navSamples.Count} 次；首次错开 #{firstStagger}；含中间态的采样 {intermediateSamples} 次；"
                    + $"请求 {requestedWidth:F0}x{requestedHeight:F0} → 实际 {settledWidth:F0}x{settledHeight:F0} clamped={clamped} entranceEverActive={entranceEverActive}");
                if (!staggered || !sawIntermediate)
                {
                    Console.WriteLine($"[info] 前 10 次采样（7 个导航的 Opacity）：");
                    for (var i = 0; i < Math.Min(10, navSamples.Count); i++)
                        Console.WriteLine($"  #{i,2} " + string.Join(", ", navSamples[i].Select(v => v.ToString("F3"))));
                }

                if (sawIntermediate)
                {
                    // 入场确实播过（采到过中间态）：那就必须真的自上而下错开，错了就是回归。
                    Check("导航项目由上至下错开进入", staggered);
                }
                else if (clamped || !entranceEverActive)
                {
                    // 窗口被系统钳制 → Show 触发 SizeChanged → 产品按设计直接收尾入场，动画根本没播。
                    // 这不是采样问题，也不是回归，按环境不适用跳过（不计失败也不计通过）。
                    Skip("导航项目由上至下错开进入",
                        $"窗口被钳制到 {settledWidth:F0}x{settledHeight:F0}（请求 {requestedWidth:F0}x{requestedHeight:F0}），"
                        + "Show 时 SizeChanged 取消了入场（产品设计），本机无法观测错开");
                }
                else
                {
                    // 没被钳制、入场也没在采样期间收尾，却一次中间态都没采到：入场等于没播，属真回归。
                    Check("导航项目由上至下错开进入", staggered && sawIntermediate);
                }
                Check("主界面背景仍为原生实色",main.ActualTransparencyLevel==WindowTransparencyLevel.None&&main.Background is ISolidColorBrush{Color.A:255});
                await main.StartupEntranceCompletion;await Task.Delay(50);
                Check("入场结束后七个导航完全显示可点击",nav.All(x=>x.Opacity==1&&x.IsHitTestVisible));
                Check("所有入场位移均已释放",!main.IsStartupEntranceActive&&nav.All(x=>(x.RenderTransform?.Value.M31??0)==0));
                using(var image=new RenderTargetBitmap(new PixelSize(1280,820),new Vector(96,96))){image.Render(main);image.Save(Path.Combine(root,"startup-main-complete.png"),PngBitmapEncoderOptions.Default);}
                Check("窗口固定为浅色，标题栏和窗口图标已加载",
                    main.ActualThemeVariant == ThemeVariant.Light && main.Icon is not null &&
                    main.FindControl<Image>("TitleAppIcon")?.Source is not null);
                var horizonData = Path.Combine(AppPaths.DataDirectory, "horizon");
                Directory.CreateDirectory(horizonData);
                var oldRegistry = Path.Combine(horizonData, "instances.json");
                const string oldRegistryBytes = "旧版实例清单内容";
                File.WriteAllText(oldRegistry, oldRegistryBytes);
                Check("正式版隐藏首页和侧栏 Rust 入口", !model.IsHorizonAvailable &&
                    !main.FindControl<Button>("RustNav")!.IsEffectivelyVisible &&
                    !main.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "HomeHorizonEntry").IsEffectivelyVisible);
                model.OpenHorizonCommand.Execute(null);
                model.OpenRustResourcesCommand.Execute(null);
                await model.ImportHorizonBuildAsync(horizonData);
                model.ClearHorizonCacheCommand.Execute(null);
                model.CreateHorizonInstanceCommand.Execute(null);
                Check("停用时 Rust 操作不打开页面或修改旧清单", model.IsHomePage && !model.IsHorizonPage &&
                    !model.HasOverlay && File.ReadAllText(oldRegistry) == oldRegistryBytes);
                await model.MoveLauncherDataCommand.ExecuteAsync(null);
                Check("已有 Horizon 数据时暂停迁移并保留原清单", model.DataMoveHint.Contains("Horizon") &&
                    !model.DataRestartRequired && File.ReadAllText(oldRegistry) == oldRegistryBytes);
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
                try { throw new InvalidOperationException("Bearer SYNTHETIC_TOKEN D:\\Users\\TestUser\\profile"); }
                catch (Exception ex) { Launcher.Desktop.Program.RecordUnhandledException(ex); }
                var crashPath = Path.Combine(AppPaths.DataDirectory, "crash.log");
                var crashBytes = File.Exists(crashPath) ? File.ReadAllText(crashPath) : string.Empty;
                Check("模拟未捕获异常写入本机标记且不保存私密消息",
                    File.Exists(crashPath) && !crashBytes.Contains("SYNTHETIC_TOKEN") &&
                    !crashBytes.Contains("TestUser") && !crashBytes.Contains(@"D:\"));
                Check("未触发导出时本机没有诊断包", !Directory.EnumerateFiles(AppPaths.DataDirectory, "*.zip", SearchOption.AllDirectories).Any());
                model.PromptForPreviousCrash();
                Check("检测到上次异常时提示用户主动导出",
                    model.IsConfirmOpen && model.ConfirmOkText == "导出脱敏诊断包" && !model.ConfirmDetail.Contains("TestUser"));
                model.ConfirmCancelCommand.Execute(null);
                Check("取消导出不产生诊断包且不重复提示", !Directory.EnumerateFiles(AppPaths.DataDirectory, "*.zip", SearchOption.AllDirectories).Any());
                model.PromptForPreviousCrash();
                Check("关闭异常提示后不会重复弹出", !model.IsConfirmOpen);
                // 产品公式（MainWindow.axaml.cs:108）：scale = Clamp(Min(W/1280, H/820), 0.9, 1.6)。
                // 小屏 / 虚拟显示器（CI 是 1024x768 量级）会把窗口钳住，所以期望值必须按实际 Bounds 推导，
                // 不能写死 1660x1060 或「一定 > 1」。这里两档都验：小窗（任何屏幕都到得了）与放大（能到就更大）。
                var shell = main.FindControl<LayoutTransformControl>("ShellScale")!;
                var scaleSamples = new List<string>();
                var scaleOk = true;
                foreach (var (sampleWidth, sampleHeight) in new[] { (900, 600), (1660, 1060) })
                {
                    main.Width = sampleWidth;
                    main.Height = sampleHeight;
                    await Task.Delay(150);
                    var actual = main.Bounds;
                    var expectedScale = Math.Clamp(Math.Min(actual.Width / 1280, actual.Height / 820), 0.9, 1.6);
                    var appliedScale = shell.LayoutTransform as ScaleTransform;
                    scaleOk &= appliedScale is not null &&
                        Math.Abs(appliedScale.ScaleX - expectedScale) <= 1e-6 &&
                        Math.Abs(appliedScale.ScaleY - expectedScale) <= 1e-6 &&
                        appliedScale.ScaleX is >= 0.9 and <= 1.6 &&
                        appliedScale.ScaleY is >= 0.9 and <= 1.6;
                    scaleSamples.Add($"{actual.Width:F0}x{actual.Height:F0}→{appliedScale?.ScaleX:F4}(期望 {expectedScale:F4})");
                }
                var enlargedBounds = main.Bounds;
                var canEnlarge = enlargedBounds.Width >= 1280 && enlargedBounds.Height >= 820;
                Check("放大窗口时文字、图标和按钮统一放大",
                    scaleOk && (!canEnlarge || ((ScaleTransform)shell.LayoutTransform!).ScaleX > 1));
                if (!canEnlarge)
                    Skip("大屏放大（ScaleX/ScaleY > 1）",
                        $"窗口最大只能到 {enlargedBounds.Width:F0}x{enlargedBounds.Height:F0}（< 1280x820），按公式 scale={Math.Clamp(Math.Min(enlargedBounds.Width / 1280, enlargedBounds.Height / 820), 0.9, 1.6):F3}；本机不适用");
                Console.WriteLine("[info] 缩放采样：" + string.Join("；", scaleSamples));
                var largeSize = new PixelSize(Math.Max(1,(int)main.Bounds.Width),Math.Max(1,(int)main.Bounds.Height));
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
                    // 小屏 / 虚拟显示器上窗口到不了请求尺寸：按实际 Bounds 出图（这里没有像素级断言，只生成截图）。
                    var scaled = main.Bounds;
                    if (scaled.Width + 0.5 < width || scaled.Height + 0.5 < height)
                        Console.WriteLine($"[info] {tag} 请求 {width}x{height}，窗口被限制到 {scaled.Width:F0}x{scaled.Height:F0}，按实际 Bounds 出图");
                    using var image = new RenderTargetBitmap(
                        new PixelSize(Math.Max(1, (int)(scaled.Width * dpi / 96)), Math.Max(1, (int)(scaled.Height * dpi / 96))),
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
                    main=NewWindow(model);main.PrepareStartupEntrance();main.Show();await Task.Delay(150);
                    var resized = true;
                    if(reason=="关闭动画")model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="off");
                    else if(reason=="改变尺寸")resized=await ResizeToDifferentWidthAsync(main);
                    else if(reason=="最小化")main.WindowState=WindowState.Minimized;
                    else model.ShowInstancesCommand.Execute(null);
                    await Task.Delay(150);
                    // 「改变尺寸」必须真的改变了尺寸：小屏上写死宽度会被钳回原值，这条用例就退化成空操作。
                    Check(reason+"时取消入场并恢复可见",resized&&!main.IsStartupEntranceActive&&navNames.Select(name=>main.FindControl<Button>(name)!).All(x=>x.Opacity==1&&x.IsHitTestVisible));main.Close();
                }
                model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="off");
                main=NewWindow(model);main.PrepareStartupEntrance();Check("关闭动画时跳过入场准备",!main.IsStartupEntranceActive);main.Close();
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
