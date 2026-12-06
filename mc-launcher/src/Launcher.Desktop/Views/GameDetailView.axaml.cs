using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media;
using Launcher.App.ViewModels;
using Launcher.Desktop.Controls;

namespace Launcher.Desktop.Views;

public sealed partial class GameDetailView:UserControl
{
    private MainViewModel? _model;
    private bool _attached;
    private readonly Dictionary<int,Control> _pages=[];

    public GameDetailView()
    {
        InitializeComponent();
        SizeChanged+=(_,_)=>UpdateCompactLayout();
        // 指示条跟着布局走：标签字重变化会改宽度，LayoutUpdated 是唯一稳定的落点。
        DetailPrimaryTabHost.LayoutUpdated+=(_,_)=>DetailTabIndicator.Follow(DetailPrimaryTabHost);
        AttachedToVisualTree+=(_,_)=>{_attached=true;MotionPreferences.Changed+=MotionChanged;PlayHeaderEntrance();UpdateTab();};
        DetachedFromVisualTree+=(_,_)=>{_attached=false;MotionPreferences.Changed-=MotionChanged;Normalize(DetailHeader);Normalize(OverviewPanel);Normalize(DetailTabHost);};
        DataContextChanged+=(_,_)=>
        {
            if(_model is not null)_model.PropertyChanged-=Changed;
            _model=DataContext as MainViewModel;
            if(_model is not null)_model.PropertyChanged+=Changed;
            UpdateTab();
        };
    }

    private void Changed(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(MainViewModel.DetailTab))UpdateTab();
    }

    private void UpdateCompactLayout()
    {
        var narrow=Bounds.Width is >0 and <800;
        InstanceCoverEditor.IsVisible=!narrow;
        InstancePresentationLayout.ColumnDefinitions=new ColumnDefinitions(narrow?"*,0":"*,180");
    }

    private void UpdateTab()
    {
        if(_model is null)return;
        if(_model.DetailTab==0)DetailTabHost.Content=null;
        else
        {
            if(!_pages.TryGetValue(_model.DetailTab,out var page))
            {
                page=_model.DetailTab switch
                {
                    1=>new InstanceModsView(),
                    2=>new InstanceHistoryView(),
                    3=>new InstanceSettingsView(),
                    5=>new InstanceModpackView(),
                    6=>new InstanceResourcePacksView(),
                    _=>new InstanceDiagnosticsView()
                };
                _pages[_model.DetailTab]=page;
            }
            DetailTabHost.Content=page;
        }
        PlayPanelEntrance();
    }

    /// <summary>标签面板淡入上移（对齐 .tab-panel.in）：只动 Opacity 与 RenderTransform。</summary>
    private void PlayPanelEntrance()
    {
        var active=_model?.IsOverviewTab==true?OverviewPanel:(Control)DetailTabHost;
        Normalize(ReferenceEquals(active,OverviewPanel)?DetailTabHost:OverviewPanel);
        if(!MotionPreferences.Enabled||!_attached){Normalize(active);return;}
        AnimatedContentHost.Move(active,0,1,6,0,MotionTokens.TabPanel,MotionEasing.Entrance);
    }

    /// <summary>页头淡入上移（对齐 .inst-head.in）。</summary>
    private void PlayHeaderEntrance()
    {
        if(!MotionPreferences.Enabled){Normalize(DetailHeader);return;}
        AnimatedContentHost.Move(DetailHeader,0,1,6,0,MotionTokens.TabPanel,MotionEasing.Entrance);
    }

    private void MotionChanged()
    {
        if(MotionPreferences.Enabled)return;
        Normalize(DetailHeader);Normalize(OverviewPanel);Normalize(DetailTabHost);
    }

    private static void Normalize(Control control)
    {
        control.Transitions=null;
        control.Opacity=1;
        control.RenderTransform=new TranslateTransform();
    }
}
