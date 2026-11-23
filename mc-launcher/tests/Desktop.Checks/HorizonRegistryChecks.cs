using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Launcher.App.ViewModels;
using Launcher.Application.Experience;
using Launcher.Infrastructure.Horizon;

internal sealed class HorizonRegistryChecks : HttpMessageHandler
{
    private readonly string _builds;
    private readonly string _instances;
    private readonly string _import;
    private readonly string _case;
    private readonly HorizonBuild _knownBuild;
    private readonly HorizonInstance _knownInstance;
    private readonly byte[]? _original;
    private readonly string _broken;
    private readonly byte[] _protectedBytes;
    private FileStream? _lock;
    private FileSecurity? _acl;
    private int _nightlyRequests;

    public HorizonRegistryChecks(string data, string scenario)
    {
        _case = scenario;
        var root = Path.Combine(data, "horizon");
        _builds = Path.Combine(root, "builds.json");
        _instances = Path.Combine(root, "instances.json");
        _import = HorizonFixture.CreateBuild(Path.Combine(data, "manual-build"));
        var known = HorizonFixture.CreateBuild(Path.Combine(data, "known-build"));
        _knownBuild = new(known, "fixture", "26.3", 25, new string('a', 64), new string('b', 64));
        _knownInstance = new("saved-fixture", "测试旧实例", _knownBuild);
        _broken = scenario == "builds" ? _builds : _instances;

        if (scenario != "missing")
        {
            // Distinct formatting makes any rewrite visible even if the records are equivalent.
            Directory.CreateDirectory(root);
            File.WriteAllText(_builds, JsonSerializer.Serialize(new[] { _knownBuild }) + "\n\n");
            File.WriteAllText(_instances, JsonSerializer.Serialize(new[] { _knownInstance }) + "\n\n");
            _original = File.ReadAllBytes(_broken);
            if (scenario is "builds" or "instances") File.WriteAllText(_broken, "[{ invalid JSON");
        }
        _protectedBytes = _original is null ? [] : File.ReadAllBytes(_broken);

        HorizonFixture.CreateBuild(Path.Combine(root, "builds", "nightly-2026-11-19-abcdef1"));
        if (scenario == "locked") _lock = new FileStream(_broken, FileMode.Open, FileAccess.Read, FileShare.None);
        if (scenario == "permission")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此检查需要 Windows 文件 ACL。");
            var file = new FileInfo(_broken);
            _acl = file.GetAccessControl(AccessControlSections.Access);
            using var identity = WindowsIdentity.GetCurrent();
            var deny = file.GetAccessControl(AccessControlSections.Access);
            deny.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ReadData, AccessControlType.Deny));
            file.SetAccessControl(deny);
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.AbsolutePath == "/repos/horizon-rust/horizon/releases/tags/nightly")
        {
            _nightlyRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name":"Nightly 2026-11-19 · abcdef1"}"""),
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public void Run(MainViewModel model, Action<int> pump, Action<string, bool> check)
    {
        void Complete(Task task)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!task.IsCompleted && clock.ElapsedMilliseconds < 20000) pump(20);
            if (!task.IsCompleted) throw new TimeoutException("Rust 清单操作未完成。");
            task.GetAwaiter().GetResult();
            pump(50);
        }

        if (_case == "missing")
        {
            check("首次启动没有清单且不提前写入", !File.Exists(_builds) && !File.Exists(_instances) &&
                model.HorizonBuilds.Count == 0 && model.HorizonInstances.Count == 0);
            Complete(model.ImportHorizonBuildAsync(_import));
            check("首次导入仅创建构建清单", model.HorizonBuilds.Count == 1 && File.Exists(_builds) && !File.Exists(_instances));
            var expected = File.ReadAllBytes(_builds);
            model.CreateHorizonInstanceCommand.Execute(null);
            check("首次创建实例仅写实例清单并保留构建字节", model.HorizonInstances.Count == 1 &&
                File.Exists(_instances) && File.ReadAllBytes(_builds).SequenceEqual(expected));
            return;
        }

        if (_case == "valid")
        {
            check("启动读取两份现有清单", model.HorizonBuilds.Single() == _knownBuild && model.HorizonInstances.Single() == _knownInstance);
            var builds = File.ReadAllBytes(_builds);
            var instances = File.ReadAllBytes(_instances);
            Complete(model.ScanRustInstancesCommand.ExecuteAsync(null));
            check("无变化扫描不重写任何清单", File.ReadAllBytes(_builds).SequenceEqual(builds) && File.ReadAllBytes(_instances).SequenceEqual(instances));
            Complete(model.ImportHorizonBuildAsync(_knownBuild.Directory));
            var updated = model.HorizonInstances.Single();
            var backup = Path.Combine(Path.GetDirectoryName(_instances)!, "instances", updated.Id, "fangyu-instance.json");
            check("更新已用构建时同步关联实例和恢复文件", updated.Build == model.HorizonBuilds.Single() &&
                updated.Build != _knownBuild && ExperienceFiles.Read<HorizonInstance>(backup) == updated);
            File.WriteAllText(_instances, "[");
            model.RustRenameText = "不应写入";
            model.RenameRustInstanceCommand.Execute(null);
            check("启动后清单被外部破坏也不会覆盖", File.ReadAllText(_instances) == "[" && model.HorizonInstances.Single() == updated);
            return;
        }

        var buildFailed = _case == "builds";
        check("启动报告读取失败并保留另一份清单", model.HorizonHint.Contains(Path.GetFileName(_broken)) &&
            (buildFailed ? model.HorizonBuilds.Count == 0 && model.HorizonInstances.Single() == _knownInstance :
                model.HorizonInstances.Count == 0 && model.HorizonBuilds.Single() == _knownBuild));

        if (_case == "permission")
        {
            try { File.ReadAllBytes(_broken); check("确实触发权限不足", false); }
            catch (UnauthorizedAccessException) { check("确实触发权限不足", true); }
        }
        if (_case == "locked")
        {
            try { File.ReadAllBytes(_broken); check("确实触发共享读取异常", false); }
            catch (IOException) { check("确实触发共享读取异常", true); }
        }

        var healthy = buildFailed ? _instances : _builds;
        var healthyBefore = File.ReadAllBytes(healthy);
        Complete(model.ImportHorizonBuildAsync(_import));
        if (_case is "builds" or "instances")
            check("导入后受保护清单逐字节一致", File.ReadAllBytes(_broken).SequenceEqual(_protectedBytes));
        Complete(model.InstallHorizonCommand.ExecuteAsync(null));
        if (buildFailed)
        {
            check("构建清单不可读时阻止导入和安装", model.HorizonBuilds.Count == 0 && _nightlyRequests == 0 &&
                File.ReadAllBytes(healthy).SequenceEqual(healthyBefore));
        }
        else
        {
            check("实例清单不可读时仍可导入和安装独立构建", model.HorizonBuilds.Count == 3 && _nightlyRequests == 1);
            var savedBuilds = File.ReadAllBytes(_builds);
            Complete(model.ImportHorizonBuildAsync(_knownBuild.Directory));
            check("无法判断实例依赖时不替换已有构建", File.ReadAllBytes(_builds).SequenceEqual(savedBuilds));
            model.CreateHorizonInstanceCommand.Execute(null);
            check("实例清单恢复前禁止创建记录", model.HorizonInstances.Count == 0);
            Complete(model.ScanRustInstancesCommand.ExecuteAsync(null));
            check("扫描无法读取的实例清单时保留保护", model.HorizonInstances.Count == 0);
        }

        ReleaseReadFailure();
        check("安装和扫描后受保护清单逐字节一致", File.ReadAllBytes(_broken).SequenceEqual(_protectedBytes));
        if (_case is "builds" or "instances") File.WriteAllBytes(_broken, _original!);
        Complete(model.ScanRustInstancesCommand.ExecuteAsync(null));
        check("修复后由现有扫描入口重新加载原有清单", model.HorizonInstances.Contains(_knownInstance) && model.HorizonBuilds.Contains(_knownBuild));

        if (buildFailed)
        {
            Complete(model.ImportHorizonBuildAsync(_import));
            Complete(model.InstallHorizonCommand.ExecuteAsync(null));
            check("重新加载后导入、安装均成功且只更新构建", model.HorizonBuilds.Count == 3 && _nightlyRequests == 1 &&
                File.ReadAllBytes(_instances).SequenceEqual(healthyBefore));
        }
        else
        {
            var builds = File.ReadAllBytes(_builds);
            model.RustRenameText = "修复后保存";
            model.RenameRustInstanceCommand.Execute(null);
            check("重新加载后正常保存实例且保留构建字节", model.HorizonInstances.Single().Name == "修复后保存" &&
                ExperienceFiles.Read<HorizonInstance[]>(_instances)?.Single().Name == "修复后保存" &&
                File.ReadAllBytes(_builds).SequenceEqual(builds));
        }
    }

    private void ReleaseReadFailure()
    {
        _lock?.Dispose();
        _lock = null;
        if (OperatingSystem.IsWindows() && _acl is {} original)
        {
            var file = new FileInfo(_broken);
            var current = file.GetAccessControl(AccessControlSections.Access);
            current.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            file.SetAccessControl(current);
            _acl = null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ReleaseReadFailure();
        base.Dispose(disposing);
    }
}
