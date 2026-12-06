using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media.Transformation;
using Avalonia.VisualTree;

namespace Launcher.Desktop.Controls;

/// <summary>
/// 顶部标签的滑动下划线。位置与宽度瞬时落位，位移与宽度变化只走 RenderTransform
/// （大纲 §6：布局动画只许侧边栏一处），因此宽度用 scaleX、原点固定在左中。
/// </summary>
public sealed class TabIndicator:Border
{
    private bool? _animated;
    private Button? _target;

    /// <summary>把下划线对到 host 里第一个带 active 类的可见按钮；没有激活项时隐藏。</summary>
    public void Follow(Control host)
    {
        var button=host.GetVisualDescendants().OfType<Button>().FirstOrDefault(b=>b.IsEffectivelyVisible&&b.Classes.Contains("active"));
        if(button is null){IsVisible=false;_target=null;return;}
        if(button.TranslatePoint(new Point(),host) is not {} position||button.Bounds.Width<=0)return;
        IsVisible=true;
        var animated=MotionPreferences.Enabled;
        if(_animated!=animated)
        {
            _animated=animated;
            Transitions=animated?new Transitions
            {
                new TransformOperationsTransition{Property=RenderTransformProperty,Duration=MotionTokens.TabIndicator,Easing=MotionEasing.Entrance}
            }:null;
        }
        var moved=_target is not null&&!ReferenceEquals(_target,button);
        var target=new Thickness(position.X,0,0,0);
        RenderTransformOrigin=new RelativePoint(0,0.5,RelativeUnit.Relative);
        if(moved&&animated&&Width>0)
        {
            var dx=Margin.Left-target.Left;
            var scale=Width/button.Bounds.Width;
            Transitions=null;
            RenderTransform=TransformOperations.Parse(FormattableString.Invariant($"translate({dx}px,0px) scale({scale},1)"));
            Width=button.Bounds.Width;Margin=target;
            Transitions=new Transitions{new TransformOperationsTransition{Property=RenderTransformProperty,Duration=MotionTokens.TabIndicator,Easing=MotionEasing.Entrance}};
            RenderTransform=TransformOperations.Identity;
        }
        else
        {
            Width=button.Bounds.Width;Margin=target;
            RenderTransform=TransformOperations.Identity;
        }
        _target=button;
    }
}
