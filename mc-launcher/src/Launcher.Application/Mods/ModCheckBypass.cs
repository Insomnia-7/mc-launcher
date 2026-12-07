namespace Launcher.Application.Mods;

/// <summary>
/// 「仍然启动（跳过启动前检查）」的放行条。
/// <para>
/// 启动前的模组兼容性检查是离线推断：遇到没见过的整合包组合时可能误判，用户除了禁用模组
/// 没有第二条路。这个类型只负责一件事——把用户「显式点过一次」变成一次性放行：
/// 用掉就作废，下一次启动重新检查，绝不会因为曾经点过就长期免检。
/// </para>
/// <para>
/// 放行范围只有模组兼容性结论。单实例/重复启动、内存与 Java 预检、目录可写预检、
/// 启动失败与退出码的崩溃诊断都不属于这里，由启动链路照常执行。
/// </para>
/// </summary>
public sealed class ModCheckBypass
{
    private bool _requested;

    /// <summary>用户刚点过逃生口，还没被某次启动取走。</summary>
    public bool Requested => _requested;

    /// <summary>记下用户这一次显式申请（只有界面上由用户点击才会调用）。</summary>
    public void Request() => _requested = true;

    /// <summary>撤销申请：换实例、换游戏库或申请作废时调用。</summary>
    public void Clear() => _requested = false;

    /// <summary>取走这一次放行；没有申请过就返回 false，不会凭空放行。</summary>
    public bool Consume()
    {
        if (!_requested) return false;
        _requested = false;
        return true;
    }

    /// <summary>拦截提示里说清后果的那句话：N 个问题会被忽略，游戏可能起不来或崩溃。</summary>
    public static string Consequence(int count) =>
        $"检查器列出的 {count} 个问题会被忽略：游戏可能起不来，或在加载到一半时崩溃。";

    /// <summary>同一处提示里说明「只跳过什么」的边界。</summary>
    public const string ScopeNote =
        "只跳过模组兼容性结论。单实例与重复启动、内存与 Java 预检、目录可写预检、启动失败与退出码的崩溃诊断仍然照常执行。";

    /// <summary>
    /// 跳过一次时写日志的那一行：只有问题数量和类别（检查器给出的标题本身就是类别），
    /// 不拼账号、身份或目录等任何用户信息。
    /// </summary>
    public static string LogLine(int count, IEnumerable<string> categories) =>
        $"用户要求跳过启动前模组检查：忽略 {count} 条问题（{string.Join("；", categories)}）。{ScopeNote}";
}
