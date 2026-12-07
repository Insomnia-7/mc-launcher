# UI 落地审计（A+C 浅色方案）

> 用途：把只读审计的结论固化下来，避免行号漂移后无从追溯。配合 `PLAN.md` 与 `verify.ps1` 使用。
>
> 注意：`PLAN.md` 是本机工作文档，仓库根目录的 `.gitignore` 用 `/*` 忽略了根目录全部文件且没有白名单它，所以它不在版本库里；M8 的进度记录只在本地，需要长期留档的内容请写在本文件或 CHANGELOG。

## 1. 工具链与门禁

- Avalonia 12.1.4 / net10.0；SDK 必须用 `D:\dotnet\dotnet.exe`（PATH 里的 6.0.410 会 NETSDK1045）。
- 统一门禁：`pwsh -File mc-launcher/verify.ps1`（build Desktop.Checks → 默认 → `--home` → `--startup-native` → build Core.Checks → Core.Checks），每个用例用新的空数据根。

### 基线（2026-12-06，M0 改动前后一致）

| 套件 | 结果 |
|---|---|
| Desktop.Checks 默认 | 347 checks passed |
| `--home` | 54 home checks passed |
| `--startup-native` | 47 native startup checks passed |
| Core.Checks | 全部 1100 项检查通过 |

### CI 实际门禁（`.github/workflows/desktop-release.yml`）

- `Core.Checks` + `Core.Checks --forge-pause` + `Core.Checks --<mode>` 循环。
- `Desktop.Checks` 默认套件。
- `Desktop.Checks --<mode>`：`catalog-refinement`、`resource-interaction`、`resource-native`、`startup-native`、`home`、`instance-storage`、`library-storage`。
- `Desktop.Checks --horizon-registry=<scenario>` 若干场景。

### 已知过期、不当门禁

- `--sidebar`（`SidebarUiChecks.cs` 期望 240px 与 `SidebarAppIcon`）、`--page-motion`（宿主实色背景断言）现在就跑不过，且不在 CI 里。
- `scripts/check-ui-m9.ps1` 引用不存在的 `MinecraftLauncher.Desktop.slnx`，已过期。

### 分支当前实测（M8 收尾，2026-12-06）

| 项目 | 结果 |
|---|---|
| `build` Desktop.Checks / Core.Checks | 0 错误（13 / 0 警告，均为既有） |
| Desktop.Checks 默认 | 350 checks passed |
| `--home` | 114 home checks passed |
| `--startup-native` | 47 native startup checks passed |
| `--palette` | 43 command palette checks passed |
| Core.Checks | 全部 1100 项检查通过 |
| `--catalog-refinement` | 18 passed |
| `--resource-interaction` | 11 passed |
| `--resource-native` | 13 passed |
| `--instance-storage` | 53 passed |
| `--library-storage` | 14 passed |
| Core.Checks `--persistent-task-failures` | 14 passed, 0 failed |
| Core.Checks `--forge-pause` | 33 passed, 0 failed |
| `src/Launcher.App`（WPF 遗留） | 编译通过，0 错误 |
| 单文件发布 `packaging/publish-desktop.ps1 -Lean -Compress` | 出包 `方隅.exe` 24.50 MiB；`FANGYU_SMOKE_TEST=1` 启动到「界面就绪 3975 ms」后退出码 0 |
| 分支基线 | `origin/main` = `17f524f`，分支包含最新 main，无需 rebase |
| 版本号 | 未改动（分支相对 main 没有改任何 `.csproj` / `props` / 版本文件） |

本机跑法与门禁脚本的三处差异（都是环境限制，不是代码问题）：

- `build` 用 `--no-restore`：本 shell 的令牌读不到 `%APPDATA%\NuGet\NuGet.Config`，还原阶段直接失败；包缓存 `NUGET_PACKAGES=D:\nuget\packages` 与 `obj/project.assets.json` 都是现成的。
- `Core.Checks --forge-pause` 必须走 apphost（`Core.Checks.exe`），与 CI `desktop-release.yml:51` 一致；用 `dotnet Core.Checks.dll` 启动时假 Java 取到的是 dotnet muxer，子进程 `dotnet -jar …` 起不来。
- `%TEMP%` 不可写：测试与单文件包解压都要写临时目录，本次用 `TEMP` / `TMP` / `DOTNET_BUNDLE_EXTRACT_BASE_DIR` / `MCLAUNCHER_HOME` 指到工作区外的 scratch 目录完成。

## 2. 关键事实

- Desktop 端锁死浅色：`MainViewModel.Appearance.cs` 的 `SetThemeMode` 对非 Light 直接 return，所以「只做浅色」与现状一致。
- 侧栏宽度 216↔64，CI 硬断言；本轮不改。
- 侧栏绘制层级：`NavSelection`（选中底）→ `NavList`（按钮）→ `NavIndicator`（竖条）；Avalonia 后声明者在上。
- 不要往 `ThemeCatalog.ColorKeys` 加键（`Core.Checks/AppearanceChecks.cs` 要求 Resolve 后键数相等），新 token 在 `AppearanceManager.Apply` 里派生。
- `StartupChecks` 断言：首页横幅必须透明且无 Image 子节点；`WindowHeader` / `SidebarPanel` 背景 alpha 必须 < 255。
- 没有黄金文件/像素对比机制；检查都是结构与属性断言，截图只写到数据根供人看。

## 3. demo ↔ 代码差异表

图例：✅ 已落地（M0） / ⏳ 待做 / ⛔ 本轮不做

| 演示里的东西 | 现状 | 状态 |
|---|---|---|
| 浅色 token（bg/panel/card/field/hover/line/text/muted/faint/accent） | `DesktopThemes.cs` 浅色 20 色已换成 ac-light | ✅ |
| 强调色半透明变体（10% 底 + 28% 描边） | `AppearanceManager` 派生 `AccentSoftBrush` / `AccentLineBrush` | ✅ |
| 侧栏选中 pill 盖在 hover 灰底之上 | `NavSelection` 移到 `NavList` 之后，导航项选中态改透明 | ✅ |
| 侧栏 216↔72 折叠 | 现为 216↔64，CI 断言 | ⛔ |
| 导航分组标题（启动/联机/内容/系统） | 无 | ⏳ |
| 96px 紧凑横幅 | `HomeHeroBanner`：96px 圆角卡片 + 淡化的风景图（26% 不透明度），文案改为「专注于更好的MC体验」/「稳定 · 流畅 · 轻量」 | ✅ |
| 状态栏键位提示（↑ ↓ Enter 空格 Delete ?） | 按用户要求移除；状态栏只保留左侧汇总与右侧任务 | ✅ 已删除 |
| 发现资源页顶部标题与副标题 | 按用户要求移除（`DiscoverView` 不再渲染「发现资源 / 下载游戏本体…」） | ✅ 已删除 |
| 当前实例条（图标+名称+徽标+主按钮） | `HomeCurrentInstanceCard` + 52px `HomeLaunchButton` | ✅ |
| 启动状态机（准备/启动中/运行中 + 计时） | 四态已落地（按钮内填充 + 整卡进度 + 运行计时）；**停止按钮未做**（需要改 `src/Launcher.App` 才能拿到 `IGameProcess` 句柄） | ✅ 部分 |
| 网络卡状态点 + 延迟微折线 + 等宽数字 | `StatusDot` + `LatencySparkline`（12 样本环形缓冲）+ 等宽字体 | ✅ |
| 实例表格（排序/多选/批量条/行内展开/键盘导航） | `ItemsControl` + Grid 列，未虚拟化；占用列暂显示「—」 | ✅ |
| 全局命令面板 Ctrl+K | `CommandPalette` + 显式注册表（14 条静态 + 每实例 2 条，无反射）+ 手写模糊匹配；焦点归还与 Esc 冲突已处理；`--palette` 43 项检查；背景模糊用 `BlurEffect`（非真 backdrop-filter） | ✅ |
| 实例详情页顶部四标签 + 指示条 | 顶部四标签 + `TabIndicator` 滑动下划线；资源包为新的只读视图 `InstanceResourcePacksView`；行→页头 ghost 过渡未做（退化为页头淡入） | ✅ |
| 下载中心队列（卡片化/筛选/镜像源/并发/聚合） | 任务卡片 + 5 档状态筛选 + 镜像源与并发入口；聚合条只有运行数与平均百分比，速度/剩余显示「—」（`PersistentTasks` 只上报百分比）；粘贴链接新建任务未做 | ✅ 部分 |
| 设置：交错入场 / 启动后最小化 / 下载并发 / 恢复默认 | 全部落地并写盘（`appearance.json` 的 `stagger` / `minimizeAfterLaunch`、`download-queue.json` 的 `maxConcurrency`）；启动后最小化仅 Windows | ✅ |
| 骨架 shimmer | 仅资源搜索有静态骨架 | ⏳（先测切页耗时） |
| 深色主题 | Desktop 已锁浅色 | ⛔ |
| 侧栏分组标题（启动 / 内容 / 联机 / 系统） | `TextBlock.nav-group`，收起态隐藏；分组顺序按用户要求把「内容」放到「联机」之前 | ✅ |
| 搜索框紫色描边 | `HomeSearchField`：`AccentBrush` 1.5px 描边 + 3px 浅紫光环（`BoxShadow 0 0 0 3 #1A6C5CE7`），搜索图标也用强调色 | ✅ |
| 动效规格卡 | 按用户要求从首页移除（`HomeMotionSpecCard` 不再存在；VM 里的 token 速查保留） | ✅ 已删除 |
| 面包屑行（游戏库 › 全部实例） | `HomeBreadcrumbs`，静态文本，当前项正文色 | ✅ |
| 底部状态栏（实例数 / 已选 / 排序 / 键位提示 + 下载进度） | `StatusBar` 常驻：左侧 `N 个实例 · 已选 X · 排序 名称↑ · Ctrl K 命令`，中间六个键位 chip，右侧任务数 + 聚合百分比 + 查看，底部 3px 进度条 | ✅ |
| 整窗全局壁纸 | 默认不再铺内置背景图，外壳是平面浅色（`Shell` 用 `BgBrush`，标题栏与侧栏用不透明 `PanelBrush`）；自定义壁纸仍可用，开启时加 `wallpaper-on` 类让标题栏/侧栏透出背景 | ✅ |
| 实例表格：加载器彩色徽标 / 相对时间 / 占用大小 | 徽标按加载器取色（Fabric 紫 / Forge 琥珀 / NeoForge 绿 / Quilt 玫红 / 原版灰蓝 / 未知中性）；上次游玩改相对时间；占用列接真实目录大小（后台扫描 + 缓存 + 可取消） | ✅ |
| 视图切换样式 | 表格 / 卡片改成图标按钮（`ActionTable` / `ActionCards`），密度切换仍是文字 | ✅ |
| 侧栏底部 | 版本号 + 「折叠侧栏」按钮（`ActionSidebar` 图标），收起态只留图标；实例数仍保留在下方 | ✅ |
| 运行中「停止」按钮 | 当前实例条新增 `HomeStopButton`，绑定共享 `StopGameCommand`（对保留的 `IGameProcess` 调 `Kill()`）；只覆盖本启动器启动的进程 | ✅ |
| 通知不遮挡页面按钮 | 通知底板 `IsHitTestVisible=False`，只有它自己的按钮可点 | ✅ |
| 命令面板分组顺序与「当前实例」标签 | 桌面仍是 实例 / 命令 / 页面；「当前实例」只出现在「打开游戏目录」右侧 | ⏳ 本批未做 |
| 卡片视图的加载器徽标配色 | 只改了表格视图 | ⏳ |

## 4. M0 改动清单

- `src/Launcher.Desktop/Appearance/DesktopThemes.cs`：浅色 20 色换成 ac-light 配色（背景降饱和、单一强调色 `#6C5CE7`）。
- `src/Launcher.Desktop/Appearance/AppearanceManager.cs`：`BorderSubtleBrush` / `DividerBrush` 对齐新描边色；新增派生 `AccentSoftBrush`（10%）与 `AccentLineBrush`（28%）。
- `src/Launcher.Desktop/MainWindow.axaml`：`NavSelection` 移到 `NavList` 之后，圆角 10，改用 `AccentSoftBrush` + `AccentLineBrush` 1px 描边。
- `src/Launcher.Desktop/Styles/Controls.axaml`：新增两个默认画刷；`Button.nav.active` 及其 hover 的背景改透明，选中态只由 pill 表达。
- `mc-launcher/verify.ps1`：新增统一门禁脚本。

## 5. 目视检查

检查套件会把截图写到数据根目录，例如 `home-light.png`、`home-collapsed.png`、`appearance.png`、`confirm-delete-danger.png`。M0 之后的一次完整运行截图在 `D:\work\produce\scratch\m0-counts\a\`（本地临时目录，不入库）。

## 6. 逐屏对照（ac-light.html ↔ 桌面端，2026-12-06）

对照方式：桌面端用 `--home` 套件写出的 `reference-home-1440-light.png` 与 `--palette` 套件的 `command-palette-open.png`；演示稿用 headless Edge 渲染 `ac-light.html?demo=0`（`?demo=0` 关掉自动演示，否则截图会停在入场动画或自动弹出的命令面板上）。截图都在本地 scratch，不入库。

已一致的部分：

- 首页区块顺序与层级：横幅 → 命令条（搜索 + `Ctrl K` + 加载器胶囊 + 视图 + 密度）→ 当前实例条（图标 / 名称 / 徽标 / 主按钮）→ 联机与网络状态卡（三项各带状态点）→ 实例表格（复选框 / 名称 / 版本 / 加载器 / 上次游玩 / 占用 / 操作）。
- 命令面板：搜索框 + `Esc` 徽标、分组结果、选中行左侧强调条 + 浅底、右侧元信息、底部 `↑↓ 选择 / Enter 执行 / Esc 关闭` 与条目数、背景模糊。
- 启动按钮、徽标、卡片圆角与描边、表格选中行高亮块。

仍有差异的部分（按影响排序）：

> 以下 1–7 项已在「对齐演示稿第二批」中落地，见第 7 节；第 8 项仍未做。

1. **整窗全局壁纸**：桌面端保留 1.0.0 的整窗背景图，整体偏紫；演示是纯浅色平面。这是观感差距最大的一处，需要用户决定是继续保留壁纸还是改成演示的平面底色。
2. **侧栏分组标题**：演示有「启动 / 联机 / 内容 / 系统」四组标题，桌面端没有。
3. **网络卡形态**：演示是三列横排（联机大厅服务 / 中继节点 / 本地网络），桌面端是三行竖排（联机服务 / 网络连接 / NAT 类型）——桌面端用的是真实数据源，不是演示的示例项。
4. **底部状态栏**：演示有「实例数 · 已选 · 排序 · 键位提示 + 下载进度」，桌面端默认隐藏（默认套件有断言）。
5. **面包屑行**：演示在命令条上方有「游戏库 › 全部实例」，桌面端没有。
6. **实例表格细节**：演示有加载器彩色徽标、相对时间（「3 天前」）和真实占用大小；桌面端是纯文本加载器、绝对时间，占用列显示「—」。
7. **视图切换与侧栏底部**：演示用图标按钮和「折叠侧栏」，桌面端是「表格 / 卡片」文字和汉堡按钮。
8. **命令面板细节**：分组顺序（桌面 实例 / 命令 / 页面，演示 命令 / 实例）与演示首项的「当前实例」标签。

## 7. 对齐演示稿第二批（2026-12-06）

用户要求「首页和界面图标都改成演示稿那样」。本批改动：

**外壳（`MainWindow.axaml` / `MainWindow.Sidebar.cs` / `MainWindow.Material.cs` / `MainViewModel.Desktop.cs`）**

- 整窗背景：默认不再铺内置背景图（`WindowBackground` 隐藏），`Shell` 用 `BgBrush`、标题栏与侧栏用不透明 `PanelBrush`；自定义壁纸仍然可用，开启时给窗口加 `wallpaper-on` 类让标题栏与侧栏透出背景。
- 侧栏：新增分组标题（启动 / 联机 / 内容 / 系统，收起态隐藏）；底部改成版本号 + 「折叠侧栏」按钮（`ActionSidebar` 图标），实例数保留。
- 标题栏：Logo 30px、标题「方隅 Fangyu」15/700、副标题 11px；账号 chip 改成头像方块 + 名称 / 角色两行；窗口按钮 34×32、圆角 7。
- 底部状态栏常驻：左侧「N 个实例 · 已选 X · 排序 名称↑ · Ctrl K 命令」，中间六个键位 chip，右侧任务数 + 聚合百分比 + 查看，底部 3px 进度条。
- 通知：卡片底板改为不参与命中测试（`ToastView.axaml`），只有它自己的按钮可点。这一条是回归里真实踩到的：通知下边距抬高后盖住了详情页的「保存设置」按钮，点击被吃掉。

**图标（`Controls/IconCatalog.cs`）**

- 线性图标的几何数据全部换成演示稿的 symbol；新增 14 个 Kind：`ActionTable`、`ActionCards`、`ActionChevronLeft`、`ActionChevronRight`、`ActionSidebar`、`ActionArrowUp`、`ActionMinimize`、`ActionMaximize`、`ActionUser`、`ActionPause`、`ActionArchive`、`ActionFolderOpen`、`ActionImage`、`ActionCube`。彩色瓦片 `Tile.*` 未动。
- 由此产生的同形图标：`NetworkWifi` 与 `NetworkSignal` 同为信号图标，`ResourceMod` 与 `ResourceLayers` 同为图层，`ResourcePack` 与 `ActionArchive` 同为归档，`ActionImport` 与 `ActionExport` 都是向上箭头。

**首页（`Views/HomeView.axaml(.cs)` / `ViewModels/MainViewModel.Home.cs` / 共享 `MainViewModel.cs`）**

- 新增面包屑行；视图切换改成图标按钮；表格的加载器徽标按加载器取色、上次游玩改相对时间、占用列接真实目录大小（后台扫描 + 内存缓存 + 可取消）；网络卡改三列横排（只有网络连接列有延迟折线，NAT 列不编数字）；横幅标题从白字改正文色；快捷入口图标对齐演示稿。
- 当前实例条新增运行中「停止」按钮：共享 `MainViewModel` 保留每个实例的 `IGameProcess` 句柄并新增 `StopGameCommand`（只发 `Kill()`，状态机仍由 `RunningGamesChanged` 回到待机），WPF 遗留端仍可编译。

**已知限制**

- 占用统计的缓存键是实例目录自身的 `LastWriteTimeUtc`：只改深层子目录（例如 `.minecraft/mods`）不会让占用刷新，直到实例目录自身变化或重启。
- 占用只统计 `GameRoot/instances/<instanceId>`，共享的 `versions/`、`libraries/`、`assets/` 不计入。
- 「停止」只覆盖本启动器启动、且句柄仍在的进程；外部启动的游戏不会出现在按钮上。
- 卡片视图的加载器徽标没有配色；命令面板分组顺序仍是 实例 / 命令 / 页面。
- Quilt 徽标借用了演示稿的 danger 色系（演示稿里 Quilt 只是一个灰色圆点）。