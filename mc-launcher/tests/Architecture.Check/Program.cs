// ADR-001 护栏：Core 层不得沾染 Windows/WPF 专有 API。
// 零依赖控制台程序，退出码 1 = 违反约束，可用于 CI / 手动巡检。
using System.Reflection;
using System.Runtime.InteropServices;

var failures = new List<string>();

// ---------- 1. 程序集级：Core 不得引用 UI / Windows 专有程序集 ----------
string[] forbiddenAssemblies =
[
    "System.Windows", "System.Windows.Forms", "PresentationFramework", "PresentationCore",
    "WindowsBase", "System.Drawing", "System.Drawing.Common", "Microsoft.Win32.Registry",
    "Microsoft.WindowsDesktop.App", "WindowsFormsIntegration"
];

Assembly[] coreAssemblies =
[
    typeof(Launcher.Domain.Versions.VersionJson).Assembly,
    typeof(Launcher.Application.Versions.VersionResolver).Assembly
];

foreach (var asm in coreAssemblies)
{
    foreach (var reference in asm.GetReferencedAssemblies())
    {
        if (forbiddenAssemblies.Contains(reference.Name, StringComparer.OrdinalIgnoreCase))
            failures.Add($"[assembly] {asm.GetName().Name} 引用了被禁程序集 {reference.Name}");
    }
}

// ---------- 2. 类型级：Core 不得出现 Windows 命名空间类型 ----------
string[] forbiddenNamespaces = ["System.Windows", "Microsoft.Win32", "System.Drawing", "System.Windows.Forms"];

foreach (var asm in coreAssemblies)
{
    foreach (var type in asm.GetTypes())
    {
        var ns = type.Namespace ?? string.Empty;
        if (forbiddenNamespaces.Any(f => ns.Equals(f, StringComparison.Ordinal) || ns.StartsWith(f + ".", StringComparison.Ordinal)))
            failures.Add($"[type] {asm.GetName().Name}!{type.FullName} 位于被禁命名空间 {ns}");
    }
}

// ---------- 3. P/Invoke 级：Core 不得直连 Win32 ----------
foreach (var asm in coreAssemblies)
{
    foreach (var type in asm.GetTypes())
    {
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (method.GetCustomAttribute<DllImportAttribute>() is { } dll)
                failures.Add($"[pinvoke] {asm.GetName().Name}!{type.FullName}.{method.Name} 直连 {dll.Value}");
        }
    }
}

// ---------- 4. 项目文件级：TFM 与 UseWPF 纪律 ----------
var root = FindRepositoryRoot();
if (root is null)
{
    Console.Error.WriteLine("[x] 找不到 MinecraftLauncher.sln，无法检查 csproj");
    return 2;
}

var coreProjects = new[]
{
    Path.Combine(root, "src", "Launcher.Domain", "Launcher.Domain.csproj"),
    Path.Combine(root, "src", "Launcher.Application", "Launcher.Application.csproj"),
    Path.Combine(root, "src", "Launcher.Infrastructure", "Launcher.Infrastructure.csproj")
};

foreach (var project in coreProjects)
{
    if (!File.Exists(project))
    {
        failures.Add($"[csproj] 缺少 {Path.GetFileName(project)}");
        continue;
    }

    var text = File.ReadAllText(project);
    var name = Path.GetFileNameWithoutExtension(project);

    if (!text.Contains("<TargetFramework>net10.0</TargetFramework>", StringComparison.Ordinal))
        failures.Add($"[csproj] {name} 的 TargetFramework 必须是 net10.0（不得 -windows）");

    if (text.Contains("UseWPF", StringComparison.OrdinalIgnoreCase))
        failures.Add($"[csproj] {name} 不得启用 UseWPF");

    if (text.Contains("UseWindowsForms", StringComparison.OrdinalIgnoreCase))
        failures.Add($"[csproj] {name} 不得启用 UseWindowsForms");
}

// ---------- 5. 跨项目共享源码：显式登记、无通配符、不得渗入 WPF ----------
// 背景：Launcher.Desktop 曾用 <Compile Include="../Launcher.App/ViewModels/*.cs"> 通配符
// 把 WPF 项目目录下的文件编进 Avalonia 主端。任何人在那里新建一个用了 System.Windows.Media
// 的文件，Desktop 编译会当场炸，而报错指向一个"不属于这个项目"的文件。
// 这里把契约钉死：登记即清单，清单外的新文件必须显式登记。
var desktopProjectPath = Path.Combine(root, "src", "Launcher.Desktop", "Launcher.Desktop.csproj");
var sharedSourceDir = Path.Combine(root, "src", "Launcher.App", "ViewModels");
string[] sharedWpfOnly = ["PlatformUi.cs", "MainViewModel.Appearance.cs"];
var registeredShared = new List<string>();

if (!File.Exists(desktopProjectPath))
{
    failures.Add("[shared] 缺少 src/Launcher.Desktop/Launcher.Desktop.csproj");
}
else
{
    foreach (var rawLine in File.ReadAllLines(desktopProjectPath))
    {
        var include = ReadInclude(rawLine);
        // 注意：不能用 Contains("Launcher.App")，那会把 Launcher.Application 也算进来。
        if (include is null) continue;
        if (!include.Contains("Launcher.App/", StringComparison.Ordinal)
            && !include.Contains(@"Launcher.App\", StringComparison.Ordinal)) continue;

        if (include.Contains('*'))
        {
            failures.Add($"[shared] 共享源码不得使用通配符：{include}");
            continue;
        }

        var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(desktopProjectPath)!, include));
        if (!File.Exists(full)) failures.Add($"[shared] 登记了不存在的共享文件：{include}");
        else registeredShared.Add(full);
    }

    if (Directory.Exists(sharedSourceDir))
    {
        // 迁移完成后共享源码已在 Launcher.Desktop 项目内，这里只剩 WPF 替身；
        // 此时清单为空是正常的，仅当目录里还有未登记的源码才报错。
        var unregistered = Directory.EnumerateFiles(sharedSourceDir, "*.cs")
            .Where(f => !sharedWpfOnly.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (registeredShared.Count == 0 && unregistered.Count > 0)
            failures.Add("[shared] Launcher.Desktop.csproj 未登记任何共享源码");
        foreach (var file in unregistered)
        {
            var name = Path.GetFileName(file);
            if (!registeredShared.Contains(Path.GetFullPath(file), StringComparer.OrdinalIgnoreCase))
                failures.Add($"[shared] {name} 未登记进 Launcher.Desktop.csproj（新增共享文件必须显式登记）");
        }
    }
    // 没有 App/ViewModels 目录（WPF 已退役）也正常：此时没有可校验的跨项目清单。

    // 注意：System.Windows.Input.ICommand 定义在 System.ObjectModel，跨平台可用，故意不拦。
    string[] wpfMarkers =
    [
        "using System.Windows;", "using System.Windows.Media", "using System.Windows.Controls",
        "using System.Windows.Markup", "System.Windows.Application", "System.Windows.Threading.Dispatcher",
        "System.Drawing.", "new BitmapImage("
    ];
    foreach (var file in registeredShared)
    {
        var lines = File.ReadAllLines(file);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("//", StringComparison.Ordinal)) continue;
            foreach (var marker in wpfMarkers)
            {
                if (line.Contains(marker, StringComparison.Ordinal))
                    failures.Add($"[shared-wpf] {Path.GetFileName(file)}:{i + 1} 共享源码出现 WPF 专有 API：{line}");
            }
        }
    }
}

// ---------- 6. Infrastructure 也不得引用 UI 程序集 ----------
// 第 1 节只查了 Domain / Application 两个程序集；实现层同样不能沾 UI。
// 这里只查"程序集引用"，不查命名空间与 P/Invoke —— 实现层本来就允许调 Win32。
var infrastructureAssembly = Assembly.Load("Launcher.Infrastructure");
foreach (var reference in infrastructureAssembly.GetReferencedAssemblies())
{
    if (forbiddenAssemblies.Contains(reference.Name, StringComparer.OrdinalIgnoreCase))
        failures.Add($"[assembly] {infrastructureAssembly.GetName().Name} 引用了被禁程序集 {reference.Name}");
}

// ---------- 结果 ----------
if (failures.Count == 0)
{
    Console.WriteLine($"[ok] ADR-001 护栏通过：{coreAssemblies.Length} 个 Core 程序集 + Infrastructure + {coreProjects.Length} 个 csproj 无 Windows/WPF 污染");
    Console.WriteLine($"[ok] 共享源码契约通过：{registeredShared.Count} 个文件显式登记，无通配符，无 WPF 专有 API");
    return 0;
}

Console.Error.WriteLine($"[FAIL] 发现 {failures.Count} 处违反 ADR-001：");
foreach (var failure in failures) Console.Error.WriteLine("  " + failure);
return 1;

static string? FindRepositoryRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "MinecraftLauncher.sln"))) return dir.FullName;
        dir = dir.Parent;
    }
    return null;
}

static string? ReadInclude(string line)
{
    const string marker = "Include=\"";
    var at = line.IndexOf(marker, StringComparison.Ordinal);
    if (at < 0) return null;
    at += marker.Length;
    var end = line.IndexOf('"', at);
    return end < 0 ? null : line[at..end];
}
