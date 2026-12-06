using System.IO.Compression;
using Launcher.Application.Mods;

/// <summary>
/// Forge/NeoForge 启动前模组检查的误报回归（t5 真实验收：33 条结果 / 6 条 IsError 把能进世界的 182 模组大包拦死）。
/// 每条误报都有正样本（不再报错）和负样本（真实冲突仍报错），夹具全部是合成的最小 jar，不含真实大包。
/// </summary>
internal static class ModCompatibilityForgeChecks
{
    public static void Run(Action<string, bool, string?> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fangyu-mod-compat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            BareConstraint(root, check);
            LoaderVersionShape(root, check);
            ReleaseMarkers(root, check);
            JarJarBootstrap(root, check);
            PatchDuplicate(root, check);
            VersionSemantics(check);
        }
        finally { Launcher.Application.Install.LongPath.DeleteDirectory(root); }
    }

    /// <summary>① mods.toml 裸版本是「该版本及以后」，Fabric 裸字符串仍是精确匹配。</summary>
    private static void BareConstraint(string root, Action<string, bool, string?> check)
    {
        var dir = Dir(root, "bare");
        Jar(dir, "moonlight-1.20-2.16.37.jar", ("META-INF/mods.toml", Toml("moonlight", "1.20-2.16.37")));
        Jar(dir, "amendments-1.20-2.2.6.jar", ("META-INF/mods.toml", Toml("amendments", "1.20-2.2.6", ("moonlight", "1.20-2.16.0"))));
        var issues = InspectForge(dir);
        check("Forge 裸版本约束按「该版本及以后」判定（1.20-2.16.0 接受 1.20-2.16.37）",
            !issues.Any(i => i.IsError), Detail(issues));

        Jar(dir, "amendments-1.20-2.2.6.jar", ("META-INF/mods.toml", Toml("amendments", "1.20-2.2.6", ("moonlight", "1.20-2.16.99"))));
        check("反向：裸版本下界之后仍拦真正的旧前置",
            InspectForge(dir).Any(i => i.IsError && i.Title.Contains("版本不符")), Detail(InspectForge(dir)));

        var fabric = Dir(root, "bare-fabric");
        Jar(fabric, "provider.jar", ("fabric.mod.json", FabricJson("provider", "1.0.5")));
        Jar(fabric, "consumer.jar", ("fabric.mod.json", FabricJson("consumer", "1.0.0", ("provider", "1.0.0"))));
        check("Fabric 裸字符串保持精确匹配，不跟着 Forge 语义放宽",
            ModCompatibility.Inspect(Directory.GetFiles(fabric), "1.20.1", "fabric", "0.16").Any(i => i.IsError && i.Title.Contains("版本不符")),
            null);
    }

    /// <summary>② forge 区间常写成 &lt;mc&gt;-&lt;loader&gt;，实例注入的是纯 loader 版本，比较前必须按同形对齐。</summary>
    private static void LoaderVersionShape(string root, Action<string, bool, string?> check)
    {
        var dir = Dir(root, "loader");
        Jar(dir, "ParticleEffects-1.6.0+1.20.1+forge.jar",
            ("META-INF/mods.toml", Toml("particle_effects", "1.6.0+1.20.1+forge", ("forge", "1.20.1-47.4.12"))));
        check("Forge 加载器区间带 mc 前缀（1.20.1-47.4.12）时按 loader 版本比较",
            !InspectForge(dir).Any(i => i.IsError), Detail(InspectForge(dir)));

        Jar(dir, "ParticleEffects-1.6.0+1.20.1+forge.jar",
            ("META-INF/mods.toml", Toml("particle_effects", "1.6.0+1.20.1+forge", ("forge", "1.20.1-47.4.99"))));
        check("反向：带 mc 前缀的更高下界仍然拦",
            InspectForge(dir).Any(i => i.IsError && i.Title.Contains("版本不符")), Detail(InspectForge(dir)));

        Jar(dir, "ParticleEffects-1.6.0+1.20.1+forge.jar",
            ("META-INF/mods.toml", Toml("particle_effects", "1.6.0+1.20.1+forge", ("forge", "[48,)"))));
        check("反向：纯 loader 区间（[48,)）对 47.4.29 仍然拦",
            InspectForge(dir).Any(i => i.IsError && i.Title.Contains("版本不符")), Detail(InspectForge(dir)));
    }

    /// <summary>③ 版本号里的 -forge/-all/-mc1.20.1 是发布标记，不参与比较；-beta/-rc 继续按预发布排序。</summary>
    private static void ReleaseMarkers(string root, Action<string, bool, string?> check)
    {
        var dir = Dir(root, "markers");
        Jar(dir, "kaleidoscope_world_liquor-1.2.0-forge+mc1.20.1-all.jar",
            ("META-INF/mods.toml", Toml("kaleidoscope_world_liquor", "1.2.0-forge+mc1.20.1")));
        Jar(dir, "kaleidoscope_tavern-1.2.0-forge+mc1.20.1.jar",
            ("META-INF/mods.toml", Toml("kaleidoscope_tavern", "1.2.0-forge+mc1.20.1", ("kaleidoscope_world_liquor", "[1.2.0,)"))));
        check("发布标记（1.2.0-forge+mc1.20.1）不再被当成小于 1.2.0",
            !InspectForge(dir).Any(i => i.IsError), Detail(InspectForge(dir)));

        Jar(dir, "kaleidoscope_tavern-1.2.0-forge+mc1.20.1.jar",
            ("META-INF/mods.toml", Toml("kaleidoscope_tavern", "1.2.0-forge+mc1.20.1", ("kaleidoscope_world_liquor", "[1.2.1,)"))));
        check("反向：真正的更高下界（[1.2.1,)）仍然拦",
            InspectForge(dir).Any(i => i.IsError && i.Title.Contains("版本不符")), Detail(InspectForge(dir)));

        Jar(dir, "release.jar", ("META-INF/mods.toml", Toml("release_provider", "1.0.0")));
        Jar(dir, "prerelease-consumer.jar",
            ("META-INF/mods.toml", Toml("prerelease_consumer", "1.0.0-beta.2", ("release_provider", "[1.0.0,)"))));
        check("真实预发布（1.0.0-beta.2）仍判为低于 1.0.0，语义没被发布标记放宽",
            InspectForge(dir).Any(i => i.IsError && i.Title.Contains("版本不符")), Detail(InspectForge(dir)));
    }

    /// <summary>④ JarJar 引导 jar（kotlinforforge-4.12.0-all.jar）没有顶层 mods.toml，真元数据在内嵌 jar 里。</summary>
    private static void JarJarBootstrap(string root, Action<string, bool, string?> check)
    {
        var dir = Dir(root, "jarjar");
        var scratch = Dir(root, "jarjar-inner");
        Jar(scratch, "kffmod-4.12.0.jar", ("META-INF/mods.toml", Toml("kotlinforforge", "4.12.0", ("minecraft", "[1.19.3,1.21)"))));
        var inner = File.ReadAllBytes(Path.Combine(scratch, "kffmod-4.12.0.jar"));
        var metadata = """
            {"jars":[{"identifier":{"group":"thedarkcolour","artifact":"kffmod"},
                      "version":{"range":"[4.12.0,)","artifactVersion":"4.12.0"},
                      "path":"META-INF/jarjar/kffmod-4.12.0.jar","isObfuscated":false}]}
            """;
        using (var zip = ZipFile.Open(Path.Combine(dir, "kotlinforforge-4.12.0-all.jar"), ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("META-INF/jarjar/metadata.json").Open())) writer.Write(metadata);
            using var entry = zip.CreateEntry("META-INF/jarjar/kffmod-4.12.0.jar").Open();
            entry.Write(inner);
        }
        Jar(dir, "fzzy_config-0.7.7+1.20.1+forge.jar",
            ("META-INF/mods.toml", Toml("fzzy_config", "0.7.7", ("kotlinforforge", "[4.11.0,4.99.0]"))));
        var issues = InspectForge(dir);
        check("JarJar 引导 jar 的内嵌 mods.toml 能被读到，kotlinforforge 不再判缺失",
            !issues.Any(i => i.IsError), Detail(issues));

        File.Delete(Path.Combine(dir, "kotlinforforge-4.12.0-all.jar"));
        check("反向：引导 jar 真不在时仍是缺少前置（不吞掉真问题）",
            InspectForge(dir).Any(i => i.IsError && i.Title.Contains("缺少前置")), Detail(InspectForge(dir)));

        File.Move(Path.Combine(scratch, "kffmod-4.12.0.jar"), Path.Combine(dir, "kotlinforforge-4.12.0-all.jar"));
        Jar(dir, "fzzy_config-0.7.7+1.20.1+forge.jar",
            ("META-INF/mods.toml", Toml("fzzy_config", "0.7.7", ("kotlinforforge", "[5.0,)"))));
        check("反向：内嵌前置版本确实不够时仍然拦",
            InspectForge(dir).Any(i => i.IsError && i.Title.Contains("版本不符")), Detail(InspectForge(dir)));

        // 内嵌库携带另一套加载器元数据很常见（byepregen 的 mixinlite 只有 fabric.mod.json），
        // 那是实现细节，不能算外层 Forge jar「加载器不匹配」。
        var mixed = Dir(root, "jarjar-crossloader");
        var mixedScratch = Dir(root, "jarjar-crossloader-inner");
        Jar(mixedScratch, "mixinlite-0.2.0.jar", ("fabric.mod.json", FabricJson("mixinlite", "0.2.0")));
        JarWithEmbedded(mixed, "byepregen-1.20.1-1.1.3.3-all.jar",
            Toml("byepregen", "1.1.3.3", ("forge", "[47,48)")),
            """{"jars":[{"path":"META-INF/jarjar/mixinlite-0.2.0.jar"}]}""",
            "META-INF/jarjar/mixinlite-0.2.0.jar",
            File.ReadAllBytes(Path.Combine(mixedScratch, "mixinlite-0.2.0.jar")));
        check("内嵌库带别的加载器元数据时不算外层 jar 加载器不匹配",
            !InspectForge(mixed).Any(i => i.Title.StartsWith("加载器可能不匹配")), Detail(InspectForge(mixed)));
    }

    /// <summary>⑤ 同 modId 的补丁 jar 只提醒；两份完整安装仍然拦启动。</summary>
    private static void PatchDuplicate(string root, Action<string, bool, string?> check)
    {
        var dir = Dir(root, "patch");
        Jar(dir, "[我的菜单] MineMenu-1.20.1-1.12.3.jar", ("META-INF/mods.toml", TomlNamed("minemenu", "1.12.3", "MineMenu")));
        Jar(dir, "[我的菜单] MineMenu-No-Shift-Conflict Patch-1.20.1-1.12.3.jar",
            ("META-INF/mods.toml", TomlNamed("minemenu", "1.12.3", "MineMenu")));
        var issues = InspectForge(dir);
        var duplicate = issues.FirstOrDefault(i => i.Title.StartsWith("重复模组"));
        check("同 modId 的补丁 jar 降为提醒并说明是补丁覆盖",
            duplicate is { IsError: false } && duplicate.Evidence.Contains("补丁") && !issues.Any(i => i.IsError), Detail(issues));

        var plain = Dir(root, "patch-plain");
        Jar(plain, "minemenu-main.jar", ("META-INF/mods.toml", TomlNamed("minemenu", "1.12.3", "MineMenu")));
        Jar(plain, "minemenu-extra.jar", ("META-INF/mods.toml", TomlNamed("minemenu", "1.12.3", "MineMenu")));
        check("反向：两份完整安装（文件名没有补丁标记）仍报重复模组错误",
            InspectForge(plain).Any(i => i.Title.StartsWith("重复模组") && i.IsError), Detail(InspectForge(plain)));

        // Patchouli 是正常模组名，不能被当成补丁标记（词边界）。
        var patchouli = Dir(root, "patch-patchouli");
        Jar(patchouli, "Patchouli-1.20.1-84.jar", ("META-INF/mods.toml", TomlNamed("patchouli", "84", "Patchouli")));
        Jar(patchouli, "Patchouli-copy.jar", ("META-INF/mods.toml", TomlNamed("patchouli", "84", "Patchouli")));
        check("反向：名字里含 Patch 的正常模组（Patchouli）不被当成补丁",
            InspectForge(patchouli).Any(i => i.Title.StartsWith("重复模组") && i.IsError), Detail(InspectForge(patchouli)));
    }

    /// <summary>比较器本身的边界：加载器语义开关、mc 前缀、区间空格、发布标记。</summary>
    private static void VersionSemantics(Action<string, bool, string?> check)
    {
        check("裸版本：Forge 语义是下界，默认语义仍是精确相等",
            ModCompatibility.Satisfies("1.20-2.16.37", "1.20-2.16.0", bareIsAtLeast: true) == true &&
            ModCompatibility.Satisfies("1.20-2.16.37", "1.20-2.16.0") == false, null);
        check("加载器区间剥 mc 前缀后比较，且容忍区间里的排版空格",
            ModCompatibility.Satisfies("47.4.29", "[1.20.1-47.4.12,)", stripPrefix: "1.20.1") == true &&
            ModCompatibility.Satisfies("47.4.29", "[46, )") == true &&
            ModCompatibility.Satisfies("47.4.29", "[37, 56)") == true, null);
        check("发布标记不影响比较，预发布语义不变",
            ModCompatibility.Satisfies("1.2.0-forge+mc1.20.1", "[1.2.0,)") == true &&
            ModCompatibility.Satisfies("1.0.0", "[1.0.0-beta.2,)") == true &&
            ModCompatibility.Satisfies("1.0.0-beta.2", "[1.0.0,)") == false, null);
    }

    private static IReadOnlyList<Launcher.Application.Experience.InspectionIssue> InspectForge(string dir) =>
        ModCompatibility.Inspect(Directory.GetFiles(dir), "1.20.1", "forge", "47.4.29");

    private static string Detail(IReadOnlyList<Launcher.Application.Experience.InspectionIssue> issues) =>
        string.Join(" | ", issues.Select(i => (i.IsError ? "ERR " : "warn ") + i.Title + " — " + i.Evidence));

    private static string Dir(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Jar(string directory, string name, params (string Entry, string Text)[] entries)
    {
        var path = Path.Combine(directory, name);
        if (File.Exists(path)) File.Delete(path);   // 同一用例里改写同名的 jar
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, text) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
            writer.Write(text);
        }
    }

    /// <summary>合成一个带 JarJar 内嵌 jar 的外层 jar（内嵌内容按字节写入）。</summary>
    private static void JarWithEmbedded(string directory, string name, string toml, string metadataJson,
        string innerName, byte[] innerBytes)
    {
        var path = Path.Combine(directory, name);
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("META-INF/mods.toml").Open())) writer.Write(toml);
        using (var writer = new StreamWriter(zip.CreateEntry("META-INF/jarjar/metadata.json").Open())) writer.Write(metadataJson);
        using var inner = zip.CreateEntry(innerName).Open();
        inner.Write(innerBytes);
    }

    /// <summary>合成一个最小 Forge mods.toml：[[mods]] 段 + 每项 required 依赖。</summary>
    private static string Toml(string modId, string version, params (string Id, string Range)[] dependencies) =>
        BuildToml(modId, version, null, dependencies);

    private static string TomlNamed(string modId, string version, string display, params (string Id, string Range)[] dependencies) =>
        BuildToml(modId, version, display, dependencies);

    private static string BuildToml(string modId, string version, string? display, (string Id, string Range)[] dependencies)
    {
        var text = new System.Text.StringBuilder();
        text.Append("modLoader=\"javafml\"\nloaderVersion=\"[46,)\"\nlicense=\"MIT\"\n\n[[mods]]\n");
        text.Append("modId=\"").Append(modId).Append("\"\nversion=\"").Append(version).Append("\"\n");
        if (display is not null) text.Append("displayName=\"").Append(display).Append("\"\n");
        foreach (var (id, range) in dependencies)
        {
            text.Append("\n[[dependencies.").Append(modId).Append("]]\n");
            text.Append("modId=\"").Append(id).Append("\"\nmandatory=true\ntype=\"required\"\n");
            text.Append("versionRange=\"").Append(range).Append("\"\nordering=\"NONE\"\nside=\"BOTH\"\n");
        }
        return text.ToString();
    }

    /// <summary>合成一个最小 fabric.mod.json（依赖值是精确版本字符串）。</summary>
    private static string FabricJson(string modId, string version, params (string Id, string Version)[] dependencies)
    {
        var depends = string.Join(",", dependencies.Select(d => $"\"{d.Id}\":\"{d.Version}\""));
        return $"{{\"id\":\"{modId}\",\"version\":\"{version}\",\"depends\":{{{depends}}}}}";
    }
}
