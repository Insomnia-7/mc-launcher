using Avalonia.Controls;

namespace Launcher.Desktop;

public sealed partial class MainWindow
{
    private void UpdateShellMaterialPreference()
    {
        // A uses stable opaque surfaces; material effects must not tint text or instance content.
        WindowTransparencyLevel[] levels = [WindowTransparencyLevel.None];
        if (!TransparencyLevelHint.SequenceEqual(levels)) TransparencyLevelHint = levels;
        UpdateWallpaperClass();
        UpdateShellMaterialState();
    }

    /// <summary>默认是平面浅色外壳；只有用户自定义了壁纸，标题栏与侧栏才透出背景。</summary>
    private void UpdateWallpaperClass() => Classes.Set("wallpaper-on", _model?.HasCustomWallpaper == true);

    private void UpdateShellMaterialState() => Classes.Set("mica",
        OperatingSystem.IsWindows() && _model?.HasCustomWallpaper != true &&
        (ActualTransparencyLevel == WindowTransparencyLevel.Mica || ActualTransparencyLevel == WindowTransparencyLevel.AcrylicBlur));
}
