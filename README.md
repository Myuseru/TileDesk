<div align="center">

> **✨ 特别声明：本项目全部代码均由哈基米独立编写完成，没有一点点人类成分！🐾**

<br/>

<img src="src/app-icon.png" width="128" height="128" alt="TileDesk Icon" />

# TileDesk

**轻量、优雅、面向 Windows 11 现代美学的桌面磁贴墙**

[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square&logo=windows)](https://github.com/Myuseru/TileDesk)
[![Runtime](https://img.shields.io/badge/Runtime-.NET%20Framework%204.x-512BD4?style=flat-square)](https://github.com/Myuseru/TileDesk)
[![Packaging](https://img.shields.io/badge/Build-Single%20EXE%20%3C%201MB-10B981?style=flat-square)](https://github.com/Myuseru/TileDesk/releases)
[![Release](https://img.shields.io/badge/Version-v4.1.0%20Fluent%20Motion-8B5CF6?style=flat-square)](https://github.com/Myuseru/TileDesk/releases)

零第三方依赖 · 单文件即开即用 · 原生 4K 丝滑物理动效 · 纯空闲 0% CPU

</div>

---

## 核心特性

### 🪟 Windows 11 Fluent 材质与美学
- **真实壁纸亚克力毛玻璃**：异步采样系统桌面壁纸并生成高质量模糊与饱和度增强层，配合可控噪点纹理与真实接触偏移双层投影，让每张磁贴自然融入桌面。
- **游戏封面与图片缩略图**：自动解析桌面快捷方式（`.lnk` / `.url`）、识别 Steam AppID 并缓存高清竖版海报；图片文件（JPG / PNG / WebP / HEIC / AVIF 等，带 EXIF 方向自动校正）自动渲染高清缩略图，同时支持右键自定义本地封面或按 Steam AppID 拉取封面。
- **桌面文件夹磁贴分组**：直接与真实桌面文件夹双向同步——拖拽一张卡片停在另一张卡片或文件夹中心即可合并建组 / 移入文件夹，闭合态展示干净通透的 **2×3 迷你缩略图网格**（含图片缩略图与游戏封面），单击弹出 Win11 原生亚克力浮窗，支持行内重命名、组内拖拽排序、拖出弹窗移回桌面、一键解散与资源管理器直达。
- **纯 DWM 亚克力右键菜单**：无边框原生圆角、阴影与系统级 `TransientWindow` 亚克力模糊，支持完整键盘（`↑`/`↓`/`Enter`/`Esc`）与鼠标操作。
- **通透亚克力设置中心**：6 大分类侧边导航、即时增量生效（改动参数零卡顿重绘）、支持实时主题色联动、内置柔光羽化哈基米叠底背景。

### ✨ 现代物理动效与 4K 高性能渲染
- **独立物理弹簧系统**：每张磁贴拥有独立的临界/微过冲弹性弹簧（错峰波浪入场、多卡同时平滑悬停进退场、按下弹性回缩、点击水波纹、启动双层扩散流光环、拖拽弹簧让位）。
- **指针追踪镜面高光与 Reveal 边框**：鼠标滑过卡片表面时，斜向玻璃镜面光带与高光边框随指针位置流转。
- **原生 Win32 DIB 极速合成管线**：
  - 预烘焙阶段采用高质量 GDI+ 矢量抗锯齿，运行时直接通过 `msimg32!AlphaBlend` 在 32bpp 预乘 DIB 上进行硬件级加速合成（单张 4K 卡片合成仅 `0.37 ~ 0.88 ms`）；
  - 两阶段空闲时间片异步预烘焙（常态 + 悬停双缓冲），首次悬停零卡顿；
  - 独立拖拽悬浮层窗口：封面卡拖拽走纯 GPU `SetWindowPos` 平移（`0.05 ms`），无封面亚克力卡拖拽每帧仅 `< 0.8 ms` 实时采样当前坐标壁纸，呈现真正“在壁纸上流动的毛玻璃”，换位与松手瞬时同步重烤无缝衔接。
- **零功耗空闲策略**：高精度按需帧时钟（支持 60Hz / 高刷屏自适应），静止自动降为 0fps，纯空闲 CPU 占用 **0.00%**；支持定时空闲优雅淡出。

### 🎵 桌面一体生态组件
- **独立流光胶囊音频频谱**：基于 WASAPI Loopback 捕获全局系统音频（兼容任意播放器、浏览器与游戏），支持 72 频段动态频谱、主题/专辑色渐变、物理重力回落 Peak Hold 峰值帽；桌面被全屏/其他窗口遮挡或静音时自动休眠。
- **迷你正在播放控制条**：基于 Windows SMTC 事件驱动监控，实时显示曲名、歌手、专辑封面、柔和环境光晕与进度条，支持上一首 / 播放暂停 / 下一首控制。
- **桌面信息条（时钟 + 实时天气）**：等宽翻动数字时钟与日期显示，支持自动定位或手动指定城市获取实时天气与局部刷新天气微动画。

---

## 快速上手

1. 前往 [Releases](https://github.com/Myuseru/TileDesk/releases) 下载单文件可执行程序 **`TileDesk.exe`**。
2. 放到任意目录双击运行即可，无需安装额外运行时（Windows 11 自带 `.NET Framework 4.8`）。
3. 首次运行会自动读取当前桌面快捷方式与项目，配置文件与缓存保存在 `%LOCALAPPDATA%\TileDesk\`。

### 常用交互与快捷键

| 操作 | 效果 |
|---|---|
| **左键单击磁贴** | 播放水波纹与流光启动环并打开应用 / 文件夹 |
| **右键单击磁贴** | 打开亚克力菜单（打开、所在位置、属性、自定义封面、Steam AppID 封面、隐藏、重命名、删除） |
| **按住拖拽磁贴** | 拖到另一张卡片/文件夹中心停留可合并建组或移入文件夹；边缘停留可自由换位或自动挤位排序；拖到右下角回收站即可删除 |
| **单击分组文件夹** | 弹出 Win11 亚克力浮窗预览组内全部卡片（点击标题行内重命名、组内拖拽排序、拖出弹窗移回桌面） |
| **鼠标滚轮** | 惯性平滑滚动磁贴墙 |
| **`Ctrl` + 滚轮** | 实时无级缩放磁贴卡片尺寸 |
| **屏幕右边缘左滑** | 快速唤起 Windows 11 通知中心（可在设置中开关） |
| **托盘图标双击 / 右键** | 快速显示/隐藏磁贴墙，或打开完整管理菜单 |

---

## 模块化源码架构

```text
TileDesk/
├── build.ps1                      # 零依赖单文件构建脚本（Roslyn csc.exe + WinRT 自动探测）
└── src/
    ├── Program.cs                 # 程序入口、命令行参数解析与单实例守护
    ├── Version.cs                 # 统一版本号定义
    ├── AssemblyInfo.cs            # 程序集元数据
    ├── app.manifest               # DPI 感知与长路径清单
    ├── app.ico / app-icon.png     # 7 档分辨率统一应用图标资源
    ├── settings-bg.jpg            # 设置中心柔光叠底插画资源
    ├── Core/
    │   ├── Config.cs              # JSON 配置序列化与增量变更标记 (SettingChangeFlags)
    │   ├── Native.cs              # Win32 / DWM / Shell / AlphaBlend P/Invoke 封装
    │   ├── DesktopHost.cs         # Win11 桌面壳层锚定、原生图标切换与自启集成
    │   ├── ImageFx.cs             # 高速 BoxBlur 与主色调提取
    │   ├── TileItem.cs            # 磁贴数据模型、DIB 缓存与独立物理弹簧状态
    │   └── TileLibrary.cs         # Shell 图标 LRU 缓存与 Steam 海报解析/拉取
    ├── Engine/
    │   ├── ClockAndScheduler.cs   # 高精度按需帧时钟 (FrameClock)
    │   ├── SpringPhysics.cs       # 1D / 2D 弹簧物理引擎与缓动曲线
    │   ├── LayerSurface.cs        # 零泄漏 32bpp DIB 分层画布与 AlphaBlend 合成器
    │   └── MaterialEngine.cs      # Win11 亚克力、双层投影工厂与镜面高光渲染
    ├── Media/
    │   ├── NowPlayingMonitor.cs   # WinRT SMTC 事件驱动媒体监控
    │   └── AudioSpectrum.cs       # 自适应休眠 WASAPI 回环 FFT 音频频谱引擎
    ├── Wall/
    │   ├── TileLayoutEngine.cs    # 网格排版、自由坐标记忆与底部组件避障算法
    │   ├── TileCardRenderer.cs    # 磁贴预烘焙、实时合成与拖拽覆盖层构建
    │   ├── TileWallForm.cs        # 磁贴墙主窗体、物理帧循环、脏区管理与交互状态机
    │   └── TileWallMenus.cs       # 磁贴菜单、控制菜单、托盘与文件操作
    ├── Widgets/
    │   ├── DragPreviewWindow.cs   # 独立拖拽悬浮层（纯 GPU 封面平移 / 实时流光毛玻璃）
    │   ├── NowPlayingWindow.cs    # 左下角迷你播放器浮层
    │   ├── SpectrumWindow.cs      # 底部独立流光音频频谱浮层
    │   └── DeskInfoWindow.cs      # 右下角时钟与实时天气信息条
    └── UI/
        ├── WpfHost.cs             # WPF 宿主、DWM 系统材质、Fluent 控件样式与内嵌资源加载
        ├── WpfMenu.cs             # 纯 DWM 实体命中 Win11 亚克力右键菜单
        ├── GroupPopupWindow.cs    # Win11 亚克力文件夹分组展开浮窗（支持行内重命名与拖出移出）
        ├── SettingsWindow.cs      # 通透亚克力 6 分类现代设置中心
        └── InputDialogWpf.cs      # Fluent 亚克力文本输入弹窗
```

---

## 从源码构建

### 环境要求
- Windows 10 / Windows 11 (x64)
- Visual Studio 2022 或更高版本（任意版本，仅使用内置 Roslyn `csc.exe`，无需安装 NuGet 包或外部 SDK）

### 一键编译

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

构建脚本会自动探测本机 Roslyn 编译器与 WinRT 元数据，在 `/warn:4` 零警告标准下将全部 27 个源文件与内嵌图标/背景资源编译打包为单个独立可执行文件：

- `build\TileDesk.exe`
- `dist\TileDesk.exe` / `dist\TileDesk-v4.0.1.exe`

### 命令行参数

| 参数 | 说明 |
|---|---|
| `--windowed` / `-w` | 以独立置顶预览窗口模式运行（方便调试或双开预览） |
| `--multi` | 跳过单实例互斥锁，允许与正在运行的主实例并存 |
| `--settings` | 启动后直接打开设置中心 |
| `--data <路径>` | 指定自定义配置与缓存目录 |
| `--install` / `--uninstall [--purge]` | 安装至用户目录并配置自启 / 卸载清理 |
