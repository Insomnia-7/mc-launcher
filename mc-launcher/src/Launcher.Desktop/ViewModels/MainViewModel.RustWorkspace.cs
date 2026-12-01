using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Application.Diagnostics;
using Launcher.Application.Experience;
using Launcher.Application.Mods;
using Launcher.Infrastructure.Horizon;

namespace Launcher.App.ViewModels;

public sealed partial class RustCatalogEntry(HorizonProject project,HorizonRelease release,string problem,
    string name,string summary,int? rank) : ObservableObject
{
    public HorizonProject Project { get; } = project;
    public HorizonRelease Release { get; } = release;
    public string Title => name + " · " + Release.Version;
    public string Summary => TranslatedSummary ?? summary;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private string? _translatedSummary;
    public string Meta => "MC " + Release.Game + " · API " + Release.Api;
    public string DownloadsText => Project.Downloads is >= 0 and var count
        ? $"第 {rank} 名 · {ResourceChinese.Count(count)} 次下载" : "暂无下载统计";
    public string Hint => Compatible ? "适用于当前 Rust 实例" : problem;
    public bool Compatible => problem.Length == 0;
    [ObservableProperty] private byte[]? _iconBytes;
}

public sealed partial class RustInstalledEntry(HorizonInstalledContent content,HorizonProject? project) : ObservableObject
{
    public HorizonInstalledContent Content { get; } = content;
    public string? IconUrl => project?.Icon;
    public string Name { get; } = HorizonChinese.Translate(content.Id,content.Name,project?.Summary??"").Name;
    [ObservableProperty] private byte[]? _iconBytes;
}

public sealed partial class MainViewModel
{
    [ObservableProperty] private int _rustTab;
    [ObservableProperty] private string _rustQuery="";
    [ObservableProperty] private string _rustInstanceQuery="";
    [ObservableProperty] private string _rustBuildFilter="全部构建";
    [ObservableProperty] private string? _rustWorld;
    [ObservableProperty] private RustCatalogEntry? _selectedRustResource;
    [ObservableProperty] private RustInstalledEntry? _selectedRustInstalled;
    [ObservableProperty] private string _rustCatalogHint="正在读取 Horizon 官方资源索引…";
    [ObservableProperty] private bool _rustCatalogBusy;
    [ObservableProperty] private bool _rustShowingInstalled;
    [ObservableProperty] private bool _rustCreatingInstance;
    [ObservableProperty] private string _rustRenameText="";
    [ObservableProperty] private bool _rustCompatibleOnly=true;
    [ObservableProperty] private int _rustSortIndex;
    [ObservableProperty] private string _rustCompatibilityStatus="";
    public ObservableCollection<RustCatalogEntry> RustResources {get;}=[];
    public ObservableCollection<RustInstalledEntry> RustInstalled {get;}=[];
    public ObservableCollection<string> RustWorlds {get;}=[];
    public ObservableCollection<string> RustBuildFilters {get;}=["全部构建"];
    private HorizonContentIndex? _rustIndex;
    private CancellationTokenSource? _rustIcons;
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
    public bool RustHasListSelection=>RustListSelection is not null;
    public HorizonInstance? RustListSelection
    {
        get=>FilteredRustInstances.FirstOrDefault(instance=>instance.Id==SelectedHorizonInstance?.Id);
        set{if(value is not null)SelectedHorizonInstance=value;}
    }
    public bool RustHasBuild=>SelectedHorizonBuild is not null;
    public bool RustHasBuilds=>HorizonBuilds.Count>0;
    public bool RustCanManageInstance=>CanEditHorizon&&RustHasSelection&&!RustInstanceRunning;
    public bool RustInstanceRunning=>SelectedHorizonInstance is {} instance&&_horizonRunning.Contains(instance.Id);
    public bool RustCanManageInstalled=>RustCanManageInstance&&SelectedRustInstalled is not null;
    public bool RustCanToggleInstalled=>RustCanManageInstalled&&SelectedRustInstalled?.Content.Kind!="modpack";
    public string RustToggleTitle=>SelectedRustInstalled?.Content.Enabled==true?"禁用":"启用";
    public bool RustNoMatchingInstances=>HasHorizonInstances&&!FilteredRustInstances.Any();
    public bool RustCatalogEmpty=>!RustShowingInstalled&&RustResources.Count==0;
    public bool RustInstalledEmpty=>RustShowingInstalled&&RustInstalled.Count==0;
    public string RustBuildUsage
    {
        get
        {
            if (SelectedHorizonBuild is not {} build) return "";
            var count=HorizonInstances.Count(i=>i.Build.Directory.Equals(build.Directory,StringComparison.OrdinalIgnoreCase));
            return count==0?"没有实例使用此构建":$"{count} 个实例使用此构建";
        }
    }
    public string RustSelectedName=>SelectedHorizonInstance?.Name??"尚未选择实例";
    public bool CanInstallRustResource=>RustCanManageInstance&&!RustCatalogBusy&&SelectedRustResource?.Compatible==true&&(!RustDataTab||RustWorld is not null);
    public bool RustIsStarting=>SelectedHorizonInstance is {} instance&&_horizonStarting.Contains(instance.Id);
    public bool CanLaunchRust=>CanEditHorizon&&RustHasSelection&&!RustIsStarting&&!RustInstanceRunning;
    public string RustLaunchTitle=>RustIsStarting?"正在启动…":RustInstanceRunning?"游戏运行中":"启动游戏";
    public string RustInstallHint
    {
        get
        {
            if (!RustHasSelection) return "请选择安装目标，或在实例页新建实例。";
            if (RustInstanceRunning) return "退出游戏后可更改该实例的资源。";
            if (RustDataTab&&RustWorld is null) return "此实例没有可选世界，请先在游戏中创建世界。";
            if (RustCatalogBusy) return "正在刷新 Horizon 官方资源索引…";
            if (RustCompatibilityStatus.Length>0) return RustCompatibilityStatus;
            return SelectedRustResource?.Hint??"选择一个项目查看可安装版本。";
        }
    }
    public string RustKind=>RustTab switch{2=>"mod",3=>"modpack",4=>"resourcepack",5=>"datapack",_=>"shader"};
    public IEnumerable<HorizonInstance> FilteredRustInstances=>HorizonInstances.Where(i=>(RustBuildFilter=="全部构建"||i.Build.Title==RustBuildFilter)&&(RustInstanceQuery.Length==0||i.Name.Contains(RustInstanceQuery,StringComparison.OrdinalIgnoreCase)||i.Build.Title.Contains(RustInstanceQuery,StringComparison.OrdinalIgnoreCase)));
    public string RustInstanceCount=>$"{FilteredRustInstances.Count()} / {HorizonInstances.Count}";
    public string RustInstalledDetails=>SelectedRustInstalled is {Content:{} item} row?$"{row.Name} · {item.Version}\n{(item.Enabled?"已启用":"已禁用")}\n"+string.Join("\n",item.Files):"选择已安装资源后可以禁用、启用或删除。";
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
    [RelayCommand] private void OpenRustResources(){if(!IsHorizonAvailable)return;OpenHorizon();BrowseInstanceResources();}
    [RelayCommand] private void ShowRustDiscover()=>RustShowingInstalled=false;
    [RelayCommand] private void ShowRustInstalled()=>RustShowingInstalled=true;
    [RelayCommand] private void BeginRustInstance()
    {
        if (!RustHasBuilds){RustTab=1;return;}
        RustInstanceQuery="";
        RustBuildFilter="全部构建";
        RustCreatingInstance=true;
        RustTab=0;
    }
    [RelayCommand] private void CancelRustInstance()=>RustCreatingInstance=false;
    [RelayCommand] private void BrowseInstanceResources()
    {
        RustShowingInstalled=false;
        RustTab=2;
    }
    partial void OnRustTabChanged(int value)
    {
        foreach(var property in new[]{nameof(RustInstancesTab),nameof(RustBuildsTab),nameof(RustResourcesTab),nameof(RustDataTab),nameof(RustModsTab),nameof(RustModpacksTab),nameof(RustResourcepacksTab),nameof(RustShadersTab)})OnPropertyChanged(property);
        NotifyRustInstall();
        RefreshRustCatalog();RefreshRustInstalled();
        if(value>=2&&_rustIndex is null&&!RustCatalogBusy)_=RefreshRustResourcesAsync();
    }
    partial void OnRustQueryChanged(string value)=>RefreshRustCatalog();
    partial void OnRustInstanceQueryChanged(string value)=>NotifyRustInstances();
    partial void OnRustBuildFilterChanged(string value)=>NotifyRustInstances();
    partial void OnSelectedRustInstalledChanged(RustInstalledEntry? value)=>NotifyRustInstalledSelection();
    partial void OnSelectedRustResourceChanged(RustCatalogEntry? value)=>NotifyRustInstall();
    partial void OnRustWorldChanged(string? value){NotifyRustInstall();if(RustDataTab)RefreshRustInstalled();}
    partial void OnRustCompatibleOnlyChanged(bool value)=>RefreshRustCatalog();
    partial void OnRustSortIndexChanged(int value)=>RefreshRustCatalog();
    partial void OnRustShowingInstalledChanged(bool value)
    {
        if(value)RefreshRustInstalled();
        else RefreshRustCatalog();
        NotifyRustResourceLists();
    }
    partial void OnRustCatalogBusyChanged(bool value)=>NotifyRustInstall();
    partial void OnRustCompatibilityStatusChanged(string value)=>NotifyRustInstall();
    partial void OnSelectedHorizonBuildChanged(HorizonBuild? value)=>NotifyRustBuild();
    private void NotifyRustBuild()
    {
        foreach(var property in new[]{nameof(RustHasBuild),nameof(RustHasBuilds),nameof(RustBuildUsage)})OnPropertyChanged(property);
    }
    private void NotifyRustResourceLists()
    {
        OnPropertyChanged(nameof(RustCatalogEmpty));
        OnPropertyChanged(nameof(RustInstalledEmpty));
    }
    private void NotifyRustInstall()
    {
        OnPropertyChanged(nameof(CanInstallRustResource));
        OnPropertyChanged(nameof(RustInstallHint));
    }
    private void NotifyRustInstalledSelection()
    {
        foreach(var property in new[]{nameof(RustInstalledDetails),nameof(RustCanManageInstalled),nameof(RustCanToggleInstalled),nameof(RustToggleTitle)})OnPropertyChanged(property);
    }
    private void NotifyRustInstances()
    {
        OnPropertyChanged(nameof(FilteredRustInstances));OnPropertyChanged(nameof(RustInstanceCount));
        OnPropertyChanged(nameof(RustNoMatchingInstances));
        NotifyRustListSelection();
    }
    private void NotifyRustListSelection()
    {
        OnPropertyChanged(nameof(RustListSelection));
        OnPropertyChanged(nameof(RustHasListSelection));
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
        foreach(var property in new[]{nameof(RustIsStarting),nameof(RustInstanceRunning),nameof(CanLaunchRust),nameof(RustLaunchTitle),nameof(RustCanManageInstance)})OnPropertyChanged(property);
        NotifyRustInstall();
        NotifyRustInstalledSelection();
    }
    private async Task SelectRustInstanceAsync()
    {
        var revision=++_rustSelectionRevision;
        NotifyRustListSelection();
        foreach(var property in new[]{nameof(RustHasSelection),nameof(RustSelectedName),nameof(RustGraphicsInfo)})OnPropertyChanged(property);
        NotifyRustLaunch();_rustContentApi=default;RustCompatibilityStatus="";RefreshRustInstalled();RefreshRustCatalog();RustWorlds.Clear();RustWorld=null;
        if(SelectedHorizonInstance is not {} instance)return;
        RustRenameText=instance.Name;
        RustCompatibilityStatus="正在检查所选构建的资源兼容性…";
        try
        {
            var saves=Path.Combine(_horizon.GameDirectory(instance),"saves");
            if(Directory.Exists(saves))foreach(var world in Directory.EnumerateDirectories(saves).Where(p=>File.Exists(Path.Combine(p,"level.dat"))))RustWorlds.Add(Path.GetFileName(world));
            RustWorld=RustWorlds.FirstOrDefault();
            if(!_rustApis.TryGetValue(instance.Build.ClientHash,out var api))api=await _horizon.ContentApiAsync(instance.Build,CancellationToken.None);
            if(revision!=_rustSelectionRevision)return;
            _rustApis[instance.Build.ClientHash]=api;_rustContentApi=api;
            RustCompatibilityStatus=api.ValueKind==JsonValueKind.Object?"":"构建没有报告资源兼容信息。请在「客户端」重新扫描或安装 Nightly。";
            RefreshRustCatalog();
        }
        catch(Exception ex){if(revision==_rustSelectionRevision)RustCompatibilityStatus="构建检查失败，可刷新重试。"+ErrorText.Describe(ex);}
    }
    [RelayCommand] private async Task RefreshRustResourcesAsync()
    {
        if(!CanEditHorizon||RustCatalogBusy)return;RustCatalogBusy=true;RustCatalogHint="正在读取 Horizon 官方资源索引…";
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
            if(RustHasSelection&&_rustContentApi.ValueKind!=JsonValueKind.Object)
                await SelectRustInstanceAsync();
        }
        catch(Exception ex){RustCatalogHint="Rust 资源索引读取失败，可重试："+ErrorText.Describe(ex);}
        finally{RustCatalogBusy=false;}
    }
    private void RefreshRustCatalog()
    {
        if(RustShowingInstalled)return;
        _rustIcons?.Cancel();
        var selectedId=SelectedRustResource?.Project.Id;
        RustResources.Clear();
        if(_rustIndex is null||!RustResourcesTab)return;
        var instance=SelectedHorizonInstance;
        var projects=_rustIndex.Projects.Where(p=>p.Kind==RustKind||RustKind=="shader"&&p.Kind=="shaderpack"||RustKind=="mod"&&p.Kind=="native-mod")
            .OrderByDescending(p=>p.Downloads is >=0?p.Downloads:null)
            .ThenBy(p=>p.Id,StringComparer.Ordinal).ToArray();
        var entries=new List<RustCatalogEntry>();
        var query=RustQuery.Trim();
        for(var index=0;index<projects.Length;index++)
        {
            var project=projects[index];
            var (name,summary)=HorizonChinese.Translate(project.Id,project.Name,project.Summary);
            if(query.Length>0&&!string.Join(' ',name,summary,project.Name,project.Id,project.Summary).Contains(query,StringComparison.OrdinalIgnoreCase))continue;
            var versions=project.Versions.OrderByDescending(v=>v.Published).ToArray();
            var selected=instance is null?versions.FirstOrDefault():versions.FirstOrDefault(v=>HorizonContent.Compatibility(project,v,_rustIndex,_rustContentApi,instance.Build.Minecraft).Length==0)??versions.FirstOrDefault();
            if(selected is not null)entries.Add(new(project,selected,instance is null?"请选择目标 Rust 实例":HorizonContent.Compatibility(project,selected,_rustIndex,_rustContentApi,instance.Build.Minecraft),
                name,summary,project.Downloads is >=0?index+1:null));
        }
        var compatibleOnly=RustCompatibleOnly&&instance is not null&&_rustContentApi.ValueKind==JsonValueKind.Object;
        var visible=entries.Where(e=>!compatibleOnly||e.Compatible);
        if(RustSortIndex==1)visible=visible.OrderBy(e=>e.Title,StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"),true));
        foreach(var entry in visible)
            RustResources.Add(entry);
        SelectedRustResource=RustResources.FirstOrDefault(e=>e.Project.Id==selectedId);
        RustCatalogHint=RustResources.Count>0?$"Horizon 官方索引 · {RustResources.Count} 个结果":
            projects.Length==0?"Horizon 官方索引在此分类暂无项目。":
            entries.Count==0?"没有匹配的项目，请调整搜索词。":"没有兼容当前构建的结果，可取消「仅兼容」查看原因。";
        NotifyRustResourceLists();
        _=LoadRustIconsAsync(RustResources.Select(entry=>(entry.Project.Icon,(Action<byte[]?>)(bytes=>entry.IconBytes=bytes))),RustResources.ToArray());
    }

    private async Task LoadRustIconsAsync(IEnumerable<(string? Url,Action<byte[]?> SetIcon)> entries,RustCatalogEntry[]? catalog=null)
    {
        _rustIcons?.Cancel();
        using var cancellation=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _rustIcons=cancellation;
        try
        {
            async Task Translate()
            {
                if(catalog is null) return;
                var pending=catalog.Where(entry=>!ResourceChinese.HasChinese(entry.Summary)).ToArray();
                try
                {
                    var translated=await _resourcePresentation.GetLiveTranslationsAsync(pending.Select(entry=>entry.Project.Summary).ToArray(),cancellation.Token);
                    if(cancellation.IsCancellationRequested)return;
                    foreach(var entry in pending)
                        if(translated.TryGetValue(entry.Project.Summary,out var summary))entry.TranslatedSummary=summary;
                }
                catch(Exception ex) when(ex is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException){}
            }
            await Task.WhenAll(entries.Select(async entry =>
            {
                if(!Uri.TryCreate(entry.Url,UriKind.Absolute,out var icon)||icon.Scheme!=Uri.UriSchemeHttps||
                   icon.Host!="horizon-rust.github.io"||!icon.AbsolutePath.StartsWith("/horizon-mods/icons/",StringComparison.Ordinal))return;
                try
                {
                    var bytes=await _resourcePresentation.GetIconAsync(icon.AbsoluteUri,cancellation.Token);
                    if(!cancellation.IsCancellationRequested)entry.SetIcon(bytes);
                }
                catch(Exception ex) when(ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException){}
            }).Append(Translate()));
        }
        finally
        {
            if(ReferenceEquals(_rustIcons,cancellation))_rustIcons=null;
        }
    }
    private void RefreshRustInstalled()
    {
        var selectedId=SelectedRustInstalled?.Content.Id;
        RustInstalled.Clear();SelectedRustInstalled=null;
        if(SelectedHorizonInstance is {} instance)
            foreach(var item in HorizonContent.Installed(_horizon.GameDirectory(instance)).Where(i=>i.Kind==RustKind||RustKind=="shader"&&i.Kind=="shaderpack"))
                if(!RustDataTab||RustWorld is {} world&&item.Files.Any(file=>file.Replace('\\','/').StartsWith($"saves/{world}/datapacks/",StringComparison.Ordinal)))
                    RustInstalled.Add(new(item,_rustIndex?.Projects.FirstOrDefault(project=>project.Id==item.Id)));
        SelectedRustInstalled=RustInstalled.FirstOrDefault(i=>i.Content.Id==selectedId);
        NotifyRustResourceLists();
        if(RustShowingInstalled)
            _=LoadRustIconsAsync(RustInstalled.Select(entry=>(entry.IconUrl,(Action<byte[]?>)(bytes=>entry.IconBytes=bytes))));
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
        if(SelectedHorizonInstance is not {} instance||SelectedRustInstalled?.Content is not {} item||HorizonBusy)return;
        if(_horizonRunning.Contains(instance.Id)){HorizonHint="请先退出此 Rust 实例。";return;}
        if(item.Kind=="modpack"){HorizonHint="整合包内的模组请在模组分类中分别管理。";return;}
        if(!item.Enabled&&_rustIndex?.Revoked.Any(r=>r.Id==item.Id&&(r.Sha256 is null||r.Sha256.Equals(item.Sha256,StringComparison.OrdinalIgnoreCase)))==true){HorizonHint="此资源已被上游撤回，不能启用。";return;}
        try{HorizonContent.Change(_horizon.GameDirectory(instance),item,!item.Enabled);RefreshRustInstalled();HorizonHint="资源状态已更新，下次启动生效。";}catch(Exception ex){HorizonHint=ErrorText.Describe(ex);}
    }
    [RelayCommand] private void DeleteRustResource()
    {
        if(SelectedHorizonInstance is not {} instance||SelectedRustInstalled is not {Content:{} item} row||HorizonBusy)return;
        if(_horizonRunning.Contains(instance.Id)){HorizonHint="请先退出此 Rust 实例。";return;}
        AskConfirm("删除 Rust 资源？",item.Kind=="modpack"?"移除整合包记录，保留其中的模组、配置和世界；可在各分类中分别管理。":"删除所选资源文件，保留世界存档。",row.Name,"删除",async()=>await HorizonOperation(ct=>
        {HorizonContent.Change(_horizon.GameDirectory(instance),item,null);RefreshRustInstalled();return Task.CompletedTask;}));
    }
    [RelayCommand] private void OpenRustResourceFolder()
    {
        if(SelectedHorizonInstance is not {} instance)return;
        var directory=SelectedRustInstalled?.Content is {Files.Length:>0} item?Path.GetDirectoryName(ExperienceFiles.Child(_horizon.GameDirectory(instance),item.Files[0]))!:_horizon.GameDirectory(instance);
        if(Directory.Exists(directory))Process.Start(new ProcessStartInfo(directory){UseShellExecute=true});
    }
    [RelayCommand] private void RenameRustInstance()
    {
        if(HorizonBusy||SelectedHorizonInstance is not {} instance)return;
        var name=RustRenameText.Trim();if(name.Length is 0 or >80){HorizonHint="实例名称需要 1–80 个字符。";return;}
        if(name==instance.Name)return;
        var renamed=instance with{Name=name};
        try
        {
            _horizonInstanceRegistry.Save(HorizonInstances.Select(i=>i==instance ? renamed : i).ToArray());
            HorizonInstances[HorizonInstances.IndexOf(instance)]=renamed;
            SelectedHorizonInstance=renamed;
            WriteHorizonInstanceRecovery(renamed);
            ReportHorizonRegistryStatus("实例已重命名。");
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {HorizonHint=ErrorText.Describe(ex);}
    }
    [RelayCommand] private Task ScanRustInstancesAsync()=>HorizonOperation(ct=>
    {
        ReloadHorizonRegistries();
        _horizonInstanceRegistry.EnsureCurrent();
        _horizonBuildRegistry.EnsureCurrent();
        var root=Path.Combine(_horizon.Root,"instances");var found=new List<HorizonInstance>();
        if(Directory.Exists(root))foreach(var directory in Directory.EnumerateDirectories(root))
        {
            ct.ThrowIfCancellationRequested();ExperienceFiles.RejectLinks(directory);
            var instance=ExperienceFiles.Read<HorizonInstance>(Path.Combine(directory,"fangyu-instance.json"));
            if(instance is null||instance.Id!=Path.GetFileName(directory)||HorizonInstances.Any(i=>i.Id==instance.Id)||!HorizonBuilds.Contains(instance.Build))continue;
            found.Add(instance);
        }
        if(found.Count>0)
        {
            _horizonInstanceRegistry.Save([..HorizonInstances,..found]);
            foreach(var instance in found)HorizonInstances.Add(instance);
        }
        SelectedHorizonInstance??=FilteredRustInstances.FirstOrDefault();
        NotifyRustInstances();ReportHorizonRegistryStatus($"本地 Rust 实例扫描完成，新增 {found.Count} 个实例。");return Task.CompletedTask;
    });
    [RelayCommand] private void DeleteRustInstance()
    {
        if(HorizonBusy||SelectedHorizonInstance is not {} instance)return;
        if(_horizonRunning.Contains(instance.Id)){HorizonHint="请先退出此 Rust 实例。";return;}
        AskConfirm("删除 Rust 实例？","删除此实例的存档、配置和资源。其他实例与共用构建保留。",instance.Name,"删除实例",async()=>await HorizonOperation(ct=>
        {
            if(_horizonRunning.Contains(instance.Id))throw new InvalidOperationException("实例正在运行，未删除。");
            _horizonInstanceRegistry.EnsureCurrent();
            var directory=_horizon.GameDirectory(instance);if(Directory.Exists(directory))ExperienceFiles.DeleteTree(directory,Path.Combine(_horizon.Root,"instances"));
            _horizonInstanceRegistry.Save(HorizonInstances.Where(i=>i!=instance).ToArray());
            HorizonInstances.Remove(instance);SelectedHorizonInstance=HorizonInstances.FirstOrDefault();ReportHorizonRegistryStatus("已删除 Rust 实例。");return Task.CompletedTask;
        }));
    }
    [RelayCommand] private void DeleteRustBuild()
    {
        if(HorizonBusy||SelectedHorizonBuild is not {} build)return;
        bool HasDependentInstances()=>HorizonInstances.Any(i=>i.Build.Directory.Equals(build.Directory,StringComparison.OrdinalIgnoreCase));
        if(HasDependentInstances()){HorizonHint="此构建仍被实例使用，请先删除相关实例。";return;}
        var managed=Path.GetFullPath(build.Directory).StartsWith(Path.Combine(_horizon.Root,"builds")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        AskConfirm("移除 Rust 构建？",managed?"删除这个未使用的受管客户端构建。":"移除导入记录，保留外部构建文件。",build.Title,"移除构建",async()=>await HorizonOperation(ct=>
        {
            _horizonBuildRegistry.EnsureCurrent();
            _horizonInstanceRegistry.EnsureCurrent();
            if(HasDependentInstances())throw new InvalidOperationException("构建已被实例使用。");
            if(managed&&Directory.Exists(build.Directory))ExperienceFiles.DeleteTree(build.Directory,Path.Combine(_horizon.Root,"builds"));
            _horizonBuildRegistry.Save(HorizonBuilds.Where(b=>b!=build).ToArray());
            HorizonBuilds.Remove(build);SelectedHorizonBuild=HorizonBuilds.LastOrDefault();ReportHorizonRegistryStatus("构建已移除。");return Task.CompletedTask;
        }));
    }
}
