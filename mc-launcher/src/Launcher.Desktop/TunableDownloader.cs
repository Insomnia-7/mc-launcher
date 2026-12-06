using System.Net.Http;
using Launcher.App.ViewModels;
using Launcher.Application.Abstractions;
using Launcher.Domain.Install;
using Launcher.Infrastructure.Http;

namespace Launcher.Desktop;

/// <summary>
/// 并发数可调的下载器：设置里的「单任务内并发」改动后，下一批下载立刻按新值构造 HttpDownloader，
/// 不必重启。HttpDownloader 除 HttpClient 与选项外没有可变状态，重建是安全的；
/// 只映射 DownloadOptions.MaxConcurrency，不改超时、重试与停滞判定。
/// </summary>
internal sealed class TunableDownloader(HttpClient http, Func<int> concurrency) : IDownloader
{
    private readonly object _sync = new();
    private HttpDownloader? _inner;
    private int _applied;

    private HttpDownloader Current()
    {
        var wanted = Math.Clamp(concurrency(), MainViewModel.MinDownloadConcurrency, MainViewModel.MaxDownloadConcurrency);
        lock (_sync)
        {
            if (_inner is null || _applied != wanted)
            {
                _applied = wanted;
                _inner = new HttpDownloader(http, new DownloadOptions(MaxConcurrency: wanted));
            }
            return _inner;
        }
    }

    public Task<DownloadSummary> DownloadAsync(
        IReadOnlyList<DownloadEntry> entries,
        string rootDirectory,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default) =>
        Current().DownloadAsync(entries, rootDirectory, progress, ct);
}
