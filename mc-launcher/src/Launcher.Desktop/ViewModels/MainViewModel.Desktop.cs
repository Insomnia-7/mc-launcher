using CommunityToolkit.Mvvm.ComponentModel;
using Launcher.Application.Settings;

namespace Launcher.App.ViewModels;

public sealed partial class MainViewModel
{
    public bool IsLightTheme => _appearance?.IsEffectiveLight ?? false;
    public bool HasInstances => Instances.Count > 0;
    public string InstanceCountText => $"{Instances.Count + HorizonInstances.Count} 个实例";
    /// <summary>标题栏账号 chip 的两行：名称 + 角色。</summary>
    public string AccountNameText => Account is null ? (_library?.OfflineIdentity.Name ?? "Developer") : Account.Name;
    public string AccountRoleText => Account is null ? "离线身份" : "正版账号";
    public string WorldVersion => SelectedInstance?.BaseVersion ?? "添加你的第一个世界";
    public string WorldDisplayName => SelectedGameName;
    public bool IsModpackSelection => SelectedInstance?.IsModpack == true;
    public string WorldKind => SelectedInstance is { IsModpack: true } ? "整合包" : SelectedInstance is { IsLoader: true } ? SelectedInstance.Subtitle : "原版 · Java Edition";
    public string MemoryText => $"{MemoryMb / 1024d:0.#} GB";
    public string JavaText => SelectedJava is { ExecutablePath: not null } java ? java.Title : "自动选择";
    public string LaunchTitle => IsSelectedGameStarting ? "正在启动…" : IsBusy ? "正在准备…" : "启动游戏";
    public string WorldCaption => HasInstances ? "你的世界，随时出发。" : "从一个新世界开始。";
    public bool HasOverlay => IsAccountsOpen || IsConfirmOpen || DataRestartRequired;
    public bool IsPreferencesOpen => IsAppearanceOpen;
    partial void OnIsNetworkOpenChanged(bool value)
    {
        if (value) { IsAppearanceOpen=false; IsExperienceOpen=false; IsAccountsOpen=false; }
        OnPropertyChanged(nameof(IsPreferencesOpen));
    }
    partial void OnSkinHeadChanging(object? value) { if (SkinHead is IDisposable old) old.Dispose(); }
    partial void OnIsAccountsOpenChanged(bool value)
    {
        if(value && !PlatformUi.CanStoreSecrets(_secretProtector)) AccountHint="此系统的安全账号存储尚未接入，当前可使用离线身份；微软登录会在安全存储接入后开放。";
    }

    private void InitializeDesktopShell()
    {
        // 下载源有两个入口（网络页下拉走 DownloadSourceIndex，下载中心/设置页按钮走 Download.UseDownloadSourceCommand）。
        // 两者写同一个 settings.json，这里只把下拉的下标跟着按钮走，不重复写盘。
        Download.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(DownloadViewModel.DownloadSource)) return;
            var index = Download.DownloadSource == DownloadSource.Bmclapi ? 1 : 0;
            // 故意写 backing field：走生成属性会触发 OnDownloadSourceIndexChanged → DownloadSourceStore.Write 再写一次盘。
            // 这里只是让下拉跟着按钮走，落盘由按钮那条路径负责。
#pragma warning disable MVVMTK0034
            if (_downloadSourceIndex == index) return;
            _downloadSourceIndex = index;
#pragma warning restore MVVMTK0034
            OnPropertyChanged(nameof(DownloadSourceIndex));
        };
        InitializeMemoryControl();
        InitializeNotices();
        InitializeWorkspace();
        InitializeHome();
        InitializeShowcase();
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(IsAccountsOpen) or nameof(IsAppearanceOpen) or nameof(IsNetworkOpen) or nameof(IsConfirmOpen)) OnPropertyChanged(nameof(HasOverlay));
            if (e.PropertyName == nameof(SelectedInstance))
            {
                OnPropertyChanged(nameof(WorldVersion)); OnPropertyChanged(nameof(WorldKind)); OnPropertyChanged(nameof(WorldDisplayName)); OnPropertyChanged(nameof(IsModpackSelection));
            }
            if (e.PropertyName == nameof(MemoryMb)) OnPropertyChanged(nameof(MemoryText));
            if (e.PropertyName == nameof(SelectedJava)) OnPropertyChanged(nameof(JavaText));
            if (e.PropertyName is nameof(AccountText) or nameof(Account) or nameof(OfflineName) or nameof(HasAccount))
            {
                OnPropertyChanged(nameof(AccountNameText)); OnPropertyChanged(nameof(AccountRoleText));
            }
            if (e.PropertyName is nameof(IsBusy) or nameof(IsSelectedGameStarting) or nameof(SelectedInstance)) {OnPropertyChanged(nameof(LaunchTitle));if(e.PropertyName==nameof(SelectedInstance))OnPropertyChanged(nameof(IsSelectedGameStarting));}
        };
        Instances.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasInstances)); OnPropertyChanged(nameof(InstanceCountText)); OnPropertyChanged(nameof(WorldCaption));
        };
    }
}
