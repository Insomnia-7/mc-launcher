using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Launcher.Desktop.Controls;

/// <summary>
/// 三态状态点（绿 / 黄 / 红）。颜色由外部样式用 DynamicResource 注入，
/// 控件本身不查主题字典，所以换肤时不需要重建。
/// </summary>
public sealed class StatusDot : Control
{
    public static readonly StyledProperty<string?> StateProperty = AvaloniaProperty.Register<StatusDot, string?>(nameof(State));
    public static readonly StyledProperty<IBrush?> OkBrushProperty = AvaloniaProperty.Register<StatusDot, IBrush?>(nameof(OkBrush));
    public static readonly StyledProperty<IBrush?> WarnBrushProperty = AvaloniaProperty.Register<StatusDot, IBrush?>(nameof(WarnBrush));
    public static readonly StyledProperty<IBrush?> BadBrushProperty = AvaloniaProperty.Register<StatusDot, IBrush?>(nameof(BadBrush));

    /// <summary>ok / warn / bad；其它值按 bad 处理。</summary>
    public string? State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public IBrush? OkBrush { get => GetValue(OkBrushProperty); set => SetValue(OkBrushProperty, value); }
    public IBrush? WarnBrush { get => GetValue(WarnBrushProperty); set => SetValue(WarnBrushProperty, value); }
    public IBrush? BadBrush { get => GetValue(BadBrushProperty); set => SetValue(BadBrushProperty, value); }

    static StatusDot() => AffectsRender<StatusDot>(StateProperty, OkBrushProperty, WarnBrushProperty, BadBrushProperty);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        var brush = State switch
        {
            "ok" => OkBrush,
            "warn" => WarnBrush,
            "bad" => BadBrush,
            _ => null
        };
        // 「none」（待机）不画点：演示稿在待机时状态点无色。
        if (brush is null) return;
        var radius = Math.Min(width, height) / 2;
        var center = new Point(width / 2, height / 2);
        // 外圈光晕对应演示稿的 box-shadow 0 0 0 3px rgba(...)，用同色 16% 画一层椭圆。
        if (brush is ISolidColorBrush solid)
        {
            var halo = new SolidColorBrush(Color.FromArgb(41, solid.Color.R, solid.Color.G, solid.Color.B));
            context.DrawEllipse(halo, null, center, radius + 3, radius + 3);
        }
        context.DrawEllipse(brush, null, center, radius, radius);
    }
}
