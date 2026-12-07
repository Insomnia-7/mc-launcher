using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Launcher.Desktop.Controls;

/// <summary>
/// 60×20 的延迟微折线。固定长度环形缓冲，只有 Sample 真的变了才追加一个点并重绘；
/// 不订阅任何定时器，所以没有数据变化时零开销。
/// </summary>
public sealed class LatencySparkline : Control
{
    public const int Capacity = 12;

    private readonly double[] _ring = new double[Capacity];
    private int _head;
    private int _count;

    public static readonly StyledProperty<double?> SampleProperty = AvaloniaProperty.Register<LatencySparkline, double?>(nameof(Sample));
    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<LatencySparkline, IBrush?>(nameof(Stroke));
    public static readonly StyledProperty<double> StrokeThicknessProperty = AvaloniaProperty.Register<LatencySparkline, double>(nameof(StrokeThickness), 1.7);

    /// <summary>最新一次实测延迟（毫秒）。null 表示当前没有有效样本。</summary>
    public double? Sample { get => GetValue(SampleProperty); set => SetValue(SampleProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public double StrokeThickness { get => GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }

    /// <summary>已缓存的样本数（测试与自检用）。</summary>
    public int SampleCount => _count;

    static LatencySparkline() => AffectsRender<LatencySparkline>(SampleProperty, StrokeProperty, StrokeThicknessProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SampleProperty) return;
        if (change.NewValue is not double value)
        {
            // 样本被清空（换了检测目标 / 检测失败）：缓冲一起清掉，别留一条过期折线。
            _count = 0;
            _head = 0;
            InvalidateVisual();
            return;
        }
        // 数据变化才重绘：这里只在一个新样本到达时写入环形缓冲。
        _ring[_head] = value;
        _head = (_head + 1) % Capacity;
        if (_count < Capacity) _count++;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0 || _count == 0) return;
        var brush = Stroke ?? Brushes.Gray;
        var pen = new Pen(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        const double padding = 2.5;
        var usableWidth = Math.Max(1, width - padding * 2);
        var usableHeight = Math.Max(1, height - padding * 2);

        if (_count == 1)
        {
            var y = height / 2;
            context.DrawLine(pen, new Point(padding, y), new Point(width - padding, y));
            return;
        }

        var min = double.MaxValue;
        var max = double.MinValue;
        for (var i = 0; i < _count; i++)
        {
            var value = _ring[(_head - _count + i + Capacity) % Capacity];
            if (value < min) min = value;
            if (value > max) max = value;
        }

        var geometry = new StreamGeometry();
        using (var sink = geometry.Open())
        {
            for (var i = 0; i < _count; i++)
            {
                var value = _ring[(_head - _count + i + Capacity) % Capacity];
                var x = padding + usableWidth * i / (_count - 1);
                var y = height - padding - (max - min < 0.0001 ? 0.5 : (value - min) / (max - min)) * usableHeight;
                if (i == 0) sink.BeginFigure(new Point(x, y), false);
                else sink.LineTo(new Point(x, y));
            }
        }
        context.DrawGeometry(null, pen, geometry);
    }
}
