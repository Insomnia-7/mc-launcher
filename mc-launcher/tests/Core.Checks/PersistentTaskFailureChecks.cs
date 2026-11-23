using Launcher.Application.Experience;
using Launcher.Application.Operations;

internal static class PersistentTaskFailureChecks
{
    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fangyu-fy02-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        var taskDirectory = Path.Combine(data, "task-center");
        var game = Path.Combine(root, "game");
        Directory.CreateDirectory(data);
        try
        {
            var tasks = new PersistentTasks(data);
            var changed = 0;
            var executed = new List<string>();
            tasks.Changed += () => changed++;
            tasks.Execute = (request, _, _) => { executed.Add(request.Title); return Task.CompletedTask; };
            DurableTaskRecord Add(string title) => tasks.Add(new("fixture", title, game, null, []));
            DurableTaskRecord Record(string id) => tasks.List().Single(task => task.Id == id);
            DurableTaskState OnDisk(string id) => new PersistentTasks(data).List().Single(task => task.Id == id).State;
            string RecordPath(string id) => Path.Combine(taskDirectory, id + ".json");

            File.WriteAllText(taskDirectory, "fixture blocks creation of the task directory");
            var addFailed = false;
            try { Add("ghost"); }
            catch (IOException) { addFailed = true; }
            check("Add 持久化失败没有幽灵记录和通知", addFailed && tasks.List().Count == 0 && changed == 0, null);
            File.Delete(taskDirectory);

            var first = Add("first");
            var next = Add("next");
            check("Ready 状态在内存和磁盘一致", Record(first.Id).State == DurableTaskState.Ready &&
                OnDisk(first.Id) == DurableTaskState.Ready && OnDisk(next.Id) == DurableTaskState.Ready, null);

            // Move the test directory aside without touching the records, then obstruct the same path.
            var previousRecords = taskDirectory + ".original";
            var original = File.ReadAllBytes(RecordPath(first.Id));
            Directory.Move(taskDirectory, previousRecords);
            File.WriteAllText(taskDirectory, "fixture blocks the Running write");
            var startFailed = false;
            var beforeStart = changed;
            try { await tasks.RunAsync(first.Id); }
            catch (IOException) { startFailed = true; }
            check("首次保存 Running 失败时执行器未调用且活动槽释放", startFailed &&
                tasks.ActiveId is null && executed.Count == 0 && changed == beforeStart, null);
            check("首次保存失败保留原 Ready 和磁盘字节", Record(first.Id).State == DurableTaskState.Ready &&
                File.ReadAllBytes(Path.Combine(previousRecords, first.Id + ".json")).SequenceEqual(original), null);
            await tasks.PauseAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            check("首次保存失败后关闭等待正常结束", tasks.ActiveId is null, null);
            File.Delete(taskDirectory);
            Directory.Move(previousRecords, taskDirectory);

            tasks.AutoContinue = true;
            await tasks.RunAsync(first.Id).WaitAsync(TimeSpan.FromSeconds(3));
            await tasks.PauseAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            check("恢复磁盘后原任务可重试并按队列完成下一项", executed.SequenceEqual(["first", "next"]) &&
                new[] { first.Id, next.Id }.All(id => Record(id).State == DurableTaskState.Completed &&
                    OnDisk(id) == DurableTaskState.Completed) && tasks.ActiveId is null, null);
            tasks.AutoContinue = false;

            var canceled = Add("cancel");
            tasks.Execute = (_, _, ct) => Task.Delay(Timeout.Infinite, ct);
            var running = tasks.RunAsync(canceled.Id);
            check("运行中的任务已记录 Running 且占用活动槽", tasks.ActiveId == canceled.Id &&
                Record(canceled.Id).State == DurableTaskState.Running &&
                ExperienceFiles.Read<DurableTaskRecord>(RecordPath(canceled.Id))?.State == DurableTaskState.Running, null);
            tasks.Cancel(canceled.Id);
            await running.WaitAsync(TimeSpan.FromSeconds(3));
            await tasks.PauseAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            check("执行中取消后完成信号释放并保存 Canceled", tasks.ActiveId is null &&
                Record(canceled.Id).State == DurableTaskState.Canceled && OnDisk(canceled.Id) == DurableTaskState.Canceled, null);

            var failed = Add("exception");
            tasks.Execute = (_, _, _) => throw new InvalidOperationException("fixture execution exception");
            await tasks.RunAsync(failed.Id).WaitAsync(TimeSpan.FromSeconds(3));
            await tasks.PauseAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            check("执行异常保存 Failed、可重试并释放活动槽和完成信号", tasks.ActiveId is null &&
                Record(failed.Id) is { CanResume: true, State: DurableTaskState.Failed } &&
                Record(failed.Id).Detail.Contains("fixture execution exception") &&
                OnDisk(failed.Id) == DurableTaskState.Failed, null);

            var interrupted = Add("shutdown-write-failure");
            var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tasks.Execute = async (_, _, ct) =>
            {
                await exit.Task;
                ct.ThrowIfCancellationRequested();
            };
            running = tasks.RunAsync(interrupted.Id);
            Directory.Move(taskDirectory, previousRecords);
            File.WriteAllText(taskDirectory, "fixture blocks saving the terminal state");
            var closing = tasks.PauseAndWaitAsync();
            check("活动任务退出之前关闭流程继续等待", !closing.IsCompleted, null);
            exit.TrySetResult();
            var endFailed = false;
            try { await running.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (IOException) { endFailed = true; }
            await closing.WaitAsync(TimeSpan.FromSeconds(3));
            check("终态保存失败仍释放正在等待的关闭，并保留可恢复状态", endFailed &&
                tasks.ActiveId is null && Record(interrupted.Id) is { State: DurableTaskState.Paused, CanResume: true }, null);
            File.Delete(taskDirectory);
            Directory.Move(previousRecords, taskDirectory);
            check("终态未写入时重启按既有规则恢复为暂停", OnDisk(interrupted.Id) == DurableTaskState.Paused, null);
            tasks.Execute = (_, _, _) => Task.CompletedTask;
            await tasks.RunAsync(interrupted.Id).WaitAsync(TimeSpan.FromSeconds(3));
            check("恢复写入后可完成中断任务", Record(interrupted.Id).State == DurableTaskState.Completed &&
                OnDisk(interrupted.Id) == DurableTaskState.Completed && tasks.ActiveId is null, null);

            var committed = Add("committed-write-failure");
            tasks.Execute = (_, _, _) =>
            {
                DurableExecution.Current!.MarkCommitted();
                Directory.Move(taskDirectory, previousRecords);
                File.WriteAllText(taskDirectory, "fixture blocks saving Completed");
                return Task.CompletedTask;
            };
            var completeFailed = false;
            try { await tasks.RunAsync(committed.Id).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (IOException) { completeFailed = true; }
            await tasks.PauseAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            File.Delete(taskDirectory);
            Directory.Move(previousRecords, taskDirectory);
            check("任务已提交但完成状态未落盘时不允许同一会话直接重做", completeFailed &&
                tasks.ActiveId is null && Record(committed.Id) is { NeedsRecovery: true, CanResume: false }, null);
        }
        finally { ExperienceFiles.DeleteTree(root, Path.GetTempPath()); }
    }
}
