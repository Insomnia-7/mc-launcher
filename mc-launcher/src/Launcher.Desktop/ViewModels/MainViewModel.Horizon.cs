using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Application.Auth;
using Launcher.Application.Diagnostics;
using Launcher.Application.Experience;
using Launcher.Domain.Install;
using Launcher.Domain.Versions;
using Launcher.Infrastructure.Horizon;
using Launcher.Infrastructure.Http;

namespace Launcher.App.ViewModels;

public sealed partial class MainViewModel
{
    private HorizonClient _horizon=null!;
    private HorizonRegistry<HorizonBuild> _horizonBuildRegistry=null!;
    private HorizonRegistry<HorizonInstance> _horizonInstanceRegistry=null!;
    private CancellationTokenSource? _horizonCts;
    private readonly HashSet<string> _horizonRunning=[];
    [ObservableProperty] private bool _isHorizonOpen;
    [ObservableProperty] private bool _horizonBusy;
    [ObservableProperty] private string _horizonHint="安装官方构建或导入完整本地构建，然后新建 Rust 实例。";
    [ObservableProperty] private string _horizonName="我的 Rust 世界";
    [ObservableProperty] private HorizonBuild? _selectedHorizonBuild;
    [ObservableProperty] private HorizonInstance? _selectedHorizonInstance;
    public ObservableCollection<HorizonBuild> HorizonBuilds {get;}=[];
    public ObservableCollection<HorizonInstance> HorizonInstances {get;}=[];
    public bool IsHorizonPage=>ShellPage=="horizon";
    public bool IsHorizonAvailable => _horizon is not null;
    public bool HasHorizonInstances=>HorizonInstances.Count>0;
    public bool CanEditHorizon=>IsHorizonAvailable&&!HorizonBusy;
    public void InitializeHorizon(HorizonClient client)
    {
        _horizon=client;
        _horizonBuildRegistry=new(Path.Combine(client.Root,"builds.json"));
        _horizonInstanceRegistry=new(Path.Combine(client.Root,"instances.json"));
        ReloadHorizonRegistries();
        HorizonBuilds.CollectionChanged+=(_,_)=>NotifyRustBuild();
        HorizonInstances.CollectionChanged+=(_,_)=>{OnPropertyChanged(nameof(HasHorizonInstances));OnPropertyChanged(nameof(InstanceCountText));RefreshRustBuildFilters();NotifyRustBuild();};
        RefreshRustBuildFilters();
        OnPropertyChanged(nameof(HasHorizonInstances));OnPropertyChanged(nameof(InstanceCountText));
    }
    [RelayCommand] private void OpenHorizon()
    {
        if(!IsHorizonAvailable)return;
        BeforeMainNavigation?.Invoke();
        if(!HorizonBusy)ReloadHorizonRegistries();
        IsHorizonOpen=true;
    }

    private void ReloadHorizonRegistries()
    {
        var reloading = _horizonBuildRegistry.Error is not null || _horizonInstanceRegistry.Error is not null;
        if (!_horizonBuildRegistry.Loaded && _horizonBuildRegistry.Load() is {} builds)
        {
            var selected = SelectedHorizonBuild?.Directory;
            HorizonBuilds.Clear();
            foreach (var build in builds) HorizonBuilds.Add(build);
            SelectedHorizonBuild = builds.FirstOrDefault(b => string.Equals(b.Directory, selected, StringComparison.OrdinalIgnoreCase)) ?? builds.LastOrDefault();
        }
        if (!_horizonInstanceRegistry.Loaded && _horizonInstanceRegistry.Load() is {} instances)
        {
            var selected = SelectedHorizonInstance?.Id;
            HorizonInstances.Clear();
            foreach (var instance in instances) HorizonInstances.Add(instance);
            SelectedHorizonInstance = instances.FirstOrDefault(i => i.Id == selected) ?? instances.FirstOrDefault();
        }
        if (!_horizonBuildRegistry.Loaded || !_horizonInstanceRegistry.Loaded)
            ReportHorizonRegistryStatus("部分 Rust 清单暂不可用。");
        else if (reloading)
            ReportHorizonRegistryStatus("已重新加载 Rust 清单。");
    }

    private void ReportHorizonRegistryStatus(string message) =>
        HorizonHint = string.Join("\n", new[]{message, _horizonBuildRegistry.Error, _horizonInstanceRegistry.Error}.OfType<string>());
    partial void OnIsHorizonOpenChanged(bool value)=>NotifyWorkspaceNavigation();
    partial void OnSelectedHorizonInstanceChanged(HorizonInstance? value)=>_=SelectRustInstanceAsync();
    partial void OnHorizonBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditHorizon));
        NotifyRustLaunch();
        if(!value&&IsHorizonOpen&&RustResourcesTab&&_rustIndex is null&&!RustCatalogBusy)
            _=RefreshRustResourcesAsync();
    }
    private async Task HorizonOperation(Func<CancellationToken,Task> action)
    {
        if(!CanEditHorizon)return;
        HorizonBusy=true;using var cts=new CancellationTokenSource();_horizonCts=cts;
        try{await action(cts.Token);}
        catch(OperationCanceledException){HorizonHint="已取消。已有实例与存档保留。";}
        catch(Exception ex){HorizonHint=ErrorText.Describe(ex);}
        finally{_horizonCts=null;HorizonBusy=false;}
    }
    [RelayCommand] private void CancelHorizon()=>_horizonCts?.Cancel();
    private void WriteHorizonInstanceRecovery(HorizonInstance instance) =>
        ExperienceFiles.Write(Path.Combine(_horizon.GameDirectory(instance),"fangyu-instance.json"),instance);

    private void AddHorizonBuild(HorizonBuild build)
    {
        bool SameDirectory(HorizonBuild other) => other.Directory.Equals(build.Directory,StringComparison.OrdinalIgnoreCase);
        var existing=HorizonBuilds.FirstOrDefault(SameDirectory);
        var changedInstances=HorizonInstances.Where(i=>SameDirectory(i.Build)&&i.Build!=build).ToArray();

        // An unavailable instance list cannot tell us which instances need an updated build.
        if ((existing is not null && existing!=build) || changedInstances.Length>0)
            _horizonInstanceRegistry.EnsureCurrent();

        if(existing!=build)
        {
            _horizonBuildRegistry.Save(existing is null ? [..HorizonBuilds,build] :
                HorizonBuilds.Select(b=>b==existing ? build : b).ToArray());
            if(existing is null)HorizonBuilds.Add(build);
            else HorizonBuilds[HorizonBuilds.IndexOf(existing)]=build;
        }
        SelectedHorizonBuild=HorizonBuilds.First(SameDirectory);

        if(changedInstances.Length>0)
        {
            var instances=HorizonInstances.Select(i=>SameDirectory(i.Build) ? i with{Build=build} : i).ToArray();
            _horizonInstanceRegistry.Save(instances);
            var selectedId=SelectedHorizonInstance?.Id;
            foreach(var old in changedInstances)
            {
                var index=HorizonInstances.IndexOf(old);
                HorizonInstances[index]=instances[index];
            }
            SelectedHorizonInstance=HorizonInstances.FirstOrDefault(i=>i.Id==selectedId);
            foreach(var old in changedInstances)
                WriteHorizonInstanceRecovery(old with{Build=build});
        }
        ReportHorizonRegistryStatus($"构建已就绪：{build.Title}。可以新建独立 Rust 实例。");
    }

    [RelayCommand] private Task InstallHorizonAsync()=>HorizonOperation(async ct=>
    {
        _horizonBuildRegistry.EnsureCurrent();
        AddHorizonBuild(await _horizon.InstallNightlyAsync(new Progress<string>(text=>HorizonHint=text),ct));
    });
    [RelayCommand] private async Task ImportHorizonAsync()
    {
        if(!CanEditHorizon)return;
        var directory=await PlatformUi.PickFolderAsync("选择完整 Horizon 构建目录");if(directory is null)return;
        AskConfirm("导入本地 Rust 构建","导入时会运行构建的接口检测。请只选择你自行编译或可信来源的程序。",directory,"导入并检测",async()=>await ImportHorizonBuildAsync(directory));
    }
    public Task ImportHorizonBuildAsync(string directory)=>HorizonOperation(async ct=>
    {
        _horizonBuildRegistry.EnsureCurrent();
        AddHorizonBuild(await _horizon.InspectAsync(directory,ct));
    });
    [RelayCommand] private Task ScanHorizonAsync()=>HorizonOperation(async ct=>
    {
        ReloadHorizonRegistries();
        _horizonBuildRegistry.EnsureCurrent();
        var directories=_horizon.LocalBuildDirectories().Concat(HorizonBuilds.Select(b=>b.Directory)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var count=0;var errors=new List<string>();
        foreach(var directory in directories)
        {
            ct.ThrowIfCancellationRequested();
            try{AddHorizonBuild(await _horizon.InspectAsync(directory,ct));count++;}
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException){errors.Add(Path.GetFileName(directory)+"："+ErrorText.Describe(ex));}
        }
        ReportHorizonRegistryStatus($"扫描完成，识别到 {count} 个本地构建。"+(errors.Count>0?"\n"+string.Join("\n",errors):count==0?" 其他位置的构建可通过“导入本地构建”选择。":""));
    });
    [RelayCommand] private void ClearHorizonCache()
    {
        if(!CanEditHorizon)return;
        if(_horizonRunning.Count>0){HorizonHint="请先退出所有正在运行的 Rust 实例，再清理缓存。";return;}
        AskConfirm("清理 Rust 缓存？","清理已转换资源、下载的原版转换文件和受管构建的转换缓存。客户端、实例与存档保留；下次启动前需要重新准备资源。",_horizon.Root,"清理缓存",async()=>await HorizonOperation(async ct=>
        {
            if(_horizonRunning.Count>0){HorizonHint="Rust 实例正在运行，未清理。";return;}
            var builds=HorizonBuilds.ToArray();var bytes=await Task.Run(()=>{ct.ThrowIfCancellationRequested();return _horizon.ClearCache(builds);},ct);
            HorizonHint=$"已清理 {bytes/1048576d:F1} MB 缓存，客户端、实例和存档已保留。";
        }));
    }
    [RelayCommand] private void CreateHorizonInstance()
    {
        if(!CanEditHorizon)return;
        if(SelectedHorizonBuild is not {} build){ReportHorizonRegistryStatus("请先安装或导入一个 Horizon 构建。");return;}
        var name=HorizonName.Trim();if(name.Length is 0 or >80){HorizonHint="请输入1–80个字符的实例名称。";return;}
        var instance=new HorizonInstance(Guid.NewGuid().ToString("N"),name,build);
        try
        {
            _horizonBuildRegistry.EnsureCurrent();
            _horizonInstanceRegistry.Save([..HorizonInstances,instance]);
            HorizonInstances.Add(instance);
            SelectedHorizonInstance=instance;
            WriteHorizonInstanceRecovery(instance);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {HorizonHint=ErrorText.Describe(ex);return;}
        RustCreatingInstance=false;
        RustTab=0;
        HorizonHint="Rust 实例已创建。点击「启动游戏」，首次运行会准备所需资源。";
    }
    private async Task<MicrosoftAccount> HorizonOwner(CancellationToken ct)
    {
        if(Account is null)throw new InvalidOperationException("Horizon 需要登录拥有 Minecraft: Java Edition 的微软账号。请使用右上角账号入口登录；Java 实例仍可使用原有离线身份。 ");
        var account=await EnsureFreshAccountAsync(ct)??throw new InvalidOperationException("请重新登录微软账号。");
        await _horizon.VerifyOwnerAsync(account,ct);return account;
    }
    [RelayCommand] private Task PrepareHorizonAsync()=>HorizonOperation(async ct=>
    {
        if(SelectedHorizonInstance is not {} instance){HorizonHint="请先创建并选择一个 Rust 实例。";return;}
        await HorizonOwner(ct);
        await _horizon.ValidateBuildAsync(instance.Build,ct);
        if((await _horizon.CheckAsync(instance.Build,ct)).ExitCode!=0)
            await PrepareHorizonResourcesAsync(instance.Build,new Progress<string>(text=>HorizonHint=text),ct);
        HorizonHint="游戏资源已就绪，可以启动。";
    });
    private async Task PrepareHorizonResourcesAsync(HorizonBuild build,IProgress<string> progress,CancellationToken ct)
    {
        var minecraft=Path.Combine(_horizon.Root,"minecraft",build.Minecraft);
        progress.Report($"正在准备 Minecraft {build.Minecraft} 文件…");
        var original=await _horizon.OriginalVersionManifestAsync(build,minecraft,ct);
        var version=JsonSerializer.Deserialize<VersionJson>(original)??throw new InvalidDataException("游戏版本信息读取失败。");
        await _installer.InstallVersionAsync(version,minecraft,true,new Progress<Launcher.Application.Abstractions.DownloadProgress>(p=>progress.Report($"下载游戏资源 · {p.Percent:F0}%")),ct);
        await File.WriteAllBytesAsync(Path.Combine(minecraft,"versions",build.Minecraft,build.Minecraft+".json"),original,ct);
        var server=version.Downloads?.Server??throw new InvalidDataException("此版本缺少服务端资源地址。");
        progress.Report("正在准备资源转换需要的服务端文件…");
        using(var http=HttpClientFactory.Create("Fangyu-Horizon/1.0",TimeSpan.FromMinutes(10)))
        {
            var downloader=new HttpDownloader(http);
            await downloader.DownloadAsync([new DownloadEntry(server.Url,"server.jar",server.Size,server.Sha1,DownloadKind.Client)],minecraft,ct:ct);
        }
        progress.Report($"正在准备转换工具使用的 Java {build.JavaMajor}…");
        var java=await _javaProvisioner.EnsureAsync(build.JavaMajor,AppPaths.DataDirectory,null,ct);
        var javaHome=Path.GetDirectoryName(Path.GetDirectoryName(java.ExecutablePath))!;
        await _horizon.PrepareAsync(build,minecraft,Path.Combine(minecraft,"server.jar"),javaHome,progress,ct);
    }
    [RelayCommand] private Task LaunchHorizonAsync()=>HorizonOperation(async ct=>
    {
        if(SelectedHorizonInstance is not {} instance){HorizonHint="请先选择 Rust 实例。";return;}
        if(_horizonRunning.Contains(instance.Id)){HorizonHint="这个 Rust 实例已经在运行。";return;}
        _horizonStarting.Add(instance.Id);NotifyRustLaunch();
        try
        {
            HorizonHint="正在检查账号与游戏资源…";
            var account=await HorizonOwner(ct);
            HorizonHint="正在检查资源并启动 Rust 客户端…";
            var progress=new Progress<string>(text=>HorizonHint=text);
            var process=await _horizon.StartAsync(instance,account,ct,token=>PrepareHorizonResourcesAsync(instance.Build,progress,token));
            _horizonRunning.Add(instance.Id);HorizonHint=$"正在打开 {instance.Name} 的游戏窗口…";
            _=WatchHorizon(process,instance);
        }
        finally{if(!_horizonRunning.Contains(instance.Id)){_horizonStarting.Remove(instance.Id);NotifyRustLaunch();}}
    });
    private async Task WatchHorizon(Launcher.Application.Abstractions.IGameProcess process,HorizonInstance instance)
    {
        try
        {
            while(!process.HasExited)
            {
                if(process.TryShowWindow()){_horizonStarting.Remove(instance.Id);NotifyRustLaunch();HorizonHint=$"{instance.Name} 的游戏窗口已打开。";break;}
                await Task.Delay(200);
            }
            var code=await process.WaitForExitAsync();HorizonHint=code==0?$"{instance.Name} 已退出。":$"Rust 客户端退出（{code}）。请查看实例目录中的 fangyu-launch.log 和 crash-reports。";
        }
        catch(Exception ex){HorizonHint="读取 Rust 客户端退出结果失败："+ErrorText.Describe(ex);}
        finally{_horizonRunning.Remove(instance.Id);_horizonStarting.Remove(instance.Id);NotifyRustLaunch();if(SelectedHorizonInstance?.Id==instance.Id)_=SelectRustInstanceAsync();process.Dispose();}
    }
    [RelayCommand] private void OpenHorizonFolder()
    {
        if(SelectedHorizonInstance is {} instance)Process.Start(new ProcessStartInfo(_horizon.GameDirectory(instance)){UseShellExecute=true});
    }
}
