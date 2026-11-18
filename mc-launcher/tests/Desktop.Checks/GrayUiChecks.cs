using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Launcher.App.ViewModels;
using Launcher.Application.Abstractions;
using Launcher.Desktop;
using Launcher.Desktop.Controls;

internal static class GrayUiChecks
{
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd,uint msg,nint wParam,nint lParam);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint{public int X,Y;}
    private sealed class CursorRestore:IDisposable{private readonly NativePoint _point;public CursorRestore()=>GetCursorPos(out _point);public void Dispose()=>SetCursorPos(_point.X,_point.Y);}
    public static async Task Run(MainViewModel model,MainWindow window,TestLauncher launcher,string root,Func<int,Task> wait,bool native)
    {
        var passed=0;void Check(string name,bool ok){if(!ok)throw new InvalidOperationException(name);passed++;Console.WriteLine("PASS "+name);}
        using var cursor=native?new CursorRestore():null;
        T Find<T>(string name)where T:Control=>window.GetVisualDescendants().OfType<T>().Single(x=>x.Name==name);
        void Move(Point point)
        {
            if(!native)window.MouseMove(point);
            else
            {
                var screen=window.PointToScreen(point);SetCursorPos(screen.X,screen.Y);var hwnd=window.TryGetPlatformHandle()!.Handle;
                var packed=(nint)((screen.X&65535)|(screen.Y&65535)<<16);var hit=SendMessage(hwnd,0x84,0,packed);
                if(hit is 8 or 9 or 20)SendMessage(hwnd,0xa0,hit,packed);
                else SendMessage(hwnd,0x200,0,(nint)(((int)(point.X*window.RenderScaling)&65535)|((int)(point.Y*window.RenderScaling)&65535)<<16));
            }
        }
        model.ShowInstancesCommand.Execute(null);model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="smooth");await wait(800);
        model.SelectThemeModeCommand.Execute("dark");await wait(450);
        if(native){window.Activate();await wait(150);}
        var samples=new List<object>();
        foreach(var name in new[]{"HomeNav","RustNav","HeaderTaskButton","ThemeSwitchButton","MaximizeButton","HeaderAccountButton","LaunchButton"})
        {
            var button=Find<Button>(name);var surface=button.GetVisualDescendants().OfType<Border>().Single(x=>x.Name=="Surface");
            Move(new Point(400,60));await wait(220);Move(button.TranslatePoint(new Point(button.Bounds.Width/2,button.Bounds.Height/2),window)!.Value);
            var peak=0;var seen=false;
            for(var i=0;i<24;i++){await wait(10);if(surface.Background is ISolidColorBrush brush&&brush.Color.A>8){peak=Math.Max(peak,brush.Color.G);seen=true;}}
            samples.Add(new{name,peak,seen});Console.WriteLine($"HOVER {name} peak green={peak}, seen={seen}");
            if(native&&name=="MaximizeButton")
            {
                var screen=button.PointToScreen(new Point(button.Bounds.Width/2,button.Bounds.Height/2));
                Check("最大化保留 Windows Snap 原生命中",SendMessage(window.TryGetPlatformHandle()!.Handle,0x84,0,(nint)((screen.X&65535)|(screen.Y&65535)<<16))==9);
            }
            else Check("暗色悬停不经过白色："+name,seen&&peak<160);
            Move(new Point(400,60));await wait(230);
        }
        File.WriteAllText(Path.Combine(root,"dark-hover.json"),JsonSerializer.Serialize(samples,new JsonSerializerOptions{WriteIndented=true}));
        model.SelectedMotion=model.MotionChoices.Single(x=>x.Id=="off");await wait(50);
        var process=new WaitingProcess();launcher.NextProcess=process;
        model.SelectedInstance=model.Instances.First(i=>i.VersionId=="1.21");
        await model.LaunchCommand.ExecuteAsync(null);await wait(100);
        Check("进程创建后继续显示正在启动",launcher.Starts==1&&model.IsSelectedGameStarting&&model.LaunchTitle.Contains("正在启动")&&!model.IsBusy);
        var buttonLaunch=Find<Button>("LaunchButton");var spinner=buttonLaunch.GetVisualDescendants().OfType<FeedbackIcon>().Single(x=>x.Name=="LabelSpinner");
        Check("启动文字和旋转图标同时保留",spinner.IsVisible&&buttonLaunch.GetVisualDescendants().OfType<IconLabel>().Single().Text=="正在启动…");
        Check("等待窗口时阻止重复启动",!model.LaunchCommand.CanExecute(null));
        var entry=model.LibraryEntries.Single(i=>i.Instance.InstanceId==model.SelectedInstance!.InstanceId);Check("实例列表同步启动状态",entry.IsStarting);
        var launching=model.SelectedInstance;model.SelectedInstance=model.Instances.First(i=>i.InstanceId!=launching.InstanceId);Check("切换实例不会错误继承启动状态",!model.IsSelectedGameStarting);model.SelectedInstance=launching;
        Check("返回启动中的实例恢复等待状态",model.IsSelectedGameStarting);
        process.Window=true;await wait(350);Check("可见游戏窗口出现后恢复启动按钮",!model.IsSelectedGameStarting&&model.LaunchTitle=="启动游戏"&&!entry.IsStarting);
        process.Exit();await wait(100);
        var exited=new WaitingProcess();launcher.NextProcess=exited;await model.LaunchCommand.ExecuteAsync(null);exited.Exit();await wait(350);
        Check("未出现窗口便退出也会清除等待状态",!model.IsSelectedGameStarting);
        model.OpenHorizonCommand.Execute(null);await wait(100);
        Check("Java 和 Rust 独立主导航",model.IsHorizonPage&&!model.IsLibraryPage&&Find<Button>("RustNav").Classes.Contains("active")&&!Find<Button>("LibraryNav").Classes.Contains("active"));
        Check("Java 页移除旧 Rust 跳转按钮",!window.GetVisualDescendants().OfType<Button>().Any(b=>b.Name=="LibraryHorizonEntry"));
        using(var bitmap=new RenderTargetBitmap(new PixelSize((int)window.ClientSize.Width,(int)window.ClientSize.Height),new Vector(96,96))){bitmap.Render(window);bitmap.Save(Path.Combine(root,"rust-workspace-dark.png"),PngBitmapEncoderOptions.Default);}
        Console.WriteLine($"{passed} gray UI checks passed");
    }
    private sealed class WaitingProcess:IGameProcess
    {
        private readonly TaskCompletionSource<int> _exit=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Window;public int Id=>4876;public bool HasExited=>_exit.Task.IsCompleted;public bool TryShowWindow()=>Window;
        public Task<int> WaitForExitAsync(CancellationToken ct=default)=>_exit.Task;public void Exit()=>_exit.TrySetResult(0);public void Kill()=>Exit();public void Dispose(){}
    }
}
