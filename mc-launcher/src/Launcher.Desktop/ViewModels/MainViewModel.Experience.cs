using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Text.Json;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App;
using Launcher.Application.Accounts;
using Launcher.Application.Abstractions;
using Launcher.Application.Diagnostics;
using Launcher.Application.Experience;
using Launcher.Application.Auth;
using Launcher.Application.FirstRun;
using Launcher.Application.Install;
using Launcher.Application.Mods;
using Launcher.Application.Operations;
using Launcher.Domain.Content;
using Launcher.Domain.Loaders;

namespace Launcher.App.ViewModels;

/// <summary>下载中心的状态筛选胶囊：Key 走命令参数，IsActive 只由 ViewModel 决定。</summary>
public sealed partial class TaskFilterChip(string key,string label):ObservableObject
{
    public string Key {get;}=key;
    public string Label {get;}=label;
    [ObservableProperty] private bool _isActive;
}
public sealed partial class DurableTaskRow(DurableTaskRecord record):ObservableObject
{
    public bool CanReorder=>Record.State==DurableTaskState.Ready;
    [ObservableProperty] private DurableTaskRecord _record=record;
    public string Id=>Record.Id;
    public string Title=>Record.Title;
    public string StateText=>Record.StateText;
    public string Detail=>Record.Detail;
    public double Percent=>Record.Percent;
    public bool IsHistory=>Record.IsHistory;
    public string ContextText => $"{Record.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm} · {Record.Request.InstanceId ?? "游戏库"} · {Record.Request.GameRoot}";
    public bool CanResume=>Record.CanResume;
    public bool CanPause=>Record.CanPause;
    public bool CanCancel=>Record.CanCancel;
    /// <summary>卡片徽标用的短状态：排队 / 进行中 / 已暂停 / 已完成 / 失败 / 已取消。</summary>
    public string StatusBadge=>Record.NeedsRecovery?"恢复文件已保留":Record.State switch{DurableTaskState.Ready=>"排队中",DurableTaskState.Running=>"进行中",DurableTaskState.Paused=>"已暂停",DurableTaskState.Completed=>"已完成",DurableTaskState.Failed=>"失败",_=>"已取消"};
    /// <summary>徽标配色：run / queue / pause / done / fail / cancel。</summary>
    public string StatusKey=>Record.State switch{DurableTaskState.Ready=>"queue",DurableTaskState.Running=>"run",DurableTaskState.Paused=>"pause",DurableTaskState.Completed=>"done",DurableTaskState.Failed=>"fail",_=>"cancel"};
    public string PercentText=>$"{Math.Clamp(Percent,0,100):0}%";
    /// <summary>状态点：ok / warn / bad / none（已取消不画点）。</summary>
    public string StatusDotState=>Record.State switch{DurableTaskState.Running or DurableTaskState.Completed=>"ok",DurableTaskState.Ready or DurableTaskState.Paused=>"warn",DurableTaskState.Failed=>"bad",_=>"none"};
    public bool IsStateRun=>Record.State==DurableTaskState.Running;
    public bool IsStateDone=>Record.State==DurableTaskState.Completed;
    public bool IsStateFail=>Record.State==DurableTaskState.Failed;
    public bool ShowsProgress=>Record.State is DurableTaskState.Ready or DurableTaskState.Running or DurableTaskState.Paused or DurableTaskState.Failed;
    /// <summary>速度与剩余时间：持久任务链路只上报百分比（TaskProgress 只有 Percent + Detail），没有字节级进度，所以不显示数字。</summary>
    public string SpeedText=>"—";
    public string EtaText=>"—";
    partial void OnRecordChanged(DurableTaskRecord value)
    {foreach(var property in new[]{nameof(Title),nameof(StateText),nameof(Detail),nameof(Percent),nameof(CanResume),nameof(CanPause),nameof(CanCancel),nameof(CanReorder),nameof(IsHistory),nameof(ContextText),nameof(StatusBadge),nameof(StatusKey),nameof(PercentText),nameof(StatusDotState),nameof(IsStateRun),nameof(IsStateDone),nameof(IsStateFail),nameof(ShowsProgress)})OnPropertyChanged(property);}
}
public sealed partial class MainViewModel
{
    private IPlayerAppearanceClient _appearanceClient=null!;
    private PersistentTasks _tasks=null!;
    private CancellationTokenSource? _wardrobeCts;
    private int _wardrobeRevision;
    private bool _experienceInitialized;
    [ObservableProperty] private bool _isExperienceOpen;
    [ObservableProperty] private int _experienceTab;
    [ObservableProperty] private bool _wardrobeBusy;
    [ObservableProperty] private bool _experienceBusy;
    [ObservableProperty] private string _experienceHint="";
    [ObservableProperty] private string _wardrobeHint="导入皮肤，预览后应用到当前身份。";
    [ObservableProperty] private string _lookName="新皮肤";
    [ObservableProperty] private bool _previewSlim;
    [ObservableProperty] private bool _previewOuterLayer=true;
    [ObservableProperty] private bool _previewAnimate=true;
    [ObservableProperty] private byte[]? _previewSkin;
    [ObservableProperty] private byte[]? _previewCape;
    [ObservableProperty] private WardrobeLook? _selectedLook;
    [ObservableProperty] private OwnedCape? _selectedOwnedCape;
    [ObservableProperty] private InstanceSnapshot? _selectedSnapshot;
    [ObservableProperty] private string _snapshotName="手动快照";
    [ObservableProperty] private bool _includeWorlds;
    [ObservableProperty] private int _restoreScope;
    [ObservableProperty] private SettingsPreset? _selectedPreset;
    [ObservableProperty] private string _presetName="我的设置";
    [ObservableProperty] private bool _includeModConfigs;
    [ObservableProperty] private string _updateChannel="正式版";
    public ObservableCollection<WardrobeLook> WardrobeLooks {get;}=[];
    public ObservableCollection<OwnedCape> OwnedCapes {get;}=[];
    public ObservableCollection<InstanceSnapshot> Snapshots {get;}=[];
    public ObservableCollection<SettingsPreset> Presets {get;}=[];
    public ObservableCollection<DurableTaskRow> DurableTasks {get;}=[];
    public ObservableCollection<DurableTaskRow> VisibleDurableTasks { get; } = [];
    public bool HasDurableTasks=>VisibleDurableTasks.Count>0;
    public int SidebarTaskCount => DurableTasks.Count(task => !task.IsHistory);
    public bool HasSidebarTasks => SidebarTaskCount > 0;
    [ObservableProperty] private bool _showsTaskHistory;
    /// <summary>状态筛选：all / run / pause / done / fail。叠在「进行中 / 历史记录」两档之上，默认 all 时行为与旧版完全一致。</summary>
    [ObservableProperty] private string _taskFilter="all";
    public ObservableCollection<TaskFilterChip> TaskFilterChips {get;}=new(new[]{new TaskFilterChip("all","全部"),new TaskFilterChip("run","进行中"),new TaskFilterChip("pause","已暂停"),new TaskFilterChip("done","已完成"),new TaskFilterChip("fail","失败")});
    public string TaskListHint => ShowsTaskHistory ? "历史记录仅保留结果；移除记录不删除游戏、备份或共享资源。" : "进行中包含等待、暂停和失败任务。完成或取消后进入历史记录。";
    public string TaskEmptyTitle => TaskFilter=="all" ? "此列表暂无任务" : "当前筛选下没有任务";
    public string TaskEmptyCaption => TaskFilter=="all" ? "去发现资源，为你的世界添加新内容。" : "换一个筛选条件，或等任务状态变化后再看。";
    // ── 顶部聚合条：任务链路只上报百分比，所以只给「运行中数量 + 平均百分比」，速度与剩余时间留空不编数字 ──
    public double TaskAggregatePercent => DurableTasks.Count==0?0:DurableTasks.Average(task=>task.Percent);
    public string TaskAggregatePercentText => $"{Math.Clamp(TaskAggregatePercent,0,100):0}%";
    public int TaskRunningCount => DurableTasks.Count(task=>task.Record.State==DurableTaskState.Running);
    public int TaskUnfinishedCount => DurableTasks.Count(task=>!task.IsHistory);
    public string TaskAggregateRunText => $"运行 {TaskRunningCount} · 未完成 {TaskUnfinishedCount}";
    public string TaskAggregateSpeedText => "—";
    public string TaskAggregateEtaText => "—";
    public string TaskAggregateNote => "速度与剩余时间暂不可用：持久任务只上报百分比，没有字节级进度。";
    private static bool MatchesTaskFilter(DurableTaskRow row,string filter)=>filter switch
    {
        "run"=>row.Record.State is DurableTaskState.Running or DurableTaskState.Ready,
        "pause"=>row.Record.State==DurableTaskState.Paused,
        "done"=>row.Record.State==DurableTaskState.Completed,
        "fail"=>row.Record.State==DurableTaskState.Failed,
        _=>true
    };
    private void SyncTaskFilterChips(){foreach(var chip in TaskFilterChips)chip.IsActive=chip.Key==TaskFilter;}
    partial void OnTaskFilterChanged(string value){SyncTaskFilterChips();OnPropertyChanged(nameof(TaskEmptyTitle));OnPropertyChanged(nameof(TaskEmptyCaption));RefreshTaskRows();}
    [RelayCommand] private void SetTaskFilter(string? key)
    {
        if(key is not ("all" or "run" or "pause" or "done" or "fail"))return;
        // 已完成只存在于历史记录；其余状态都在「进行中」档，切胶囊时顺手把档位带过去，避免出现空列表。
        var history=key=="done";
        // 故意写 backing field：OnShowsTaskHistoryChanged 会把 _taskFilter 重置成 "all"，
        // 与下面 TaskFilter=key 冲突。这里只要通知，不要那条副作用。
#pragma warning disable MVVMTK0034
        if(key!="all"&&ShowsTaskHistory!=history){_showsTaskHistory=history;OnPropertyChanged(nameof(ShowsTaskHistory));OnPropertyChanged(nameof(TaskListHint));}
#pragma warning restore MVVMTK0034
        TaskFilter=key;
    }
    partial void OnShowsTaskHistoryChanged(bool value) { _taskFilter="all";SyncTaskFilterChips();OnPropertyChanged(nameof(TaskFilter));OnPropertyChanged(nameof(TaskEmptyTitle));OnPropertyChanged(nameof(TaskEmptyCaption));OnPropertyChanged(nameof(TaskListHint));RefreshTaskRows(); }
    [RelayCommand] private void ShowActiveTasks() => ShowsTaskHistory = false;
    [RelayCommand] private void ShowTaskHistory() => ShowsTaskHistory = true;
    [RelayCommand] private void RemoveTaskHistory(DurableTaskRow? row)
    { try { if (!IsBusy && row is not null) _tasks.RemoveHistory(row.Id); } catch(Exception ex) { ExperienceHint = ex.Message; } }
    [RelayCommand] private void OpenTaskResult(DurableTaskRow? row)
    {
        if (row is null || !row.IsHistory) return;
        var kind = row.Record.Request.Kind;
        var path = kind == "world-backup" ? Path.Combine(AppPaths.DataDirectory,"world-backups") : row.Record.Request.GameRoot;
        try { if (!Directory.Exists(path)) { ExperienceHint = "目标位置暂不可用："+path; return; } System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path){UseShellExecute=true}); }
        catch(Exception ex) { ExperienceHint = ex.Message; }
    }
    [RelayCommand] private void ClearTaskHistory()
    { if (IsBusy) return; try { var count = _tasks.ClearHistory(); ExperienceHint = $"已清除 {count} 条历史记录，游戏与备份保持原状。"; } catch(Exception ex) { ExperienceHint = ex.Message; } }
    public ObservableCollection<InspectionIssue> InspectionIssues {get;}=[];
    public ObservableCollection<string> LockedModFiles {get;}=[];
    public string[] UpdateChannels {get;}=["正式版","测试版","开发版"];
    public string[] RestoreScopes {get;}=["仅模组与配置（保留存档）","仅恢复存档","模组配置与存档"];
    public bool IsWardrobeTab=>ExperienceTab==0;
    public bool PreviewActive=>IsRolePage;
    public bool IsHistoryTab=>ExperienceTab==1;
    public bool IsToolsTab=>ExperienceTab==2;
    public bool CanEditExperience=>!ExperienceBusy&&!IsBusy&&!Download.IsBusy&&!IsModBusy;
    public bool CanEditWardrobe=>!WardrobeBusy;
    public string AppearanceIdentity=>AccountText;
    public string LocalSkinHint=>HasAccount?"官方外观同步到账号；本地衣柜方案不会自动上传。":"离线外观需安装兼容皮肤模组；本地导入不会自动让其他玩家看见。";
    private WardrobeStore CurrentWardrobe=>new(AppPaths.DataDirectory,Account?.Uuid??_library!.OfflineIdentity.Uuid);
    private InstanceSnapshots CurrentSnapshots=>new(AppPaths.DataDirectory,GameRoot,SelectedInstance?.InstanceId??throw new InvalidOperationException("请先选择游戏版本。"));
    public void InitializeExperience(IPlayerAppearanceClient appearance)
    {
        InitializeMaintenance();
        InitializeLauncherUpdates();
        _appearanceClient=appearance;_tasks=new(AppPaths.DataDirectory);_tasks.Execute=ExecuteDurableTaskAsync;
        // Old releases did not write instance metadata for an explicitly chosen vanilla install.
        foreach(var task in _tasks.List().Where(t=>t.State==DurableTaskState.Completed&&t.Request.Kind=="version"&&t.Request.GameRoot==GameRoot))
            if(task.Request.Arguments.TryGetValue("loader",out var loader)&&loader=="Vanilla"&&task.Request.Arguments.TryGetValue("game",out var version)&&File.Exists(Path.Combine(GameRoot,"versions",version,version+".json"))&&InstanceMetadata.TryRead(GameRoot,version) is null)
                Launcher.Application.Instances.InstanceRegistry.RegisterStandaloneVersion(GameRoot,version);
        var queuePreferences = ExperienceFiles.Read<QueuePreferences>(QueuePreferencesPath(AppPaths.DataDirectory));
        _tasks.AutoContinue = queuePreferences?.AutoContinue ?? true;
        LoadQueuePreferences(queuePreferences);
        InitializePackWorkbench();
        InitializeSettingsSync();
        foreach(var task in _tasks.List())_noticeTaskStates[task.Id]=task.State;
        _tasks.CleanupRequest = request =>
        {
            if (request.Kind == "pack-update" && request.Arguments.TryGetValue("plan", out var path) && ExperienceFiles.Read<PackUpdatePlan>(path) is {} plan && plan.GameRoot == request.GameRoot && plan.InstanceId == request.InstanceId)
                _packUpdates.Discard(plan);
        };
        _tasks.Changed+=()=>{_ = PlatformUi.RunOnUiAsync(RefreshTaskRows);};
        // 删除实例前拦截仍挂在它上面的未终止持久化任务（Ready/Running/Paused/Failed），
        // 否则任务恢复后会按 request.InstanceId 操作一个已被删掉的目录（大纲 4.3-5）。
        // InstanceId 为 null 的全局任务（version/setup/import/resource/loader）会写同一个 GameRoot
        // 的 versions/instances，删除时也必须拦截，避免并发恢复写进半删目录。
        HasPendingInstanceTasks=(root,id)=>
        {
            IReadOnlyList<DurableTaskRecord> tasks;
            try { tasks = _tasks.List(); } catch { return false; }
            return tasks.Any(t=>
                string.Equals(t.Request.GameRoot,root,StringComparison.OrdinalIgnoreCase)
                && t.State is DurableTaskState.Ready or DurableTaskState.Running or DurableTaskState.Paused or DurableTaskState.Failed
                && (string.Equals(t.Request.InstanceId,id,StringComparison.OrdinalIgnoreCase)
                    // InstanceId 为 null 的全局任务只在「明确要写这个版本」时拦截：
                    // 否则别的版本的安装任务会无端阻止删除（同 root 多版本并存）。
                    || (t.Request.InstanceId is null
                        && t.Request.Kind is "version" or "setup" or "import" or "resource" or "loader" or "pack-update" or "mod-update"
                        && t.Request.Arguments.TryGetValue("game", out var game)
                        && string.Equals(game, id, StringComparison.OrdinalIgnoreCase))));
        };
        Download.QueueTask=QueueExperienceTaskAsync;
        CancelPersistentTask=()=>{if(_tasks.ActiveId is not {} id)return false;_tasks.Cancel(id);return true;};
        Download.CancelPersistentTask=CancelPersistentTask;
        PersistentImport=path=>QueueExperienceTaskAsync(new("import","导入 "+Path.GetFileName(path),GameRoot,null,new(){{"path",Path.GetFullPath(path)}}));
        PersistentModUpdate=(id,candidate)=>QueueExperienceTaskAsync(new("update","更新 "+candidate.ModId,GameRoot,id,new()
        {
            {"source",candidate.Source},{"project",candidate.ProjectId??""},{"release",candidate.VersionId??""},
            {"file",candidate.FileName},{"current",candidate.CurrentVersion??""},{"latest",candidate.LatestVersion??""},{"hash",candidate.CurrentSha1??""}
        }));
        BeforeModUpdate=async(id,title,ct)=>
        {
            EnsureInstanceStopped(id);await new InstanceSnapshots(AppPaths.DataDirectory,GameRoot,id).CaptureAsync("更新模组前："+title,ct:ct);
        };
        IsModUpdateAllowed=c=>SelectedInstance is {} instance&&new ModUpdatePreferences(GameRoot,instance.InstanceId).Allows(c);
        ModUpdateReleaseChannel="release";
        PrepareAppearance=(id,online,ct)=>
        {
            if(online){WardrobeStore.RemoveLocalProfile(Path.Combine(GameRoot,"instances",id,".minecraft"));return Task.CompletedTask;}
            if(!online&&CurrentWardrobe.Selection is {UseInGame:true} selection&&CurrentWardrobe.List().FirstOrDefault(x=>x.Id==selection.LookId) is {} look)
            {
                var game=Path.Combine(GameRoot,"instances",id,".minecraft");
                var mods=InstalledModScanner.Scan(Path.Combine(game,"mods"),ct);
                if(!mods.Mods.Any(m=>m.Enabled&&(m.ModId?.Contains("customskinloader",StringComparison.OrdinalIgnoreCase)==true||m.FileName.Contains("customskinloader",StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidOperationException("该实例尚未安装 CustomSkinLoader，请在角色衣柜中安装适配组件，或停用游戏内本地外观。");
                CurrentWardrobe.ApplyLocal(game,_library!.OfflineIdentity.Name,look);
            }
            return Task.CompletedTask;
        };
        PropertyChanged+=(_,e)=>
        {
            if(e.PropertyName is nameof(Account) or nameof(OfflineName))
            {OnPropertyChanged(nameof(AppearanceIdentity));OnPropertyChanged(nameof(LocalSkinHint));if(IsExperienceOpen&&IsWardrobeTab)_=RefreshWardrobeAsync();}
            if(e.PropertyName==nameof(SelectedInstance)&&(IsExperienceOpen||IsDetailOpen))ReloadExperienceLists();
            if(e.PropertyName is nameof(IsBusy) or nameof(IsModBusy) or nameof(ExperienceBusy))OnPropertyChanged(nameof(CanEditExperience));
        };
        _experienceInitialized=true;RefreshTaskRows();
    }
    partial void OnExperienceTabChanged(int value)
    {
        OnPropertyChanged(nameof(PreviewActive));
        OnPropertyChanged(nameof(IsWardrobeTab));OnPropertyChanged(nameof(IsHistoryTab));OnPropertyChanged(nameof(IsToolsTab));
        if(IsExperienceOpen&&value==0)_=RefreshWardrobeAsync();
    }
    partial void OnWardrobeBusyChanged(bool value)=>OnPropertyChanged(nameof(CanEditWardrobe));
    partial void OnUpdateChannelChanged(string value)=>ModUpdateReleaseChannel=value=="测试版"?"beta":value=="开发版"?"alpha":"release";
    partial void OnIsExperienceOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(PreviewActive));
        OnPropertyChanged(nameof(HasOverlay));
        if(!value){WardrobeBusy=false;_wardrobeCts?.Cancel();_wardrobeRevision++;PreviewSkin=null;PreviewCape=null;}
    }
    [RelayCommand] private async Task OpenWardrobeAsync()
    {
        IsAccountsOpen=false;IsAppearanceOpen=false;IsNetworkOpen=false;
        ExperienceTab=0;IsExperienceOpen=true;await RefreshWardrobeAsync();
    }
    [RelayCommand] private void OpenInstanceHistory(){OpenGame(null);DetailTab=2;ReloadExperienceLists();}
    [RelayCommand] private void OpenTaskCenter(){IsAccountsOpen=false;IsAppearanceOpen=false;IsNetworkOpen=false;ExperienceTab=2;IsExperienceOpen=true;RefreshTaskRows();}
    [RelayCommand] private void CloseExperience(){ShowInstances();}
    [RelayCommand] private void SelectExperienceTab(string? value)
    {
        if(value=="1")OpenInstanceHistory();else if(value=="2")OpenTaskCenter();else if(value=="0"){ExperienceTab=0;IsExperienceOpen=true;}
    }
    public void PauseExperienceForShutdown()=>_tasks?.PauseActiveForShutdown();
    public bool HasActivePersistentTask=>_tasks?.ActiveId is not null;
    public Task PauseTasksForShutdownAsync()=>_tasks?.PauseAndWaitAsync()??Task.CompletedTask;
    private void RefreshTaskRows()
    {
        OnPropertyChanged(nameof(HasActivePersistentTask));
        if(!_experienceInitialized)return;
        var ordered = _tasks.List().OrderBy(t=>t.State==DurableTaskState.Running?0:t.State==DurableTaskState.Ready?1:2)
            .ThenBy(t=>t.State==DurableTaskState.Ready?(t.QueueOrder==0?t.CreatedAt.UtcTicks:t.QueueOrder):-t.CreatedAt.UtcTicks).ToArray();
        foreach (var task in ordered) NotifyTaskFeedback(task);
        var ids = ordered.Select(t => t.Id).ToHashSet();
        foreach (var old in DurableTasks.Where(t => !ids.Contains(t.Id)).ToArray()) DurableTasks.Remove(old);
        for(var index=0;index<ordered.Length;index++)
        {
            var task=ordered[index];
            NotifyTaskFeedback(task);
            var row=DurableTasks.FirstOrDefault(r=>r.Id==task.Id);
            if(row is null)DurableTasks.Insert(index,new(task));
            else { row.Record=task; var current=DurableTasks.IndexOf(row); if(current!=index)DurableTasks.Move(current,index); }
        }
        var visible = DurableTasks.Where(t => t.IsHistory == ShowsTaskHistory && MatchesTaskFilter(t, TaskFilter)).ToArray();
        foreach (var old in VisibleDurableTasks.Where(t => !visible.Contains(t)).ToArray()) VisibleDurableTasks.Remove(old);
        for (var i = 0; i < visible.Length; i++)
        {
            var current = VisibleDurableTasks.IndexOf(visible[i]);
            if (current < 0) VisibleDurableTasks.Insert(i,visible[i]); else if (current != i) VisibleDurableTasks.Move(current,i);
        }
        OnPropertyChanged(nameof(CanEditExperience));
        OnPropertyChanged(nameof(HasDurableTasks));
        OnPropertyChanged(nameof(SidebarTaskCount));
        OnPropertyChanged(nameof(HasSidebarTasks));
        foreach(var property in new[]{nameof(TaskAggregatePercent),nameof(TaskAggregatePercentText),nameof(TaskRunningCount),nameof(TaskUnfinishedCount),nameof(TaskAggregateRunText)})OnPropertyChanged(property);
        RefreshPackTaskState();
    }
    private void ReloadExperienceLists()
    {
        if(IsDetailOpen && DetailTab == 2) _ = RefreshWorldsAsync();
        try
        {
            Snapshots.Clear();if(SelectedInstance is not null)foreach(var snapshot in CurrentSnapshots.List())Snapshots.Add(snapshot);
            SelectedSnapshot=Snapshots.FirstOrDefault();Presets.Clear();foreach(var preset in new SettingsPresets(AppPaths.DataDirectory).List())Presets.Add(preset);SelectedPreset=Presets.FirstOrDefault();
            LockedModFiles.Clear();if(SelectedInstance is {} instance)foreach(var file in new ModUpdatePreferences(GameRoot,instance.InstanceId).Read().LockedFiles)LockedModFiles.Add(file);
        }
        catch(Exception ex){ExperienceHint=ErrorText.Describe(ex);}
    }
    private void EnsureInstanceStopped(string id,string? root=null)
    {
        var version=Launcher.Application.Instances.InstanceRegistry.ResolveVersionId(root??GameRoot,id);
        lock(_running)if(_running.ContainsKey(version))throw new InvalidOperationException("请先关闭此实例的游戏，再修改外观组件、配置或存档。");
    }
    private async Task ExperienceActionAsync(Func<CancellationToken,Task> action)
    {
        if(!CanEditExperience){ExperienceHint="请等待当前任务结束，或先在任务中心暂停。";return;}
        try{if(SelectedInstance is {} instance)EnsureInstanceStopped(instance.InstanceId);}catch(Exception ex){ExperienceHint=ex.Message;return;}
        using var operation=GameOperationCoordinator.Shared.TryEnter(GameRoot,"实例管理");
        if(operation is null){ExperienceHint=GameOperationCoordinator.Shared.BusyMessage(GameRoot);return;}
        ExperienceBusy=true;IsBusy=true;using var ct=new CancellationTokenSource();
        try {await action(ct.Token);ReloadExperienceLists();}
        catch(Exception ex){ExperienceHint=ErrorText.Describe(ex);}
        finally{ExperienceBusy=false;IsBusy=false;}
    }
    private static void ValidatePreview(byte[] png)
    {using var stream=new MemoryStream(png);using var bitmap=new Bitmap(stream);if(bitmap.PixelSize.Width!=64||bitmap.PixelSize.Height is not (32 or 64))throw new InvalidDataException("PNG 图片无法作为 Minecraft 皮肤使用。");}
    private async Task WardrobeActionAsync(Func<CancellationToken,Task> action)
    {
        if(WardrobeBusy)return;WardrobeBusy=true;
        try{await action(CancellationToken.None);}catch(Exception ex){WardrobeHint=ErrorText.Describe(ex);}finally{WardrobeBusy=false;}
    }
    [RelayCommand] private async Task RefreshWardrobeAsync()
    {
        if(_appearanceClient is null)return;
        _wardrobeCts?.Cancel();_wardrobeCts?.Dispose();var cancellation=_wardrobeCts=new();var revision=++_wardrobeRevision;
        SelectedLook=null;WardrobeLooks.Clear();foreach(var look in CurrentWardrobe.List())WardrobeLooks.Add(look);
        SelectedLook=WardrobeLooks.FirstOrDefault(x=>x.Id==CurrentWardrobe.Selection?.LookId)??WardrobeLooks.FirstOrDefault();OwnedCapes.Clear();PreviewCape=null;
        if(Account is null){WardrobeHint="离线外观保存在本机。导入皮肤后，可为所选实例安装适配组件。";return;}
        WardrobeBusy=true;
        try
        {
            var account=await EnsureFreshAccountAsync(cancellation.Token)??throw new InvalidOperationException("请先登录正版账号。");
            var profile=await _appearanceClient.GetAsync(account.AccessToken,cancellation.Token);
            if(revision!=_wardrobeRevision||!IsExperienceOpen)return;
            if(!profile.Id.Replace("-","").Equals(account.Uuid.Replace("-",""),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("返回的外观资料与当前账号不一致。");
            foreach(var cape in profile.Capes)OwnedCapes.Add(cape);SelectedOwnedCape=OwnedCapes.FirstOrDefault(c=>c.Active);
            if(SelectedLook is null&&profile.SkinUrl is {} url){var bytes=await _appearanceClient.GetTextureAsync(url,cancellation.Token);if(revision==_wardrobeRevision){ValidatePreview(bytes);PreviewSkin=bytes;PreviewSlim=profile.Model=="slim";}}
            WardrobeHint="已读取官方资料。上传皮肤会同步到账号；披风只能选择账号已拥有的项目。";
        }
        catch(OperationCanceledException)when(cancellation.IsCancellationRequested){}
        catch(Exception ex){if(revision==_wardrobeRevision)WardrobeHint=ErrorText.Describe(ex);}
        finally{if(revision==_wardrobeRevision)WardrobeBusy=false;}
    }
    partial void OnSelectedLookChanged(WardrobeLook? value)
    {
        if(value is null){PreviewSkin=null;return;}
        try{var skin=CurrentWardrobe.Skin(value);ValidatePreview(skin);PreviewSkin=skin;PreviewCape=CurrentWardrobe.Cape(value);PreviewSlim=value.Model=="slim";}catch(Exception ex){WardrobeHint=ErrorText.Describe(ex);}
    }
    partial void OnSelectedOwnedCapeChanged(OwnedCape? value){if(value is not null)_=PreviewOwnedCapeAsync(value);}
    private async Task PreviewOwnedCapeAsync(OwnedCape cape)
    {
        var revision=_wardrobeRevision;
        try{var bytes=await _appearanceClient.GetTextureAsync(cape.Url,_wardrobeCts?.Token??CancellationToken.None);if(revision==_wardrobeRevision&&SelectedOwnedCape?.Id==cape.Id)PreviewCape=bytes;}catch(OperationCanceledException){}catch(Exception ex){WardrobeHint=ErrorText.Describe(ex);}
    }
    [RelayCommand] private async Task ImportWardrobeSkinAsync()
    {
        var path=await PlatformUi.PickFileAsync("导入皮肤","PNG 皮肤|*.png");if(path is null)return;await ImportWardrobeSkinFileAsync(path);
    }
    public async Task ImportWardrobeSkinFileAsync(string path)
    {
        await WardrobeActionAsync(async ct=>
        {
            if(new FileInfo(path).Length>2097152)throw new InvalidDataException("皮肤不能超过 2 MiB。");
            var bytes=await File.ReadAllBytesAsync(path,ct);WardrobeStore.ValidatePng(bytes);ValidatePreview(bytes);
            var look=CurrentWardrobe.Import(LookName,bytes,PreviewSlim?"slim":"classic");WardrobeLooks.Add(look);SelectedLook=look;WardrobeHint="已加入本地衣柜，尚未上传或应用到游戏。";
        });
    }
    [RelayCommand] private async Task ImportWardrobeCapeAsync()
    {
        if(SelectedLook is not {} look){WardrobeHint="请先选择本地皮肤方案。";return;}
        var path=await PlatformUi.PickFileAsync("导入本地披风","PNG 披风|*.png");if(path is null)return;
        await WardrobeActionAsync(async ct=>
        {
            var bytes=await File.ReadAllBytesAsync(path,ct);WardrobeStore.ValidatePng(bytes,true);
            var updated=CurrentWardrobe.Import(look.Name,CurrentWardrobe.Skin(look),PreviewSlim?"slim":"classic",bytes);WardrobeLooks.Add(updated);SelectedLook=updated;WardrobeHint="已保存为含本地披风的新方案；这不是官方账号披风。";
        });
    }
    [RelayCommand] private async Task UploadWardrobeSkinAsync()
    {
        await WardrobeActionAsync(async ct=>
        {
            if(SelectedLook is not {} look)throw new InvalidOperationException("请先选择本地皮肤方案。");
            var account=await EnsureFreshAccountAsync(ct)??throw new InvalidOperationException("离线身份不能上传到官方账号。");
            look=CurrentWardrobe.SetModel(look,PreviewSlim?"slim":"classic");
            await _appearanceClient.UploadSkinAsync(account.AccessToken,CurrentWardrobe.Skin(look),look.Model,ct);
            var profile=await _appearanceClient.GetAsync(account.AccessToken,ct);
            WardrobeHint=profile.SkinUrl is null?"上传请求已成功，官方资料尚未返回皮肤，请稍后刷新。":"上传成功，官方资料已刷新；已运行的游戏可能需要重新进入。";
            if(profile.SkinUrl is {} url&&Account?.Uuid==account.Uuid)SkinHead=PlatformUi.DecodeSkinHead(await _appearanceClient.GetTextureAsync(url,ct));
        });
    }
    [RelayCommand] private async Task ResetOfficialSkinAsync()=>await WardrobeActionAsync(async ct=>{var account=await EnsureFreshAccountAsync(ct)??throw new InvalidOperationException("请先登录正版账号。");await _appearanceClient.ResetSkinAsync(account.AccessToken,ct);WardrobeHint="已请求恢复默认官方皮肤，请刷新资料。";});
    [RelayCommand] private async Task ApplyOwnedCapeAsync()=>await WardrobeActionAsync(async ct=>{var account=await EnsureFreshAccountAsync(ct)??throw new InvalidOperationException("请先登录正版账号。");var cape=SelectedOwnedCape??throw new InvalidOperationException("请选择已拥有的披风。");await _appearanceClient.SetCapeAsync(account.AccessToken,cape.Id,ct);WardrobeHint="官方披风已切换。";});
    [RelayCommand] private async Task HideOfficialCapeAsync()=>await WardrobeActionAsync(async ct=>{var account=await EnsureFreshAccountAsync(ct)??throw new InvalidOperationException("请先登录正版账号。");await _appearanceClient.SetCapeAsync(account.AccessToken,null,ct);PreviewCape=null;WardrobeHint="已隐藏官方披风。";});
    [RelayCommand] private void DeleteWardrobeLook(){if(SelectedLook is not {} look)return;CurrentWardrobe.Delete(look);WardrobeLooks.Remove(look);SelectedLook=WardrobeLooks.FirstOrDefault();}
    [RelayCommand] private async Task UseLocalLookAsync()
    {
        await ExperienceActionAsync(async ct=>
        {
            if(HasAccount)throw new InvalidOperationException("当前是正版身份，请使用「上传到账号」；本地游戏外观用于离线身份。");
            var look=SelectedLook??throw new InvalidOperationException("请先导入并选择皮肤。");var instance=SelectedInstance??throw new InvalidOperationException("请先选择游戏实例。");
            var game=Path.Combine(GameRoot,"instances",instance.InstanceId,".minecraft");
            if(!InstalledModScanner.Scan(Path.Combine(game,"mods"),ct).Mods.Any(m=>m.Enabled&&(m.ModId?.Contains("customskinloader",StringComparison.OrdinalIgnoreCase)==true||m.FileName.Contains("customskinloader",StringComparison.OrdinalIgnoreCase))))throw new InvalidOperationException("请先点击「安装离线皮肤组件」。纯原版实例需要先选择适配加载器。");
            await CurrentSnapshots.CaptureAsync("应用离线外观前",ct:ct);look=CurrentWardrobe.SetModel(look,PreviewSlim?"slim":"classic");
            CurrentWardrobe.ApplyLocal(game,_library!.OfflineIdentity.Name,look);CurrentWardrobe.Select(look,true);SkinHead=PlatformUi.DecodeSkinHead(CurrentWardrobe.Skin(look));WardrobeHint="本地外观已应用；其他玩家能否看到取决于其客户端与服务器配置。";
        });
    }
    [RelayCommand] private async Task DisableLocalLookAsync()=>await ExperienceActionAsync(async ct=>
    {
        var instance=SelectedInstance??throw new InvalidOperationException("请选择实例。");await CurrentSnapshots.CaptureAsync("停用离线外观前",ct:ct);
        WardrobeStore.RemoveLocalProfile(Path.Combine(GameRoot,"instances",instance.InstanceId,".minecraft"),true);CurrentWardrobe.DisableInGame();SkinHead=null;WardrobeHint="已停用此实例的方隅本地外观，其他皮肤源和配置保留。";
    });
    [RelayCommand] private async Task InstallOfflineSkinComponentAsync()
    {
        if(SelectedInstance is not {} instance){WardrobeHint="请先选择实例。";return;}
        try
        {
            EnsureInstanceStopped(instance.InstanceId);var environment=InstanceEnvironment.Resolve(GameRoot,instance.InstanceId);
            if(environment.LoaderSlug is null)throw new InvalidOperationException("这是纯原版实例，请先在发现资源中安装 Fabric / Forge 等加载器版本。");
            var release=await Download.ResolveOfflineSkinVersionAsync(instance.InstanceId);
            await QueueExperienceTaskAsync(new("resource","CustomSkinLoader 本地皮肤组件",GameRoot,instance.InstanceId,new(){{"source",DownloadViewModel.ModrinthSource},{"project","customskinloader"},{"category",DownloadCategory.Mod.ToString()},{"release",release}}));
            WardrobeHint="组件任务已处理，请查看任务中心结果；成功后点击应用本地外观。";
        }
        catch(Exception ex){WardrobeHint=ErrorText.Describe(ex);}
    }
    [RelayCommand] private async Task CreateSnapshotAsync()=>await ExperienceActionAsync(async ct=>{var snapshot=await CurrentSnapshots.CaptureAsync(SnapshotName,IncludeWorlds,ct);ExperienceHint="快照已保存："+snapshot.Name;});
    [RelayCommand] private void RestoreSnapshot()
    {
        if(SelectedSnapshot is not {} snapshot)return;
        AskConfirm("恢复实例快照",RestoreScope==0?"将恢复模组和配置，保留当前存档。":"将恢复选定范围；选中存档恢复时，会替换当前存档。",snapshot.Name+"\n"+snapshot.Summary,"确认恢复",()=>_ = RestoreSnapshotCoreAsync(snapshot,(SnapshotRestoreScope)RestoreScope));
    }
    private async Task RestoreSnapshotCoreAsync(InstanceSnapshot snapshot,SnapshotRestoreScope scope)=>await ExperienceActionAsync(async ct=>{await CurrentSnapshots.CaptureAsync("恢复前自动备份",scope!=SnapshotRestoreScope.Configuration,ct);await CurrentSnapshots.RestoreAsync(snapshot,scope,ct);RefreshInstances();await RefreshModsAsync();ExperienceHint="快照已恢复；恢复前状态已另存为快照。";});
    [RelayCommand] private void DeleteSnapshot(){if(SelectedSnapshot is not {} snapshot)return;AskConfirm("删除快照","仅删除这份备份，当前游戏数据不变。",snapshot.Name,"删除快照",()=>{CurrentSnapshots.Delete(snapshot);ReloadExperienceLists();},danger:true);}
    [RelayCommand] private async Task SavePresetAsync()=>await ExperienceActionAsync(_=>{var instance=SelectedInstance??throw new InvalidOperationException("请选择实例。");new SettingsPresets(AppPaths.DataDirectory).Capture(GameRoot,instance.InstanceId,PresetName,IncludeModConfigs);ExperienceHint="设置预设已保存，不包含账号和本机 Java 路径。";return Task.CompletedTask;});
    [RelayCommand] private async Task ApplyPresetAsync()=>await ExperienceActionAsync(async ct=>{var preset=SelectedPreset??throw new InvalidOperationException("请选择预设。");var instance=SelectedInstance??throw new InvalidOperationException("请选择实例。");var count=await new SettingsPresets(AppPaths.DataDirectory).ApplyAsync(preset,GameRoot,instance.InstanceId,IncludeModConfigs,ct);LoadSettings(instance.InstanceId);ExperienceHint=$"预设已应用，共 {count} 项游戏设置；原配置已自动备份。";});
    [RelayCommand] private void DeletePreset(){if(SelectedPreset is not {} preset)return;new SettingsPresets(AppPaths.DataDirectory).Delete(preset);ReloadExperienceLists();}
    [RelayCommand] private void LockModUpdate(ModUpdateRow? row){if(row is null||SelectedInstance is not {} instance)return;new ModUpdatePreferences(GameRoot,instance.InstanceId).Lock(row.FileName,true);ModUpdates.Remove(row);ReloadExperienceLists();}
    [RelayCommand] private void SkipModUpdate(ModUpdateRow? row){if(row is null||SelectedInstance is not {} instance)return;new ModUpdatePreferences(GameRoot,instance.InstanceId).Skip(row.Candidate);ModUpdates.Remove(row);ExperienceHint="已跳过此发布版本，后续其他版本仍会提示。";}
    [RelayCommand] private void UnlockModUpdate(string? file){if(file is null||SelectedInstance is not {} instance)return;new ModUpdatePreferences(GameRoot,instance.InstanceId).Lock(file,false);ReloadExperienceLists();}
    [RelayCommand] private async Task InspectInstanceAsync()
    {
        await ExperienceActionAsync(async ct=>
        {
            var instance=SelectedInstance??throw new InvalidOperationException("请选择游戏实例。");var root=GameRoot;InspectionIssues.Clear();
            var version=await _versionLoader.LoadAsync(root,instance.VersionId,ct);var required=version.JavaVersion?.MajorVersion??8;
            var javas=await _javaLocator.DiscoverAsync(ct);
            if(root!=GameRoot||SelectedInstance?.InstanceId!=instance.InstanceId)return;
            if(!javas.Any(j=>j.MajorVersion>=required))InspectionIssues.Add(new("缺少合适的 Java",$"版本资料声明 Java {required}+；本机尚未发现。","启动时可自动准备，或在版本设置中指定 Java。",true));
            var settings=InstanceSettings.Load(GameRoot,instance.InstanceId);
            if(settings.MemoryMb>InstanceSettings.AdaptiveMemoryMb()*2)InspectionIssues.Add(new("分配内存偏高",$"当前分配 {settings.MemoryMb} MiB。","请结合整合包要求与系统剩余内存调整。"));
            var scan=InstalledModScanner.Scan(Path.Combine(GameRoot,"instances",instance.InstanceId,".minecraft","mods"),ct);
            var environment=InstanceEnvironment.Resolve(GameRoot,instance.InstanceId);
            var compatibility = await Task.Run(() => ModCompatibility.Inspect(scan.Mods.Where(m=>m.Enabled).Select(m=>m.FullPath), environment.GameVersion, environment.LoaderSlug, environment.LoaderVersion, ct:ct, runtimeFiles:InstanceEnvironment.RuntimeModFiles(root,instance.InstanceId)), ct);
            if(root!=GameRoot||SelectedInstance?.InstanceId!=instance.InstanceId)return;
            foreach(var issue in compatibility) InspectionIssues.Add(issue);
            var log=Path.Combine(GameRoot,"instances",instance.InstanceId,".minecraft","logs","latest.log");
            if(StartupDiagnostics.Analyze(log) is {} diagnosis)InspectionIssues.Add(new(diagnosis.Summary,diagnosis.Evidence??"匹配最近游戏日志规则。",diagnosis.Advice));
            if(InspectionIssues.Count==0)InspectionIssues.Add(new("基础检查通过","未发现 Java 版本与重复 Mod ID 问题。","这不代表所有模组运行逻辑均兼容，可结合实际启动结果判断。"));
            ExperienceHint=$"体检完成，共 {InspectionIssues.Count} 条结果。";
        });
    }
    [RelayCommand] private async Task ExportDiagnosticsAsync()
    {
        if(SelectedInstance is not {} instance){ExperienceHint="请选择实例。";return;}
        var path=await PlatformUi.SaveFileAsync("导出已脱敏诊断包","Zip 诊断包|*.zip","方隅-诊断.zip");if(path is null)return;
        await ExperienceActionAsync(async ct=>{await DiagnosticBundle.ExportAsync(path,GameRoot,instance.InstanceId,DiagnosisText+"\n"+string.Join("\n\n",InspectionIssues.Select(i=>i.Title+"\n依据："+i.Evidence+"\n建议："+i.Advice)),ct);ExperienceHint="已导出日志尾部与模组列表，未包含账号文件，敏感令牌已脱敏。";});
    }

    /// <summary>
    /// 上次运行留下的异常标记：只提示，不自动导出。用户点「导出脱敏诊断包」才会写文件。
    /// </summary>
    internal void PromptForPreviousCrash()
    {
        var directory = AppPaths.DataDirectory;
        if (CrashDiagnostic.Read(directory) is not { } diagnostic) return;
        AskConfirm("上次运行出现异常", "可以将这次异常摘要导出到本机。诊断包仅包含事件、时间和错误码。",
            diagnostic.Describe(), "导出脱敏诊断包", () => _ = ExportCrashDiagnosticAsync(diagnostic));
        CrashDiagnostic.Acknowledge(directory, diagnostic);
    }

    private async Task ExportCrashDiagnosticAsync(CrashDiagnostic diagnostic)
    {
        try
        {
            var path = await PlatformUi.SaveFileAsync("导出脱敏诊断包", "Zip 诊断包|*.zip", "方隅-异常诊断.zip");
            if (path is null) return;
            await DiagnosticBundle.ExportCrashAsync(path, diagnostic, BuildInfo.Version);
            StatusText = "已导出脱敏诊断包。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = "无法导出脱敏诊断包：" + ErrorText.Describe(ex);
        }
    }
    private async Task<DurableTaskRecord?> QueueExperienceTaskAsync(DurableTaskRequest request)

    {
        var version = request.Kind == "version";
        if (version && !AppPaths.IsGameRootConfirmed && !ExperienceBusy && !DataRestartRequired)
        {
            if (!await PickGameRootAsync()) return null;
            request = request with { GameRoot = GameRoot };
        }
        if (ExperienceBusy) { Download.Status = ExperienceHint = "请等待实例管理完成。"; return null; }
        if (DataRestartRequired) { Download.Status = ExperienceHint = "数据位置已更改，请退出并重新打开启动器后继续。"; return null; }
        if (request.Kind is not ("world-backup" or "world-restore" or "repair") && !RefreshGameRootHealth())
        {
            ExperienceHint = Download.Status = GameRootProblem;
            if (!version && !AppPaths.IsGameRootConfirmed) await ChooseGameRootAsync();
            return null;
        }
        var task = _tasks.Add(request);
        ExperienceHint = "已保存任务：" + request.Title;
        if (version)
        {
            Download.Status = "已加入下载进度：" + request.Title;
            ShowsTaskHistory = false;
            TaskFilter = "all";
            OpenTaskCenter();
        }
        if(_tasks.ActiveId is null&&!IsBusy&&!Download.IsBusy)
        {
            await _tasks.RunAsync(task.Id);
            var result=_tasks.List().Single(t=>t.Id==task.Id);
            StatusText=Download.Status=result.State switch
            {
                DurableTaskState.Completed=>request.Kind=="import"||request.Arguments.GetValueOrDefault("category")==DownloadCategory.Modpack.ToString()?"「"+request.Title+"」导入完成":request.Kind=="resource"?"「"+request.Title+"」已装到实例":result.Detail+" · "+request.Title,
                DurableTaskState.Failed=>"任务失败："+result.Detail,
                DurableTaskState.Canceled=>"已取消",
                _=>"已暂停，断点与任务清单已保存。"
            };
            ExperienceHint=result.Detail;
        }
        return _tasks.List().Single(t=>t.Id==task.Id);
    }
    [RelayCommand] private async Task ResumeDurableTaskAsync(DurableTaskRow? task)
    {
        if (DataRestartRequired) return;
        if(task is null||!task.CanResume)return;
        try{if(IsBusy||Download.IsBusy||ExperienceBusy)throw new InvalidOperationException("请先等待或暂停当前操作。");await _tasks.RunAsync(task.Id);}catch(Exception ex){ExperienceHint=ErrorText.Describe(ex);}
    }
    [RelayCommand] private void PauseDurableTask(DurableTaskRow? task){if(task is not null)_tasks.Pause(task.Id);}
    [RelayCommand] private void CancelDurableTask(DurableTaskRow? task){if(task is not null)_tasks.Cancel(task.Id);}
    [RelayCommand] private void MoveDurableTaskUp(DurableTaskRow? task){if(task is not null)_tasks.MoveReady(task.Id,-1);}
    [RelayCommand] private void MoveDurableTaskDown(DurableTaskRow? task){if(task is not null)_tasks.MoveReady(task.Id,1);}
    private async Task ExecuteDurableTaskAsync(DurableTaskRequest request,IProgress<TaskProgress> progress,CancellationToken ct)
    {
        if(request.InstanceId is {} targetInstance)EnsureInstanceStopped(targetInstance,request.GameRoot);
        using var operation=GameOperationCoordinator.Shared.TryEnter(request.GameRoot,request.Title);
        if(operation is null)throw new InvalidOperationException(GameOperationCoordinator.Shared.BusyMessage(request.GameRoot));
        await PlatformUi.RunOnUiAsync(()=>{IsBusy=true;Download.IsBusy=true;StatusText="任务："+request.Title;});
        try
        {
            var activeTask=_tasks.ActiveId;
            IProgress<TaskProgress> uiProgress=new Progress<TaskProgress>(p=>{if(ct.IsCancellationRequested||_tasks.ActiveId!=activeTask||!_tasks.List().Any(t=>t.Id==activeTask&&t.State==DurableTaskState.Running))return;ProgressPercent=p.Percent;Download.ProgressPercent=p.Percent;StatusText=Download.Status=p.Detail;progress.Report(p);});
            if(request.Kind is "world-backup" or "world-restore")
            {
                var worlds = new WorldCatalog(AppPaths.DataDirectory, request.GameRoot, request.InstanceId ?? throw new InvalidOperationException("缺少实例。"));
                uiProgress.Report(new(0, request.Kind == "world-backup" ? "正在压缩世界文件…" : "正在校验备份并恢复世界…"));
                if(request.Kind == "world-backup") await Task.Run(() => worlds.BackupAsync(request.Arguments["folder"], request.Arguments["name"], ct), ct);
                else await Task.Run(() => worlds.RestoreAsync(request.Arguments["backup"], ct), ct);
                uiProgress.Report(new(100, "世界操作已完成"));
            }
            else if(request.Kind == "repair")
            {
                var version = await _versionLoader.LoadAsync(request.GameRoot, request.Arguments["version"], ct);
                var repairProgress = new Progress<DownloadProgress>(p => uiProgress.Report(new(p.Percent, "修复游戏文件 · " + p.CurrentFile)));
                await Task.Run(() => _installer.RepairAsync(version, request.GameRoot, repairProgress, ct), ct);
            }
            else if(request.Kind == "pack-update")
            {
                var plan = ExperienceFiles.Read<PackUpdatePlan>(request.Arguments["plan"]) ?? throw new InvalidDataException("更新预览已不存在，请重新准备。");
                if (plan.GameRoot != request.GameRoot || plan.InstanceId != request.InstanceId) throw new InvalidDataException("更新任务与预览目标不符。");
                var choices = JsonSerializer.Deserialize<Dictionary<string,bool>>(request.Arguments["choices"]) ?? new();
                await _packUpdates.ApplyAsync(plan, choices, _modpackFactory, new Progress<ModpackImportProgress>(p=>uiProgress.Report(new(p.Percent,p.Stage+" · "+p.Detail))), ct);
                _packUpdates.Discard(plan);
            }
            else if(request.Kind == "pack-restore")
            {
                await _packUpdates.RestoreAsync(request.GameRoot, request.InstanceId!, request.Arguments["recovery"], ct);
            }
            else if(request.Kind is "mod-batch" or "clone" or "trial-update")
            {
                await ExecuteWorkbenchTaskAsync(request,uiProgress,ct);
            }
            else if(request.Kind=="update")
            {
                var id=request.InstanceId??throw new InvalidOperationException("更新任务缺少目标实例。");
                var args=request.Arguments;
                await new InstanceSnapshots(AppPaths.DataDirectory,request.GameRoot,id).CaptureAsync("更新模组前："+request.Title,ct:ct);
                var candidate=new ModUpdateCandidate(args["project"],args["file"],args["current"],args["latest"],true,null,0,args["source"]){ProjectId=args["project"],VersionId=args["release"],CurrentSha1=args["hash"]};
                await _modUpdateInstaller.UpdateAsync(request.GameRoot,id,candidate,new Progress<ModInstallProgress>(p=>uiProgress.Report(new(p.Percent,p.Stage+" · "+p.Detail))),ct);
            }
            else if(request.Kind=="setup")
            {
                await new FirstRunInstaller(_installer,_versionMeta,_javaProvisioner).InstallAsync(new(request.Arguments["game"],int.Parse(request.Arguments["memory"]),request.Arguments.TryGetValue("automaticMemory",out var auto)&&bool.TryParse(auto,out var enabled)&&enabled),request.GameRoot,AppPaths.DataDirectory,new Progress<FirstRunProgress>(p=>uiProgress.Report(new(p.Percent,p.Stage+" · "+p.Detail))),ct);
            }
            else if(request.Kind=="import")
            {
                await using var source=_modpackFactory.Open(request.Arguments["path"]);
                await _modpackInstaller.ImportAsync(source,request.GameRoot,new Progress<ModpackImportProgress>(p=>uiProgress.Report(new(p.Percent,p.Stage+" · "+p.Detail))),ct);
            }
            else await Download.ExecutePersistentInstallAsync(request,uiProgress,ct);
            DurableExecution.Current?.MarkCommitted();
            await PlatformUi.RunOnUiAsync(()=>
            {
                StatusText=Download.Status="任务已完成："+request.Title;
                if(GameRoot!=request.GameRoot)return;
                RefreshInstances();
                if(request.Kind is "pack-update" or "pack-restore") RefreshPackRecovery();
                if(request.Kind is "clone" or "trial-update")
                {
                    var clone=System.Text.Json.JsonSerializer.Deserialize<Launcher.Application.Instances.InstanceCloneRequest>(request.Arguments["clone"]);
                    SelectedInstance=Instances.FirstOrDefault(i=>i.InstanceId==clone?.DestinationId)??SelectedInstance;
                    IsDetailOpen=true;DetailTab=request.Kind=="trial-update"?1:0;
                }
            });
        }
        finally{await PlatformUi.RunOnUiAsync(()=>{IsBusy=false;Download.IsBusy=false;ProgressPercent=0;Download.ProgressPercent=0;if(request.Kind is "clone" or "trial-update"&&GameRoot==request.GameRoot)RefreshInstances();});}
    }
}
