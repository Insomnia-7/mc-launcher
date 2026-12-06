# UI 落地审计（A+C 浅色方案）

> 用途：把只读审计的结论固化下来，避免行号漂移后无从追溯。配合 `PLAN.md` 与 `verify.ps1` 使用。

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
| 96px 紧凑横幅 | `HomeHeroBanner` 高度 96，保持透明、无图片 | ✅ |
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

## 4. M0 改动清单

- `src/Launcher.Desktop/Appearance/DesktopThemes.cs`：浅色 20 色换成 ac-light 配色（背景降饱和、单一强调色 `#6C5CE7`）。
- `src/Launcher.Desktop/Appearance/AppearanceManager.cs`：`BorderSubtleBrush` / `DividerBrush` 对齐新描边色；新增派生 `AccentSoftBrush`（10%）与 `AccentLineBrush`（28%）。
- `src/Launcher.Desktop/MainWindow.axaml`：`NavSelection` 移到 `NavList` 之后，圆角 10，改用 `AccentSoftBrush` + `AccentLineBrush` 1px 描边。
- `src/Launcher.Desktop/Styles/Controls.axaml`：新增两个默认画刷；`Button.nav.active` 及其 hover 的背景改透明，选中态只由 pill 表达。
- `mc-launcher/verify.ps1`：新增统一门禁脚本。

## 5. 目视检查

检查套件会把截图写到数据根目录，例如 `home-light.png`、`home-collapsed.png`、`appearance.png`、`confirm-delete-danger.png`。M0 之后的一次完整运行截图在 `D:\work\produce\scratch\m0-counts\a\`（本地临时目录，不入库）。