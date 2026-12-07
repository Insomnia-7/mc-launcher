using CommunityToolkit.Mvvm.ComponentModel;
using Launcher.Application.Diagnostics;
using Launcher.Application.Experience;
namespace Launcher.App.ViewModels;
/// <summary>下载队列偏好。旧文件没有 MaxConcurrency 时按默认 16 读（与旧行为一致）。</summary>
public sealed record QueuePreferences(bool AutoContinue,int MaxConcurrency=16);
public sealed partial class MainViewModel
{
    public const int MinDownloadConcurrency=1;
    public const int MaxDownloadConcurrency=32;
    public const int DefaultDownloadConcurrency=16;
    private static string QueuePreferencesPath(string directory)=>Path.Combine(directory,"download-queue.json");
    /// <summary>当前数据目录里的「单任务内并发」。供 DI 构造下载器时读取，改动后下一批下载生效。</summary>
    public static int ResolveDownloadConcurrency(string directory)=>Math.Clamp(ExperienceFiles.Read<QueuePreferences>(QueuePreferencesPath(directory))?.MaxConcurrency??DefaultDownloadConcurrency,MinDownloadConcurrency,MaxDownloadConcurrency);
    private bool _readingQueuePreferences;
    [ObservableProperty] private bool _autoContinueDownloads = true;
    /// <summary>单个任务内部的下载并发数（PersistentTasks 仍是单任务串行，这里只映射到 DownloadOptions.MaxConcurrency）。</summary>
    [ObservableProperty] private int _downloadConcurrency = DefaultDownloadConcurrency;
    partial void OnAutoContinueDownloadsChanged(bool value)
    {
        if (_tasks.AutoContinue == value) return;
        try
        {
            ExperienceFiles.Write(QueuePreferencesPath(AppPaths.DataDirectory),new QueuePreferences(value,DownloadConcurrency));
            _tasks.AutoContinue = value;
        }
        catch(Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutoContinueDownloads = _tasks.AutoContinue;
            StatusText = "无法保存下载接续设置：" + ErrorText.Describe(ex);
        }
    }
    partial void OnDownloadConcurrencyChanged(int value)
    {
        var clamped=Math.Clamp(value,MinDownloadConcurrency,MaxDownloadConcurrency);
        if(clamped!=value){_downloadConcurrency=clamped;OnPropertyChanged(nameof(DownloadConcurrency));}
        if (_readingQueuePreferences) return;
        try { ExperienceFiles.Write(QueuePreferencesPath(AppPaths.DataDirectory),new QueuePreferences(AutoContinueDownloads,clamped)); }
        catch(Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = "无法保存下载并发设置：" + ErrorText.Describe(ex);
        }
    }
    /// <summary>启动时把磁盘上的队列偏好读进界面，不回写。</summary>
    private void LoadQueuePreferences(QueuePreferences? preferences)
    {
        _readingQueuePreferences=true;
        try
        {
            AutoContinueDownloads=preferences?.AutoContinue??true;
            DownloadConcurrency=Math.Clamp(preferences?.MaxConcurrency??DefaultDownloadConcurrency,MinDownloadConcurrency,MaxDownloadConcurrency);
        }
        finally { _readingQueuePreferences=false; }
    }
}
