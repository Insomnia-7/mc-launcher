namespace Launcher.Infrastructure.Loaders;

/// <summary>
/// 「已验证的安装器」清单：maven.neoforged.net 在国内被 DNS 投毒 + TCP 黑洞，第一次安装需要 installer jar；
/// 官方字节拿不到时，允许用镜像那份**同版本的旧安装器程序**兜底，但必须逐字节对上这里钉住的 sha1，
/// 并且 jar 里的 <c>install_profile.json</c> 也要对上（载荷指纹），否则一律拒绝。
///
/// 取值来源（t24 侦察，2026-12-06）：
/// - 官方 sha1 <c>0c6074dd…</c>：t15 经本机代理从
///   <c>https://maven.neoforged.net/releases/net/neoforged/forge/1.20.1-47.1.106/forge-1.20.1-47.1.106-installer.jar</c>
///   取回的本地副本（7,846,890 B，jar 内 Implementation-Version: 3.0.24）。属**观测值**，不是 maven 发布的 .sha1
///   （发布值在本机网络下拿不到：直连超时、代理失效、镜像不代理 .sha1）。
/// - 镜像 sha1 <c>0c00955f…</c>：USTC bmclapi 同一路径下的一份（7,836,067 B，Implementation-Version: 3.0.20；
///   bmclapi2 的 /maven 302 到 USTC，最终是同一份）。
/// - install_profile.json sha1 <c>cc0f6393…</c>：两份 build 里都逐字节相同（124,154 B）——
///   两版安装器装的 NeoForge 47.1.106 载荷一致，差异只落在安装器程序本身（3.0.20 少两个翻译、逻辑较旧）。
/// </summary>
public static class LoaderInstallerPins
{
    /// <summary>一条已验证的安装器。</summary>
    /// <param name="VersionId">installer 的版本标识（NeoForge 47.x 的 installer 版本号，如 <c>47.1.106</c>）。</param>
    /// <param name="OfficialSha1">官方字节的 sha1；未知为 null（只做 allow-list 校验）。</param>
    /// <param name="AllowedSha1">允许使用的整包 sha1 集合（官方 + 已验证镜像）。</param>
    /// <param name="InstallProfileSha1">jar 内 install_profile.json 的 sha1，用来确认装的是同一份 NeoForge 载荷。</param>
    /// <param name="Note">人读说明：版本差异与来源，审计/排障用。</param>
    public sealed record Pin(
        string VersionId,
        string? OfficialSha1,
        IReadOnlyList<string> AllowedSha1,
        string InstallProfileSha1,
        string Note);

    /// <summary>已验证清单。新增条目必须附上来源与取得方式（见类型注释）。</summary>
    public static readonly IReadOnlyDictionary<string, Pin> All = new Dictionary<string, Pin>(StringComparer.OrdinalIgnoreCase)
    {
        ["47.1.106"] = new Pin(
            VersionId: "47.1.106",
            OfficialSha1: "0c6074dd66487388258e1bb5d2a962d52080a22c",
            AllowedSha1:
            [
                "0c6074dd66487388258e1bb5d2a962d52080a22c",   // 官方 3.0.24，7,846,890 B
                "0c00955fbd7aa6cc5f4c2ba005038be79b298605",   // USTC 镜像 3.0.20，7,836,067 B
            ],
            InstallProfileSha1: "cc0f63930bcc80a0a43eeee00e23b7c6c328dfa4",
            Note: "官方 maven 为安装器 3.0.24（7,846,890 B）；USTC 镜像缓存的是同版本旧安装器 3.0.20（7,836,067 B），"
                + "两份 301/322 条目逐字节相同，install_profile.json 与 version.json 完全一致，装的 NeoForge 载荷相同。"),
    };

    /// <summary>按 installer 版本号查；没有就返回 null（调用方不得用镜像兜底）。</summary>
    public static Pin? Find(string? installerVersion)
    {
        if (string.IsNullOrWhiteSpace(installerVersion)) return null;
        return All.TryGetValue(installerVersion.Trim(), out var pin) ? pin : null;
    }

    /// <summary>该 sha1 是否被允许（官方或已验证镜像）。</summary>
    public static bool Allows(Pin pin, string? sha1) =>
        pin is not null && !string.IsNullOrWhiteSpace(sha1) &&
        pin.AllowedSha1.Contains(sha1.Trim(), StringComparer.OrdinalIgnoreCase);
}
