<div align="center">

# TileDesk

**Windows 11 原生 WinUI 3 + DirectComposition GPU 桌面磁贴墙**

> ✨ **本项目全部代码均由哈基米（Gemini）输出** ✨

[![Version](https://img.shields.io/badge/Release-v5.0.2.1-7C9EFF?style=flat-square)](https://github.com/Myuseru/TileDesk/releases/tag/v5.0.2.1)
[![Platform](https://img.shields.io/badge/Windows-11%20x64-60CDFF?style=flat-square)](https://github.com/Myuseru/TileDesk)
[![Engine](https://img.shields.io/badge/WinUI%203-DirectComposition%20GPU-A78BFA?style=flat-square)](https://github.com/Myuseru/TileDesk)
[![Single EXE](https://img.shields.io/badge/Package-Pure%20Single%20EXE-34D399?style=flat-square)](https://github.com/Myuseru/TileDesk/releases/tag/v5.0.2.1)

<br />

<img src="docs/demo-desktop.svg" alt="TileDesk v5.0.1 桌面全景动态演示" width="100%" />

</div>

---

**TileDesk v5** 是一次面向 Windows 11 的全栈原生架构重构：彻底告别陈旧 GDI 整窗重绘，采用 **.NET 8 + WinUI 3 + DirectComposition GPU** 硬件合成引擎，将桌面快捷方式、Steam 游戏与文件夹化作 2:3 亚克力海报磁贴墙；并深度融合 **96 分区水彩动态任务栏**、**全局流光音频频谱**、**SMTC 迷你播放器** 与 **纯矢量动态小哈基米天气精灵**。

> **100% 纯单文件交付**：从 `v5.0.1` 起，不再需要任何伴随的 `.dll`、`.xbf` 或 `.pri` 散落文件——整个程序已收拢为**单个独立的 `TileDesk.exe`**（内嵌应用图标、设置底图与 213 KB 轻量化 Win11 XAML TAP），下载后双击即可运行。

---

## 核心特性一览

<table>
<tr>
<td width="50%" valign="top">

### 🎴 GPU 硬件合成磁贴墙
- **2:3 封面海报墙**：自动匹配桌面与 Steam 本地/云端竖版封面（兼容新版哈希缓存目录）；无封面应用采用与壁纸像素级对齐的亚克力磨砂底板。
- **拖拽分组 & 无边框亚克力浮窗**：卡片拖拽叠加即可建组、组内排序与拖出还原，点击展开原生亚克力分组浮窗。
- **120Hz+ 硬件弹簧 & 空白穿透**：`Microsoft.UI.Composition` 独立合成线程驱动弹性微动；精确窗口区域裁剪保证桌面空白区原生右键与框选 100% 穿透。
- **全自动壁纸取色（`Auto`）**：24 桶 HSL 算法从当前壁纸提取鲜活主色调，换壁纸即时联动全局强调色与组件柔雾底板。

</td>
<td width="50%" valign="top">

### 🌊 沉浸式动态任务栏 & 顶部守护
- **96 分区水彩融色**：内嵌 213 KB Win11 XAML TAP，桌面平时全透明；窗口最大化落位后实时采样接缝 96 分区，以水彩浸润动效无缝融色。
- **防误染色隔离**：智能屏蔽开始菜单、系统托盘溢出弹窗与窗口关闭按钮红框悬停，自动反算半透明/亚克力窗口真实透明度。
- **顶部任务栏防遮挡（`topTaskbarGuard`）**：专治 Windows 顶部任务栏场景下程序窗口钻入任务栏底部的顽疾，自动将遮挡窗口推回可见工作区（自动放行拖拽、全屏游戏与视频）。

</td>
</tr>
<tr>
<td width="50%" valign="top">

### 🎵 底部流光频谱 & 迷你播放器
- **WASAPI 全局音频频谱**：2048 点 FFT，支持 **圆角胶囊 / 利落直角 / 圆润波形** 3 种形态、常驻/关闭峰值悬浮帽、主题色渐变与 X/Y 自由偏移。
- **0% CPU 自动休眠**：静音或主屏存在最大化窗口时平滑淡出并自动休眠采集线程。
- **SMTC 迷你播放器**：实时同步系统媒体封面与进度条；常态隐藏按钮让歌名拉满全宽，鼠标悬停 VSync 高刷收缩并展开切歌控制。

</td>
<td width="50%" valign="top">

### 🐱 悬停让位时钟 & 动态天气小哈基米
- **实时定位中文天气**：原生 Windows 定位 + 中文反查 + 自定义城市，可选同步主题色的空气感宽羽化柔雾底板。
- **VSync 悬停让位微交互**：平时右下角回收站与设置按钮淡隐，时钟天气与小哈基米舒展靠右；鼠标移入以原生屏幕刷新率丝滑左移让位并展开控制按钮。
- **纯矢量动态二头身小哈基米**：零 WebView、零外部贴图、仅增 ~32 KB，随实时天气与昼夜自动切换 6 种动态形态，遮挡时自动休眠。

</td>
</tr>
</table>

---

## 动态二头身小哈基米 · 天气 6 态演示

> 纯 C# GDI+ 矢量路径实时渲染（任意 4K / 高 DPI 锐利不糊），支持在设置中心「时钟与天气」一键开关：

<div align="center">
  <img src="docs/demo-hakimi-weather.svg" alt="纯矢量动态二头身小哈基米 6 态天气演示" width="100%" />
</div>

---

## 7 模块 Fluent 2 设置中心

原生 WinUI 3 `DesktopAcrylicBackdrop` 设置中心，全部 **37 项配置** 按模块与子节归类，改完即时生效并 100% 兼容 v4 `config.json`：

| 模块 | 分组与核心设置 |
| :--- | :--- |
| **磁贴墙** | 尺寸与间距（2:3 自动比例 / 圆角） · 排列与排序（自由落位 / 4 种排序 / 倒序） · 标签与 120Hz 硬件弹簧 / 空闲淡出 |
| **外观与材质** | 主题强调色（**自动壁纸取色** / 预设 / 自定义取色器） · 卡片与封面独立透明度 · 亚克力磨砂模糊 / 饱和度 / 明度 |
| **沉浸任务栏** | 动态水彩融色（自适应颜料浸润 / 经典深邃暗色） · 顶部任务栏防遮挡守护 |
| **时钟与天气** | 时钟天气开关 · 柔雾底板 · **动态小哈基米开关** · 自定义城市 · 底部组件统一上提高度 |
| **迷你播放器** | SMTC 播放控制条开关 · 柔雾底板浓度 · 宽度与左边距 |
| **音频频谱** | 形态（胶囊 / 直角 / 波形） · 主题色融合 · 峰值悬浮帽 · 柱数 / 高度 / 宽度 / 回落灵敏度 · X / Y 位置偏移 |
| **系统与维护** | 隐藏原生桌面图标 · 开机自启 · 桌面文件监听 · Steam 海报自动补全 · 详细日志 · 一键打开目录 / 恢复默认外观 |

---

## 快速开始

### 运行环境
- **操作系统**：Windows 10 19041+ / Windows 11（推荐 Windows 11 24H2 / 26H2 x64）
- **运行时**：[.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) 与 [Windows App Runtime 1.8 (x64)](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)

### 下载即用
前往 [Releases](https://github.com/Myuseru/TileDesk/releases) 下载单个 **`TileDesk.exe`**，放到任意文件夹直接双击运行，无需安装、无散落伴随文件。

### 常用交互
| 操作 | 效果 |
| :--- | :--- |
| 单击卡片 | 启动应用 / 打开文件，或展开文件夹亚克力分组浮窗 |
| 拖拽卡片 | 自由网格落位、拖拽叠放合并分组，或拖至右下角回收站删除 |
| `Ctrl + 滚轮` | 实时等比缩放卡片尺寸（自动保持 2:3 比例并保存） |
| 右键卡片 | 打开 / 定位 / 属性 / 自定义封面 / Steam AppID 封面 / 重命名 / 隐藏 / 删除 |
| 移入右下角 | 时钟天气与小哈基米平滑左移，浮出回收站与设置按钮（托盘图标同样可用） |

### 命令行参数
```powershell
TileDesk.exe --windowed       # 独立窗口预览模式（调试用）
TileDesk.exe --multi          # 允许与现有实例并存运行
TileDesk.exe --settings       # 启动后直接打开设置中心
TileDesk.exe --data <目录>     # 指定独立配置与缓存目录
```

---

## 从源码编译纯单文件 EXE

需安装 **.NET 8 SDK (x64)**。克隆仓库后在根目录执行一键脚本即可生成独立 `dist\TileDesk.exe`：

```powershell
powershell -ExecutionPolicy Bypass -File .\publish.ps1
```

脚本会自动先编译 213 KB 的 `TaskbarTap`（Win11 XAML TAP）并作为内嵌资源打包进主程序，最终在 `dist\` 下输出**单个可直接运行的 `TileDesk.exe`**。

---

## 仓库目录结构与数据路径

<details>
<summary>点击展开完整源码目录结构</summary>

```text
TileDesk/
├─ App.xaml / App.xaml.cs          # WinUI 3 应用入口（纯 C# 资源加载，零 xbf/pri 外部依赖）
├─ Version.cs                      # 统一版本号（5.0.2.1）
├─ TileDesk.csproj                 # 主项目配置（内嵌图标、底图与 TAP 自动预构建）
├─ publish.ps1                     # 一键单文件发布脚本
├─ docs/                           # README 动态演示 SVG 动画
├─ Assets/
│  ├─ app.ico                      # 内嵌多尺寸应用与托盘图标
│  └─ settings-bg.jpg              # 内嵌设置中心右下角柔边羽化底图
├─ Core/
│  ├─ Config.cs                    # 100% 兼容 v4 键名的配置模型与持久化
│  ├─ Native.cs                    # Win32 / DWM / Shell P/Invoke 封装
│  ├─ DesktopScanner.cs            # 桌面扫描、图标提取、Steam 封面解析与排序
│  ├─ WallpaperBlurService.cs      # 壁纸监听、磨砂烘焙与 24 桶自动主题色提取
│  ├─ ImmersiveTaskbarService.cs   # 96 分区水彩动态任务栏与顶部任务栏防遮挡
│  ├─ LayeredOverlayHost.cs        # 零 WinForms 依赖 32bpp 预乘透明分层浮层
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

</details>

所有用户数据默认保存在 `%LOCALAPPDATA%\TileDesk\`，升级程序不会丢失个人布局与封面缓存：
- 配置文件：`%LOCALAPPDATA%\TileDesk\config.json`
- Steam 封面缓存：`%LOCALAPPDATA%\TileDesk\art\`
- 自定义封面：`%LOCALAPPDATA%\TileDesk\covers\`
- 运行日志：`%LOCALAPPDATA%\TileDesk\tiledesk-v5.log`
