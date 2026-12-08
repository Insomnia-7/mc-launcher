// 从 tests/App.Checks 迁来的 ViewModel 层行为断言。
//
// 为什么要迁：App.Checks 原本寄生在 WPF 宿主里（System.Windows.Application + MainWindow），
// 但它真正保护的是 MainViewModel 的故障行为——登录失败、续期失败、写盘回滚、坏游戏目录拒绝、
// 代理配置损坏。这些行为与 WPF 无关，删掉 WPF 端不能连带删掉这层回归网。
//
// 迁移原则：断言文本与顺序逐条保留，只把宿主从 WPF 换成 Avalonia.Headless；
// 纯 WPF 渲染/标题栏断言（Chrome.cs、Appearance.cs 的 WPF 部分）不迁，Avalonia 端各有对应套件。
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Launcher.App;
using Launcher.App.ViewModels;
using Launcher.Application.Abstractions;
using Launcher.Application.Auth;
using Launcher.Application.Install;
using Launcher.Application.Java;
using Launcher.Application.Mods;
using Launcher.Application.Settings;
using Launcher.Domain.Content;
using Launcher.Domain.Java;
using Launcher.Domain.Versions;
using Launcher.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

internal static class LegacyViewModelChecks
{
    private static LegacyState State = new();
    private static int _passed;
    private static MainViewModel? _vm;

    internal static int Run(string root)
    {
        var data = Path.Combine(root, "legacy-vm");
        var game = Path.Combine(data, "game");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(game);
        Environment.SetEnvironmentVariable("FANGYU_ALLOW_MULTI_INSTANCE", "1");
        Environment.SetEnvironmentVariable("MCLAUNCHER_HOME", data);
        Environment.SetEnvironmentVariable("MCLAUNCHER_GAME_ROOT", game);

        AppBuilder.Configure<Launcher.Desktop.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        AppPaths.EnsureCreated();
        try
        {
            Accounts();
            GameRoot(root);
            Network();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[FAIL] 旧 VM 断言迁移套件失败：" + ex);
            return 1;
        }
        Console.WriteLine($"[ok] {_passed} 项旧 VM 行为检查通过（原 App.Checks 迁入）");
        return 0;
    }

    // ── 账号：登录 / 续期 / 写盘回滚 / 移除 ─────────────────────────────
    private static void Accounts()
    {
        var alpha = FixtureAccount('1', "Alpha");
        var beta = FixtureAccount('2', "Beta");
        Directory.CreateDirectory(AppPaths.DataDirectory);
        foreach (var file in Directory.EnumerateFiles(AppPaths.DataDirectory, "account*.json")) File.Delete(file);

        var library = AccountLibrary.Load(AppPaths.DataDirectory, new LegacyProtector());
        library.AddOrUpdate(alpha); library.AddOrUpdate(beta); library.SetOfflineName("Offline_01");
        library.Save(AppPaths.DataDirectory, new LegacyProtector());

        var calls = State.AuthRequests;
        var vm = NewVm();
        Check("已保存账号构造不发登录或续期请求", State.AuthRequests == calls && vm.Account?.Name == "Beta");
        Check("账号列表包含所有正版与离线身份", vm.AccountChoices.Count == 3 && vm.AccountChoices.Count(c => c.IsCurrent) == 1);
        Check("展示模型不包含令牌字段", typeof(AccountChoice).GetProperties().All(p => !p.Name.Contains("Token")) && !vm.AccountChoices[1].ToString()!.Contains(alpha.AccessToken));
        vm.OpenAccountsCommand.Execute(null);
        Check("账号管理可从主界面打开", vm.IsAccountsOpen);
        vm.SelectedAccountChoice = vm.AccountChoices.Single(c => c.Uuid == alpha.Uuid); vm.UseAccountCommand.Execute(null);
        Check("账号切换无需重新登录并持久保存", vm.Account?.Uuid == alpha.Uuid && SavedAccounts().Selected?.Uuid == alpha.Uuid && State.AuthRequests == calls);
        var reload = NewVm();
        Check("重新构造恢复上次选择", reload.Account?.Uuid == alpha.Uuid && reload.AccountChoices.Count == 3);

        vm.OfflineName = "Offline_02";
        Check("编辑离线名称不改变正版身份", vm.Account?.Uuid == alpha.Uuid && SavedAccounts().OfflineIdentity.Name == "Offline_02");
        vm.SelectedAccountChoice = vm.AccountChoices.Single(c => c.Uuid is null); vm.UseAccountCommand.Execute(null);
        Check("主动切换离线身份", vm.Account is null && SavedAccounts().Selected is null && vm.AccountText.Contains("Offline_02"));

        State.FailAccountSave = true;
        vm.SelectedAccountChoice = vm.AccountChoices.Single(c => c.Uuid == beta.Uuid); vm.UseAccountCommand.Execute(null);
        Check("切换保存失败保留内存与磁盘原身份", vm.Account is null && SavedAccounts().Selected is null && vm.AccountHint.Contains("保持不变"));
        State.FailAccountSave = false; vm.UseAccountCommand.Execute(null);
        Check("切换保存失败后可直接重试", vm.Account?.Uuid == beta.Uuid && SavedAccounts().Selected?.Uuid == beta.Uuid);

        State.FailLogin = true;
        try { Pump(vm.LoginCommand.ExecuteAsync(null)); } catch { /* 断言看状态，不看异常 */ }
        State.FailLogin = false;
        Check("添加账号失败保留已有账号", vm.Account?.Uuid == beta.Uuid && vm.AccountChoices.Count == 3 && !vm.IsLoggingIn && vm.LoginCommand.CanExecute(null));

        State.DelayLogin = true;
        var login = vm.LoginCommand.ExecuteAsync(null);
        PumpUntil(() => vm.IsLoggingIn);
        Check("登录期间禁止切换移除与启动", vm.IsLoggingIn && !vm.CanManageAccounts && !vm.UseAccountCommand.CanExecute(null) && !vm.RemoveAccountCommand.CanExecute(null) && !vm.LaunchCommand.CanExecute(null));
        vm.LoginCancelCommand.Execute(null); Pump(login); State.DelayLogin = false;
        Check("取消添加账号恢复操作且不移除已有账号", !vm.IsLoggingIn && vm.CanManageAccounts && vm.Account?.Uuid == beta.Uuid && SavedAccounts().Accounts.Count == 2);

        var gamma = FixtureAccount('3', "Gamma");
        Check("登录成功新增账号并自动选中", InvokeAccount<bool>(vm, "SaveSignedInAccount", gamma) && vm.Account?.Uuid == gamma.Uuid && vm.AccountChoices.Count == 4);
        gamma = gamma with { Name = "Gamma_New", RefreshToken = "fixture-replacement-refresh" };
        Check("重复登录更新同 UUID 而不重复新增", InvokeAccount<bool>(vm, "SaveSignedInAccount", gamma) && vm.AccountChoices.Count == 4 && SavedAccounts().Selected?.Name == "Gamma_New");

        State.FailAccountSave = true;
        Check("新增账号保存失败不丢失原账号", !InvokeAccount<bool>(vm, "SaveSignedInAccount", FixtureAccount('4', "Delta")) && vm.Account?.Uuid == gamma.Uuid && SavedAccounts().Accounts.Count == 3);
        State.FailAccountSave = false;

        vm.SelectedAccountChoice = vm.AccountChoices.Single(c => c.Uuid == alpha.Uuid); vm.RemoveAccountCommand.Execute(null);
        Check("移除账号需确认且尚未写盘", vm.IsConfirmOpen && SavedAccounts().Accounts.Count == 3);
        vm.ConfirmCancelCommand.Execute(null);
        Check("取消移除保留账号和当前选择", SavedAccounts().Accounts.Count == 3 && vm.Account?.Uuid == gamma.Uuid);

        vm.RemoveAccountCommand.Execute(null); vm.ConfirmOkCommand.Execute(null);
        Check("移除非当前账号保留当前身份和其他账号", vm.Account?.Uuid == gamma.Uuid && SavedAccounts().Accounts.Count == 2 && SavedAccounts().Accounts.All(a => a.Uuid != alpha.Uuid));
        Check("移除账号同时清理旧版登录文件", !File.Exists(AccountStore.PathFor(AppPaths.DataDirectory)));

        vm.SelectedAccountChoice = vm.AccountChoices.Single(c => c.Uuid == gamma.Uuid); vm.RemoveAccountCommand.Execute(null);
        State.FailAccountSave = true; vm.ConfirmOkCommand.Execute(null); State.FailAccountSave = false;
        Check("移除保存失败保留原账号", vm.Account?.Uuid == gamma.Uuid && SavedAccounts().Accounts.Count == 2);
        vm.RemoveAccountCommand.Execute(null); vm.ConfirmOkCommand.Execute(null);
        Check("移除当前账号回到离线而不改选其他正版", vm.Account is null && SavedAccounts().Selected is null && SavedAccounts().Accounts.Single().Uuid == beta.Uuid && SavedAccounts().OfflineIdentity.Name == "Offline_02");
        Check("离线身份不能从列表移除", vm.SelectedAccountChoice?.Uuid is null && !vm.RemoveAccountCommand.CanExecute(null));

        beta = FixtureAccount('2', "Beta", expired: true); InvokeAccount<bool>(vm, "SaveSignedInAccount", beta);
        var refresh = InvokeAccount<Task<MicrosoftAccount?>>(vm, "EnsureFreshAccountAsync", CancellationToken.None); Pump(refresh);
        Check("仅续期当前账号并保存旋转后的令牌", refresh.Result?.Uuid == beta.Uuid && State.RefreshedUuid == beta.Uuid && SavedAccounts().Selected?.RefreshToken == "fixture-rotated-refresh");

        InvokeAccount<bool>(vm, "SaveSignedInAccount", beta); State.FailRefresh = true;
        var failed = false;
        try { Pump(InvokeAccount<Task<MicrosoftAccount?>>(vm, "EnsureFreshAccountAsync", CancellationToken.None)); } catch (InvalidOperationException) { failed = true; }
        State.FailRefresh = false;
        Check("续期失败不静默切换离线身份", failed && vm.Account?.Uuid == beta.Uuid && SavedAccounts().Selected?.Uuid == beta.Uuid);

        State.CancelRefresh = true; var canceled = false;
        try { Pump(InvokeAccount<Task<MicrosoftAccount?>>(vm, "EnsureFreshAccountAsync", CancellationToken.None)); } catch (OperationCanceledException) { canceled = true; }
        State.CancelRefresh = false;
        Check("续期取消向上传播并保留当前身份", canceled && vm.Account?.Uuid == beta.Uuid);

        State.WrongRefreshIdentity = true; var mismatch = false;
        try { Pump(InvokeAccount<Task<MicrosoftAccount?>>(vm, "EnsureFreshAccountAsync", CancellationToken.None)); } catch (InvalidOperationException) { mismatch = true; }
        State.WrongRefreshIdentity = false;
        Check("异常续期身份不覆盖当前账号", mismatch && SavedAccounts().Selected?.Uuid == beta.Uuid);

        vm.IsBusy = true; vm.SelectedAccountChoice = vm.AccountChoices[0]; vm.UseAccountCommand.Execute(null);
        Check("启动或安装期间账号操作被阻止", !vm.CanManageAccounts && !vm.LoginCommand.CanExecute(null) && vm.Account?.Uuid == beta.Uuid);
        vm.IsBusy = true;
        Check("安装时禁止账号切换", !vm.OpenAccountsCommand.CanExecute(null)); vm.IsBusy = false;
        vm.IsUpdating = true; Check("更新期间禁止账号切换", !vm.UseAccountCommand.CanExecute(null)); vm.IsUpdating = false;

        var many = SavedAccounts();
        for (var i = 0; i < 20; i++) many.AddOrUpdate(new MicrosoftAccount(i.ToString("x32"), "Fixture_" + i, "fixture-access", "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1)));
        many.Save(AppPaths.DataDirectory, new LegacyProtector());
        var wide = NewVm(); wide.OpenAccountsCommand.Execute(null);
        Check("多账号列表支持完整选择", wide.AccountChoices.Count == 22 && wide.SelectedAccountChoice?.IsCurrent == true && wide.AccountChoices[1].IsCurrent);
    }

    // ── 游戏目录：坏路径拒绝 / 环境变量保护 / 运行中失效 ────────────────
    private static void GameRoot(string root)
    {
        var vm = NewVm();
        var occupied = Path.Combine(root, "occupied.txt");
        File.WriteAllText(occupied, "x");
        Check("坏游戏目录被拒绝并给出原因",
            !vm.TryUseGameRoot(Path.Combine(occupied, "game"), out var error)
            && error!.Contains("建不出来") && vm.GameRootProblem.Length == 0);

        var altRoot = Path.Combine(root, "alt-game");
        Check("环境变量固定的游戏目录不被界面覆盖", !vm.TryUseGameRoot(altRoot, out _));
        Environment.SetEnvironmentVariable("MCLAUNCHER_GAME_ROOT", null);
        Check("可用游戏目录就地切换",
            vm.TryUseGameRoot(altRoot, out _)
            && !vm.HasGameRootProblem
            && vm.GameRoot.EndsWith("alt-game", StringComparison.OrdinalIgnoreCase)
            && vm.StatusText.Contains("游戏目录已切换"));

        Directory.Delete(altRoot, recursive: true);
        File.WriteAllText(altRoot, "x");
        Check("运行中目录失效会被重新发现",
            !vm.RefreshGameRootHealth() && vm.HasGameRootProblem
            && vm.GameRootProblem.Contains("暂不可用") && File.Exists(altRoot));
        File.Delete(altRoot);
        Check("换回可用目录后恢复",
            vm.TryUseGameRoot(Path.Combine(root, "alt-game-2"), out _) && !vm.HasGameRootProblem);
    }

    // ── 网络设置：代理保存 / 未知字段保留 / 损坏与占用 ──────────────────
    private static void Network()
    {
        var path = LauncherDataPaths.ResolveSettingsFile(AppPaths.DataDirectory);
        var old = File.Exists(path) ? File.ReadAllText(path) : null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{\"downloadSource\":\"bmclapi\",\"extra\":true}");
            var vm = NewVm();
            vm.IsInstanceSection = true;
            vm.OpenNetworkCommand.Execute(null);
            Check("网络设置默认自动且打开不发起网络请求", vm.IsNetworkOpen && vm.ProxyModeIndex == 0 && !vm.IsCustomProxy);

            var active = vm.ActiveNetworkText;
            vm.ProxyModeIndex = 2; vm.ProxyAddress = "invalid";
            var original = File.ReadAllText(path);
            vm.SaveNetworkCommand.Execute(null);
            Check("无效代理保持编辑界面且不覆盖配置", vm.IsNetworkOpen && vm.NetworkHint.Contains("请输入") && File.ReadAllText(path) == original);

            vm.ProxyAddress = "http://127.0.0.1:7890";
            vm.SaveNetworkCommand.Execute(null);
            Check("自定义代理保存并提示重启", vm.IsCustomProxy && vm.NetworkHint.Contains("重启") && ProxySettingsStore.Read(AppPaths.DataDirectory).Mode == ProxyMode.Custom);
            Check("保存代理不改变当前进程网络策略", vm.ActiveNetworkText == active);
            Check("代理界面保存保留其它配置", JsonNode.Parse(File.ReadAllText(path))!["extra"]!.GetValue<bool>());

            vm.ShowsNetworkFix = true;
            Pump(vm.ImportModpackFileAsync(Path.Combine(Path.GetTempPath(), "no-such-pack.mrpack")));
            Check("开始新操作时清掉上一次的网络提示", !vm.ShowsNetworkFix);

            vm.CloseNetworkCommand.Execute(null);
            vm.ProxyAddress = "discarded edit";
            vm.OpenNetworkCommand.Execute(null);
            Check("关闭不保存且重新打开恢复已保存代理", vm.ProxyAddress == "http://127.0.0.1:7890");

            vm.ProxyModeIndex = 1; vm.SaveNetworkCommand.Execute(null);
            Check("切换直连隐藏地址并写入模式", !vm.IsCustomProxy && ProxySettingsStore.Read(AppPaths.DataDirectory) == new ProxySettings(ProxyMode.Direct));

            File.WriteAllText(path, "{broken");
            vm.OpenNetworkCommand.Execute(null); vm.SaveNetworkCommand.Execute(null);
            Check("配置损坏显示失败并保留文件", vm.NetworkHint.Contains("保存失败") && File.ReadAllText(path) == "{broken");

            File.WriteAllText(path, "{}");
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                vm.SaveNetworkCommand.Execute(null);
                Check("文件被占用时不显示保存成功", vm.NetworkHint.Contains("保存失败"));
            }
            vm.SaveNetworkCommand.Execute(null);
            Check("解除占用后可以重新保存", vm.NetworkHint.Contains("已保存"));
            vm.CloseNetworkCommand.Execute(null);
            Check("网络设置可正常关闭", !vm.IsNetworkOpen);
        }
        finally
        {
            if (old is null) { if (File.Exists(path)) File.Delete(path); }
            else File.WriteAllText(path, old);
        }
    }

    // ── 基础设施 ────────────────────────────────────────────────────────
    internal static bool FailAccountProtection => State.FailAccountSave;

    private static MainViewModel NewVm() => _vm = (MainViewModel)Resolve(typeof(MainViewModel))!;

    private static MicrosoftAccount FixtureAccount(char digit, string name, bool expired = false) =>
        new(new string(digit, 32), name, "fixture-access-" + name, "fixture-refresh-" + name,
            expired ? DateTimeOffset.UtcNow.AddHours(-1) : DateTimeOffset.UtcNow.AddHours(12));

    private static T InvokeAccount<T>(MainViewModel vm, string method, params object[] args) =>
        (T)typeof(MainViewModel).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, args)!;

    private static AccountLibrary SavedAccounts() => AccountLibrary.Load(AppPaths.DataDirectory, new LegacyProtector());

    private static void Check(string name, bool condition)
    {
        if (!condition) throw new InvalidOperationException(name);
        _passed++;
        Console.WriteLine("PASS " + name);
    }

    private static void Pump(Task task)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.ElapsedMilliseconds < 15000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
        task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < 5000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
    }

    private static object? Resolve(Type type)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Microsoft.Extensions.Logging.ILogger<>))
            return typeof(NullLogger<>).MakeGenericType(type.GenericTypeArguments).GetField("Instance")!.GetValue(null);
        if (type == typeof(ISecretProtector)) return new LegacyProtector();
        if (type == typeof(DownloadSourceProvider)) return new DownloadSourceProvider(AppPaths.DataDirectory);
        if (type.IsInterface)
        {
            var proxy = DispatchProxy.Create(type, typeof(LegacyProxy));
            ((LegacyProxy)proxy).Shared = State;
            return proxy;
        }
        var ctor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        return ctor.Invoke(ctor.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : Resolve(p.ParameterType)).ToArray());
    }
}

public sealed class LegacyState
{
    public int Downloads;
    public int AuthRequests, RefreshRequests;
    public bool FailAccountSave, FailLogin, DelayLogin, FailRefresh, CancelRefresh, WrongRefreshIdentity;
    public string? RefreshedUuid;
    public TaskCompletionSource<DeviceCodeSession>? LoginStart;
}

/// <summary>只实现迁移断言真正需要的故障注入；其余接口方法返回默认值。</summary>
public class LegacyProxy : DispatchProxy
{
    public LegacyState? Shared;
    public int Downloads;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var state = Shared ?? new LegacyState();
        switch (method!.Name)
        {
            case "StartDeviceCodeAsync":
                state.AuthRequests++;
                if (state.FailLogin) return Task.FromException<DeviceCodeSession>(new IOException("模拟登录网络故障"));
                if (state.DelayLogin)
                {
                    state.LoginStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    ((CancellationToken)args![0]!).Register(() => state.LoginStart.TrySetCanceled());
                    return state.LoginStart.Task;
                }
                return Task.FromCanceled<DeviceCodeSession>(new CancellationToken(true));
            case "RefreshAsync":
                state.AuthRequests++; state.RefreshRequests++;
                var account = (MicrosoftAccount)args![0]!; state.RefreshedUuid = account.Uuid;
                if (state.FailRefresh) return Task.FromException<MicrosoftAccount>(new IOException("模拟验证失败"));
                if (state.CancelRefresh) return Task.FromCanceled<MicrosoftAccount>(new CancellationToken(true));
                return Task.FromResult(account with
                {
                    Uuid = state.WrongRefreshIdentity ? "wrong-identity" : account.Uuid,
                    AccessToken = "fixture-renewed-access",
                    RefreshToken = "fixture-rotated-refresh",
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(1)
                });
            case "Protect": return Encoding.UTF8.GetBytes((string)args![0]!);
            case "Rewrite": return args![0];
        }
        if (method.ReturnType == typeof(void)) return null;
        if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
        if (method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var t = method.ReturnType.GenericTypeArguments[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(t).Invoke(null, [t.IsValueType ? Activator.CreateInstance(t) : null]);
        }
        return method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null;
    }
}

/// <summary>确定性测试保护器；生产 DI 永远不会用到。</summary>
internal sealed class LegacyProtector : ISecretProtector
{
    public string Describe() => "Legacy VM checks protector";
    public byte[] Protect(string text)
    {
        if (LegacyViewModelChecks.FailAccountProtection) throw new IOException("模拟账号保存失败");
        return Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
    }
    public string? TryUnprotect(ReadOnlySpan<byte> payload)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(Encoding.UTF8.GetString(payload))); }
        catch (FormatException) { return null; }
    }
}
