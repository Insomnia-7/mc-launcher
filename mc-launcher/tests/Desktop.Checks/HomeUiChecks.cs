using System.Diagnostics;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.ViewModels;
using Launcher.Application.Abstractions;
using Launcher.Application.Settings;
using Launcher.Desktop;
using Launcher.Desktop.Controls;
using Launcher.Desktop.Views;

internal static class HomeUiChecks
{
    /// <summary>可控游戏进程：让「启动中 / 运行中」两态能被确定性地观察到。</summary>
    private sealed class ControllableProcess : IGameProcess
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ShowWindow { get; set; }
        public bool CanCloseNormally { get; set; }
        public bool CloseRequested { get; private set; }
        public int Id => 4242;
        public bool HasExited { get; private set; }
        /// <summary>「停止」命令是否真的杀到了这个进程。</summary>
        public bool Killed { get; private set; }
        public Task<int> WaitForExitAsync(CancellationToken ct = default) => _exit.Task;
        public bool TryShowWindow() => ShowWindow;
        public bool TryRequestClose()
        {
            CloseRequested = true;
            if (!CanCloseNormally) return false;
            Exit();
            return true;
        }
        public void Kill() { Killed = true; Exit(0); }
        public void Dispose() { }
        public void Exit(int code = 0) { HasExited = true; _exit.TrySetResult(code); }
    }

    public static void Run(MainViewModel model, MainWindow window, MultiplayerFixture multiplayer, TestLauncher launcher,
        Action<int> pump, Action<string,bool> check, Action<string,bool> capture, Action<Control> click, Func<int> requests, string root)
    {
        T Find<T>(string name) where T:Control => window.GetVisualDescendants().OfType<T>().Single(c=>c.Name==name);
        void Wait(Task task){var clock=Stopwatch.StartNew();while(!task.IsCompleted && clock.ElapsedMilliseconds<15000)pump(10);if(!task.IsCompleted)throw new TimeoutException();task.GetAwaiter().GetResult();pump(100);}
        void PumpUntil(Func<bool> condition,int timeout=10000){var clock=Stopwatch.StartNew();while(!condition() && clock.ElapsedMilliseconds<timeout)pump(10);}
        Button Chip(string host,string label)=>Find<Control>(host).GetVisualDescendants().OfType<Button>().First(b=>b.Content as string==label);
        // 首页现在比首屏高，靠近底部的控件先滚进视口再点，否则点击坐标落在窗口外。
        void ClickVisible(Control control){control.BringIntoView();pump(160);click(control);}
        Control Row(LibraryEntry entry)=>Find<ItemsControl>("HomeInstancesList").ContainerFromItem(entry)!;
        Button RowCheck(LibraryEntry entry)=>Row(entry).GetVisualDescendants().OfType<Button>().First(b=>b.Classes.Contains("row-check"));
        Button RowMore(LibraryEntry entry)=>Row(entry).GetVisualDescendants().OfType<Button>().First(b=>b.Classes.Contains("row-more"));
        Grid RowGrid(LibraryEntry entry)=>Row(entry).GetVisualDescendants().OfType<Grid>().First(g=>g.Classes.Contains("home-row"));
        void Press(Key key,RawInputModifiers modifiers,PhysicalKey physical){window.KeyPress(key,modifiers,physical,null);window.KeyRelease(key,modifiers,physical,null);pump(60);}
        void FocusHome()=>Find<ScrollViewer>("HomeScroll").Focus(NavigationMethod.Tab);
        LibraryEntry Live(string id)=>model.HomeEntries.First(e=>e.Instance.InstanceId==id);

        var host=Find<AnimatedContentHost>("PageHost");var home=host.Content;

        // ── 入口与外壳 ───────────────────────────────────────────────────────
        check("默认进入真实首页并显示主页标题",model.IsHomePage && home is HomeView && Find<TextBlock>("TitleEdition").Text=="Minecraft 启动器");
        check("主页导航连接命令并成为唯一选中入口",Find<Button>("HomeNav").Command==model.ShowHomeCommand && Find<Button>("HomeNav").Classes.Contains("active") && !Find<Button>("LibraryNav").Classes.Contains("active"));
        check("首页不主动扫描联机或发起联网请求",requests()==0 && multiplayer.Scans==0 && multiplayer.Queries==0);

        // ── 区块存在性：演示稿首页的六段结构（动效规格卡已按要求移除） ─────────
        var blockNames=new[]{"HomeHeroBanner","HomeCommandBar","HomeCurrentInstanceCard","HomeNetworkStatusCard","HomeInstancesCard","HomeShortcutsCard"};
        var blockTops=blockNames.Select(n=>Find<Border>(n).TranslatePoint(default,Find<Grid>("HomeLayout"))!.Value.Y).ToArray();
        check("首页按演示稿顺序排出六个区块",blockTops.Zip(blockTops.Skip(1),(a,b)=>b>a).All(x=>x));
        check("首页不再包含动效规格卡",!home.GetVisualDescendants().OfType<Border>().Any(b=>b.Name=="HomeMotionSpecCard"));
        var hero=Find<Border>("HomeHeroBanner");
        check("横幅是 96px 圆角卡片并带淡化背景图",hero.Bounds.Height==96 && hero.CornerRadius.TopLeft==14 &&
            hero.GetVisualDescendants().OfType<Image>().Count()==1);
        check("横幅文案改为「专注于更好的MC体验」与「稳定 · 流畅 · 轻量」",
            Find<TextBlock>("HomeHeroTitle").Text=="专注于更好的MC体验" &&
            Find<TextBlock>("HomeHeroSubtitle").Text=="稳定 · 流畅 · 轻量");

        // ── 面包屑：游戏库 › 全部实例，位于命令条上方 ─────────────────────────
        var crumbs=Find<Border>("HomeBreadcrumbs").GetVisualDescendants().OfType<TextBlock>().ToArray();
        check("面包屑给出游戏库 › 全部实例且当前项用正文色",
            crumbs.Select(t=>t.Text).SequenceEqual(new[]{"游戏库","›","全部实例"}) &&
            Find<TextBlock>("HomeBreadcrumbCurrent").FontWeight==FontWeight.SemiBold &&
            crumbs[2].Foreground is ISolidColorBrush { Color: var curCrumb } && crumbs[0].Foreground is ISolidColorBrush { Color: var rootCrumb } && curCrumb!=rootCrumb);
        check("面包屑行排在命令条上方",Find<Border>("HomeBreadcrumbs").TranslatePoint(default,Find<Grid>("HomeLayout"))!.Value.Y<
            Find<Border>("HomeCommandBar").TranslatePoint(default,Find<Grid>("HomeLayout"))!.Value.Y);

        // ── 命令条 ──────────────────────────────────────────────────────────
        check("命令条提供搜索框与 Ctrl K 提示",Find<TextBox>("HomeSearchBox").PlaceholderText=="搜索或输入命令" && Find<Button>("HomeCommandHint").Content is TextBlock { Text: "Ctrl K" });
        check("搜索框由紫色描边包围",Find<Border>("HomeSearchField") is { BorderThickness.Top: 1.5 } field &&
            field.BorderBrush is ISolidColorBrush { Color: var searchBorder } &&
            searchBorder==((ISolidColorBrush)Avalonia.Application.Current!.FindResource("AccentBrush")!).Color &&
            field.BoxShadow.Count==1);
        check("筛选胶囊为全部/原版/Fabric/Forge/NeoForge/Quilt",Find<ItemsControl>("HomeFilterChips").GetVisualDescendants().OfType<Button>().Select(b=>b.Content as string)
            .SequenceEqual(new[]{"全部","原版","Fabric","Forge","NeoForge","Quilt"}));
        check("视图切换改成图标按钮而密度切换保留文字",
            Find<Border>("HomeViewSwitch").GetVisualDescendants().OfType<Button>().Select(b=>b.GetVisualDescendants().OfType<UiIcon>().Single().Kind)
                .SequenceEqual(new[]{"ActionTable","ActionCards"}) &&
            Find<Border>("HomeViewSwitch").GetVisualDescendants().OfType<Button>().All(b=>b.Content is not string && b.Classes.Contains("icon-seg")) &&
            Find<Border>("HomeViewSwitch").GetVisualDescendants().OfType<Button>().Select(b=>b.CommandParameter as string).SequenceEqual(new[]{"table","cards"}) &&
            Find<Border>("HomeDensitySwitch").GetVisualDescendants().OfType<Button>().Select(b=>b.Content as string).SequenceEqual(new[]{"舒适","紧凑"}));
        click(Find<Button>("HomeCommandHint"));pump(60);
        var palette=Find<CommandPalette>("CommandPalette");
        check("点击 Ctrl K 提示打开命令面板",palette.IsOpen&&Find<TextBox>("PaletteInput").IsFocused);
        palette.Close();pump(60);

        // ── 列表数据与选择 ──────────────────────────────────────────────────
        check("实例表格来自完整真实库",model.HomeEntries.Count==12 && Find<ItemsControl>("HomeInstancesList").ItemCount==12 && ReferenceEquals(Find<ItemsControl>("HomeInstancesList").ItemsSource,model.HomeVisibleEntries));
        var first=model.HomeVisibleEntries[0];var second=model.HomeVisibleEntries[1];var third=model.HomeVisibleEntries[2];
        var firstId=first.Instance.InstanceId;var secondId=second.Instance.InstanceId;
        model.SelectHomeRowCommand.Execute(third);pump(120);
        check("选行同步主启动实例",model.SelectedInstance?.InstanceId==third.Instance.InstanceId && ReferenceEquals(model.SelectedHomeEntry,third) && third.IsHomeCurrent);
        check("选中行有滑动高亮块且高度跟随密度",Find<Border>("HomeRowHighlight").Opacity==1 && Find<Border>("HomeRowHighlight").Height==model.HomeRowHeight);
        model.LibraryQuery="不会命中的搜索条件";pump(80);
        check("实例页搜索不隐藏首页可启动实例",model.LibraryEntries.Count==0 && model.HomeEntries.Count==12 && Find<ItemsControl>("HomeInstancesList").ItemCount==12);
        ClickVisible(Find<Button>("HomeAllInstances"));
        check("全部实例进入原完整管理页并保留其筛选",model.IsLibraryPage && model.LibraryEntries.Count==0 && host.Content is LibraryView);
        model.ShowHomeCommand.Execute(null);pump(250);
        check("返回复用首页并保留所选实例",ReferenceEquals(home,host.Content) && model.SelectedInstance?.InstanceId==third.Instance.InstanceId);
        model.LibraryQuery="";pump(60);

        // ── 搜索 / 筛选 / 空状态 ────────────────────────────────────────────
        model.HomeSearchText="1.21.1";pump(80);
        check("搜索按名称实时过滤且全部命中关键词",model.HomeVisibleEntries.Count is >0 and <12 &&
            model.HomeVisibleEntries.All(e=>(e.Name+" "+e.VersionBadgeText+" "+e.LoaderBadgeText).Contains("1.21.1",StringComparison.OrdinalIgnoreCase)));
        model.HomeSearchText="zzz-没有这个实例";pump(80);
        check("无结果时显示空状态与清除筛选",model.HomeVisibleEntries.Count==0 && Find<StackPanel>("HomeEmptyState").IsVisible && Find<Button>("HomeClearFilters").IsVisible);
        ClickVisible(Find<Button>("HomeClearFilters"));pump(80);
        check("清除筛选恢复全部实例",model.HomeSearchText.Length==0 && model.HomeLoaderFilter=="all" && model.HomeVisibleEntries.Count==12);
        click(Chip("HomeFilterChips","Fabric"));pump(80);
        check("加载器筛选生效并进入空状态",model.HomeLoaderFilter=="Fabric" && model.HomeVisibleEntries.Count==0 && Find<StackPanel>("HomeEmptyState").IsVisible);
        click(Chip("HomeFilterChips","原版"));pump(80);
        check("原版筛选命中全部真实实例",model.HomeLoaderFilter=="原版" && model.HomeVisibleEntries.Count==12 && Chip("HomeFilterChips","原版").Classes.Contains("active"));
        click(Chip("HomeFilterChips","全部"));pump(80);

        // ── 排序 / 密度 / 视图 ──────────────────────────────────────────────
        check("默认按名称升序",model.HomeSortKey=="name" && !model.HomeSortDescending &&
            model.HomeVisibleEntries.Zip(model.HomeVisibleEntries.Skip(1),(a,b)=>string.Compare(a.Name,b.Name,StringComparison.CurrentCultureIgnoreCase)<=0).All(x=>x));
        click(Find<Button>("HomeSortName"));pump(80);
        check("再次点击名称列切到降序且箭头旋转",model.HomeSortDescending && Find<Button>("HomeSortName").Classes.Contains("desc") &&
            model.HomeVisibleEntries.Zip(model.HomeVisibleEntries.Skip(1),(a,b)=>string.Compare(a.Name,b.Name,StringComparison.CurrentCultureIgnoreCase)>=0).All(x=>x));
        click(Find<Button>("HomeSortSize"));pump(80);
        check("占用列按真实字节数排序且无数据时显示占位",model.HomeSortKey=="size" && Find<Button>("HomeSortSize").Classes.Contains("active") &&
            model.HomeVisibleEntries.All(e=>e.SizeBytes is null ? e.SizeText=="—" : e.SizeText.Length>0) &&
            model.HomeVisibleEntries.Zip(model.HomeVisibleEntries.Skip(1),(a,b)=>b.SizeKey<=a.SizeKey).All(x=>x));
        click(Find<Button>("HomeSortLast"));pump(80);
        check("上次游玩列可排序",model.HomeSortKey=="last" && Find<Button>("HomeSortLast").Classes.Contains("active"));

        // ── 相对时间 / 占用文案 / 加载器徽标配色 / 表格页脚 ─────────────────
        var now=new DateTimeOffset(new DateTime(2026,1,15,12,0,0,DateTimeKind.Local));
        check("上次游玩改用演示稿的相对时间",
            LibraryEntry.FormatRelativeTime(null,now)=="—" && LibraryEntry.FormatRelativeTime(now.AddSeconds(-30),now)=="刚刚" &&
            LibraryEntry.FormatRelativeTime(now.AddMinutes(-5),now)=="5 分钟前" && LibraryEntry.FormatRelativeTime(now.AddHours(-3),now)=="3 小时前" &&
            LibraryEntry.FormatRelativeTime(now.AddDays(-1),now)=="昨天" && LibraryEntry.FormatRelativeTime(now.AddDays(-4),now)=="4 天前" &&
            LibraryEntry.FormatRelativeTime(now.AddDays(-70),now)=="2 个月前" &&
            model.HomeEntries.Where(e=>e.LastPlayed is not null).All(e=>(e.LastPlayedText is "刚刚" or "1 分钟前" or "1 小时前" or "昨天") || e.LastPlayedText.EndsWith("前",StringComparison.Ordinal)));
        check("占用文案按字节格式化",
            LibraryEntry.FormatSize((long)(5.4*1024*1024*1024))=="5.4 GB" && LibraryEntry.FormatSize(812L*1024*1024)=="812 MB" &&
            LibraryEntry.FormatSize(96L*1024)=="96 KB" && LibraryEntry.FormatSize(12)=="12 B");
        check("加载器徽标每种加载器一个底色且未知加载器用中性色",
            new[]{"Fabric","Forge","NeoForge","Quilt","原版"}.Select(LibraryEntry.LoaderBadgeBackgroundFor).Distinct().Count()==5 &&
            new[]{"Fabric","Forge","NeoForge","Quilt","原版"}.Select(LibraryEntry.LoaderBadgeForegroundFor).Distinct().Count()==5 &&
            LibraryEntry.LoaderBadgeBackgroundFor("整合包")==LibraryEntry.LoaderBadgeBackgroundFor("未知加载器") &&
            LibraryEntry.LoaderBadgeBackgroundFor("NeoForge")!=LibraryEntry.LoaderBadgeBackgroundFor("Forge") &&
            first.LoaderBadgeText=="原版" && ReferenceEquals(first.LoaderBadgeBackground,LibraryEntry.LoaderBadgeBackgroundFor("原版")) &&
            Row(first).GetVisualDescendants().OfType<Border>().Any(b=>b.Classes.Contains("loader-badge") && ReferenceEquals(b.Background,first.LoaderBadgeBackground)));
        check("表格底部不再保留键位提示页脚",
            window.GetVisualDescendants().OfType<Border>().All(b=>b.Name!="HomeTableFooter") &&
            Find<Border>("HomeInstancesCard").GetVisualDescendants().OfType<TextBlock>().All(t=>t.Text!="↑ ↓ 选行" && t.Text!="Enter 启动"));

        // ── 占用列接真实大小：后台异步统计 + 目录时间缓存 ────────────────────
        var sizeRoot=Path.Combine(model.GameRoot,"instances",first.Instance.InstanceId);
        var sizeFile=Path.Combine(sizeRoot,".minecraft","mods","size-fixture.jar");
        Directory.CreateDirectory(Path.GetDirectoryName(sizeFile)!);
        File.WriteAllBytes(sizeFile,new byte[3*1024*1024]);
        var expectedBytes=new FileInfo(sizeFile).Length;
        model.RefreshHomeEntrySizes();
        PumpUntil(()=>Live(firstId).SizeBytes is not null,8000);
        check("占用列显示后台统计出的真实目录大小",Live(firstId).SizeBytes==expectedBytes && Live(firstId).SizeText=="3 MB" &&
            Row(first).GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="3 MB"));
        File.Delete(sizeFile);
        model.RefreshHomeEntrySizes();pump(200);
        check("占用大小按目录路径与最后写入时间走内存缓存（不重扫）",Live(firstId).SizeBytes==expectedBytes);
        model.SetHomeDensityCommand.Execute("dense");pump(120);
        check("紧凑密度把行高压到 36",model.HomeRowHeight==36 && RowGrid(first).Bounds.Height==36);
        model.SetHomeDensityCommand.Execute("comfort");pump(120);
        check("舒适密度恢复 44 行高",model.HomeRowHeight==44 && RowGrid(first).Bounds.Height==44);
        model.SetHomeViewModeCommand.Execute("cards");pump(120);
        check("卡片视图替换表格视图",model.HomeIsCardsView && Find<ItemsControl>("HomeCardsList").IsVisible && !Find<ItemsControl>("HomeInstancesList").IsVisible && Find<Border>("HomeRowHighlight").Opacity==0);
        model.SetHomeViewModeCommand.Execute("table");pump(120);
        check("切回表格视图",model.HomeIsTableView && Find<ItemsControl>("HomeInstancesList").IsVisible && !Find<ItemsControl>("HomeCardsList").IsVisible);

        // ── 多选与批量操作条 ────────────────────────────────────────────────
        check("未选时批量操作条收起",!model.HomeHasChecked && !Find<RevealPanel>("HomeBatchBar").IsOpen);
        click(RowCheck(first));pump(80);
        check("勾选行首复选框进入多选",model.HomeCheckedCount==1 && first.IsHomeChecked && Find<RevealPanel>("HomeBatchBar").IsOpen);
        model.RangeHomeCheckCommand.Execute(third);pump(80);
        check("Shift 区间选中首尾之间的行",model.HomeCheckedCount==3 && second.IsHomeChecked && third.IsHomeChecked);
        model.ToggleHomeCheckCommand.Execute(second);pump(80);
        check("Ctrl 加减单行",model.HomeCheckedCount==2 && !second.IsHomeChecked);
        check("批量操作条提供六项操作且停用如实禁用",
            new[]{"HomeBatchLaunch","HomeBatchDisable","HomeBatchGroup","HomeBatchExport","HomeBatchDelete","HomeBatchClear"}.All(n=>Find<Button>(n) is not null) &&
            !Find<Button>("HomeBatchDisable").IsEffectivelyEnabled && Find<Button>("HomeBatchDelete").Command==model.HomeBatchDeleteCommand);
        model.ToggleHomeCheckAllCommand.Execute(null);pump(80);
        check("部分勾选时表头可以选中当前所有行",model.HomeAllChecked && second.IsHomeChecked);
        model.ToggleHomeCheckAllCommand.Execute(null);pump(80);
        check("已全选时表头取消当前行的勾选",!model.HomeHasChecked && !model.HomeAllChecked);
        FocusHome();Press(Key.A,RawInputModifiers.Control,PhysicalKey.A);
        check("Ctrl A 全选当前列表",model.HomeCheckedCount==model.HomeVisibleEntries.Count && model.HomeAllChecked && Find<Button>("HomeCheckAll").Classes.Contains("checked"));
        Press(Key.Escape,RawInputModifiers.None,PhysicalKey.Escape);
        check("Esc 清空选择并收起批量条",model.HomeCheckedCount==0 && !model.HomeHasChecked && !Find<RevealPanel>("HomeBatchBar").IsOpen);
        model.ToggleHomeCheckCommand.Execute(first);pump(60);
        model.ClearHomeChecksCommand.Execute(null);pump(60);

        // ── 键盘导航 ────────────────────────────────────────────────────────
        model.SelectHomeRowCommand.Execute(first);pump(80);FocusHome();
        Press(Key.Down,RawInputModifiers.None,PhysicalKey.ArrowDown);
        check("↓ 移动到下一行",model.SelectedInstance?.InstanceId==secondId);
        Press(Key.Up,RawInputModifiers.None,PhysicalKey.ArrowUp);
        check("↑ 移动回上一行",model.SelectedInstance?.InstanceId==firstId);

        // ── 行内详情 ────────────────────────────────────────────────────────
        check("未展开时行内详情不占位",!model.IsHomeDetailOpen && !first.IsHomeExpanded);
        Press(Key.Space,RawInputModifiers.None,PhysicalKey.Space);
        check("空格展开当前行的行内详情",model.IsHomeDetailOpen && first.IsHomeExpanded &&
            Row(first).GetVisualDescendants().OfType<RevealPanel>().Single().IsOpen);
        check("行内详情提供改名、分组、Java、内存与两个真实命令",
            Row(first).GetVisualDescendants().OfType<TextBox>().Any(t=>t.Classes.Contains("detail-name")) &&
            Row(first).GetVisualDescendants().OfType<TextBox>().Any(t=>t.Classes.Contains("detail-group")) &&
            Row(first).GetVisualDescendants().OfType<ComboBox>().Any(c=>c.Classes.Contains("detail-java")) &&
            Row(first).GetVisualDescendants().OfType<Slider>().Any(s=>s.Classes.Contains("detail-memory")) &&
            Row(first).GetVisualDescendants().OfType<Button>().Any(b=>b.Classes.Contains("detail-open-directory") && b.Command==model.OpenGameDirectoryCommand) &&
            Row(first).GetVisualDescendants().OfType<Button>().Any(b=>b.Classes.Contains("detail-open-logs") && b.Command==model.OpenSelectedDiagnosticsOrLogsCommand));
        check("保存按钮连接既有名称分组与实例设置命令",
            Row(first).GetVisualDescendants().OfType<Button>().Any(b=>b.Classes.Contains("detail-save-presentation") && b.Command==model.SaveGamePresentationCommand) &&
            Row(first).GetVisualDescendants().OfType<Button>().Any(b=>b.Classes.Contains("detail-save-settings") && b.Command==model.SaveSettingsCommand));
        Press(Key.Space,RawInputModifiers.None,PhysicalKey.Space);
        check("再按空格收起行内详情",!model.IsHomeDetailOpen && !first.IsHomeExpanded);

        // ── 联机与网络状态卡 ────────────────────────────────────────────────
        check("未检测时如实显示未测速",model.HomeLatencyText=="未测速" && model.Multiplayer.LastPingMs is null && !model.HomeHasLatency);
        check("未安装组件不显示在线成功",model.HomeMultiplayerStateText=="待安装组件" && !model.Multiplayer.HasSession);
        var netNames=new[]{"HomeNetRowService","HomeNetRowLatency","HomeNetRowNat"};
        var netWidths=netNames.Select(n=>Find<Border>(n).Bounds.Width).ToArray();
        var netTops=netNames.Select(n=>Find<Border>(n).TranslatePoint(default,Find<Border>("HomeNetworkStatusCard"))!.Value.Y).ToArray();
        var netLefts=netNames.Select(n=>Find<Border>(n).TranslatePoint(default,Find<Border>("HomeNetworkStatusCard"))!.Value.X).ToArray();
        check("网络卡为联机服务/网络连接/NAT 三列等宽横排且各带状态点",
            netNames.All(n=>Find<Border>(n).GetVisualDescendants().OfType<StatusDot>().Any()) &&
            Find<Border>("HomeNetRowService").GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="联机服务") &&
            Find<Border>("HomeNetRowLatency").GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="网络连接") &&
            Find<Border>("HomeNetRowNat").GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="NAT 类型") &&
            // 窗口开启 UseLayoutRounding，三等分列会取整到整像素，宽度允许差 1px。
            Math.Abs(netWidths[0]-netWidths[1])<=1.5 && Math.Abs(netWidths[1]-netWidths[2])<=1.5 &&
            Math.Abs(netTops[0]-netTops[1])<1 && Math.Abs(netTops[1]-netTops[2])<1 &&
            netLefts[0]<netLefts[1] && netLefts[1]<netLefts[2]);
        check("只有网络连接列画延迟折线且 NAT 列不画假折线",
            Find<Border>("HomeNetRowLatency").GetVisualDescendants().OfType<LatencySparkline>().Count()==1 &&
            !Find<Border>("HomeNetRowService").GetVisualDescendants().OfType<LatencySparkline>().Any() &&
            !Find<Border>("HomeNetRowNat").GetVisualDescendants().OfType<LatencySparkline>().Any() &&
            Find<Border>("HomeNetRowService").GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="—"));
        check("状态点使用绿黄红三态且延迟数字用等宽样式",
            Find<Border>("HomeNetRowService").GetVisualDescendants().OfType<StatusDot>().Single().State==model.HomeMultiplayerDotState &&
            Find<Border>("HomeNetRowLatency").GetVisualDescendants().OfType<StatusDot>().Single().State==model.HomeLatencyDotState &&
            Find<Border>("HomeNetRowNat").GetVisualDescendants().OfType<StatusDot>().Single().State=="warn" &&
            Find<TextBlock>("HomeLatencyNumber").Classes.Contains("num") && Find<LatencySparkline>("HomeLatencySparkline").SampleCount==0);
        var probe=new LatencySparkline();
        for(var i=1;i<=15;i++)probe.Sample=i;
        check("延迟折线使用固定长度环形缓冲",probe.SampleCount==LatencySparkline.Capacity && LatencySparkline.Capacity==12);
        probe.Sample=null;
        check("样本清空时折线一起清空",probe.SampleCount==0);

        // ── 当前实例条 ──────────────────────────────────────────────────────
        check("当前实例条给出图标、名称、版本与加载器徽标",
            Find<Border>("HomeCurrentInstanceCard").GetVisualDescendants().OfType<InstanceTypeIcon>().Any() &&
            Find<TextBlock>("HomeStageName").Text==model.SelectedGameName && Find<TextBlock>("HomeStageName").FontSize>=20 &&
            Find<TextBlock>("HomeStageVersionBadge").Text==first.VersionBadgeText && Find<TextBlock>("HomeStageLoaderBadge").Text==first.LoaderBadgeText);
        check("主启动按钮高 52 且连接共用业务命令",Find<Button>("HomeLaunchButton").Bounds.Height==52 && Find<Button>("HomeLaunchButton").Command==model.LaunchCommand &&
            Find<Button>("HomeLaunchButton").GetVisualDescendants().OfType<IconLabel>().Single().Icon=="ActionPlay");
        check("待机态显示待机与启动",model.HomeLaunchState=="idle" && Find<TextBlock>("HomeStageState").Text=="待机" && model.HomeLaunchButtonText=="启动" &&
            Find<Border>("HomeLaunchFill").Opacity==0 && Find<Border>("HomeLaunchBar").Opacity==0);
        check("待机态不显示停止按钮",!model.CanStopGame && !Find<Button>("HomeStopButton").IsVisible &&
            Find<Button>("HomeStopButton").Command==model.StopGameCommand && (Find<Button>("HomeStopButton").Content as string)=="停止");

        // ── 动效开关：新增动效必须能被 MotionPreferences 关掉 ──────────────────
        var savedMotion=MotionPreferences.Mode;
        MotionPreferences.Mode="off";pump(60);
        check("关闭动画时本页新增动效全部停用",
            Find<Border>("HomeLaunchFill").RenderTransform is ScaleTransform { Transitions: null } &&
            Find<Border>("HomeLaunchBar").RenderTransform is ScaleTransform { Transitions: null } &&
            Find<Border>("HomeLaunchBarAccent").RenderTransform is ScaleTransform { Transitions: null } &&
            Find<Border>("HomeLaunchBarSuccess").RenderTransform is ScaleTransform { Transitions: null } &&
            Find<Border>("HomeRowHighlight").RenderTransform is TranslateTransform { Transitions: null } &&
            Find<Button>("HomeSortName").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single().Transitions is null or { Count: 0 });
        MotionPreferences.Mode="smooth";pump(80);
        check("开启动画时启动状态机过渡按 token 装回",
            Find<Border>("HomeLaunchFill").RenderTransform is ScaleTransform { Transitions: { Count: 1 } } &&
            Find<Border>("HomeLaunchBar").RenderTransform is ScaleTransform { Transitions: { Count: 1 } } &&
            Find<Border>("HomeLaunchBarAccent").RenderTransform is ScaleTransform { Transitions: { Count: 1 } } &&
            Find<Border>("HomeLaunchBarSuccess").RenderTransform is ScaleTransform { Transitions: { Count: 1 } });
        check("开启动画时行高亮块过渡按 token 装回",Find<Border>("HomeRowHighlight").RenderTransform is TranslateTransform { Transitions: { Count: 1 } });
        check("开启动画时表头排序箭头过渡恢复",
            Find<Button>("HomeSortName").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single().Transitions is { Count: > 0 } &&
            !window.Classes.Contains("reduced-motion"));
        MotionPreferences.Mode=savedMotion;pump(60);

        // ── 启动状态机四态 ──────────────────────────────────────────────────
        var gate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousGate=model.BeforeLaunchChecks;
        model.BeforeLaunchChecks=async (_,_,_)=>{await gate.Task;return true;};
        var process=new ControllableProcess();
        launcher.NextProcess=process;
        var launching=model.QuickLaunchEntryCommand.ExecuteAsync(first);
        PumpUntil(()=>model.HomeLaunchState=="preparing");
        check("准备中：按钮内填充并显示正在准备",model.HomeLaunchState=="preparing" && model.HomeLaunchButtonText=="正在准备…" &&
            Find<TextBlock>("HomeStageState").Text=="准备中" && Find<Border>("HomeLaunchFill").Opacity>0);
        gate.TrySetResult(true);
        PumpUntil(()=>model.HomeLaunchState=="launching");
        check("启动中：整卡进度条展开且按钮显示启动中",model.HomeLaunchState=="launching" && model.HomeLaunchButtonText=="启动中…" &&
            Find<TextBlock>("HomeStageState").Text=="启动中" && model.HomeLaunchBarReveal==1 && model.HomeLaunchBarScale==0.92);
        check("启动中登记真实进程并在行内标记运行中",model.IsInstanceRunning(first.Instance) && Live(firstId).IsHomeRunning);
        process.ShowWindow=true;
        PumpUntil(()=>model.HomeLaunchState=="running");
        check("运行中：按钮显示等宽计时并换成成功色进度条",model.HomeLaunchState=="running" && model.HomeLaunchButtonText.StartsWith("运行中 · ") &&
            model.HomeRunClockText.Length==5 && model.HomeRunClockText[2]==':' && Find<Border>("HomeLaunchBarSuccess").IsVisible &&
            Find<Button>("HomeLaunchButton").Classes.Contains("running"));
        check("运行中出现停止按钮并绑定真实停止命令",
            model.CanStopGame && Find<Button>("HomeStopButton").IsVisible && Find<Button>("HomeStopButton").Command==model.StopGameCommand &&
            Find<Button>("HomeStopButton").Classes.Contains("stop") &&
            Find<Button>("HomeStopButton").TranslatePoint(default,window)!.Value.X>
                Find<Button>("HomeLaunchButton").TranslatePoint(default,window)!.Value.X);
        Wait(model.StopGameCommand.ExecuteAsync(null));
        check("无法正常关闭时先确认强制结束",process.CloseRequested && !process.Killed && model.IsConfirmOpen && model.ConfirmIsDanger);
        model.ConfirmCancelCommand.Execute(null);
        check("取消强制结束后游戏仍在运行",!process.Killed && model.IsInstanceRunning(first.Instance));
        process.CanCloseNormally = true;
        Wait(model.StopGameCommand.ExecuteAsync(null));
        PumpUntil(()=>model.HomeLaunchState=="idle");
        check("正常退出不强杀并回到待机",!process.Killed && model.HomeLaunchState=="idle" && !model.CanStopGame &&
            !Find<Button>("HomeStopButton").IsVisible && !model.IsInstanceRunning(first.Instance));
        PumpUntil(()=>model.HomeLaunchState=="idle");
        Wait(launching);
        check("进程退出后回到待机且运行标记清除",model.HomeLaunchState=="idle" && !model.IsInstanceRunning(first.Instance) && !Live(firstId).IsHomeRunning &&
            model.HomeLaunchButtonText=="启动" && model.HomeRunClockText=="00:00");
        model.BeforeLaunchChecks=previousGate;

        // ── 快捷入口 ────────────────────────────────────────────────────────
        var shortcuts=Find<Grid>("HomeShortcuts");var buttons=shortcuts.Children.OfType<Button>().ToArray();
        check("六个快捷按钮以三列两行排列",buttons.Length==6 && buttons.Select((b,i)=>Grid.GetRow(b)==i/3 && Grid.GetColumn(b)==i%3).All(x=>x));
        check("资源包、目录和导入快捷入口连接现有命令",Find<Button>("HomeManageResources").Command==model.OpenGameResourceFolderCommand && Find<Button>("HomeManageResources").CommandParameter as string=="resourcepacks" && Find<Button>("HomeOpenGameDirectory").Command==model.OpenGameDirectoryCommand && Find<Button>("HomeImportModpack").Command==model.ImportModpackCommand);
        check("快捷入口图标按演示稿 symbol 对齐",
            new (string,string)[]{("HomeNewInstance","ActionPlus"),("HomeImportModpack","ActionImport"),("HomeManageMods","ResourceMod"),
                ("HomeManageResources","ActionArchive"),("HomeOpenGameDirectory","ActionFolderOpen"),("HomeDiagnostics","ActionLogs")}
                .All(p=>Find<Button>(p.Item1).GetVisualDescendants().OfType<UiIcon>().Single().Kind==p.Item2));

        // ── 布局与截图 ──────────────────────────────────────────────────────
        var navNames=new[]{"HomeNav","LibraryNav","DiscoverNav","TaskCenterEntry","MultiplayerNav","NetworkNav","SettingsEntry"};
        window.Width=1280;window.Height=800;model.IsSidebarCollapsed=false;pump(200);
        var navY=navNames.Select(n=>Find<Button>(n).TranslatePoint(default,window)!.Value.Y).ToArray();
        var navGaps=navY.Zip(navY.Skip(1),(a,b)=>b-a).ToArray();
        // 侧栏现在有分组标题：同组相邻项仍要求 <60，跨组（中间夹一个标题）放宽到 <90。
        check("七项正式版导航连续排列",
            navGaps.All(g=>g>0) &&
            navGaps.Where((_,i)=>i is 1 or 3 or 5).All(g=>g<90) &&
            navGaps.Where((_,i)=>i is not 1 and not 3 and not 5).All(g=>g<60));
        click(Find<Button>("NetworkNav"));check("网络与连接导航打开真实网络设置且成为唯一设置选中项",model.IsNetworkSettingsPage && !model.IsGeneralSettingsPage && Find<Button>("NetworkNav").Classes.Contains("active") && !Find<Button>("SettingsEntry").Classes.Contains("active"));
        model.ShowHomeCommand.Execute(null);pump(180);
        foreach(var (width,height,name) in new[]{(1280,800,"reference-home-1280-light"),(1440,900,"reference-home-1440-light")})
        {
            window.Width=width;window.Height=height;pump(250);
            check($"{width} 主按钮为饱和紫底白字",Find<Button>("HomeLaunchButton").Foreground is ISolidColorBrush foreground && foreground.Color==Colors.White && ((ISolidColorBrush)Avalonia.Application.Current!.FindResource("PrimaryFillBrush")!).Color.B>190);
            check($"{width} 启动入口在窗口内",Find<Button>("HomeLaunchButton").TranslatePoint(new Point(0,0),window) is { X:>=0,Y:>=0 } p && p.X+Find<Button>("HomeLaunchButton").Bounds.Width<=window.ClientSize.Width+1);
            capture(name,true);
        }
        window.Width=900;window.Height=560;pump(200);
        check("最小窗口提供纵向滚动且不横向溢出",Find<ScrollViewer>("HomeScroll").Extent.Width<=Find<ScrollViewer>("HomeScroll").Viewport.Width+1);
        capture("reference-home-900",true);
        window.Width=1280;window.Height=800;pump(150);

        // ── 启动与取消使用既有业务命令 ──────────────────────────────────────
        model.ShowInstancesCommand.Execute(null);pump(100);model.ShowHomeCommand.Execute(null);pump(120);
        check("首页往返保留所选实例",ReferenceEquals(home,host.Content) && model.SelectedInstance?.InstanceId==firstId && Find<Border>("HomeCommandBar").IsEffectivelyVisible);
        check("启动与取消使用既有业务命令",Find<Button>("HomeLaunchButton").Command==model.LaunchCommand && Find<Button>("HomeCancelLaunch").Command==model.CancelCommand);
        model.IsBusy=true;model.ProgressPercent=37;model.StatusText="正在准备测试环境";pump(30);
        check("准备阶段显示真实状态行且待机态不填充按钮",Find<TextBlock>("HomeStatusLine").IsVisible && Find<TextBlock>("HomeStatusLine").Text=="正在准备测试环境" && model.HomeLaunchFillScale==0);
        model.IsBusy=false;pump(30);
        var starts=launcher.Starts;
        FocusHome();Press(Key.Enter,RawInputModifiers.None,PhysicalKey.Enter);
        PumpUntil(()=>launcher.Starts==starts+1);
        check("Enter 启动当前行并委托真实启动链路",launcher.Starts==starts+1 && model.SelectedInstance?.InstanceId==firstId);
        PumpUntil(()=>!model.IsBusy);
        check("真实启动后首页最近游玩记录更新",model.HomeLastPlayedText.StartsWith("最近游玩") && model.HomeEntries.Any(e=>e.Instance.InstanceId==firstId && e.LastPlayed is not null));
        check("按上次游玩降序时最近启动的实例排第一",model.HomeSortKey=="last" && model.HomeSortDescending && model.HomeVisibleEntries[0].Instance.InstanceId==firstId);

        // ── 行内更多菜单 ────────────────────────────────────────────────────
        var entry=model.HomeEntries[1];var more=RowMore(entry);
        more.BringIntoView();pump(120);
        var hit=window.InputHitTest(more.TranslatePoint(new Point(more.Bounds.Width/2,more.Bounds.Height/2),window)!.Value) as Visual;
        check("列表滚动条不遮挡右侧实例操作按钮",ReferenceEquals(hit,more) || hit?.GetVisualAncestors().Contains(more)==true);
        click(more);var menu=(MenuFlyout)FlyoutBase.GetAttachedFlyout(more)!;var items=menu.Items.OfType<MenuItem>().ToArray();
        check("实例菜单提供六项真实操作并携带当前行实例",items.Length==6 && items.All(i=>ReferenceEquals(i.CommandParameter,entry)) && items.All(i=>i.Command is not null));
        menu.Hide();items.Single(i=>i.Header as string=="删除实例").Command!.Execute(entry);pump(60);
        check("删除操作先选择目标行并进入原确认流程",model.IsConfirmOpen && model.SelectedInstance?.InstanceId==entry.Instance.InstanceId && model.Instances.Count==12);
        model.ConfirmCancelCommand.Execute(null);pump(50);
        model.CloneHomeEntryCommand.Execute(entry);pump(150);
        check("创建副本进入既有副本编辑器",model.IsCloneEditorOpen && model.SelectedInstance?.InstanceId==entry.Instance.InstanceId);
        model.CloseCloneEditorCommand.Execute(null);model.ShowHomeCommand.Execute(null);pump(200);
        ClickVisible(Find<Button>("HomeManageMods"));check("管理模组打开所选实例模组页",model.IsDetailOpen && model.IsModsDetailTab && model.SelectedInstance?.InstanceId==entry.Instance.InstanceId);
        model.ShowHomeCommand.Execute(null);pump(180);ClickVisible(Find<Button>("HomeDiagnostics"));check("查看日志打开所选实例诊断页",model.IsDetailOpen && model.IsDiagnosticsDetailTab);
        model.ShowHomeCommand.Execute(null);pump(150);
        ClickVisible(Find<Button>("HomeNewInstance"));check("新建实例直达发现资源",model.IsDiscoverPage&&model.Download.IsVersionMode&&!model.HasOverlay);
        check("正式版隐藏发现资源页的 Rust 入口",!Find<Button>("DiscoverHorizonEntry").IsEffectivelyVisible);
        model.ShowHomeCommand.Execute(null);pump(60);
        ClickVisible(Find<Button>("HomeNetworkEntry"));check("网络状态直达独立网络页",model.IsNetworkOpen && !model.IsPreferencesOpen && model.ShellPage=="network");model.ShowHomeCommand.Execute(null);pump(120);
        var runtimeSummary=model.HomeNetworkSummary;model.ProxyModeIndex=2;model.ProxyAddress="http://127.0.0.1:45678";model.SaveNetworkCommand.Execute(null);
        check("保存待重启代理不冒充运行中的网络模式",model.HomeNetworkSummary==runtimeSummary);
        model.DownloadSourceIndex=model.DownloadSourceIndex==1?0:1;pump(20);
        check("下载源切换立即同步真实首页状态",model.HomeNetworkSummary.Contains(model.DownloadSourceIndex==1?"BMCLAPI":"官方源"));

        // ── 联机状态与延迟折线 ──────────────────────────────────────────────
        Wait(model.Multiplayer.InstallEngineCommand.ExecuteAsync(null));check("组件安装完成自动更新首页状态",model.HomeMultiplayerStateText=="组件已就绪" && model.HomeMultiplayerDotState=="warn");
        model.Multiplayer.ConnectAddress="127.0.0.1:25565";Wait(model.Multiplayer.CheckConnectionCommand.ExecuteAsync(null));
        check("连接检测回传实测16ms且首页同步",model.Multiplayer.LastPingMs==16 && model.HomeLatencyText=="优秀 (16 ms)" && model.HomeLatencyDotState=="ok");
        check("延迟折线收到真实样本且数字同步",Find<LatencySparkline>("HomeLatencySparkline").SampleCount==1 && Find<TextBlock>("HomeLatencyNumber").Text=="16 ms");
        model.Multiplayer.ConnectAddress="127.0.0.1:25566";pump(60);
        check("更换检测目标立即清除旧延迟与折线",model.Multiplayer.LastPingMs is null && model.HomeLatencyText=="未测速" && Find<LatencySparkline>("HomeLatencySparkline").SampleCount==0 && model.HomeLatencyDotState=="warn");
        multiplayer.FailQuery=true;Wait(model.Multiplayer.CheckConnectionCommand.ExecuteAsync(null));multiplayer.FailQuery=false;
        check("检测失败不保留成功延迟",model.Multiplayer.LastPingMs is null && !model.HomeHasLatency);
        model.Multiplayer.HostPort="25565";model.Multiplayer.PeerAddress="tcp://127.0.0.1:11010";Wait(model.Multiplayer.CreateRoomCommand.ExecuteAsync(null));
        check("真实房间会话建立后首页显示共享中",model.Multiplayer.HasSession && model.HomeMultiplayerStateText=="房间共享中" && model.HomeMultiplayerDotState=="ok");
        Wait(model.Multiplayer.DisconnectCommand.ExecuteAsync(null));check("断开房间同步清空延迟并恢复就绪",!model.Multiplayer.HasSession && model.Multiplayer.LastPingMs is null && model.HomeMultiplayerStateText=="组件已就绪");

        // ── 空库 ────────────────────────────────────────────────────────────
        var saved=model.Instances.ToArray();model.Instances.Clear();model.SelectedInstance=null;pump(160);
        check("空库显示真实引导和新建主操作",Find<StackPanel>("HomeEmptyLibrary").IsVisible && Find<Button>("HomeCreateFirstButton").IsVisible && !Find<Button>("HomeLaunchButton").IsEffectivelyVisible);
        check("空库禁用资源目录操作而保留新建和导入",!Find<Button>("HomeManageResources").IsEffectivelyEnabled && !Find<Button>("HomeOpenGameDirectory").IsEffectivelyEnabled && Find<Button>("HomeNewInstance").IsEffectivelyEnabled && Find<Button>("HomeImportModpack").IsEffectivelyEnabled);
        check("空库仍然显示六个区块",blockNames.All(n=>Find<Border>(n).IsEffectivelyVisible));
        capture("reference-home-empty",true);ClickVisible(Find<Button>("HomeManageMods"));check("空库管理模组进入下载进度模组分类",model.IsDiscoverPage && model.Download.SelectedCategory?.Category==Launcher.Domain.Content.DownloadCategory.Mod);
        foreach(var instance in saved)model.Instances.Add(instance);model.SelectedInstance=saved[0];model.ShowHomeCommand.Execute(null);pump(200);
        check("恢复实例后首页表格和总数一起更新",model.HomeEntries.Count==12 && Find<ItemsControl>("HomeInstancesList").ItemCount==12 && model.AllInstancesLinkText=="全部实例 (12) ›");
    }
}
