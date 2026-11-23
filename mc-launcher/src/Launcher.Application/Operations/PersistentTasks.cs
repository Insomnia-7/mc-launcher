using System.Collections.Concurrent;
using Launcher.Application.Diagnostics;
using Launcher.Application.Experience;
using Launcher.Application.Install;

namespace Launcher.Application.Operations;

public enum DurableTaskState { Ready, Running, Paused, Completed, Failed, Canceled }
public sealed record DurableTaskRequest(string Kind,string Title,string GameRoot,string? InstanceId,Dictionary<string,string> Arguments);
public sealed record DurableTaskRecord(string Id,DurableTaskRequest Request,DurableTaskState State,double Percent,string Detail,DateTimeOffset CreatedAt,IReadOnlyList<string> Partials)
{
    public long QueueOrder {get;init;}
    public bool NeedsRecovery {get;init;}
    public string Title=>Request.Title;
    public string StateText=>NeedsRecovery?"恢复文件已保留":State switch {DurableTaskState.Ready=>"待开始",DurableTaskState.Running=>"进行中",DurableTaskState.Paused=>"已暂停，可恢复",DurableTaskState.Completed=>"已完成",DurableTaskState.Failed=>"失败，可重试",_=>"已取消"};
    public bool CanResume=>!NeedsRecovery&&State is DurableTaskState.Ready or DurableTaskState.Paused or DurableTaskState.Failed;
    public bool CanPause=>State==DurableTaskState.Running;
    public bool CanCancel=>!NeedsRecovery&&State != DurableTaskState.Completed && (State != DurableTaskState.Canceled || Partials.Count > 0);
    public bool IsHistory => !NeedsRecovery&&(State == DurableTaskState.Completed || State == DurableTaskState.Canceled && Partials.Count == 0);
}
public sealed record TaskProgress(double Percent,string Detail);

/// <summary>Flows through asynchronous installers, including parallel downloads. No account tokens are persisted.</summary>
public sealed class DurableExecution
{
    private static readonly AsyncLocal<DurableExecution?> Context=new();
    public static DurableExecution? Current {get=>Context.Value;internal set=>Context.Value=value;}
    public string Directory {get;}
    public bool Pausing {get;internal set;}
    public bool Committed {get;private set;}
    public bool RecoveryRequired {get;private set;}
    public void PreserveRecovery() => RecoveryRequired=true;
    public void MarkCommitted() => Committed=true;
    public ConcurrentDictionary<string,byte> Partials {get;}=new(StringComparer.OrdinalIgnoreCase);
    internal DurableExecution(string directory)=>Directory=directory;
    public static void TrackPartial(string path)=>Current?.Partials.TryAdd(Path.GetFullPath(path),0);
}

public sealed class PersistentTasks
{
    private readonly string _root;
    public static string WorkspacePath(DurableTaskRecord task) => ExperienceFiles.Child(Path.Combine(task.Request.GameRoot,".cache","tasks"),task.Id);
    private string LegacyWorkspace(string id) => ExperienceFiles.Child(_root,id);
    private string WorkspaceOwner(DurableTaskRecord task) => Path.Combine(task.Request.GameRoot,".cache","tasks");
    private readonly object _sync=new();
    private readonly List<DurableTaskRecord> _tasks=[];
    private CancellationTokenSource? _running;
    private DurableExecution? _execution;
    private string? _active;
    private TaskCompletionSource? _completion;
    private int _queueEpoch;
    public Func<DurableTaskRequest,IProgress<TaskProgress>,CancellationToken,Task>? Execute {get;set;}
    public Action<DurableTaskRequest>? CleanupRequest {get;set;}
    public bool AutoContinue {get;set;}
    public event Action? Changed;
    public string? ActiveId {get{lock(_sync)return _active;}}
    public IReadOnlyList<DurableTaskRecord> List() {lock(_sync)return _tasks.OrderByDescending(t=>t.CreatedAt).ToArray();}
    public bool RemoveHistory(string id)
    {
        lock (_sync)
        {
            var record = _tasks.FirstOrDefault(t => t.Id == id);
            if (record is null || !record.IsHistory || _active == id) return false;
            var file = ExperienceFiles.Child(_root, id + ".json");
            ExperienceFiles.RejectLinks(file); File.Delete(file); _tasks.Remove(record);
        }
        Changed?.Invoke(); return true;
    }
    public int ClearHistory()
    {
        var count = 0;
        foreach (var task in List().Where(t => t.IsHistory)) if (RemoveHistory(task.Id)) count++;
        return count;
    }
    public bool ConflictsWithCleanup(string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var target = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return List().Any(t => t.CanPause || t.CanResume &&
            (target.StartsWith(Path.GetFullPath(t.Request.GameRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison) ||
             t.Partials.Any(p => ReferencesPath(p, target, comparison))));
    }
    private static bool ReferencesPath(string path, string target, StringComparison comparison)
    { try { return Path.GetFullPath(path).StartsWith(target, comparison); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return false; } }
    public PersistentTasks(string dataDirectory)
    {
        _root=Path.Combine(dataDirectory,"task-center");
        if(!System.IO.Directory.Exists(_root))return;
        foreach(var file in System.IO.Directory.EnumerateFiles(_root,"*.json"))
        {
            var record=ExperienceFiles.Read<DurableTaskRecord>(file);
            if(record is null||!Guid.TryParseExact(record.Id,"N",out _))continue;
            if(record.State==DurableTaskState.Running)record=record with{State=DurableTaskState.Paused,Detail="上次运行中断，点击恢复继续校验和安装。"};
            _tasks.Add(record);
        }
    }
    public DurableTaskRecord Add(DurableTaskRequest request)
    {
        var item=new DurableTaskRecord(Guid.NewGuid().ToString("N"),request with{GameRoot=Path.GetFullPath(request.GameRoot),Arguments=new(request.Arguments)},DurableTaskState.Ready,0,"等待开始",DateTimeOffset.UtcNow,[]){QueueOrder=DateTimeOffset.UtcNow.UtcTicks};
        lock (_sync)
        {
            Save(item);
            _tasks.Add(item);
        }
        Changed?.Invoke();
        return item;
    }
    private void Save(DurableTaskRecord record)=>ExperienceFiles.Write(ExperienceFiles.Child(_root,record.Id+".json"),record);
    private void Update(string id,Func<DurableTaskRecord,DurableTaskRecord> update)
    {
        lock (_sync)
        {
            var index = _tasks.FindIndex(task => task.Id == id);
            if (index < 0) return;
            var previous = _tasks[index];
            var updated = update(previous);
            if (ReferenceEquals(updated, previous)) return;
            Save(updated);
            _tasks[index] = updated;
        }
        Changed?.Invoke();
    }
    public async Task RunAsync(string id,CancellationToken ct=default)
    {
        int epoch; lock(_sync) epoch=_queueEpoch;
        while(true)
        {
            await RunOneAsync(id,ct).ConfigureAwait(false);
            lock(_sync)
            {
                if(epoch!=_queueEpoch||!AutoContinue||ct.IsCancellationRequested||_tasks.FirstOrDefault(t=>t.Id==id)?.State!=DurableTaskState.Completed||_active is not null)return;
                var next=_tasks.Where(t=>t.State==DurableTaskState.Ready).OrderBy(t=>t.QueueOrder==0?t.CreatedAt.UtcTicks:t.QueueOrder).FirstOrDefault();
                if(next is null)return;
                id=next.Id;
            }
        }
    }
    public void MoveReady(string id,int direction)
    {
        lock(_sync)
        {
            var ready=_tasks.Where(t=>t.State==DurableTaskState.Ready).OrderBy(t=>t.QueueOrder==0?t.CreatedAt.UtcTicks:t.QueueOrder).ToArray();
            var index=Array.FindIndex(ready,t=>t.Id==id);var other=index+Math.Sign(direction);
            if(index<0||other<0||other>=ready.Length)return;
            var a=ready[index];var b=ready[other];
            Update(a.Id,t=>t with{QueueOrder=b.QueueOrder==0?b.CreatedAt.UtcTicks:b.QueueOrder});
            Update(b.Id,t=>t with{QueueOrder=a.QueueOrder==0?a.CreatedAt.UtcTicks:a.QueueOrder});
        }
    }
    private async Task RunOneAsync(string id,CancellationToken ct)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        TaskCompletionSource completion;
        DurableTaskRecord item;
        DurableExecution execution;
        lock (_sync)
        {
            if (_active is not null) throw new InvalidOperationException("请先暂停或完成当前任务。");
            var index = _tasks.FindIndex(task => task.Id == id);
            if (index < 0 || !_tasks[index].CanResume) throw new InvalidOperationException("该任务无需恢复。");
            item = _tasks[index];
            // Continue existing archives in their old location; new bulk tasks live on the game disk.
            var legacy = LegacyWorkspace(id);
            execution = new(Directory.Exists(legacy) ? legacy : WorkspacePath(item));
            foreach (var path in item.Partials) execution.Partials.TryAdd(path, 0);

            // Publish the active slot only after the Running record is durable.
            var running = item with { State = DurableTaskState.Running, Detail = "正在校验已完成文件…" };
            Save(running);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _tasks[index] = running;
            _active = id;
            _running = cancellation;
            _execution = execution;
            _completion = completion;
        }

        var previous = DurableExecution.Current;
        var last = DateTimeOffset.MinValue;
        var completing = false;
        try
        {
            DurableExecution.Current = execution;
            Changed?.Invoke();
            var handler=Execute??throw new InvalidOperationException("任务处理器尚未就绪。");
            await handler(item.Request,new DirectProgress<TaskProgress>(p=>
            {
                if(cancellation.IsCancellationRequested)return;
                var now=DateTimeOffset.UtcNow;if(now-last<TimeSpan.FromMilliseconds(250)&&p.Percent<100)return;
                last=now;Update(id,t=>ReferenceEquals(_execution,execution)&&t.State==DurableTaskState.Running?t with{Percent=Math.Clamp(p.Percent,0,100),Detail=p.Detail,Partials=execution.Partials.Keys.ToArray()}:t);
            }),cancellation.Token).ConfigureAwait(false);
            if(!execution.Committed)cancellation.Token.ThrowIfCancellationRequested();
            var leftover=CleanWorkspaces(item);
            completing = true;
            Update(id,t=>t with{State=DurableTaskState.Completed,Percent=100,Detail=(item.Request.Kind switch { "world-backup" => "世界备份已完成", "world-restore" or "pack-restore" => "恢复已完成", "repair" => "文件修复已完成", "clone" => "游戏副本已创建", "update" or "pack-update" or "mod-batch" => "更新已完成", _ => "安装完成" })+(leftover.Count>0?"；部分临时文件被占用，可在存储管理重试清理。":""),Partials=leftover});
        }
        catch(OperationCanceledException) when (!completing)
        {
            Update(id,t=>t with{State=execution.Pausing?DurableTaskState.Paused:DurableTaskState.Canceled,Detail=execution.Pausing?"断点与安装清单已保存；可恢复。":"任务已取消，正在清理未完成文件。",Partials=execution.Partials.Keys.ToArray(),NeedsRecovery=execution.RecoveryRequired});
            if(!execution.Pausing)Cleanup(id);
        }
        catch(Exception ex) when (!completing)
        {Update(id,t=>t with{State=DurableTaskState.Failed,Detail=ErrorText.Describe(ex)+(execution.RecoveryRequired?"；原文件恢复未完成，恢复资料已保留，请先检查下载暂存目录。":""),Partials=execution.Partials.Keys.ToArray(),NeedsRecovery=execution.RecoveryRequired});}
        finally
        {
            DurableExecution.Current=previous;
            lock (_sync)
            {
                _active = null;
                _execution = null;
                _running = null;
                _completion = null;
                completion.TrySetResult();

                var index = _tasks.FindIndex(task => task.Id == id);
                if (index >= 0 && _tasks[index].State == DurableTaskState.Running)
                {
                    // Preserve the recovery view of the last durable Running record.
                    var needsRecovery = execution.RecoveryRequired || execution.Committed;
                    _tasks[index] = _tasks[index] with
                    {
                        State = DurableTaskState.Paused,
                        Detail = needsRecovery ? "任务状态未能写入磁盘，请先检查已提交的操作或恢复目录。" :
                            "任务状态未能写入磁盘。恢复写入后可继续处理。",
                        Partials = execution.Partials.Keys.ToArray(),
                        NeedsRecovery = needsRecovery,
                    };
                }
            }
            Changed?.Invoke();
        }
    }
    public void Pause(string id)
    {
        lock(_sync)if(_active==id&&_execution is {Committed:false}){_execution.Pausing=true;_running?.Cancel();}
    }
    public void Cancel(string id)
    {
        if(List().Single(t=>t.Id==id).NeedsRecovery)return;
        lock(_sync)if(_active==id){if(_execution?.Committed==true)return;if(_execution is not null)_execution.Pausing=false;_running?.Cancel();return;}
        Update(id,t=>t with{State=DurableTaskState.Canceled});Cleanup(id);
    }
    private void Cleanup(string id)
    {
        var record=List().Single(t=>t.Id==id);var failures=new List<string>();
        if(record.NeedsRecovery){Update(id,t=>t with{Detail="原文件恢复未完成，已保留下载暂存中的恢复资料，请先检查。"});return;}
        try { CleanupRequest?.Invoke(record.Request); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException) { failures.Add(ex.Message); }
        var allowedRoots=new[]{record.Request.GameRoot,LegacyWorkspace(id),Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_root))!,"java",".cache")};
        foreach(var path in record.Partials)
        {
            try
            {
                var full=LongPath.Canonical(path);
                var owner=allowedRoots.FirstOrDefault(root=>full.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal));
                if(!full.EndsWith(".part",StringComparison.OrdinalIgnoreCase)||owner is null||!LongPath.FileExists(full))continue;
                ExperienceFiles.Child(owner,Path.GetRelativePath(owner,full));
                ExperienceFiles.RejectLinks(full);LongPath.DeleteFile(full);
            }
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException){failures.Add(path);}
        }
        failures.AddRange(CleanWorkspaces(record));
        Update(id,t=>t with{Detail=failures.Count==0?"已取消，未完成文件已清理；完整共享资源保留。":"部分文件无法清理，请检查："+string.Join("；",failures),Partials=failures});
    }
    private List<string> CleanWorkspaces(DurableTaskRecord task)
    {
        var failures=new List<string>();
        foreach(var (path,owner) in new[]{(WorkspacePath(task),WorkspaceOwner(task)),(LegacyWorkspace(task.Id),_root)})
            try{ExperienceFiles.DeleteTree(path,owner);}
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){failures.Add(path);}
        return failures;
    }
    public void PauseActiveForShutdown() {lock(_sync)_queueEpoch++;if(ActiveId is {} id)Pause(id);}
    public async Task PauseAndWaitAsync()
    {
        Task? completion;
        lock(_sync){_queueEpoch++;if(_execution is not null)_execution.Pausing=true;_running?.Cancel();completion=_completion?.Task;}
        if(completion is not null)await completion.ConfigureAwait(false);
    }
    private sealed class DirectProgress<T>(Action<T> report):IProgress<T>{public void Report(T value)=>report(value);}
}
