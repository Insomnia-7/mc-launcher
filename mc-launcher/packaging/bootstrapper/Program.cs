// 方隅启动引导器（.NET Framework 4.8，Windows 自带运行时，用户无需安装任何东西）。
//
// 为什么需要它：主程序是"exe + 三个 native 库"四个文件，而 .NET 的 PublishSingleFile
// 在本机把 native 解压到 %TEMP%\.net 时会让进程在 host 初始化之前退出（0x800080A0），
// 所以真正的单文件形态只能由外层引导器实现。
//
// 做法：四个文件压成 zip 内嵌在这个 exe 里。首次运行时释放到
// %LOCALAPPDATA%\Fangyu\app\<内容标记>\，然后启动真正的程序；之后每次直接复用，
// 不再解压。内容标记取自 payload 的 SHA-256 前 6 字节，换版本会自动换目录。
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal static class Program
{
    private const string PayloadResource = "Fangyu.Payload.zip";
    private const string MainExeName = "方隅.exe";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource))
            {
                if (payload == null) return Fail("安装包损坏：缺少启动数据。请重新下载。");

                var mark = ContentMark(payload);
                var root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Fangyu", "app", mark);
                var exe = Path.Combine(root, MainExeName);

                if (!File.Exists(exe))
                {
                    // 上一次可能解压到一半被中断，先清干净再解。
                    if (Directory.Exists(root))
                    {
                        try { Directory.Delete(root, true); } catch { }
                    }
                    Directory.CreateDirectory(root);
                    using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            if (entry.Name.Length == 0) continue; // 目录项跳过
                            var target = Path.Combine(root, entry.Name);
                            using (var source = entry.Open())
                            using (var destination = File.Create(target))
                                source.CopyTo(destination);
                        }
                    }
                }

                // 数据目录固定在与版本无关的位置：换版本只换 app\<标记>，设置、账号、
                // 实例和存档都留在 data\ 下，升级不会丢东西。
                // 只靠 fangyu-data-root.txt 传递（程序自己认这个文件，优先级高于便携目录），
                // 不改子进程环境：UseShellExecute=false + 只设一个环境变量会让子进程丢掉
                // PATH/TEMP 等必需项，Process.Start 直接失败。
                var dataRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Fangyu", "data");
                Directory.CreateDirectory(dataRoot);
                try { File.WriteAllText(Path.Combine(root, "fangyu-data-root.txt"), dataRoot); } catch { }

                var info = new ProcessStartInfo(exe)
                {
                    WorkingDirectory = root,
                    UseShellExecute = true
                };
                if (args.Length > 0) info.Arguments = JoinArguments(args);
                Process.Start(info);
                return 0;
            }
        }
        catch (Exception ex)
        {
            return Fail("启动失败：" + ex.Message);
        }
    }

    /// <summary>payload 的内容指纹；换版本就换目录，避免新旧文件混在一起。</summary>
    private static string ContentMark(Stream payload)
    {
        using (var sha = SHA256.Create())
        {
            var hash = sha.ComputeHash(payload);
            payload.Position = 0;
            var text = new StringBuilder(12);
            for (var i = 0; i < 6; i++) text.Append(hash[i].ToString("x2"));
            return text.ToString();
        }
    }

    private static string JoinArguments(string[] args)
    {
        var text = new StringBuilder();
        foreach (var arg in args)
        {
            if (text.Length > 0) text.Append(' ');
            if (arg.IndexOf(' ') >= 0 || arg.IndexOf('"') >= 0)
                text.Append('"').Append(arg.Replace("\"", "\\\"")).Append('"');
            else
                text.Append(arg);
        }
        return text.ToString();
    }

    private static int Fail(string message)
    {
        try { MessageBoxW(IntPtr.Zero, message, "方隅", 0x00000010 /* MB_ICONERROR */); } catch { }
        return 1;
    }
}
