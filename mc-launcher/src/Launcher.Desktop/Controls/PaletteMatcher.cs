namespace Launcher.Desktop.Controls;

/// <summary>
/// 命令面板的手写模糊匹配：先看子串命中，再退到按顺序的子序列命中并按连续段打分。
/// 全程大小写不敏感；返回 -1 表示不命中，0 表示空查询（不过滤）。
/// </summary>
public static class PaletteMatcher
{
    /// <summary>命中分：子串命中 &gt; 连续子序列命中 &gt; 零散子序列命中；同档内越靠前越高。</summary>
    public static int Score(string haystack, string query)
    {
        if (string.IsNullOrEmpty(query)) return 0;
        if (string.IsNullOrEmpty(haystack)) return -1;

        // 子串命中：整段连续出现，权重最高，位置越靠前越好，落在词首再加分。
        var index = haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            var score = 1000 - Math.Min(index, 900);
            if (index == 0 || IsBoundary(haystack[index - 1])) score += 80;
            return score;
        }

        // 子序列命中：必须按顺序命中全部字符；连续命中段越长、跳过的字符越少、起点越靠前，分越高。
        var matched = 0;
        var first = -1;
        var longest = 0;
        var run = 0;
        var gaps = 0;
        for (var i = 0; i < haystack.Length && matched < query.Length; i++)
        {
            if (char.ToLowerInvariant(haystack[i]) != char.ToLowerInvariant(query[matched]))
            {
                if (run > 0) gaps++;
                run = 0;
                continue;
            }
            if (first < 0) first = i;
            matched++;
            run++;
            if (run > longest) longest = run;
        }
        if (matched < query.Length) return -1;
        return 200 + longest * 40 - Math.Min(first, 120) - gaps * 5;
    }

    /// <summary>命中多段查询词：每个词都要命中，返回总分；任一词不命中返回 -1。</summary>
    public static int ScoreAll(string haystack, IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0) return 0;
        var total = 0;
        foreach (var token in tokens)
        {
            var score = Score(haystack, token);
            if (score < 0) return -1;
            total += score;
        }
        return total;
    }

    private static bool IsBoundary(char c) => char.IsWhiteSpace(c) || c is '·' or '/' or '-' or '(' or ')' or '「' or '」' or ':';
}
