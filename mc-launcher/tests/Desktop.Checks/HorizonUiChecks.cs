using Avalonia.Controls;
using Avalonia.VisualTree;
using Launcher.App;
using Launcher.App.ViewModels;
using Launcher.Desktop;
using Launcher.Desktop.Controls;
using Launcher.Desktop.Views;
using Launcher.Infrastructure.Horizon;

internal static class HorizonUiChecks
{
    public static void Run(MainViewModel model,MainWindow window,string root,Action<int> pump,Action<string,bool> check,Action<string,bool> capture,bool live=false)
    {
        void Complete(Task task){var watch=System.Diagnostics.Stopwatch.StartNew();while(!task.IsCompleted&&watch.ElapsedMilliseconds<30000)pump(20);task.GetAwaiter().GetResult();pump(100);}
        T Find<T>(string name)where T:Control=>window.GetVisualDescendants().OfType<T>().Single(x=>x.Name==name);
        var java=model.SelectedInstance;var javaCount=model.Instances.Count;
        model.OpenHorizonCommand.Execute(null);pump(120);
        check("Rust 页面有独立主导航",model.ShellPage=="horizon"&&!model.IsLibraryPage&&Find<Button>("RustNav").Classes.Contains("active")&&!Find<Button>("LibraryNav").Classes.Contains("active"));
        check("Rust 页面单独挂载",Find<AnimatedContentHost>("PageHost").Content is HorizonView);
        check("Rust 页面保留实例导航高亮背景",Find<Border>("NavSelection").IsVisible&&Find<Border>("NavIndicator").IsVisible);
        check("空实例页可直接前往构建下载",window.GetVisualDescendants().OfType<Button>().Any(b=>b.Name=="RustEmptyBuildsButton"&&b.IsEffectivelyVisible&&b.IsEffectivelyEnabled));
        model.CreateHorizonInstanceCommand.Execute(null);
        check("未选择构建不能创建实例",model.HorizonInstances.Count==0&&model.HorizonHint.Contains("构建"));
        var directory=HorizonFixture.CreateBuild(Path.Combine(root,"native-fixture"));Complete(model.ImportHorizonBuildAsync(directory));
        check("导入完整构建会检测接口",model.HorizonBuilds.Count==1&&model.SelectedHorizonBuild?.Minecraft=="26.3");
        var buildsNav=Find<Button>("RustBuildsNav");
        buildsNav.Command!.Execute(buildsNav.CommandParameter);pump(100);
        check("客户端导航参数可以从真实控件进入客户端页",model.RustBuildsTab);
        check("Rust 页面提供本地扫描和清理按钮",Find<Button>("ScanHorizonButton").Command==model.ScanHorizonCommand&&Find<Button>("ClearHorizonCacheButton").Command==model.ClearHorizonCacheCommand);
        Complete(model.ScanHorizonCommand.ExecuteAsync(null));
        check("本地扫描刷新已导入构建且不重复",model.HorizonBuilds.Count==1&&model.HorizonHint.Contains("1 个"));
        model.ClearHorizonCacheCommand.Execute(null);pump(40);
        check("缓存清理先说明保留存档并请求确认",model.HasOverlay);
        model.ConfirmCancelCommand.Execute(null);pump(40);
        check("取消清理保留本地构建",model.HorizonBuilds.Count==1&&File.Exists(Path.Combine(directory,HorizonClient.ClientName)));
        model.HorizonName=" ";model.CreateHorizonInstanceCommand.Execute(null);check("空白名称不会保存",model.HorizonInstances.Count==0);
        model.HorizonName="Rust 生存世界";model.CreateHorizonInstanceCommand.Execute(null);model.CreateHorizonInstanceCommand.Execute(null);
        check("同名 Rust 实例保持不同标识",model.HorizonInstances.Count==2&&model.HorizonInstances[0].Id!=model.HorizonInstances[1].Id);
        check("Rust 实例不混入 Java 启动列表",model.Instances.Count==javaCount&&ReferenceEquals(java,model.SelectedInstance));
        check("侧栏总计实例且导航使用游戏实例",model.InstanceCountText==$"{javaCount+2} 个实例"&&Find<Button>("LibraryNav").Content is IconLabel {Text:"游戏实例"});
        model.RustTab=0;pump(100);
        model.RustRenameText="Rust 创造模式";model.RenameRustInstanceCommand.Execute(null);pump(80);
        model.RustInstanceQuery="创造";pump(40);check("Rust 实例可以重命名和本地搜索",model.FilteredRustInstances.Count()==1&&model.SelectedHorizonInstance?.Name=="Rust 创造模式");
        model.RustTab=2;pump(100);
        var target=Find<ComboBox>("RustResourceTarget");
        target.SelectedItem=model.HorizonInstances.First();pump(80);
        check("实例筛选保留时仍能在资源页切换安装目标",target.IsEffectivelyVisible&&model.SelectedHorizonInstance==model.HorizonInstances.First()&&model.RustInstanceQuery=="创造");
        if(live)
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();
            while((model.RustCatalogBusy||model.RustCompatibilityStatus.StartsWith("正在"))&&watch.ElapsedMilliseconds<25000)pump(25);
            model.SelectedRustResource=model.RustResources.FirstOrDefault(resource=>resource.Compatible);
            pump(120);
            check("实时官方模组索引有兼容结果且可安装",model.RustResources.Count>0&&Find<Button>("InstallRustResourceButton").IsEffectivelyEnabled);
            var downloadCounts=model.RustResources.Select(row=>row.Project.Downloads??-1).ToArray();
            check("下载排行采用官方项目下载量",downloadCounts.Length>1&&downloadCounts[0]>0&&downloadCounts.SequenceEqual(downloadCounts.OrderDescending()));
            model.RustQuery="更多照明";pump(60);
            var lights=model.RustResources.SingleOrDefault(row=>row.Project.Id=="additional_lights");
            check("中文译名和简介生效，兼容信息不显示校验哈希",lights is not null&&lights.Title.StartsWith("更多照明")&&lights.Summary.Contains("壁挂火把")&&!lights.Meta.Contains("SHA")&&lights.DownloadsText.Contains("次下载"));
            model.RustQuery="Additional Lights";pump(40);
            lights=model.RustResources.SingleOrDefault(row=>row.Project.Id=="additional_lights");
            check("可用原名找到汉化后的项目",lights is not null&&lights.Title.StartsWith("更多照明"));
            watch.Restart();
            while(lights?.IconBytes is null&&watch.ElapsedMilliseconds<20000)pump(25);
            check("作者图标链接和图像内容来自 Horizon 官方索引",lights?.Project.Icon?.Contains("/icons/additional_lights.")==true&&lights.IconBytes is {Length:>8});
            model.RustQuery="";pump(80);
            Find<ComboBox>("RustCatalogSort").SelectedIndex=1;pump(80);
            var titles=model.RustResources.Select(row=>row.Title).ToArray();
            check("可切换为中文名称排序",titles.SequenceEqual(titles.Order(StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"),true))));
            Find<ComboBox>("RustCatalogSort").SelectedIndex=0;pump(450);
            capture("horizon-resources-live",true);
            using var http=new HttpClient();
            var game=new HorizonClient(http,AppPaths.DataDirectory).GameDirectory(model.SelectedHorizonInstance!);
            var installed=new HorizonInstalledContent("additional_lights","Additional Lights","mod","3.1.4","fixture",[]);
            Launcher.Application.Experience.ExperienceFiles.Write(Path.Combine(game,".fangyu-content.json"),new[]{installed});
        }
        window.Width=900;window.Height=560;pump(150);
        check("最小窗口保留资源列表高度及安装入口",Find<ListBox>("RustResourceList").Bounds.Height>=96&&Find<Button>("InstallRustResourceButton").IsEffectivelyVisible);
        capture("horizon-resources-minimum",true);
        model.ShowRustInstalledCommand.Execute(null);pump(60);
        check("切到已安装时让出整个列表并保留安装目标",model.RustShowingInstalled&&ReferenceEquals(target.SelectedItem,model.SelectedHorizonInstance)&&!Find<ListBox>("RustResourceList").IsEffectivelyVisible);
        if(live)
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();
            while(model.RustInstalled.FirstOrDefault()?.IconBytes is null&&watch.ElapsedMilliseconds<5000)pump(25);
            check("已安装列表使用同一个项目译名和原图",model.RustInstalled.SingleOrDefault() is {Name:"更多照明",IconBytes.Length:>8});
        }
        window.Width=1180;window.Height=800;pump(60);
        model.RustTab=0;pump(60);
        model.RustInstanceQuery="";pump(40);check("清空检索恢复所有 Rust 实例",model.FilteredRustInstances.Count()==2);
        var scanned=model.HorizonInstances.First();model.HorizonInstances.Remove(scanned);Complete(model.ScanRustInstancesCommand.ExecuteAsync(null));
        check("本地扫描可恢复已登记目录的实例",model.HorizonInstances.Count==2&&model.HorizonInstances.Any(i=>i.Id==scanned.Id));
        Complete(model.PrepareHorizonCommand.ExecuteAsync(null));
        check("离线身份不能下载 Rust 游戏资源",model.HorizonHint.Contains("微软账号")&&!Directory.Exists(Path.Combine(AppPaths.DataDirectory,"horizon","minecraft")));
        Complete(model.LaunchHorizonCommand.ExecuteAsync(null));
        check("离线身份不能启动 Rust 客户端",model.HorizonHint.Contains("微软账号")&&!File.Exists(Path.Combine(AppPaths.DataDirectory,"horizon","instances",model.SelectedHorizonInstance!.Id,"argv.json")));
        check("账号检查失败后恢复操作",!model.HorizonBusy&&model.CanEditHorizon);
        using(var http=new HttpClient())
        {
            var reloaded=new HorizonClient(http,AppPaths.DataDirectory);
            check("Rust 实例独立持久化且无会话凭据",File.ReadAllText(Path.Combine(reloaded.Root,"instances.json")).Contains("Rust")&&!File.ReadAllText(Path.Combine(reloaded.Root,"instances.json")).Contains("access_token"));
        }
        foreach(var theme in new[]{"light","dark"})
        {
            model.SelectThemeModeCommand.Execute(theme);pump(100);capture("horizon-"+theme,true);
            window.Width=1000;window.Height=680;pump(100);
            check($"{theme} 最小窗口保留底部状态",Find<TextBlock>("HorizonStatus").IsEffectivelyVisible&&Find<TextBlock>("HorizonStatus").Bounds.Height>0);
            capture("horizon-compact-"+theme,true);window.Width=1180;window.Height=800;pump(60);
        }
        model.OpenNetworkCommand.Execute(null);pump(80);check("Rust 到网络只选中网络",model.ShellPage=="network"&&!model.IsLibraryPage);
        model.OpenAppearanceCommand.Execute(null);pump(80);check("Rust 到设置只选中设置",model.IsSettingsPage&&!model.IsLibraryPage);
        model.ShowInstancesCommand.Execute(null);pump(100);
        check("返回 Java 实例保留原选择",model.ShellPage=="library"&&ReferenceEquals(java,model.SelectedInstance));
    }
}
