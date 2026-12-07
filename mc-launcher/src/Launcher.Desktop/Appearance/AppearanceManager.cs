using System.IO;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Launcher.Application.Settings;
using BitmapSource = Avalonia.Media.Imaging.Bitmap;

namespace Launcher.App.Appearance;

public sealed class AppearanceManager : IDisposable
{
    private readonly string _directory;
    private readonly IResourceDictionary _resources;
    private readonly Dictionary<string, SolidColorBrush> _brushes = new(StringComparer.Ordinal);
    private IPlatformSettings? _platformSettings;
    private bool _disposed;

    public string DataDirectory => _directory;
    public string ImageDirectory => Path.Combine(_directory, "appearance-data");
    public bool IsEffectiveLight { get; private set; }
    public event Action? SystemThemeChanged;

    public AppearanceManager(string directory, IResourceDictionary resources)
    {
        _directory = directory;
        _resources = resources;
        _platformSettings = Avalonia.Application.Current?.PlatformSettings;
        if (_platformSettings is not null)
            _platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
    }

    public AppearanceSettings Read() => AppearanceStore.Read(_directory);

    public bool IsSystemLight() =>
        _platformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Light;

    private void OnPlatformColorValuesChanged(object? sender, PlatformColorValues e) =>
        Dispatcher.UIThread.Post(() => SystemThemeChanged?.Invoke());

    public void Apply(ThemeDefinition theme) => Apply(theme, animate: true);

    public void Apply(ThemeDefinition theme, bool animate)
    {
        var colors = ThemeCatalog.Resolve(theme);
        var duration = animate && Launcher.Desktop.MotionPreferences.Enabled
            ? Launcher.Desktop.MotionTiming.Theme
            : TimeSpan.Zero;

        foreach (var pair in colors)
            SetBrush(pair.Key, Color.Parse(pair.Value), duration);

        var bg = Color.Parse(colors["BgBrush"]);
        var light = (bg.R + bg.G + bg.B) > 420;
        IsEffectiveLight = light;

        SetBrush("PressedBrush", Color.Parse(light ? "#E1E4EB" : "#303642"), duration);
        SetBrush("BorderSubtleBrush", Color.Parse(light ? "#E8EAF0" : "#22262E"), duration);
        SetBrush("DividerBrush", Color.Parse(light ? "#DDE1E9" : "#2E333E"), duration);
        // 强调色的半透明变体：侧栏选中 pill 用 10% 底 + 28% 描边（盖在导航项 hover 灰底之上）。
        var accentBase = Color.Parse(colors["AccentBrush"]);
        SetBrush("AccentSoftBrush", Color.FromArgb(0x1A, accentBase.R, accentBase.G, accentBase.B), duration);
        SetBrush("AccentLineBrush", Color.FromArgb(0x47, accentBase.R, accentBase.G, accentBase.B), duration);
        SetBrush("DisabledTextBrush", Color.Parse(light ? "#9CA3AF" : "#5B6170"), duration);
        SetBrush("NavSelectedBrush", Color.Parse(colors["SelectedBrush"]), duration);
        SetBrush("NavAccentBrush", Color.Parse(colors["AccentBrush"]), duration);
        SetBrush("AccentStrongBrush", Color.Parse(colors["AccentBrush"]), duration);
        SetBrush("AccentStrongSoftBrush", Color.Parse(colors["SelectedBrush"]), duration);
        SetBrush("DangerFillBrush", Color.Parse(light ? "#C93B4B" : "#D14755"), duration);
        SetBrush("DangerFillHoverBrush", Color.Parse(light ? "#B2303F" : "#BA3947"), duration);
        SetBrush("MicaShellTintBrush", Color.Parse(light ? "#ECF7F8FA" : "#E6101114"), duration);
        SetBrush("MicaSidebarBrush", Color.Parse(light ? "#E6F1F2F5" : "#DE14161B"), duration);
        SetBrush("PrimaryTextBrush", Colors.White, TimeSpan.Zero);
        var hover=Color.Parse(colors["HoverBrush"]);
        SetBrush("ClearHoverBrush",Color.FromArgb(0,hover.R,hover.G,hover.B),TimeSpan.Zero);

        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;

        SetBrush("PrimaryFillBrush", Color.Parse(colors["AccentFillBrush"]), duration);
        SetBrush("PrimaryHoverBrush", Color.Parse(colors["AccentHoverBrush"]), duration);

        // Submenus are hosted in separate popup roots. Share the live palette brushes
        // with Fluent's popup resources, including while a theme transition is running.
        _resources["MenuFlyoutPresenterBackground"] = _brushes["CardBrush"];
        _resources["MenuFlyoutPresenterBorderBrush"] = _brushes["LineBrush"];
        _resources["ComboBoxDropDownBackground"] = _brushes["CardBrush"];
        _resources["ComboBoxDropDownBorderBrush"] = _brushes["LineBrush"];
        _resources["TextControlBackgroundFocused"] = _brushes["CardBrush"];
        _resources["TextControlBackgroundPointerOver"] = _brushes["HoverBrush"];
        _resources["RepeatButtonBackgroundPointerOver"] = _brushes["HoverBrush"];
        _resources["RepeatButtonBackgroundPressed"] = _brushes["SelectedBrush"];

        var text = Color.Parse(colors["TextBrush"]);
        var accent = Color.Parse(colors["AccentBrush"]);
        _resources["GlassEdgeBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new(Color.FromArgb(48, text.R, text.G, text.B), 0),
                new(Color.FromArgb(14, text.R, text.G, text.B), 0.6),
                new(Color.FromArgb(28, text.R, text.G, text.B), 1)
            ]
        };
        _resources["BackdropGlowBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = [new(Color.FromArgb(20, accent.R, accent.G, accent.B), 0), new(Colors.Transparent, 0.65)]
        };
    }

    private void SetBrush(string key, Color target, TimeSpan duration)
    {
        if (!_brushes.TryGetValue(key, out var brush))
        {
            brush = new SolidColorBrush(target);
            _brushes[key] = brush;
            _resources[key] = brush;
            return;
        }
        brush.Transitions = duration > TimeSpan.Zero
            ? [new ColorTransition { Property = SolidColorBrush.ColorProperty, Duration = duration, Easing = Launcher.Desktop.MotionEasing.Linear }]
            : null;
        brush.Color = target;
    }

    public static BitmapSource Decode(byte[] bytes)
    {
        if (bytes.Length > 24 * 1024 * 1024) throw new ArgumentException("壁纸不能超过 24 MB。");
        using var stream = new MemoryStream(bytes);
        return Bitmap.DecodeToWidth(stream, 1600);
    }

    public async Task<BitmapSource?> LoadWallpaperAsync(AppearanceSettings settings)
    {
        if (settings.WallpaperFile is null) return null;
        var path = Path.Combine(ImageDirectory, settings.Validate().WallpaperFile!);
        if (!File.Exists(path)) return null;
        return await Task.Run(() =>
        {
            if (new FileInfo(path).Length > 24 * 1024 * 1024) throw new ArgumentException("壁纸不能超过 24 MB。");
            return Decode(File.ReadAllBytes(path));
        });
    }

    public async Task<(AppearanceSettings Settings, BitmapSource Image)> ImportWallpaperAsync(string source, AppearanceSettings settings)
    {
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp")) throw new ArgumentException("请选择 PNG、JPG 或 BMP 图片。");
        var bytes = await Task.Run(() =>
        {
            if (new FileInfo(source).Length > 24 * 1024 * 1024) throw new ArgumentException("壁纸不能超过 24 MB。");
            return File.ReadAllBytes(source);
        });
        var image = await Task.Run(() => Decode(bytes));
        Directory.CreateDirectory(ImageDirectory);
        var name = Guid.NewGuid().ToString("N") + extension;
        var path = Path.Combine(ImageDirectory, name);
        var next = settings with { WallpaperFile = name };
        try { await File.WriteAllBytesAsync(path, bytes); AppearanceStore.Write(_directory, next); }
        catch { if (File.Exists(path)) File.Delete(path); throw; }
        DeleteWallpaper(settings.WallpaperFile);
        return (next, image);
    }

    public void DeleteWallpaper(string? name)
    {
        if (name is null) return;
        try { var valid = new AppearanceSettings(WallpaperFile: name).Validate(); File.Delete(Path.Combine(ImageDirectory, valid.WallpaperFile!)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_platformSettings is not null)
        {
            _platformSettings.ColorValuesChanged -= OnPlatformColorValuesChanged;
            _platformSettings = null;
        }
    }
}
