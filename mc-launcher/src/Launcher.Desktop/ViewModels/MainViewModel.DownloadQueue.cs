using CommunityToolkit.Mvvm.ComponentModel;
using Launcher.Application.Diagnostics;
using Launcher.Application.Experience;
namespace Launcher.App.ViewModels;
public sealed record QueuePreferences(bool AutoContinue);
public sealed partial class MainViewModel
{
    [ObservableProperty] private bool _autoContinueDownloads = true;
    partial void OnAutoContinueDownloadsChanged(bool value)
    {
        if (_tasks.AutoContinue == value) return;
        try
        {
            ExperienceFiles.Write(Path.Combine(AppPaths.DataDirectory,"download-queue.json"),new QueuePreferences(value));
            _tasks.AutoContinue = value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutoContinueDownloads = _tasks.AutoContinue;
            StatusText = "无法保存下载接续设置：" + ErrorText.Describe(ex);
        }
    }
}
