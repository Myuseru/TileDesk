# TileDesk v5.0.0 — Windows 11 原生 WinUI 3 桌面磁贴墙

**TileDesk v5** 是一次面向 Windows 11 的全栈原生架构重构：基于 **.NET 8 + WinUI 3 + DirectComposition GPU** 合成引擎，将零散的桌面快捷方式与文件夹转化为通透、高帧率、低占用的 2:3 亚克力磁贴墙，并融合了沉浸式动态任务栏、全局音频频谱、SMTC 迷你播放器与纯矢量动态天气小哈基米。

整个发布产物已收拢为极简的 **3 文件单 EXE 形态**（`TileDesk.exe` + `App.xbf` + `TileDesk.pri`），内嵌图标、设置底图与 213 KB 轻量化 Win11 XAML TAP，无需散落一堆 DLL 即可直接运行。

---

## 核心特性

### 1. GPU 硬件合成磁贴墙
- **2:3 封面海报与真实壁纸磨砂**：自动扫描桌面与 Steam 本地/云端竖版封面（支持新版哈希缓存目录）；无封面快捷方式采用与壁纸像素级对齐的亚克力磨砂底板。
- **文件夹分组与无边框亚克力浮窗**：支持拖拽合并创建桌面文件夹分组、组内拖拽排序与拖出还原，点击即可展开 Fluent 亚克力浮窗。
- **120Hz+ 硬件弹簧与空白区 100% 穿透**：卡片悬停/按压由 `Microsoft.UI.Composition` 独立合成线程驱动；通过精确窗口区域裁剪（`SetWindowRgn`）保证壁纸空白处原生右键、框选零干扰。
- **全自动壁纸主题色（Auto）**：直接从当前桌面壁纸提取鲜活主色调（24 桶 HSL 评分），更换壁纸自动同步卡片描边、拖拽高亮、音频频谱、进度条与柔雾底板。

### 2. 沉浸式动态任务栏 & 顶部任务栏守护
- **96 分区无缝融色 + 水彩浸润动效**：桌面平时全透明（内嵌 213 KB Win11 26H2 XAML TAP 清除系统底板）；应用窗口最大化落位后，实时采样接缝下方 96 分区像素，以水彩浸润动效无缝融接，并自动屏蔽系统托盘弹窗、开始菜单与窗口关闭按钮红框悬停造成的误染色。
- **窗口透明度同步**：支持自适应融色与经典深邃暗色两种风格，遇到半透明/亚克力窗口自动反算真实窗口不透明度。
- **顶部任务栏防遮挡守护（`topTaskbarGuard`）**：适配 Windows 顶部任务栏布局，自动将启动或最大化后钻入顶部任务栏下方导致标题栏不可点的窗口推回工作区，同时智能放行鼠标拖拽、全屏游戏与全屏视频。

### 3. 底部桌面生态组件（Per-Pixel Alpha 真透明浮层）
- **右下角时钟天气 + 纯矢量动态小哈基米**：
  - 支持 Windows 原生定位 + 中文城市反查与自定义城市；底板可选同步主题色的空气感宽羽化柔雾。
  - 右侧常驻纯 GDI+ 矢量动态二头身 **Gemini 哈基米**（仅增 ~32 KB，零 WebView、零位图素材），随实时天气与昼夜自动切换 **6 种形态**：晴天（`ω` 猫嘴 + 扁平旋转小太阳）、多云（怀抱微笑云）、下雨（星空小伞 + 渐隐斜雨）、雷阵雨（标准 `の` 字回旋晕晕眼 + 轻抖 + 闪电）、下雪（流苏针织围巾 + 渐隐飘雪）、夜间晴（香睡鼻涕泡 + 弯月 `Zzz`）。
  - **VSync 悬停让位微交互**：平时右下角回收站与设置按钮淡出隐藏、时钟天气与小哈基米舒展靠右；鼠标移入右下角时以原生屏幕刷新率丝滑左移让位并淡入控制按钮。
- **左下角 SMTC 迷你播放器**：事件驱动同步系统媒体封面、曲名与进度条；未悬停时自动隐藏切歌按钮让曲名与进度条拉满全宽，悬停平滑收缩并浮出控制按钮。
- **底部居中流光音频频谱**：WASAPI 系统音频回环 2048 点 FFT，支持 **圆角胶囊 / 利落直角 / 圆润波形** 3 种形态、常驻/关闭峰值悬浮帽、主题色渐变与 X/Y 屏幕偏移；静音或主屏存在最大化窗口时平滑淡出并自动 0% CPU 休眠。

### 4. 模块化 Fluent 2 设置中心
原生 WinUI 3 `DesktopAcrylicBackdrop` 设置窗口，全部 37 项参数按 **7 大模块** 清晰归类、修改即时生效并持久化：
- **磁贴墙**：尺寸与间距 / 排列与排序 / 标签与交互动效
- **外观与材质**：主题强调色（含自动壁纸取色 & 自定义取色器）/ 卡片透明度 / 亚克力磨砂
- **沉浸任务栏**：动态水彩融色 / 顶部任务栏守护
- **时钟与天气**：显示与外观（含动态小哈基米开关）/ 定位与底部高度
- **迷你播放器**：媒体控制条 / 外观与位置
- **音频频谱**：开关与视觉形态 / 尺寸与灵敏度 / 屏幕位置偏移
- **系统与维护**：Windows 桌面集成 / 同步与封面 / 诊断与快捷维护

---

## 运行环境与快速开始

- **系统要求**：Windows 10 19041+ / Windows 11（推荐 Windows 11 24H2 / 26H2 x64）
- **运行时要求**：[.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) 与 [Windows App Runtime 1.8 (x64)](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)
- **直接运行**：确保 `TileDesk.exe`、`App.xbf`、`TileDesk.pri` 位于同一目录，双击 `TileDesk.exe` 即可启动。

### 常用交互
| 操作 | 效果 |
| :--- | :--- |
| 单击卡片 | 启动应用 / 打开文件或展开分组浮窗 |
| 拖拽卡片 | 自由网格落位、拖拽合并分组，或拖至右下角回收站删除 |
| `Ctrl + 滚轮` | 快速等比缩放卡片尺寸（自动保持 2:3 并保存） |
| 右键卡片 | 打开 / 定位 / 属性 / 自定义封面 / Steam AppID 封面 / 重命名 / 隐藏 / 删除 |
| 移入右下角 | 时钟天气与小哈基米平滑左移，浮出回收站与设置入口（托盘图标同样可用） |

### 命令行参数
```powershell
TileDesk.exe --windowed       # 独立窗口预览模式（调试用）
TileDesk.exe --multi          # 允许与现有实例并存运行
TileDesk.exe --data <目录>     # 指定独立配置与缓存目录
TileDesk.exe --test-settings  # 启动后自动打开设置中心
```

---

## 从源码编译与单文件打包

需要安装 **.NET 8 SDK (x64)**。克隆仓库后，在根目录直接执行一键打包脚本：

```powershell
powershell -ExecutionPolicy Bypass -File .\publish.ps1
```

脚本会自动完成：
1. 编译 213 KB 轻量化 `TaskbarTap`（Win11 XAML TAP COM 组件）并嵌入主程序资源；
2. 以单文件模式发布 x64 `TileDesk.exe`；
3. 将必需的 `App.xbf` 与 `TileDesk.pri` 输出到 `dist\` 目录，直接拷贝 `dist\` 中的 3 个文件即可分发运行。

---

## 仓库目录结构

```text
TileDesk/
├─ App.xaml / App.xaml.cs          # WinUI 3 应用入口与单实例管理
├─ Version.cs                      # 统一版本号（5.0.0）
├─ TileDesk.csproj                 # 主项目配置（内嵌资源与 TAP 自动预构建）
├─ publish.ps1                     # 一键单文件发布脚本
├─ Assets/
│  ├─ app.ico                      # 内嵌多尺寸应用与托盘图标
│  └─ settings-bg.jpg              # 内嵌设置中心右下角柔边羽化底图
├─ Core/
│  ├─ Config.cs                    # 100% 兼容 v4 键名的配置读写与持久化
│  ├─ Native.cs                    # Win32 / DWM / Shell P/Invoke 封装
│  ├─ DesktopScanner.cs            # 桌面扫描、图标提取、Steam 封面解析与排序
│  ├─ WallpaperBlurService.cs      # 壁纸监听、磨砂纹理烘焙与自动主色调提取
│  ├─ ImmersiveTaskbarService.cs   # 96 分区水彩动态任务栏与顶部任务栏防遮挡
│  ├─ LayeredOverlayHost.cs        # 零 WinForms 依赖的 32bpp 预乘透明分层浮层
│  ├─ AcrylicHelper.cs             # WinUI 3 DesktopAcrylicBackdrop 控制器
│  ├─ SystemIntegration.cs         # 原生桌面图标显隐与开机自启管理
│  └─ Clock.cs                     # 高精度单调时钟
├─ Wall/
│  └─ TileWallWindow.xaml.cs       # GPU 磁贴墙主窗口、拖拽分组与窗口区域裁剪
├─ Widgets/
│  ├─ DesktopWidgetsBar.cs         # 迷你播放器、音频频谱、时钟天气与悬停让位调度
│  └─ HakimiWeatherRenderer.cs     # 纯 GDI+ 矢量动态二头身小哈基米 6 态渲染器
├─ Media/
│  ├─ AudioSpectrum.cs             # WASAPI 全局音频回环采集与 2048 点 FFT
│  └─ NowPlayingMonitor.cs         # SMTC 系统媒体会话与专辑封面监听
├─ UI/
│  ├─ SettingsWindow.cs            # 7 模块 Fluent 2 原生设置中心
│  ├─ CornerButtonsOverlay.cs      # 右下角径向羽化控制按钮浮层
│  ├─ GroupPopupWindow.cs          # 桌面分组亚克力展开浮窗
│  ├─ AcrylicMenuWindow.cs         # 原生系统亚克力上下文菜单
│  ├─ TileCardFactory.cs           # 磁贴分组缩略与 Composition 硬件弹簧工厂
│  ├─ DragPreviewWindow.cs         # 跨层拖拽跟随预览浮窗
│  ├─ InputDialogWindow.cs         # 原生亚克力输入弹窗
│  └─ TrayIconHost.cs              # 系统托盘图标与右键菜单宿主
└─ TaskbarTap/                     # 独立编译并内嵌的 Win11 任务栏 XAML TAP 组件
   ├─ TileDeskTaskbarTap.csproj
   ├─ TaskbarTapSite.cs
   ├─ NativeMethods.json
   └─ NativeMethods.txt
```

---

## 数据与日志位置

所有用户数据默认保存在 `%LOCALAPPDATA%\TileDesk\`，更新程序不会覆盖个人布局与封面缓存：
- 配置文件：`%LOCALAPPDATA%\TileDesk\config.json`
- Steam 封面缓存：`%LOCALAPPDATA%\TileDesk\art\`
- 自定义封面：`%LOCALAPPDATA%\TileDesk\covers\`
- 运行日志：`%LOCALAPPDATA%\TileDesk\tiledesk-v5.log`
