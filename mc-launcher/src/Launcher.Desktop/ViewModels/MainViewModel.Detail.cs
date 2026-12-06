using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Desktop.Controls;

namespace Launcher.App.ViewModels;

/// <summary>资源包 / 光影包的一行只读条目：名字、类别、大小、修改时间与完整路径。</summary>
public sealed class ResourcePackRow(string name,string kind,string sizeText,string modifiedText,string path)
{
    public string Name {get;}=name;
    public string Kind {get;}=kind;
    public string SizeText {get;}=sizeText;
    public string ModifiedText {get;}=modifiedText;
    public string Path {get;}=path;
}

public sealed partial class MainViewModel
{
    // ── 详情页页头：图标与徽标（只读派生，不新增业务状态） ──────────────────
    public string DetailVersionBadge=>SelectedInstance?.BaseVersion??"";
    public string DetailLoaderBadge=>SelectedInstance is {} instance
        ?instance.LoaderName is {Length:>0} loader?loader:instance.IsModpack?"整合包":"原版"
        :"";
    public string DetailIconKind=>SelectedInstance is {} instance?InstanceTypeIcon.KeyFor(instance):"vanilla";

    // ── 资源包标签：DetailTab==6，在 Desktop 侧做映射，不改 App 侧公开契约 ────
    public bool IsResourcePacksDetailTab=>DetailTab==6;
    public ObservableCollection<ResourcePackRow> ResourcePackRows {get;}=[];
    [ObservableProperty] private string _resourcePackSummary="";
    public bool HasResourcePacks=>ResourcePackRows.Count>0;

    /// <summary>按实例目录列出 .minecraft/resourcepacks 与 .minecraft/shaderpacks 里的条目（只读）。</summary>
    [RelayCommand]
    private void RefreshResourcePacks()
    {
        ResourcePackRows.Clear();
        if(SelectedInstance is not {} instance||ResolveInstancePath(instance,"instances") is not {} instancePath)
        {
            ResourcePackSummary="先选一个版本";
            OnPropertyChanged(nameof(HasResourcePacks));
            return;
        }
        var packs=0;var shaders=0;
        try
        {
            foreach(var (folder,kind) in new[]{("resourcepacks","资源包"),("shaderpacks","光影")})
            {
                var directory=Path.Combine(instancePath,".minecraft",folder);
                if(!Directory.Exists(directory))continue;
                foreach(var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(e=>e.Name,StringComparer.CurrentCultureIgnoreCase))
                {
                    var size=entry is FileInfo file?$"{file.Length/1048576d:0.##} MB":"文件夹";
                    ResourcePackRows.Add(new ResourcePackRow(entry.Name,kind,size,entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),entry.FullName));
                    if(kind=="资源包")packs++;else shaders++;
                }
            }
            ResourcePackSummary=ResourcePackRows.Count==0
                ?"这个版本还没有资源包或光影包"
                :$"资源包 {packs} 个 · 光影 {shaders} 个";
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException)
        {
            ResourcePackSummary="读取资源包失败："+ex.Message;
        }
        OnPropertyChanged(nameof(HasResourcePacks));
    }
}
