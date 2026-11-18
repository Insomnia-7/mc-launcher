using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Application.Diagnostics;
using Launcher.Application.Experience;
using Launcher.Infrastructure.Horizon;

namespace Launcher.App.ViewModels;

public sealed record RustCatalogEntry(HorizonProject Project,HorizonRelease Release,string Problem)
{
    public string Title=>Project.Name+" · "+Release.Version;
    public string Meta=>"MC "+Release.Game+" · "+Release.Api+" · "+Project.SignatureText;
    public string Hint=>Problem.Length==0?"适用于当前 Rust 实例":Problem;
    public bool Compatible=>Problem.Length==0;
}
public sealed partial class MainViewModel
{
    [ObservableProperty] private int _rustTab;
    [ObservableProperty] private string _rustQuery="";
    [ObservableProperty] private string _rustInstanceQuery="";
    [ObservableProperty] private string _rustBuildFilter="全部构建";
    [ObservableProperty] private string? _rustWorld;
    [ObservableProperty] private RustCatalogEntry? _selectedRustResource;
    [ObservableProperty] private HorizonInstalledContent? _selectedRustInstalled;
    [ObservableProperty] private string _rustCatalogHint="选择 Rust 实例后刷新官方资源索引。";
    [ObservableProperty] private bool _rustCatalogBusy;
    public ObservableCollection<RustCatalogEntry> RustResources {get;}=[];
    public ObservableCollection<HorizonInstalledContent> RustInstalled {get;}=[];
    public ObservableCollection<string> RustWorlds {get;}=[];
    public ObservableCollection<string> RustBuildFilters {get;}=["全部构建"];
    private HorizonContentIndex? _rustIndex;
    private JsonElement _rustContentApi;
    private readonly Dictionary<string,JsonElement> _rustApis=[];
    private readonly HashSet<string> _horizonStarting=[];
    private int _rustSelectionRevision;
    public bool RustInstancesTab=>RustTab==0;
    public bool RustBuildsTab=>RustTab==1;
    public bool RustResourcesTab=>RustTab>=2;
    public bool RustDataTab=>RustTab==5;
    public bool RustModsTab=>RustTab==2;
    public bool RustModpacksTab=>RustTab==3;
    public bool RustResourcepacksTab=>RustTab==4;
    public bool RustShadersTab=>RustTab==6;
    public bool RustHasSelection=>SelectedHorizonInstance is not null;
    public string RustSelectedName=>SelectedHorizonInstance?.Name??"尚未选择实例";
    public bool CanInstallRustResource=>!HorizonBusy&&SelectedRustResource?.Compatible==true&&(!RustDataTab||RustWorld is not null);
    public bool RustIsStarting=>SelectedHorizonInstance is {} instance&&_horizonStarting.Contains(instance.Id);
    public bool CanLaunchRust=>CanEditHorizon&&RustHasSelection&&!RustIsStarting;
    public string RustLaunchTitle=>RustIsStarting?"正在启动…":"启动游戏";
    public string RustSelectionText=>SelectedHorizonInstance is {} instance?"安装目标："+instance.Name+" · "+instance.Build.Title:"请先在实例管理中选择一个 Rust 实例。";
    public string RustKind=>RustTab switch{2=>"mod",3=>"modpack",4=>"resourcepack",5=>"datapack",_=>"shader"};
    public string RustResourceTitle=>RustTab switch{2=>"Rust 模组",3=>"Rust 整合包",4=>"Rust 资源包",5=>"Rust 数据包",_=>"Rust 光影包"};
    public IEnumerable<HorizonInstance> FilteredRustInstances=>HorizonInstances.Where(i=>(RustBuildFilter=="全部构建"||i.Build.Title==RustBuildFilter)&&(RustInstanceQuery.Length==0||i.Name.Contains(RustInstanceQuery,StringComparison.OrdinalIgnoreCase)||i.Build.Title.Contains(RustInstanceQuery,StringComparison.OrdinalIgnoreCase)));
    public string RustInstanceCount=>$"{FilteredRustInstances.Count()} / {HorizonInstances.Count}";
    public string RustInstalledDetails=>SelectedRustInstalled is {} item?$"{item.Name} · {item.Version}\n{(item.Enabled?"已启用":"已禁用")}\n"+string.Join("\n",item.Files):"选择已安装资源后可以禁用、启用或删除。";
    public string RustGraphicsInfo
    {
        get
        {
            if(SelectedHorizonInstance is not {} instance)return "";
            var file=Path.Combine(_horizon.GameDirectory(instance),"horizon-graphics.txt");
            var options=File.Exists(file)?File.ReadAllLines(file).Where(l=>l.StartsWith("lodDistance:")||l.StartsWith("farDetail:")||l.StartsWith("resolutionScale:")||l.StartsWith("dynamicResolution:")):[];
            return "Horizon 的远景使用独立细节层级。可在游戏画质设置中关闭远景（LOD 距离设为 0）进行对照。方隅保留游戏画质设置。"+string.Concat(options.Select(l=>"\n"+l));
        }
    }
    [RelayCommand] private void SetRustTab(string? tab)
    {
        if(int.TryParse(tab,out var value)&&value is >=0 and <=6)RustTab=value;
    }
    [RelayCommand] private void OpenRustResources(){OpenHorizon();RustTab=2;}
    partial void OnRustTabChanged(int value)
    {
        foreach(var property in new[]{nameof(RustInstancesTab),nameof(RustBuildsTab),nameof(RustResourcesTab),nameof(RustDataTab),nameof(RustModsTab),nameof(RustModpacksTab),nameof(RustResourcepacksTab),nameof(RustShadersTab),nameof(RustResourceTitle)})OnPropertyChanged(property);
        RefreshRustCatalog();RefreshRustInstalled();
        if(value>=2&&_rustIndex is null&&!RustCatalogBusy)_=RefreshRustResourcesAsync();
    }
    partial void OnRustQueryChanged(string value)=>RefreshRustCatalog();
    partial void OnRustInstanceQueryChanged(string value)=>NotifyRustInstances();
    partial void OnRustBuildFilterChanged(string value)=>NotifyRustInstances();
    partial void OnSelectedRustInstalledChanged(HorizonInstalledContent? value)=>OnPropertyChanged(nameof(RustInstalledDetails));
    partial void OnSelectedRustResourceChanged(RustCatalogEntry? value)=>OnPropertyChanged(nameof(CanInstallRustResource));
    partial void OnRustWorldChanged(string? value)=>OnPropertyChanged(nameof(CanInstallRustResource));
    private void NotifyRustInstances()
    {
        var selected=SelectedHorizonInstance;
        OnPropertyChanged(nameof(FilteredRustInstances));OnPropertyChanged(nameof(RustInstanceCount));
        if(selected is not null&&FilteredRustInstances.Contains(selected))SelectedHorizonInstance=selected;
    }
    private void RefreshRustBuildFilters()
    {
        var selected=RustBuildFilter;var titles=HorizonInstances.Select(i=>i.Build.Title).Distinct().ToArray();
        foreach(var old in RustBuildFilters.Where(x=>x!="全部构建"&&!titles.Contains(x)).ToArray())RustBuildFilters.Remove(old);
        foreach(var title in titles)if(!RustBuildFilters.Contains(title))RustBuildFilters.Add(title);
        RustBuildFilter=RustBuildFilters.Contains(selected)?selected:"全部构建";NotifyRustInstances();
    }
    private void NotifyRustLaunch()
    {
        foreach(var property in new[]{nameof(RustIsStarting),nameof(CanLaunchRust),nameof(RustLaunchTitle),nameof(CanInstallRustResource)})OnPropertyChanged(property);
    }
    private async Task SelectRustInstanceAsync()
    {
        var revision=++_rustSelectionRevision;
        foreach(var property in new[]{nameof(RustHasSelection),nameof(RustSelectedName),nameof(RustSelectionText),nameof(RustGraphicsInfo)})OnPropertyChanged(property);
        NotifyRustLaunch();_rustContentApi=default;RefreshRustInstalled();RefreshRustCatalog();RustWorlds.Clear();RustWorld=null;
        if(SelectedHorizonInstance is not {} instance)return;
        HorizonName=instance.Name;
        var saves=Path.Combine(_horizon.GameDirectory(instance),"saves");
        if(Directory.Exists(saves))foreach(var world in Directory.EnumerateDirectories(saves).Where(p=>File.Exists(Path.Combine(p,"level.dat"))))RustWorlds.Add(Path.GetFileName(world));
        RustWorld=RustWorlds.FirstOrDefault();
        try
        {
            if(!_rustApis.TryGetValue(instance.Build.ClientHash,out var api))api=await _horizon.ContentApiAsync(instance.Build,CancellationToken.None);
            if(revision!=_rustSelectionRevision)return;
            _rustApis[instance.Build.ClientHash]=api;_rustContentApi=api;RefreshRustCatalog();
        }
        catch(Exception ex){if(revision==_rustSelectionRevision)RustCatalogHint="构建兼容信息读取失败："+ErrorText.Describe(ex);}
    }
    [RelayCommand] private async Task RefreshRustResourcesAsync()
    {
        if(RustCatalogBusy||HorizonBusy)return;RustCatalogBusy=true;RustCatalogHint="正在读取 Horizon 官方资源索引…";
        try
        {
            _rustIndex=await _horizon.ContentClient.LoadAsync(CancellationToken.None);
            if(SelectedHorizonInstance is {} instance&&!_horizonRunning.Contains(instance.Id))
            {
                foreach(var installed in HorizonContent.Installed(_horizon.GameDirectory(instance)))
                    if(installed.Enabled&&_rustIndex.Revoked.Any(r=>r.Id==installed.Id&&(r.Sha256 is null||r.Sha256.Equals(installed.Sha256,StringComparison.OrdinalIgnoreCase))))
                    {HorizonContent.Change(_horizon.GameDirectory(instance),installed,false);HorizonHint="已禁用上游撤回的资源："+installed.Name;}
            }
            RefreshRustCatalog();RefreshRustInstalled();
        }
        catch(Exception ex){RustCatalogHint="Rust 资源索引读取失败，可重试："+ErrorText.Describe(ex);}
        finally{RustCatalogBusy=false;}
    }
    private void RefreshRustCatalog()
    {
        RustResources.Clear();SelectedRustResource=null;
        if(_rustIndex is null)return;
        var instance=SelectedHorizonInstance;
        foreach(var project in _rustIndex.Projects.Where(p=>p.Kind==RustKind||RustKind=="shader"&&p.Kind=="shaderpack"||RustKind=="mod"&&p.Kind=="native-mod"))
        {
            if(RustQuery.Length>0&&!string.Join(' ',project.Name,project.Id,project.Summary).Contains(RustQuery,StringComparison.OrdinalIgnoreCase))continue;
            var versions=project.Versions.OrderByDescending(v=>v.Published).ToArray();
            var selected=instance is null?versions.FirstOrDefault():versions.FirstOrDefault(v=>HorizonContent.Compatibility(project,v,_rustIndex,_rustContentApi,instance.Build.Minecraft).Length==0)??versions.FirstOrDefault();
            if(selected is not null)RustResources.Add(new(project,selected,instance is null?"请选择目标 Rust 实例":HorizonContent.Compatibility(project,selected,_rustIndex,_rustContentApi,instance.Build.Minecraft)));
        }
        RustCatalogHint=$"Horizon 官方索引 · {RustResources.Count} 项 · 仅安装兼容当前构建的 Rust 资源"+(RustResources.Count==0?"。当前分类暂无匹配项目，可刷新或调整搜索。":"");
    }
    private void RefreshRustInstalled()
    {
        RustInstalled.Clear();SelectedRustInstalled=null;
        if(SelectedHorizonInstance is not {} instance)return;
        foreach(var item in HorizonContent.Installed(_horizon.GameDirectory(instance)).Where(i=>i.Kind==RustKind||RustKind=="shader"&&i.Kind=="shaderpack"))RustInstalled.Add(item);
    }
    [RelayCommand] private Task InstallRustResourceAsync()=>HorizonOperation(async ct=>
    {
        if(SelectedHorizonInstance is not {} instance||SelectedRustResource is not {Compatible:true} item||_rustIndex is null){HorizonHint="请先选择兼容的资源和 Rust 实例。";return;}
        if(_horizonRunning.Contains(instance.Id)){HorizonHint="请先退出此 Rust 实例，再安装资源。";return;}
        var content=_rustContentApi;var index=_rustIndex;var world=RustWorld;
        await _horizon.ValidateBuildAsync(instance.Build,ct);
        await _horizon.ContentClient.InstallAsync(item.Project,item.Release,index,content,instance.Build.Minecraft,_horizon.GameDirectory(instance),world,new Progress<string>(t=>HorizonHint=t),ct);
        RefreshRustInstalled();HorizonHint="已安装 "+item.Title+"，下次启动生效。";
    });
    [RelayCommand] private void ToggleRustResource()
    {
        if(SelectedHorizonInstance is not {} instance||SelectedRustInstalled is not {} item||HorizonBusy)return;
        if(_horizonRunning.Contains(instance.Id)){HorizonHint="请先退出此 Rust 实例。";return;}
        if(item.Kind=="modpack"){HorizonHint="整合包内的模组请在模组分类中分别管理。";return;}
        if(!item.Enabled&&_rustIndex?.Revoked.Any(r=>r.Id==item.Id&&(r.Sha256 is null||r.Sha256.Equals(item.Sha256,StringComparison.OrdinalIgnoreCase)))==true){HorizonHint="此资源已被上游撤回，不能启用。";return;}
        try{HorizonContent.Change(_horizon.GameDirectory(instance),item,!item.Enabled);RefreshRustInstalled();HorizonHint="资源状态已更新，下次启动生效。";}catch(Exception ex){HorizonHint=ErrorText.Describe(ex);}
    }
    [RelayCommand] private void DeleteRustResource()
    {
        if(SelectedHorizonInstance is not {} instance||SelectedRustInstalled is not {} item||HorizonBusy)return;
        if(_horizonRunning.Contains(instance.Id)){HorizonHint="请先退出此 Rust 实例。";return;}
        AskConfirm("删除 Rust 资源？",item.Kind=="modpack"?"移除整合包记录，保留其中的模组、配置和世界；可在各分类中分别管理。":"删除所选资源文件，保留世界存档。",item.Name,"删除",async()=>await HorizonOperation(ct=>
        {HorizonContent.Change(_horizon.GameDirectory(instance),item,null);RefreshRustInstalled();return Task.CompletedTask;}));
    }
    [RelayCommand] private void OpenRustResourceFolder()
    {
        if(SelectedHorizonInstance is not {} instance)return;
        var directory=SelectedRustInstalled is {Files.Length:>0} item?Path.GetDirectoryName(ExperienceFiles.Child(_horizon.GameDirectory(instance),item.Files[0]))!:_horizon.GameDirectory(instance);
        if(Directory.Exists(directory))Process.Start(new ProcessStartInfo(directory){UseShellExecute=true});
    }
    [RelayCommand] private void RenameRustInstance()
    {
        if(HorizonBusy||SelectedHorizonInstance is not {} instance)return;
        var name=HorizonName.Trim();if(name.Length is 0 or >80){HorizonHint="实例名称需要 1–80 个字符。";return;}
        var renamed=instance with{Name=name};var index=HorizonInstances.IndexOf(instance);HorizonInstances[index]=renamed;SelectedHorizonInstance=renamed;SaveHorizon();HorizonHint="实例已重命名。";
    }
    [RelayCommand] private Task ScanRustInstancesAsync()=>HorizonOperation(ct=>
    {
        var root=Path.Combine(_horizon.Root,"instances");var found=0;
        if(Directory.Exists(root))foreach(var directory in Directory.EnumerateDirectories(root))
        {
            ct.ThrowIfCancellationRequested();ExperienceFiles.RejectLinks(directory);
            var instance=ExperienceFiles.Read<HorizonInstance>(Path.Combine(directory,"fangyu-instance.json"));
            if(instance is null||instance.Id!=Path.GetFileName(directory)||HorizonInstances.Any(i=>i.Id==instance.Id)||!HorizonBuilds.Contains(instance.Build))continue;
            HorizonInstances.Add(instance);found++;
        }
        SaveHorizon();NotifyRustInstances();HorizonHint=$"本地 Rust 实例扫描完成，新增 {found} 个实例。";return Task.CompletedTask;
    });
    [RelayCommand] private void DeleteRustInstance()
    {
        if(HorizonBusy||SelectedHorizonInstance is not {} instance)return;
        if(_horizonRunning.Contains(instance.Id)){HorizonHint="请先退出此 Rust 实例。";return;}
        AskConfirm("删除 Rust 实例？","删除此实例的存档、配置和资源。其他实例与共用构建保留。",instance.Name,"删除实例",async()=>await HorizonOperation(ct=>
        {
            if(_horizonRunning.Contains(instance.Id))throw new InvalidOperationException("实例正在运行，未删除。");
            var directory=_horizon.GameDirectory(instance);if(Directory.Exists(directory))ExperienceFiles.DeleteTree(directory,Path.Combine(_horizon.Root,"instances"));
            HorizonInstances.Remove(instance);SelectedHorizonInstance=HorizonInstances.FirstOrDefault();SaveHorizon();HorizonHint="已删除 Rust 实例。";return Task.CompletedTask;
        }));
    }
    [RelayCommand] private void DeleteRustBuild()
    {
        if(HorizonBusy||SelectedHorizonBuild is not {} build)return;
        if(HorizonInstances.Any(i=>i.Build.Directory==build.Directory)){HorizonHint="此构建仍被实例使用，请先删除相关实例。";return;}
        var managed=Path.GetFullPath(build.Directory).StartsWith(Path.Combine(_horizon.Root,"builds")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        AskConfirm("移除 Rust 构建？",managed?"删除这个未使用的受管客户端构建。":"移除导入记录，保留外部构建文件。",build.Title,"移除构建",async()=>await HorizonOperation(ct=>
        {if(HorizonInstances.Any(i=>i.Build.Directory==build.Directory))throw new InvalidOperationException("构建已被实例使用。");if(managed&&Directory.Exists(build.Directory))ExperienceFiles.DeleteTree(build.Directory,Path.Combine(_horizon.Root,"builds"));HorizonBuilds.Remove(build);SelectedHorizonBuild=HorizonBuilds.LastOrDefault();SaveHorizon();HorizonHint="构建已移除。";return Task.CompletedTask;}));
    }
}
