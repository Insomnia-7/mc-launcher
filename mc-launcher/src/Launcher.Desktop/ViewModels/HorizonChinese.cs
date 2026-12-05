namespace Launcher.App.ViewModels;

internal static class HorizonChinese
{
    private static readonly Lazy<Dictionary<string,(string Name,string Summary)>> Translations = new(() =>
    {
        using var stream = typeof(HorizonChinese).Assembly.GetManifestResourceStream("Launcher.Horizon.zh-CN.tsv")!;
        using var reader = new StreamReader(stream);
        var entries = new Dictionary<string,(string,string)>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var columns = line.Split('\t', 3);
            entries.Add(columns[0], (columns[1], columns[2]));
        }
        return entries;
    });

    public static (string Name,string Summary) Translate(string id,string name,string summary)
        => Translations.Value.TryGetValue(id, out var translation) ? translation : (name, summary);
}
