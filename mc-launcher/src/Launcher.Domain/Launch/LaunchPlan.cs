using System.Text;

namespace Launcher.Domain.Launch;

/// <summary>启动计划的最终形态。生成之后才允许被平台层拿去起进程。</summary>
public sealed record LaunchPlan(
    string JavaPath,
    string MainClass,
    IReadOnlyList<string> JvmArguments,
    IReadOnlyList<string> GameArguments,
    string WorkingDirectory)
{
    public int DirectJvmArgumentCount { get; internal init; }

    /// <summary>Only the JVM suffix after the last credential-bearing argument may be written to disk.</summary>
    public string ToJvmArgFileContent()
    {
        var builder = new StringBuilder();
        foreach (var argument in JvmArguments.Skip(DirectJvmArgumentCount))
        {
            var escaped = argument.Replace("\\", "\\\\").Replace("\"", "\\\"")
                .Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t").Replace("\f", "\\f");
            builder.Append('"').Append(escaped).AppendLine("\"");
        }

        return builder.ToString();
    }

    /// <summary>便于日志/诊断的完整命令行（令牌需调用方自行打码）。</summary>
    public string ToCommandLinePreview() =>
        string.Join(' ', new[] { JavaPath }.Concat(JvmArguments).Append(MainClass).Concat(GameArguments).Select(Quote));

    private static string Quote(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (!arg.Any(c => c is ' ' or '\t' or '"')) return arg;
        return "\"" + arg.Replace("\"", "\\\"") + "\"";
    }
}
