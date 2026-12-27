using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Logging;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App;
using Launcher.App.ViewModels;
using Launcher.Application.Abstractions;
using Launcher.Application.Install;
using Launcher.Desktop;
using Launcher.Desktop.Controls;
using Launcher.Domain.Java;
using Launcher.Domain.Launch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if(HorizonFixture.IsFixture)return HorizonFixture.Run(args);
        // 无头检查不参与单实例互斥：用户开着启动器时，检查进程不能被单实例逻辑直接退掉。
        Environment.SetEnvironmentVariable("FANGYU_ALLOW_MULTI_INSTANCE","1");
        if(args.Contains("--path-probe"))
        {
            AppPaths.EnsureCreated();
            var saved = Environment.GetEnvironmentVariable("FANGYU_PROBE_SAVE");
            bool? accepted = saved is null ? null : AppPaths.TrySetGameRoot(saved);
            Console.WriteLine(JsonSerializer.Serialize(new { AppPaths.GameRoot, AppPaths.IsGameRootConfirmed, GameCreated=Directory.Exists(AppPaths.GameRoot), Accepted=accepted })); return 0;
        }
        if(args.Contains("--showcase")||args.Contains("--showcase-native"))Environment.SetEnvironmentVariable("FANGYU_DEV_SHOWCASE","1");
        if(args.Contains("--showcase-disabled"))Environment.SetEnvironmentVariable("FANGYU_DEV_SHOWCASE",null);
        if(args.Contains("--showcase-invalid"))Environment.SetEnvironmentVariable("FANGYU_DEV_SHOWCASE","true");
        var root = Path.GetFullPath(args.FirstOrDefault(a => !a.StartsWith("--")) ?? Path.Combine(Path.GetTempPath(), "mclauncher-desktop-checks-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        if(args.Contains("--legacy-vm"))return LegacyViewModelChecks.Run(root);
        if(args.Contains("--startup-native"))return StartupChecks.Start(root);
        if(args.Contains("--navigation-native"))return ShellNativeChecks.Start(root,navigation:true);
        if(args.Contains("--resource-native"))return ShellNativeChecks.Start(root,resources:true);
        if(args.Contains("--page-size-native"))return ShellNativeChecks.Start(root,pageSize:true);
        if(args.Contains("--controls-native"))return ShellNativeChecks.Start(root,controls:true);
        if(args.Contains("--gray-native"))return ShellNativeChecks.Start(root,gray:true);
        if(args.Contains("--motion-preview-native"))return ShellNativeChecks.Start(root,preview:true);
        if(args.Contains("--workbench-native"))return ShellNativeChecks.Start(root,workbench:true);
        if(args.Contains("--real-install-fabric"))return RealGameChecks.Start(root, installOnly:true);
        if(args.Contains("--real-game"))return RealGameChecks.Start(root);
        if(args.Contains("--redesign-native"))return ShellNativeChecks.Start(root,redesign:true);
        if(args.Contains("--showcase-native"))return ShellNativeChecks.Start(root,showcase:true);
        if(args.Contains("--components-native"))return ShellNativeChecks.Start(root, components: true);
        if(args.Contains("--home-native"))return ShellNativeChecks.Start(root, home: true);
        if(args.Contains("--page-motion-native"))return ShellNativeChecks.Start(root, pageMotion: true);
        if(args.Contains("--sidebar-native"))return ShellNativeChecks.Start(root, sidebar: true);
        if(args.Contains("--shell-native"))return ShellNativeChecks.Start(root);
        if(args.Contains("--gpu-native"))return GpuPreviewChecks.Start(root);
        var data = Path.Combine(root, "fixture"); var game = Path.Combine(data, "game");
        Environment.SetEnvironmentVariable("MCLAUNCHER_HOME", data);
        Environment.SetEnvironmentVariable("MCLAUNCHER_GAME_ROOT", game);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "appearance.json"), args.Contains("--unknown-theme") ? """{"themeId":"missing-historical-preset","motionMode":"off"}""" : args.Contains("--legacy-theme")
            ? """{"themeId":"custom","customTheme":{"schema":1,"name":"旧彩色主题","colors":{"BgBrush":"#FF0000"}},"wallpaperOpacity":0.35,"motionMode":"off"}"""
            : """{"themeId":"glacier","motionMode":"off"}""");
        foreach (var id in args.Contains("--empty") ? [] : (args.Contains("--home") || args.Contains("--palette") || args.Contains("--navigation-fixes") || args.Contains("--redesign") || args.Contains("--workbench")) ? Enumerable.Range(1,12).Select(i=>$"1.21.{i}").ToArray() : new[] { "1.21", "1.21.4", "26.3" })
        {
            var directory = Path.Combine(game, "versions", id); Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, id + ".json"), JsonSerializer.Serialize(new { id, type = "release", mainClass = "net.minecraft.client.main.Main", arguments = new { jvm = new[] { "-cp", "${classpath}" }, game = new[] { "--username", "${auth_player_name}" } }, libraries = Array.Empty<object>(), javaVersion = new { majorVersion = 21 } }));
            File.WriteAllBytes(Path.Combine(directory, id + ".jar"), [80,75,3,4]);
        }
        var javaPath = Path.Combine(data, OperatingSystem.IsWindows() ? "java.exe" : "java"); File.WriteAllBytes(javaPath, [0]);
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var log = new BindingLog(); Logger.Sink = log;
        var http = new OfflineHandler(); var launch = new TestLauncher(); var bypassLog = new CapturingLogger<MainViewModel>(); var installFixture = new VersionInstallFixture(); var resourceFixture = new ResourceFixture(); var appearanceFixture=new AppearanceFixture();var workbenchFixture=new WorkbenchFixture();
        var liveHorizon=args.Contains("--horizon-live");
        var registryScenario=args.FirstOrDefault(a=>a.StartsWith("--horizon-registry=",StringComparison.Ordinal));
        using var registryChecks=registryScenario is null ? null : new HorizonRegistryChecks(data,registryScenario.Split('=',2)[1]);
        using var clientForHorizon=liveHorizon?new HttpClient():new HttpClient(registryChecks ?? (HttpMessageHandler)http,registryChecks is null);
        using var services = LauncherServices.Create(s => { s.AddSingleton(clientForHorizon); s.AddSingleton<IJavaLocator>(new TestJava(javaPath)); s.AddSingleton<IProcessLauncher>(launch);s.AddSingleton<Launcher.Application.Accounts.IPlayerAppearanceClient>(appearanceFixture);s.AddSingleton<Launcher.Application.Accounts.ISkinService>(appearanceFixture); s.AddSingleton<IVersionMetaClient>(installFixture); s.AddSingleton<ILoaderMetaClient>(installFixture); s.AddSingleton<IDownloader>(installFixture); s.AddSingleton<Launcher.Application.Java.IJavaProvisioner>(installFixture); s.AddSingleton<IForgeInstaller>(installFixture); s.AddSingleton<INeoForgeInstaller>(installFixture); s.AddSingleton<Launcher.Application.Mods.IModrinthClient>(resourceFixture); s.AddSingleton<Launcher.Application.Mods.ICurseForgeClient>(resourceFixture); s.AddSingleton<Launcher.Application.Mods.IResourcePresentationClient>(resourceFixture); s.AddSingleton<IDownloader>(resourceFixture);
            s.AddSingleton(workbenchFixture.Plans);
            if(liveHorizon)
                s.AddSingleton<Launcher.Application.Mods.IResourcePresentationClient>(
                    new Launcher.Infrastructure.Meta.ResourcePresentationClient(clientForHorizon,Path.Combine(root,"horizon-icons")));
            if(args.Contains("--workbench") || args.Contains("--multiplayer") || args.Contains("--home") || args.Contains("--components") || args.Contains("--showcase")) {var fixture=new MultiplayerFixture();s.AddSingleton(fixture);s.AddSingleton<Launcher.Application.Multiplayer.ILanWorldDiscovery>(fixture);s.AddSingleton<Launcher.Application.Multiplayer.IGameServerStatusClient>(fixture);s.AddSingleton<Launcher.Application.Multiplayer.IRoomNetwork>(fixture);}
            if(args.Contains("--live-catalog")||args.Contains("--live-scroll"))
            {
                var handler=new HttpClientHandler();
                if(Environment.GetEnvironmentVariable("MCLAUNCHER_TEST_PROXY") is {Length:>0} proxy) {handler.Proxy=new WebProxy(proxy);handler.UseProxy=true;}
                var client=new HttpClient(handler){BaseAddress=new Uri("https://api.modrinth.com/v2/"),Timeout=TimeSpan.FromSeconds(20)};
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MCLauncher-UI-Checks/0.2.0");
                s.AddSingleton<Launcher.Application.Mods.IModrinthClient>(new Launcher.Infrastructure.Modrinth.ModrinthClient(client));
                s.AddSingleton<Launcher.Application.Mods.IResourcePresentationClient>(new Launcher.Infrastructure.Meta.ResourcePresentationClient(client,Path.Combine(root,"live-cache")));
            }
            // 模组检查逃生口的回归要断言「跳过时写了一条带数量与类别的日志」，用能捕获输出的 ILogger 换掉默认实现。
            if(args.Contains("--mod-check-bypass")) s.AddSingleton<ILogger<MainViewModel>>(bypassLog);
            }, enableHorizon: registryChecks is not null || liveHorizon ||
                args.Any(a => a is "--horizon" or "--gray" or "--navigation-fixes"));
        var clock = Stopwatch.StartNew();
        var model = services.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = model, Width = 1180, Height = 800 }; PlatformUi.Window = window;
        if (args.Contains("--palette"))
        {
            MotionPreferences.Mode = "smooth";
            Pump(120); // Let the fixture populate the instance list before starting the entrance.
            window.PrepareStartupEntrance();
        }
        window.Show();
        // Send the palette shortcut before the first render can consume the stagger on a busy runner.
        if (!args.Contains("--palette")) Pump(120);
        // Existing business suites retain their library fixtures; the home suite verifies the new default.
        if (!args.Contains("--home") && !args.Contains("--palette") && !args.Contains("--empty")) { model.ShowInstancesCommand.Execute(null); Pump(150); }
        var readyMs = clock.Elapsed.TotalMilliseconds;
        var passed = 0;
        void Check(string name, bool condition) { if (!condition) throw new InvalidOperationException(name); passed++; Console.WriteLine("PASS " + name); }
        T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
        void Capture(string name, bool resetPointer=true)
        {
            if(resetPointer) { window.MouseMove(new Point(0,0)); window.MouseMove(new Point(0,0)); }
            Pump(220); window.UpdateLayout();
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.ClientSize.Width, (int)window.ClientSize.Height), new Vector(96,96));
            bitmap.Render(window); bitmap.Save(Path.Combine(root, name + ".png"));
        }
        void Click(Control control)
        {
            // 底部状态栏常驻后内容区变矮：先滚进可视区再按坐标点击，和真实操作一致。
            control.BringIntoView();
            Pump(60); window.UpdateLayout();
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window) ?? throw new InvalidOperationException("Control is detached");
            window.MouseMove(point); window.MouseDown(point, MouseButton.Left); Pump(25); window.MouseUp(point, MouseButton.Left); Pump(120);
        }
        try
        {
            if(args.Contains("--live-scroll")){LiveCatalogScrollChecks.Run(model,window,Pump,Check,Capture);Check("真实检索与滚动无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} live catalog scroll checks passed");return 0;}
            if(args.Contains("--card-fade-preview")){CardFadePreview.Record(model,window,root,Pump);return 0;}
            if(args.Contains("--instance-storage")){InstanceStorageUiChecks.Run(model,window,workbenchFixture,Pump,Check,Capture);Check("实例与内存页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} instance storage checks passed");return 0;}
            if(args.Contains("--catalog-refinement")){CatalogRefinementChecks.Run(model,window,resourceFixture,installFixture,Pump,Check,Capture);Check("资源分类与版本检索无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} catalog refinement checks passed");return 0;}
            if(args.Contains("--resource-interaction")){ResourceInteractionChecks.Run(model,window,resourceFixture,root,Pump,Check,Capture);Check("资源交互无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} resource interaction checks passed");return 0;}
            if(registryChecks is not null){registryChecks.Run(model,Pump,Check);Console.WriteLine($"{passed} Horizon registry checks passed");return 0;}
            if(args.Contains("--horizon")||liveHorizon){HorizonUiChecks.Run(model,window,root,Pump,Check,Capture,liveHorizon);Check("Rust 页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} Horizon UI checks passed");return 0;}
            if(args.Contains("--gray")){var task=GrayUiChecks.Run(model,window,launch,root,ms=>{Pump(ms);return Task.CompletedTask;},false);PumpUntil(()=>task.IsCompleted,20000);task.GetAwaiter().GetResult();Check("灰度功能无绑定错误",log.Errors.Count==0);return 0;}
            if(args.Contains("--navigation-split")){NavigationSeparationChecks.Run(model,window,Pump,Check,Capture);Check("独立网络与设置无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} navigation separation checks passed");return 0;}
            if(args.Contains("--controls")){var task=ControlStyleChecks.Run(model,window,root,ms=>{Pump(ms);return Task.CompletedTask;},Check);task.GetAwaiter().GetResult();Check("控件样式无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} control style checks passed");return 0;}
            if(args.Contains("--navigation-fixes")){NavigationFixChecks.Run(model,window,Pump,Check,Capture);PageMotionChecks.Run(model,window,Pump,Check,()=>http.Requests);Check("导航修复无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} navigation fix checks passed");return 0;}
            if(args.Contains("--workbench-consistency")){WorkbenchChecks.Consistency(model,window,Pump,Check,Capture);Check("所有A页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} workbench consistency checks passed");return 0;}
            if(args.Contains("--workbench-manage")){ModWorkbenchUiChecks.Run(model,window,workbenchFixture,Pump,Check,Capture,Click,root);MaintenanceUiChecks.Run(window,Pump,Check,Capture);ModpackUpgradeUiChecks.Run(model,window,Pump,Check,Capture,root);SettingsSyncUiChecks.Run(model,window,Pump,Check,Capture,root);Check("实例管理无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} workbench management checks passed");return 0;}
            if(args.Contains("--first-install"))
            {
                Environment.SetEnvironmentVariable("MCLAUNCHER_GAME_ROOT", null);
                var target = Directory.CreateDirectory(Path.Combine(root, "首次安装")).FullName;
                var vm = model.Download;
                model.ShowDownloadsCommand.Execute(null);
                Pump(100);
                vm.SelectVersionCommand.Execute(new VersionItem("1.21.4", "release", DateTimeOffset.UtcNow));
                foreach (var marker in new[] { "saves", "mods", "versions" })
                {
                    var external = Path.Combine(root, "external-" + marker);
                    Directory.CreateDirectory(Path.Combine(external, marker));
                    model.GameFolderPicker = (_, _) => Task.FromResult<string?>(external);
                    var blocked = vm.InstallVersionCommand.ExecuteAsync(null);
                    PumpUntil(() => blocked.IsCompleted, 3000);
                    Check("保护外部目录 " + marker, vm.FooterStatus.Contains("外部游戏库") &&
                        !model.TryUseGameRoot(external, out _) && !File.Exists(Path.Combine(external, ".fangyu-library")) &&
                        !model.IsConfirmOpen && !model.DurableTasks.Any());
                }
                model.GameFolderPicker = (_, _) => throw new IOException("picker failure");
                var failed = vm.InstallVersionCommand.ExecuteAsync(null);
                PumpUntil(() => failed.IsCompleted, 3000);
                Check("目录选择异常可见且能重试", vm.FooterStatus.Contains("失败") && vm.InstallVersionCommand.CanExecute(null));
                var changed = Directory.CreateDirectory(Path.Combine(root, "changed")).FullName;
                model.GameFolderPicker = (_, _) => Task.FromResult<string?>(changed);
                var stale = vm.InstallVersionCommand.ExecuteAsync(null);
                Directory.CreateDirectory(Path.Combine(changed, "mods"));
                model.ConfirmOkCommand.Execute(null);
                PumpUntil(() => stale.IsCompleted, 3000);
                Check("确认时重新验证目录", vm.FooterStatus.Contains("外部游戏库") && !File.Exists(Path.Combine(changed, ".fangyu-library")) && !model.DurableTasks.Any());
                model.GameFolderPicker = (_, _) => Task.FromResult<string?>(target);
                var pending = vm.InstallVersionCommand.ExecuteAsync(null);
                Check("未确认目录时等待，不创建任务", model.IsConfirmOpen && !pending.IsCompleted && !model.DurableTasks.Any());
                model.ConfirmCancelCommand.Execute(null);
                PumpUntil(() => pending.IsCompleted, 3000);
                Check("取消后显示原因且未安装", vm.FooterStatus.Contains("已取消") && !model.DurableTasks.Any());
                var retry = vm.InstallVersionCommand.ExecuteAsync(null);
                model.ConfirmOkCommand.Execute(null);
                PumpUntil(() => retry.IsCompleted, 5000);
                retry.GetAwaiter().GetResult();
                Check("确认后自动在新目录安装一次", model.IsTaskPage && model.DurableTasks.Count == 1 && Directory.Exists(Path.Combine(target, "versions", "1.21.4")));
                return 0;
            }
            if(args.Contains("--workbench-catalog")){VersionInstallChecks.Run(model,window,installFixture,Pump,Check,Capture,Click);ResourceCenterChecks.Run(model,window,resourceFixture,Pump,Check,Capture,Click);CatalogScrollChecks.Run(model,window,resourceFixture,Pump,Check,Capture);Check("安装与资源无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} workbench catalog checks passed");return 0;}
            if(args.Contains("--workbench-account")){ExperienceUiChecks.Run(model,window,appearanceFixture,resourceFixture,Pump,Check,Capture,root);SkinPreviewChecks.Run(root,Check,Pump);LauncherUpdateUiChecks.Run(window,Pump,Check,Capture);Check("账号与设置无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} workbench account checks passed");return 0;}
            if(args.Contains("--workbench")){HomeUiChecks.Run(model,window,services.GetRequiredService<MultiplayerFixture>(),launch,Pump,Check,Capture,Click,()=>http.Requests,root);Check("A 主页和实例无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} workbench home checks passed");return 0;}
            if(args.Contains("--workbench-shell")){WorkbenchChecks.Shell(model,window,Pump,Check,Capture,Click);Check("A 外壳无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} workbench shell checks passed");return 0;}
            if(args.Contains("--showcase-disabled")||args.Contains("--showcase-invalid")){ShowcaseChecks.Disabled(model,window,Pump,Check);Check("正常模式无开发绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} showcase gate checks passed");return 0;}
            if(args.Contains("--showcase")){ShowcaseChecks.Run(model,window,services.GetRequiredService<MultiplayerFixture>(),launch,Pump,Check,Capture,Click,()=>http.Requests);Check("开发预览无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} showcase checks passed");return 0;}
            if(args.Contains("--components")){ComponentChecks.Run(model,window,services.GetRequiredService<MultiplayerFixture>(),Pump,Check,Capture);Check("全局组件无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} component checks passed");return 0;}
            if(args.Contains("--palette")){CommandPaletteChecks.Run(model,window,Pump,Check,Capture,root);Check("命令面板无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} command palette checks passed");return 0;}
            if(args.Contains("--home")){HomeUiChecks.Run(model,window,services.GetRequiredService<MultiplayerFixture>(),launch,Pump,Check,Capture,Click,()=>http.Requests,root);Check("首页无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} home checks passed");return 0;}
            if(args.Contains("--page-motion")){PageMotionChecks.Run(model,window,Pump,Check,()=>http.Requests);Check("页面动效无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} page motion checks passed");return 0;}
            if(args.Contains("--sidebar")){SidebarUiChecks.Run(model,window,Pump,Check,Capture,Click,data);Check("侧边栏无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} sidebar checks passed");return 0;}
            if(args.Contains("--shell")){ShellUiChecks.Run(model,window,Pump,Check,Capture,Click,data,root);Check("标题栏与主题无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} shell checks passed");return 0;}
            if(args.Contains("--multiplayer")){MultiplayerUiChecks.Run(model,window,services.GetRequiredService<MultiplayerFixture>(),launch,Pump,Check,Capture);Check("联机页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} multiplayer UI checks passed");return 0;}
            if(args.Contains("--instance-icons")){InstanceIconUiChecks.Run(model,window,Pump,Check,Capture,root);Check("实例图标页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} instance icon checks passed");return 0;}
            if(args.Contains("--library-storage")){LibraryStorageUiChecks.Run(model,window,Pump,Check,Capture,root,resourceFixture);Check("目录存储页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} library storage UI checks passed");return 0;}
            if(args.Contains("--mod-check-bypass")){ModCheckBypassUiChecks.Run(model,window,Pump,(name,okay)=>Check(name,okay),root,launch,bypassLog);Check("模组检查逃生口页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} mod check bypass checks passed");return 0;}
            if(args.Contains("--skin-preview")){SkinPreviewChecks.Run(root,Check,Pump);return 0;}
            if(args.Contains("--settings-sync")){SettingsSyncUiChecks.Run(model,window,Pump,Check,Capture,root);Check("设置同步与动效无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} settings sync checks passed");return 0;}
            if(args.Contains("--pack-upgrade")){ModpackUpgradeUiChecks.Run(model,window,Pump,Check,Capture,root);Check("整合包页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} pack upgrade checks passed");return 0;}
            if(args.Contains("--launcher-update")){LauncherUpdateUiChecks.Run(window,Pump,Check,Capture);Check("自动更新页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} launcher update checks passed");return 0;}
            if(args.Contains("--maintenance")){MaintenanceUiChecks.Run(window,Pump,Check,Capture);Check("维护页面无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} maintenance checks passed");return 0;}
            if(args.Contains("--workspace")){WorkspaceUiChecks.Run(model,window,Pump,Check,Capture,Click,root);Check("新版工作区无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} workspace checks passed");return 0;}
            if(args.Contains("--mod-workbench")){ModWorkbenchUiChecks.Run(model,window,workbenchFixture,Pump,Check,Capture,Click,root);Check("模组工作台无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} mod workbench checks passed");return 0;}
            if(args.Contains("--redesign")){UiV11RedesignChecks.Run(model,window,Pump,Check,root);Check("M9专项无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} redesign checks passed");return 0;}
            if(args.Contains("--unknown-theme")){Check("未知历史主题回退默认深色",!model.IsLightTheme && model.SelectedTheme?.Id=="aurora" && model.ThemeChoices.Count==2);Check("未知主题持久化已清理",Launcher.Application.Settings.AppearanceStore.Read(data).ThemeId=="aurora");Check("未知主题无绑定错误",log.Errors.Count==0);Console.WriteLine($"{passed} unknown theme checks passed");return 0;}
            if(args.Contains("--legacy-theme"))
            {
                Check("旧彩色主题迁移为深色主题", !model.IsLightTheme && model.SelectedTheme?.Id=="aurora" && model.ThemeChoices.Count==2);
                var saved=Launcher.Application.Settings.AppearanceStore.Read(data);
                Check("迁移保存深色主题并清除旧配色", saved.ThemeId=="aurora" && saved.CustomTheme is null);
                Check("迁移保留其他外观偏好", saved.MotionMode=="off" && saved.WallpaperOpacity==0.35);
                Check("旧主题迁移后无绑定错误", log.Errors.Count==0);
                return 0;
            }
            if(args.Contains("--empty"))
            {
                Check("首次启动直接进入主页面",!model.HasOverlay&&model.Instances.Count==0&&model.ShellPage=="home");
                Check("空游戏库也不阻塞首页联网",http.Requests==0);
                Capture("empty-library");
                model.CreateInstanceCommand.Execute(null);Pump(120);
                Check("添加游戏直接打开发现资源",model.IsDiscoverPage&&model.Download.IsVersionMode);
                Check("移除旧安装向导弹窗",!window.GetVisualDescendants().OfType<AnimatedDialog>().Any(c=>c.Name=="SetupDialog"));
                Capture("create-instance-discover");
                model.ShowHomeCommand.Execute(null);Pump(50);
                Check("可以从资源返回空首页",model.IsHomePage&&!model.HasInstances&&!model.HasOverlay);
                Check("首次启动页面没有绑定错误", log.Errors.Count==0);
                Console.WriteLine($"{passed} empty startup checks passed");
                return 0;
            }
            if(args.Contains("--live-catalog"))
            {
                void WaitLive(Task task) { PumpUntil(()=>task.IsCompleted,45000); if(!task.IsCompleted) throw new TimeoutException("Live request timed out");task.GetAwaiter().GetResult();Pump(100); }
                var livePacks=args.Contains("--live-packs");
                model.IsInstanceSection=false;model.Download.SelectedCategory=model.Download.Categories.First(c=>!c.IsSeparator&&c.Category==(livePacks?Launcher.Domain.Content.DownloadCategory.Modpack:Launcher.Domain.Content.DownloadCategory.Mod));model.Download.Query=livePacks?"Fabulously Optimized":"sodium";
                WaitLive(model.Download.SearchCommand.ExecuteAsync(null));
                Check("真实平台返回项目元数据",model.Download.Results.Any(i=>(livePacks||i.Slug=="sodium")&&i.DownloadsText.Length>0));
                var project=model.Download.Results.First(i=>livePacks||i.Slug=="sodium");PumpUntil(()=>project.IconBytes is {Length:>0},25000);
                Check("真实项目原色图标下载成功",project.IconBytes is {Length:>0});Capture("live-resource-list");
                WaitLive(model.Download.OpenResourceCommand.ExecuteAsync(project));
                if(livePacks)
                {
                    Check("真实整合包介绍页可用",model.Download.ShowsPackOverview&&model.Download.PackDescription.Length>0);Capture("live-pack-overview");
                    model.Download.ShowPackVersionsCommand.Execute(null);Pump(100);
                }
                Check("真实项目版本可按游戏版本浏览",model.Download.ResourceReleaseGroups.Count>0);Capture("live-resource-versions");
                Check("真实项目无绑定错误",log.Errors.Count==0);return 0;
            }
            Check("真实版本目录加载", model.Instances.Count == 3 && model.SelectedInstance is not null);
            Check("外观提供深浅双主题", model.ThemeChoices.Count==2 && model.ThemeChoices.Select(t=>t.Id).SequenceEqual(new[]{"aurora","glacier"}));
            Check("双主题均含非灰阶强调色", model.ThemeChoices.Select(t=>Color.Parse(t.Definition.Colors["AccentBrush"])).All(c=>c.R!=c.G || c.G!=c.B));
            Check("首页构造不联网", http.Requests == 0);
            // 底部状态栏常驻：实例数 / 已选 / 排序 / Ctrl K + 键位提示；旧的「就绪」状态行与 JAVA EDITION 不再出现
            var statusBar = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "StatusBar");
            Check("底部状态栏常驻显示", statusBar.IsEffectivelyVisible);
            Check("状态栏汇总包含实例数、已选、排序与 Ctrl K", statusBar.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "StatusBarSummary").Inlines.Count == 6);
            Check("状态栏不再显示键位提示", !statusBar.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("kbd")));
            Check("底栏不再显示 JAVA EDITION", !statusBar.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "JAVA EDITION"));
            Check("底栏不再显示旧状态行", !statusBar.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == model.StatusText));
            // 侧栏分组标题：启动 / 联机 / 内容 / 系统
            var navGroups = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("nav-group")).ToArray();
            Check("侧栏提供四个分组标题", navGroups.Select(t => t.Text).SequenceEqual(new[] { "启动", "内容", "联机", "系统" }) && navGroups.All(t => t.IsEffectivelyVisible));
            Check("新版界面不依赖 WPF 程序集", !typeof(MainWindow).Assembly.GetReferencedAssemblies().Any(a=>a.Name is "PresentationCore" or "PresentationFramework" or "WindowsBase"));
            Check("缺少安全存储时不降级明文令牌", !PlatformUi.CanStoreSecrets(null));
            Check("首页启动按钮连接共用业务命令", Find<Button>("LaunchButton").Command == model.LaunchCommand);
            Check("主操作接入矢量图标", Find<Button>("LaunchButton").Content is IconLabel { Icon:"ActionPlay" } && Find<Button>("LibraryNav").Content is IconLabel { Icon:"NavVersions" });
            Check("图标保留素材原色", IconCatalog.Items["Tile.LoaderVanilla"].Parts.Where(p=>p.Fill is not null).Select(p=>Color.Parse(p.Fill!)).Any(c=>c.R!=c.G || c.G!=c.B));
            Check("全部矢量图标可解码", IconCatalog.Items.Values.SelectMany(icon=>icon.Parts).All(part=>Geometry.Parse(part.Path) is not null));
            Check("版本类型图标可区分加载器与整合包", new InstanceIconConverter().Convert(new InstanceCard("fabric","fabric-loader-0.16.9-1.21","Fabric","Fabric","1.21",false),typeof(string),null,System.Globalization.CultureInfo.InvariantCulture).ToString()=="Tile.LoaderFabric" && new InstanceIconConverter().Convert(new InstanceCard("pack","1.21","Pack","Pack","1.21",true),typeof(string),null,System.Globalization.CultureInfo.InvariantCulture).ToString()=="Tile.LoaderModpack");
            Capture("home-light");
            var accountEntry=Find<Button>("HeaderAccountButton");
            var accountMenu=(MenuFlyout)accountEntry.Flyout!;
            Click(accountEntry);
            var manageAccount=accountMenu.Items.OfType<MenuItem>().Single(item=>item.Header is "管理账号");
            var manageAccountCommand=manageAccount.Command;
            Check("账号菜单可打开并连接管理命令",accountMenu.IsOpen&&manageAccountCommand==model.OpenAccountsCommand);
            accountMenu.Hide();
            manageAccountCommand!.Execute(null); Pump(120);
            Check("管理账号入口打开账号面板",model.IsAccountsOpen);
            Capture("accounts"); model.CloseAccountsCommand.Execute(null); Pump(50);
            Click(Find<Button>("SettingsEntry")); Check("设置入口打开外观选项", model.IsPreferencesOpen && Find<Border>("PreferencesSurface").IsEffectivelyVisible);
            var preferences=Find<Border>("PreferencesSurface");
            Click(Find<Button>("NetworkNav"));
            Check("网络使用独立页面", model.IsNetworkOpen && !model.IsAppearanceOpen && !model.IsPreferencesOpen && Find<AnimatedContentHost>("PageHost").Content is Launcher.Desktop.Views.NetworkView);
            model.ProxyModeIndex=1; model.SaveNetworkCommand.Execute(null);
            Check("统一设置保留网络保存功能", Launcher.Application.Settings.ProxySettingsStore.Read(data).Mode==Launcher.Application.Settings.ProxyMode.Direct);
            model.ProxyModeIndex=2; model.ProxyAddress="invalid proxy"; model.SaveNetworkCommand.Execute(null);
            Check("无效代理提示错误且不覆盖已保存配置", model.NetworkHint.Length>0 && Launcher.Application.Settings.ProxySettingsStore.Read(data).Mode==Launcher.Application.Settings.ProxyMode.Direct);
            Capture("settings-network");
            model.CloseTopOverlayCommand.Execute(null); Pump(60);
            Check("统一设置可关闭并恢复页面操作", !model.IsPreferencesOpen && !model.HasOverlay);
            model.OpenNetworkCommand.Execute(null); Pump(50);
            Check("网络快捷入口打开独立网络页", model.IsNetworkOpen && model.ShellPage=="network" && model.ProxyModeIndex==1);
            Click(Find<Button>("SettingsEntry"));
            Check("网络返回外观时仅显示一个设置面板", model.IsAppearanceOpen && !model.IsNetworkOpen && model.IsPreferencesOpen);
            Check("固定浅色主题且已写盘",model.IsLightTheme&&File.ReadAllText(Path.Combine(data, "appearance.json")).Contains("glacier"));
            Capture("appearance"); model.CloseAppearanceCommand.Execute(null); Pump(50);
            if(OperatingSystem.IsWindows())
            {
                Check("一体化标题栏保留可缩放窗口", window.ExtendClientAreaToDecorationsHint && window.CanResize && Find<Button>("MaximizeButton").IsEffectivelyVisible);
                Click(Find<Button>("MaximizeButton"));
                Check("最大化后提供还原入口", window.WindowState==WindowState.Maximized && Avalonia.Automation.AutomationProperties.GetName(Find<Button>("MaximizeButton"))=="还原窗口");
                Click(Find<Button>("MaximizeButton"));
                Check("还原按钮恢复普通窗口", window.WindowState==WindowState.Normal);
                Click(Find<Button>("MinimizeButton"));
                Check("标题栏最小化按钮可用", window.WindowState==WindowState.Minimized);
                window.WindowState=WindowState.Normal; window.Activate(); Pump(60);
            }
            Check("固定浅色时不显示主题快切",!window.GetVisualDescendants().OfType<Button>().Any(b=>b.Name=="ThemeSwitchButton"));
            Check("日间主题已保存", model.IsLightTheme && Launcher.Application.Settings.AppearanceStore.Read(data).ThemeId=="glacier");
            var primaryForeground=(ISolidColorBrush)Avalonia.Application.Current!.Resources["PrimaryTextBrush"]!;
            Check("日间主按钮使用白字", primaryForeground.Color==Colors.White);
            Check("日间矢量图标同步主按钮字色", Find<Button>("LaunchButton").GetVisualDescendants().OfType<UiIcon>().Single().Foreground is ISolidColorBrush { Color:var iconColor } && iconColor==Colors.White);
            Check("其他配色入口已移除", !window.GetVisualDescendants().OfType<Button>().Any(b=>b.Content is string name && name is "导入配色" or "导出配色"));
            model.IsSettingsOpen = true; Pump(40);
            model.MemoryMb = 3072; model.SaveSettingsCommand.Execute(null);
            Check("版本设置写入真实实例", InstanceSettings.Load(game,model.SelectedInstance!.InstanceId).MemoryMb == 3072);
            model.IsSettingsOpen = false;
            model.SelectedInstance = model.Instances[1]; Pump(50);
            Check("版本选择更新实例详情",model.SelectedHomeEntry?.Instance.InstanceId==model.SelectedInstance.InstanceId);
            var before = model.SelectedInstance.InstanceId;
            Click(Find<Button>("LaunchButton")); PumpUntil(() => !model.IsBusy, 3000);
            Check("启动按钮走真实启动准备并交给进程适配器", launch.Starts == 1 && launch.Plan?.MainClass == "net.minecraft.client.main.Main");
            Check("启动后恢复可交互", !model.IsBusy);
            // Switch the visual section directly: a navigation rendering check must not fetch public version lists.
            for (var i=0;i<20;i++) model.IsInstanceSection = i%2==0;
            model.IsInstanceSection=false; Pump(80); Capture("discover");
            Check("资源页可渲染", window.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="发现资源"));
            model.IsInstanceSection=true; model.SelectedMotion=model.MotionChoices.Single(m=>m.Id=="smooth"); Pump(300);
            for(var i=0;i<8;i++) { model.IsInstanceSection=!model.IsInstanceSection; Pump(12); }
            model.IsInstanceSection=true; Pump(350);
            Check("开启动画时快速往返切页仍显示当前页面", Find<Button>("LaunchButton").IsEffectivelyVisible && Find<Button>("LaunchButton").IsEffectivelyEnabled);
            // 过渡期间最多两页，结束后只挂当前页。
            {
                var host = Find<Launcher.Desktop.Controls.AnimatedContentHost>("PageHost");
                var pageTypes = new[] { "LibraryView", "DiscoverView", "ExperienceView", "PreferencesView", "GameDetailView", "MultiplayerView" };
                int AttachedPageCount() => window.GetVisualDescendants().OfType<Control>()
                    .Count(c => pageTypes.Contains(c.GetType().Name));
                model.ShowInstancesCommand.Execute(null); Pump(300);
                for (var i = 0; i < 12; i++)
                {
                    (i % 2 == 0 ? (Action)(() => model.OpenAppearanceCommand.Execute(null)) : () => model.ShowInstancesCommand.Execute(null))();
                    Pump(12);
                }
                model.ShowInstancesCommand.Execute(null); Pump(300);
                var attached = AttachedPageCount();
                Check($"快速连续切页后只挂当前页（页面实例 {attached} 个）",
                    attached == 1 && host.Content is Launcher.Desktop.Views.LibraryView && Math.Abs(host.Opacity - 1) < 0.01);
                Check("实色切页底层不参与透明度动画", host.Opacity >= 0.99);

                model.OpenAppearanceCommand.Execute(null); Pump(80);
                Check("切到设置时最多挂两页", AttachedPageCount() <= 2 && host.Content is Launcher.Desktop.Views.PreferencesView);
                model.ShowInstancesCommand.Execute(null); Pump(80);
                Check("切回游戏库时最多挂两页", AttachedPageCount() <= 2 && host.Content is Launcher.Desktop.Views.LibraryView);
            }

            model.OpenAppearanceCommand.Execute(null); model.CloseAppearanceCommand.Execute(null); model.OpenAccountsCommand.Execute(null); Pump(250);
            Check("快速切换弹窗后可继续操作", model.IsAccountsOpen && !model.IsAppearanceOpen);
            model.CloseAccountsCommand.Execute(null); Pump(250);
            var feedback=Find<Button>("HeaderAccountButton");
            var launchButton=Find<Button>("LaunchButton");
            var hoverShadow=launchButton.GetVisualDescendants().OfType<Border>().Single(b=>b.Name=="HoverShadow");
            window.MouseMove(new Point(0,0)); Pump(220);
            var launchPoint=launchButton.TranslatePoint(new Point(launchButton.Bounds.Width/2,launchButton.Bounds.Height/2),window)!.Value;
            window.MouseMove(launchPoint);
            Pump(220); Capture("button-hover",false);
            Check("主按钮悬停不显示多余阴影",launchButton.IsPointerOver&&!hoverShadow.IsVisible);
            var savedMotionMode = Launcher.Desktop.MotionPreferences.Mode;
            Launcher.Desktop.MotionPreferences.Mode = "smooth"; Pump(40);
            var launchesBeforePress=launch.Starts;
            window.MouseDown(launchPoint,MouseButton.Left); Pump(60);
            var rippleHost = launchButton.GetVisualDescendants().OfType<Canvas>().FirstOrDefault(c => c.Name == "RippleHost");
            var stateLayer = launchButton.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "StateLayer");
            Check("主按钮按下有颜色反馈且不播放水波纹",stateLayer is { Opacity: > 0 }&&rippleHost is { Children.Count: 0 });
            Pump(160);
            Check("按压时文字保持清晰",launchButton.Opacity>0.95);
            Check("主操作按钮按压时同样收回", Math.Abs(launchButton.RenderTransform!.Value.M11 - 0.98) < 0.01);
            Launcher.Desktop.MotionPreferences.Mode = savedMotionMode; Pump(40);
            window.MouseMove(new Point(0,0)); window.MouseUp(new Point(0,0),MouseButton.Left); Pump(250);
            Check("移出后松开不会误启动",launch.Starts==launchesBeforePress);
            Check("松开后恢复正常尺寸",launchButton.RenderTransform!.Value.M11>=0.99);
            Find<Button>("LibraryNav").Focus(NavigationMethod.Tab); feedback.Focus(NavigationMethod.Tab); Pump(80);
            Check("键盘导航显示焦点框", feedback.IsFocused && feedback.GetVisualDescendants().OfType<Border>().Single(b=>b.Name=="FocusRing").IsVisible);
            feedback.IsEnabled=false; Pump(30); Click(feedback);
            Check("禁用按钮不可触发账号弹窗", !model.IsAccountsOpen && !feedback.IsEffectivelyEnabled && feedback.Opacity<0.6);
            feedback.IsEnabled=true;
            model.SelectedMotion=model.MotionChoices.Single(m=>m.Id=="off"); Check("关闭动画立即生效", !MotionPreferences.Enabled && window.Classes.Contains("reduced-motion"));
            window.Width=900; window.Height=640; Pump(60); Capture("home-compact");
            model.ShowHomeCommand.Execute(null); Pump(100);
            var libraryScroll=Find<ScrollViewer>("HomeScroll");
            var verticalBar=libraryScroll.GetVisualDescendants().OfType<ScrollBar>().First(b=>b.Orientation==Avalonia.Layout.Orientation.Vertical && b.GetVisualAncestors().OfType<ScrollViewer>().First()==libraryScroll);
            Check("首页滚动条只在内容溢出时显示", libraryScroll.VerticalScrollBarVisibility==ScrollBarVisibility.Auto && verticalBar.IsVisible==(libraryScroll.Extent.Height>libraryScroll.Viewport.Height));
            var scrollPoint=libraryScroll.TranslatePoint(new Point(60,60),window)!.Value;
            window.MouseMove(scrollPoint); window.MouseWheel(scrollPoint,new Vector(0,-3)); Pump(100);
            Check("首页可用滚轮滚动", libraryScroll.Offset.Y>0);
            libraryScroll.Offset=default; libraryScroll.Focus(NavigationMethod.Tab);
            window.KeyPress(Key.PageDown,RawInputModifiers.None,PhysicalKey.PageDown,null); window.KeyRelease(Key.PageDown,RawInputModifiers.None,PhysicalKey.PageDown,null); Pump(60);
            Check("首页保留键盘翻页", libraryScroll.Offset.Y>0);
            window.KeyPress(Key.PageUp,RawInputModifiers.None,PhysicalKey.PageUp,null); window.KeyRelease(Key.PageUp,RawInputModifiers.None,PhysicalKey.PageUp,null); Pump(60);
            Check("首页可用键盘翻回上方",libraryScroll.Offset.Y==0);
            libraryScroll.Offset=default; Capture("home-compact");
            var homeLaunch=Find<Button>("HomeLaunchButton");
            Check("最小窗口下启动入口仍在窗口内",homeLaunch.TranslatePoint(new Point(0,0),window) is { X:>=0,Y:>=0 } p && p.X+homeLaunch.Bounds.Width<=window.ClientSize.Width+1);
            VersionInstallChecks.Run(model, window, installFixture, Pump, Check, Capture, Click);
            var metadataChecks=VersionInstallChecks.CheckMetadataAsync(Check); PumpUntil(()=>metadataChecks.IsCompleted,3000); metadataChecks.GetAwaiter().GetResult();
            ResourceCenterChecks.Run(model,window,resourceFixture,Pump,Check,Capture,Click);
            CatalogScrollChecks.Run(model,window,resourceFixture,Pump,Check,Capture);
            var presentationChecks=ResourceCenterChecks.CheckPresentationCacheAsync(root,Check);PumpUntil(()=>presentationChecks.IsCompleted,5000);presentationChecks.GetAwaiter().GetResult();
            ExperienceUiChecks.Run(model,window,appearanceFixture,resourceFixture,Pump,Check,Capture,root);
            SkinPreviewChecks.Run(root,Check,Pump);
            WorkspaceUiChecks.Run(model,window,Pump,Check,Capture,Click,root);
            ModWorkbenchUiChecks.Run(model,window,workbenchFixture,Pump,Check,Capture,Click,root);
            MaintenanceUiChecks.Run(window,Pump,Check,Capture);
            LauncherUpdateUiChecks.Run(window,Pump,Check,Capture);
            ModpackUpgradeUiChecks.Run(model,window,Pump,Check,Capture,root);
            SettingsSyncUiChecks.Run(model,window,Pump,Check,Capture,root);
            // 删除确认：危险动作的确认按钮要红底白字，其他确认维持主色
            model.SelectedInstance = model.Instances.First(); Pump(80);            model.DeleteInstanceCommand.Execute(null); Pump(150);
            var dangerOk = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("danger-solid"));
            Check("删除版本的确认框弹出且确认按钮带危险样式", model.IsConfirmOpen && dangerOk is not null && dangerOk.Content as string == "删除");
            Check("删除确认按钮红底白字",
                dangerOk!.Background is ISolidColorBrush redFill && redFill.Color == ((ISolidColorBrush)Avalonia.Application.Current!.Resources["DangerFillBrush"]!).Color
                && dangerOk.Foreground is ISolidColorBrush whiteText && whiteText.Color == Colors.White);
            Capture("confirm-delete-danger");
            model.ConfirmCancelCommand.Execute(null); Pump(120);
            Check("取消删除后实例仍在且弹窗关闭", model.Instances.Count >= 3 && !model.IsConfirmOpen
                && !window.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("danger-solid") && b.IsEffectivelyVisible));
            Check("普通确认按钮不带危险样式", window.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("primary")));
            window.Width=1180; window.Height=800; model.ShowInstancesCommand.Execute(null); Pump(150);
            var sidebar=Find<Border>("SidebarPanel");
            var libraryNav=Find<Button>("LibraryNav");
            var labels=Find<Grid>("SidebarBrandExpanded");
            Check("宽窗口展开侧栏并显示导航文字",!model.IsSidebarCollapsed&&sidebar.Width==216&&labels.IsEffectivelyVisible);
            Click(Find<ToggleButton>("SidebarToggle")); Pump(250);
            var compactToggle=Find<ToggleButton>("SidebarToggleCollapsed");
            Check("收起侧栏保留导航、标题图标和展开按钮",model.IsSidebarCollapsed&&sidebar.Width==64&&
                !labels.IsEffectivelyVisible&&libraryNav.IsEffectivelyVisible&&Find<Image>("TitleAppIcon").IsEffectivelyVisible&&compactToggle.IsEffectivelyVisible);
            Check("收起侧栏后显示导航提示并保存偏好",ToolTip.GetServiceEnabled(libraryNav)&&Launcher.Application.Settings.AppearanceStore.Read(data).SidebarCollapsed);
            Capture("home-collapsed");
            Click(compactToggle); Pump(250);
            Check("真实点击再次展开恢复标题和导航",!model.IsSidebarCollapsed&&sidebar.Width==216&&labels.IsEffectivelyVisible&&
                !Launcher.Application.Settings.AppearanceStore.Read(data).SidebarCollapsed&&!ToolTip.GetServiceEnabled(libraryNav));
            window.Width=900; Pump(100);
            Check("最小窗口自动使用紧凑侧栏但不改变偏好",sidebar.Width==64&&!model.IsSidebarCollapsed&&libraryNav.IsEffectivelyVisible);
            window.Width=1180; Pump(100);
            Check("恢复宽窗口时还原已保存的侧栏偏好",sidebar.Width==216&&labels.IsEffectivelyVisible);

            var indicator=Find<Border>("NavIndicator");
            var list=Find<DockPanel>("NavList");
            bool PointsTo(Button button)
            {
                var y=button.TranslatePoint(new Point(0,(button.Bounds.Height-indicator.Height)/2),list)?.Y;
                return indicator.IsVisible&&y is double expected&&indicator.RenderTransform is TranslateTransform offset&&Math.Abs(offset.Y-expected)<1;
            }
            Check("唯一导航指示条对准游戏实例",window.GetVisualDescendants().Count(c=>c.Name=="NavIndicator")==1&&PointsTo(libraryNav));
            var multiplayerNav=Find<Button>("MultiplayerNav"); Click(multiplayerNav); Pump(300);
            Check("导航指示条移动到联机入口",model.IsMultiplayerPage&&PointsTo(multiplayerNav));
            model.ShowInstancesCommand.Execute(null); Pump(300);
            Check("返回游戏实例后恢复指示条位置",PointsTo(libraryNav));
            Check("无数据绑定错误", log.Errors.Count==0);
            using(var portableServices=LauncherServices.Create(s=>s.RemoveAll<ISecretProtector>()))
            {
                var portableModel=portableServices.GetRequiredService<MainViewModel>();
                Check("缺少 Windows 加密服务时仍能创建跨平台首页", portableModel.Instances.Count>=3);
                Check("缺少安全存储时禁用微软登录入口", !portableModel.LoginCommand.CanExecute(null));
            }
            File.WriteAllText(Path.Combine(root,"checks.json"),JsonSerializer.Serialize(new { passed, viewConstructionAndFirstLayoutMs=readyMs, networkRequestsBeforeUserActions=0, launchRequests=launch.Starts, bindingErrors=log.Errors },new JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine($"{passed} checks passed. View construction and initial layout: {readyMs:F0} ms");
            return 0;
        }
        catch(Exception e)
        {
            Console.Error.WriteLine(e); foreach(var error in log.Errors) Console.Error.WriteLine(error);
            Capture("failure"); return 1;
        }
        finally { window.Close(); PlatformUi.Window=null; }
    }
    private static void Pump(int milliseconds)
    {
        var clock=Stopwatch.StartNew();
        Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        do { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); } while(clock.ElapsedMilliseconds<milliseconds);
        Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(1); Dispatcher.UIThread.RunJobs();
    }
    private static void PumpUntil(Func<bool> condition,int timeout) { var clock=Stopwatch.StartNew(); while(!condition() && clock.ElapsedMilliseconds<timeout) Pump(10); }
}

internal sealed class OfflineHandler : HttpMessageHandler
{
    public int Requests;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) { Requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)); }
}
internal sealed class TestJava(string path) : IJavaLocator
{
    public Task<IReadOnlyList<JavaInstall>> DiscoverAsync(CancellationToken ct=default) => Task.FromResult<IReadOnlyList<JavaInstall>>([new(path,21,"21","Fixture","x64")]);
    public Task<JavaInstall?> ProbeAsync(string path,CancellationToken ct=default) => Task.FromResult<JavaInstall?>(new(path,21,"21","Fixture","x64"));
}
internal sealed class TestLauncher : IProcessLauncher
{
    public int Starts; public LaunchPlan? Plan;
    public IGameProcess? NextProcess;
    public IGameProcess Start(LaunchPlan plan,string log,IReadOnlyDictionary<string,string>? env=null) { Starts++; Plan=plan; var process=NextProcess??new TestProcess();NextProcess=null;return process; }
    private sealed class TestProcess : IGameProcess { public int Id=>19442; public bool HasExited=>true; public Task<int> WaitForExitAsync(CancellationToken ct=default)=>Task.FromResult(0); public void Kill(){} public void Dispose(){} }
}
internal sealed class BindingLog : ILogSink
{
    public List<string> Errors {get;}=[];
    public bool IsEnabled(LogEventLevel level,string area)=>level>=LogEventLevel.Warning && area=="Binding";
    public void Log(LogEventLevel level,string area,object? source,string messageTemplate)=>Errors.Add(messageTemplate);
    public void Log(LogEventLevel level,string area,object? source,string messageTemplate,params object?[] values)=>Errors.Add(messageTemplate+" "+string.Join(",",values.Select(v=>v?.ToString())));
}
