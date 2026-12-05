using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Application.Mods;
using Launcher.Application.Diagnostics;
using Launcher.Domain.Content;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels;

public sealed record ResourceSortOption(ResourceSort Value, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class DownloadViewModel
{
    public IReadOnlyList<int> PageSizes {get;}=[10,20,35,50];
    [ObservableProperty] private int _pageSize=20;
    [ObservableProperty] private bool _isInfiniteScroll=true;
    [ObservableProperty] private bool _isLoadingMore;
    private int _nextOffset;
    private bool _hasMoreResults, _loadMoreFailed;
    public bool HasMoreResults=>_hasMoreResults;
    public bool CanAutoLoadMore=>CanLoadMoreResources()&&!_loadMoreFailed;
    public bool ShowsPagination=>!IsInfiniteScroll;
    public string MoreResourcesText=>IsLoadingMore?"正在加载…":_loadMoreFailed?"重试加载更多":_hasMoreResults?"加载更多":"已显示全部结果";
    partial void OnPageSizeChanged(int value)
    {
        if(!PageSizes.Contains(value)) { PageSize=20;return; }
        RestartPresentation();
    }
    partial void OnIsInfiniteScrollChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsPagination));RestartPresentation();
    }
    private void RestartPresentation()
    {
        var hadRequest=_lastRequest is not null;
        ClearSearchResults();NotifyPaging();
        if(hadRequest&&!IsBusy&&IsSearchMode) _=BrowseAsync();
    }
    private bool CanLoadMoreResources()=>IsInfiniteScroll&&IsResourceList&&!IsBusy&&_lastRequest is not null&&_hasMoreResults;
    [RelayCommand(CanExecute=nameof(CanLoadMoreResources))]
    private Task LoadMoreResourcesAsync()=>BrowseAsync(append:true);
    private int _browserGeneration;
    private bool _searching;
    [ObservableProperty] private bool _isSearchingResources;
    public bool ShowsSearchSkeleton => IsSearchingResources && !IsLoadingMore && Results.Count == 0;
    public bool ShowsSearchProgress => IsSearchingResources && !IsLoadingMore && Results.Count > 0;
    public bool CanBrowseCategories => !IsBusy || _searching;
    public string SearchStateText => !IsSearchingResources && Results.Count == 0 ? Status : "";
    public int ResultRevision { get; private set; }
    partial void OnIsSearchingResourcesChanged(bool value)
    { foreach (var name in new[]{nameof(ShowsSearchSkeleton),nameof(ShowsSearchProgress),nameof(CanBrowseCategories),nameof(SearchStateText),nameof(CanEditSearch)}) OnPropertyChanged(name); }

    private ResourceSearchRequest? _lastRequest;
    private ResourceSearchRequest? _installRequest;
    private string? _taxonomyKey;
    private bool _updatingTaxonomy;
    private bool _searchVersionsLoaded;
    public ObservableCollection<string> GameVersions { get; } = ["全部"];
    public ObservableCollection<string> Loaders { get; } = ["全部", "fabric", "forge", "neoforge", "quilt", "liteloader"];
    public ObservableCollection<ResourceTag> ResourceTags { get; } = [new("", "全部")];
    public ObservableCollection<ResourceSortOption> SortOptions { get; } =
    [ new(ResourceSort.Relevance, "相关度"), new(ResourceSort.Downloads, "下载量最大"),
      new(ResourceSort.Popularity, "热度最高"), new(ResourceSort.Updated, "最近更新"), new(ResourceSort.Newest, "最新发布") ];
    [ObservableProperty] private string _gameVersionFilter = "";
    [ObservableProperty] private string _loaderFilter = "全部";
    [ObservableProperty] private ResourceTag? _selectedTag;
    [ObservableProperty] private ResourceSortOption? _selectedSort = new(ResourceSort.Popularity, "热度最高");
    [ObservableProperty] private int _pageNumber = 1;
    [ObservableProperty] private long _totalResults;
    [ObservableProperty] private string _resultHeading = "热门资源推荐";
    public bool CanEditSearch => !IsBusy || _searching;
    public bool ShowsLoaderFilter => SelectedCategory?.Category.UsesLoader() == true;
    // CurseForge explicitly limits search to the first 10,000 results.
    private long ReachableResults => SelectedSource == CurseForgeSource ? Math.Min(10000, TotalResults) : TotalResults;
    public int TotalPages => (int)Math.Max(1, (ReachableResults + PageSize - 1) / PageSize);
    public string PageText => (IsInfiniteScroll?$"已显示 {Results.Count} / {TotalResults:N0} 项":$"{PageNumber} / {TotalPages} 页 · {TotalResults:N0} 项") +
        (TotalResults > ReachableResults ? "（可浏览前 10,000 项，请缩小筛选）" : "");
    public string SortHint => SelectedSource == ModrinthSource ? "热度按关注数排序" : "热度按平台人气排序；相关度采用平台默认排序";
    private static string? FilterValue(string? value) => string.IsNullOrWhiteSpace(value) || value.Trim() == "全部" ? null : value.Trim();

    private void ResetBrowserState()
    {
        CloseResourceDetails(); _resourceExtrasCts?.Cancel();
        _browserGeneration++;
        _nextOffset=0;_hasMoreResults=false;_loadMoreFailed=false;
        if (_searching) _runningCts?.Cancel();
        _taxonomyKey = null;
        _updatingTaxonomy = true;
        try { ResourceTags.Clear(); ResourceTags.Add(new("", "全部")); SelectedTag = ResourceTags[0]; }
        finally { _updatingTaxonomy = false; }
        Results.Clear(); SelectedResult = null; TotalResults = 0; PageNumber = 1; _lastRequest = null; _installRequest = null;
        OnPropertyChanged(nameof(ShowsLoaderFilter)); OnPropertyChanged(nameof(SortHint));
    }
    partial void OnQueryChanged(string value) => ClearSearchResults();
    partial void OnGameVersionFilterChanged(string value) => ClearSearchResults();
    partial void OnLoaderFilterChanged(string value) => ClearSearchResults();
    partial void OnSelectedSortChanged(ResourceSortOption? value) => ClearSearchResults();
    partial void OnSelectedTagChanged(ResourceTag? oldValue, ResourceTag? newValue)
    {
        if (_updatingTaxonomy || newValue is null || FilterValue(oldValue?.Id) == FilterValue(newValue.Id)) return;
        ClearSearchResults();
        if (_autoLoadEnabled && IsSearchMode) _ = BrowseAsync();
    }
    private void ClearSearchResults()
    {
        CloseResourceDetails(); _resourceExtrasCts?.Cancel();
        _browserGeneration++;
        if(_searching) _runningCts?.Cancel();
        Results.Clear(); SelectedResult = null; PageNumber = 1; TotalResults = 0;
        _nextOffset=0;_hasMoreResults=false;_loadMoreFailed=false;
        _lastRequest = null; _installRequest = null;
        NotifyPaging();
    }
    partial void OnPageNumberChanged(int value) => NotifyPaging();
    partial void OnTotalResultsChanged(long value) => NotifyPaging();
    private void NotifyPaging()
    {
        OnPropertyChanged(nameof(PageText)); OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(HasMoreResults));OnPropertyChanged(nameof(CanAutoLoadMore));OnPropertyChanged(nameof(MoreResourcesText));
        LoadMoreResourcesCommand.NotifyCanExecuteChanged();
        FirstPageCommand.NotifyCanExecuteChanged(); PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged(); LastPageCommand.NotifyCanExecuteChanged();
        PopularCommand.NotifyCanExecuteChanged(); ResetFiltersCommand.NotifyCanExecuteChanged();
    }
    private bool CanPreviousPage() => !IsBusy && PageNumber > 1 && _lastRequest is not null;
    private bool CanNextPage() => !IsBusy && PageNumber < TotalPages && _lastRequest is not null;
    [RelayCommand(CanExecute = nameof(CanPreviousPage))] private Task FirstPageAsync() => ChangePageAsync(1);
    [RelayCommand(CanExecute = nameof(CanPreviousPage))] private Task PreviousPageAsync() => ChangePageAsync(PageNumber - 1);
    [RelayCommand(CanExecute = nameof(CanNextPage))] private Task NextPageAsync() => ChangePageAsync(PageNumber + 1);
    [RelayCommand(CanExecute = nameof(CanNextPage))] private Task LastPageAsync() => ChangePageAsync(TotalPages);
    private Task ChangePageAsync(int page)
    {
        PageNumber = Math.Clamp(page, 1, TotalPages);
        return BrowseAsync(paging: true);
    }
    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task PopularAsync()
    {
        Query = ""; SelectedSort = SortOptions.Single(s => s.Value == ResourceSort.Popularity);
        PageNumber = 1; await BrowseAsync();
    }
    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task ResetFiltersAsync()
    {
        Query = ""; GameVersionFilter = ""; LoaderFilter = "全部";
        SelectedSort = SortOptions.Single(s => s.Value == ResourceSort.Popularity);
        _updatingTaxonomy = true;
        try { SelectedTag = ResourceTags.FirstOrDefault(); }
        finally { _updatingTaxonomy = false; }
        ClearSearchResults();
        PageNumber = 1; await BrowseAsync();
    }
    /// <summary>单次检索的上限时长：超过就当作超时，避免界面一直停在「正在搜索」。</summary>
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(25);

    private async Task BrowseAsync(CancellationToken ct = default, bool paging = false, bool append = false)
    {
        if (IsBusy || !IsSearchMode || SelectedCategory is null || append&&!CanLoadMoreResources()) return;
        var previousRequest = _lastRequest; var previousTotal = TotalResults;
        var category=SelectedCategory.Category;var source=SelectedSource;var generation=_browserGeneration;
        var offset=append?_nextOffset:(PageNumber-1)*PageSize;
        var request=(paging||append)&&_lastRequest is not null ? _lastRequest with {Offset=offset,Limit=PageSize} :
            new ResourceSearchRequest(ResourceChinese.SearchQuery(Query.Trim()),category,FilterValue(GameVersionFilter),
                category.UsesLoader()?FilterValue(LoaderFilter):null,FilterValue(SelectedTag?.Id),
                SelectedSort?.Value??ResourceSort.Popularity,PageSize,offset);
        if(source==CurseForgeSource) request=request with {Limit=Math.Min(request.Limit,10000-offset)};
        if(request.Limit<=0) return;
        // 平台接口最坏要等 HttpClient 的 100 秒超时，期间界面只能一直显示「正在搜索」。
        // 这里给一次检索独立设上限：到点就报「检索超时」并复位，不让进度条无限转。
        using var timeout=new CancellationTokenSource();
        timeout.CancelAfter(SearchTimeout);
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(ct,timeout.Token);
        _runningCts=cts;_searching=true;IsLoadingMore=append;IsBusy=true;IsSearchingResources=true;_loadMoreFailed=false;
        if(!append) {SelectedResult=null;_installRequest=null;_hasMoreResults=false;}
        Status=append?"正在加载更多资源…":$"正在从 {source} 获取资源…";
        ResultHeading=string.IsNullOrWhiteSpace(request.Query)&&request.Sort==ResourceSort.Popularity?"热门资源推荐":"检索结果";
        try
        {
            if(source==CurseForgeSource&&!_curseForge.IsConfigured)
            {TotalResults=0;Status="此构建尚未启用 CurseForge 项目接口，请使用 Modrinth 或安装启用接口的方隅版本。";return;}
            if(!append) _=LoadSearchMetadataSafelyAsync(source,category,generation,cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            DownloadItem[] items;int received;long total;
            if(source==CurseForgeSource)
            {
                try
                {
                    var page=await _curseForge.SearchAsync(request,cts.Token);
                    cts.Token.ThrowIfCancellationRequested();if(generation!=_browserGeneration) return;
                    items=page.Data.Where(m=>m.ClassId==category.CurseForgeClassId()).Select(m=>CurseForgeItem(m,category)).ToArray();
                    received=page.Data.Count;total=page.TotalCount;
                }
                catch(CurseForgeSearchUnavailableException) when(!append)
                {
                    _lastRequest=null;TotalResults=0;PageNumber=1;
                    Results.Clear();
                    await SearchCurseForgeByIdAsync(category,cts.Token);
                    cts.Token.ThrowIfCancellationRequested();if(generation!=_browserGeneration) return;
                    TotalResults=Results.Count;_installRequest=request;_hasMoreResults=false;
                    _=EnrichResultsAsync(Results.ToArray());return;
                }
            }
            else
            {
                var response=await _modrinth.SearchAsync(request,cts.Token);
                cts.Token.ThrowIfCancellationRequested();if(generation!=_browserGeneration) return;
                items=response.Hits.Where(h=>MatchesCategory(h,category)).Select(h=>ModrinthItem(h,category)).ToArray();
                received=response.Hits.Count;total=response.TotalHits;
            }
            if (!append) Results.Clear();
            var added=new List<DownloadItem>();
            var seen=Results.Select(i=>i.Source+":"+i.Id).ToHashSet(StringComparer.Ordinal);
            foreach(var item in items) if(seen.Add(item.Source+":"+item.Id)) {Results.Add(item);added.Add(item);}
            TotalResults=total;_nextOffset=request.Offset+received;
            // Advance by raw platform rows, including filtered/duplicate rows, to avoid overlap or loops.
            _hasMoreResults=received>0&&_nextOffset<ReachableResults;
            PageNumber=request.Offset/PageSize+1;
            _lastRequest=request;_installRequest=request;
            _=EnrichResultsAsync(added.ToArray(),append);
            ResultRevision++; OnPropertyChanged(nameof(ResultRevision));
            Status=Results.Count==0?"没有匹配资源，可调整版本、分类或关键词。":$"{source} · {ResultHeading} · 当前 {Results.Count} 项";
        }
        catch(OperationCanceledException)
        {
            if(generation==_browserGeneration)
            {
                // 区分「用户点了取消」和「超时」：后者要给可操作的提示，而不是安静地停住。
                var timedOut=timeout.IsCancellationRequested&&!ct.IsCancellationRequested;
                if(append) {_loadMoreFailed=true;Status=timedOut?"后续加载超时，已有结果保留，可点击加载更多重试。":"已取消后续加载，已有结果保留";}
                else
                {
                    _lastRequest=paging?previousRequest:null; TotalResults=paging?previousTotal:0; PageNumber=paging&&previousRequest is not null?previousRequest.Offset/PageSize+1:1;
                    Status=timedOut?$"检索超时（{SearchTimeout.TotalSeconds:0} 秒无响应），请检查网络或切换资源平台后重试。":"已取消搜索，已有结果保留。";
                }
            }
        }
        catch(Exception ex)
        {
            if(generation==_browserGeneration)
            {
                if(append) {_loadMoreFailed=true;Status="后续加载失败，点击加载更多重试："+ErrorText.Describe(ex);}
                else { TotalResults=paging?previousTotal:0; _lastRequest=paging?previousRequest:null; if(paging&&previousRequest is not null)PageNumber=previousRequest.Offset/PageSize+1; Status="检索失败，已有结果保留："+ErrorText.Describe(ex); }
            }
            _logger.LogWarning(ex,"资源检索失败");
        }
        finally
        {
            _searching=false;if(ReferenceEquals(_runningCts,cts)) _runningCts=null;
            IsLoadingMore=false;IsBusy=false;IsSearchingResources=false;NotifyPaging();
            OnPropertyChanged(nameof(SearchStateText));
            if(generation!=_browserGeneration&&IsSearchMode&&_autoLoadEnabled) _=BrowseAsync();
        }
    }
    private async Task LoadSearchMetadataSafelyAsync(string source, DownloadCategory category, int generation, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await LoadSearchMetadataAsync(source, category, generation, timeout.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogDebug(ex, "筛选元数据加载失败，仍可搜索"); }
    }
    private async Task LoadSearchMetadataAsync(string source, DownloadCategory category, int generation, CancellationToken ct)
    {
        var key = source + category;
        if (_taxonomyKey != key)
        {
            try
            {
                var tags = source == CurseForgeSource ? await _curseForge.GetCategoriesAsync(category, ct) : await _modrinth.GetCategoriesAsync(category, ct);
                ct.ThrowIfCancellationRequested();
                if (generation != _browserGeneration || SelectedSource != source || SelectedCategory?.Category != category) return;
                var selected = SelectedTag;
                // ComboBox temporarily writes null when its selected item is removed. This is
                // metadata refresh, not a user filter edit; it must not cancel/clear the search.
                _updatingTaxonomy = true;
                try
                {
                    ResourceTags.Clear(); ResourceTags.Add(new("", "全部"));
                    foreach (var tag in tags) ResourceTags.Add(tag);
                    var matchingTag = ResourceTags.FirstOrDefault(t => t.Id == selected?.Id);
                    if (matchingTag is null && selected is { Id.Length: > 0 })
                    {
                        ResourceTags.Add(selected);
                        matchingTag = selected;
                    }
                    SelectedTag = matchingTag ?? ResourceTags[0];
                }
                finally { _updatingTaxonomy = false; }
                _taxonomyKey = key;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "分类列表暂不可用"); }
        }
        if (!_searchVersionsLoaded)
        {
            try
            {
                var manifest = await _meta.GetManifestAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (generation != _browserGeneration) return;
                GameVersions.Clear(); GameVersions.Add("全部");
                foreach (var version in manifest.Versions.Where(v => v.Type == "release").Select(v => v.Id).Distinct()) GameVersions.Add(version);
                _searchVersionsLoaded = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "版本列表暂不可用，仍可手动输入"); }
        }
    }
    private static string DateText(DateTimeOffset? value) => value?.ToLocalTime().ToString("yyyy-MM-dd") ?? "未知";
    private static string VersionsText(System.Collections.Generic.IEnumerable<string> versions)
    {
        var list = versions.Distinct().ToArray();
        return list.Length == 0 ? "版本未标注" : string.Join(", ", list.TakeLast(3)) + (list.Length > 3 ? " 等" : "");
    }
    private static bool MatchesCategory(ModrinthProject project, DownloadCategory category) =>
        category == DownloadCategory.Datapack ? project.AllProjectTypes?.Contains("datapack") == true || project.ProjectType == "datapack" || project.Categories.Contains("datapack") :
        project.ProjectType is null || project.ProjectType == category.ModrinthProjectType();
}
