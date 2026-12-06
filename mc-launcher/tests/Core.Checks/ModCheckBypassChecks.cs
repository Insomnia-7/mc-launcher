using Launcher.Application.Mods;

internal static class ModCheckBypassChecks
{
    public static void Run(Action<string, bool, string?> check)
    {
        void Check(string name, bool value) => check(name, value, null);

        var bypass = new ModCheckBypass();
        Check("没有申请过就不会跳过", !bypass.Requested && !bypass.Consume() && !bypass.Consume());

        bypass.Request();
        Check("显式申请后只放行一次", bypass.Requested && bypass.Consume() && !bypass.Requested && !bypass.Consume());

        bypass.Request();
        bypass.Clear();
        Check("撤销申请后不再放行", !bypass.Requested && !bypass.Consume());

        Check("文案说清 N 个问题会被忽略且可能崩溃",
            ModCheckBypass.Consequence(3).Contains("3 个问题") && ModCheckBypass.Consequence(3).Contains("崩溃"));
        Check("文案声明只跳过模组兼容性结论",
            ModCheckBypass.ScopeNote.Contains("单实例") && ModCheckBypass.ScopeNote.Contains("Java 预检") &&
            ModCheckBypass.ScopeNote.Contains("目录可写") && ModCheckBypass.ScopeNote.Contains("崩溃诊断"));

        var line = ModCheckBypass.LogLine(2, ["重复模组：alpha", "缺少前置：beta"]);
        Check("日志包含问题数量与类别", line.Contains("2 条问题") && line.Contains("重复模组：alpha") && line.Contains("缺少前置：beta"));
        Check("日志只有数量与类别，不写路径或账号信息",
            line == $"用户要求跳过启动前模组检查：忽略 2 条问题（重复模组：alpha；缺少前置：beta）。{ModCheckBypass.ScopeNote}" &&
            !line.Contains('\\') && !line.Contains('/') && !line.Contains("token", StringComparison.OrdinalIgnoreCase));
    }
}
