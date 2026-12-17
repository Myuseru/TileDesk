using System;
using System.IO;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using WinRT.Interop;

namespace TileDesk
{
    /// <summary>
    /// 100% 原生 WinUI 3 Fluent 2 设置中心：
    ///   · 微软官方 DesktopAcrylicBackdrop + 原生 NavigationView 6 大分类 + 哈基米柔光羽化底图；
    ///   · 所有参数修改实时保存并即时刷新磁贴墙与桌面组件。
    /// </summary>
    internal sealed class SettingsWindow : Window
    {
        private readonly Config cfg;
        private readonly Action<bool, bool> onApply; // (rebuildWallpaperBlur, reloadDesktopItems)
        private readonly Action onRequestAppExit;
        private readonly Action<bool> onOpenAiChat; // param: openProfilesManager
        private readonly Action onPreviewChibi;
        private readonly AcrylicBackdropHandle backdrop;
        private readonly StackPanel pageHost;
        private readonly ScrollViewer pageScroller;
        private readonly NavigationView nav;
        public bool IsGamepadFocused => gamepadFocusIdx >= 0;
        private sealed class GamepadSettingEntry
        {
            public FrameworkElement Visual;
            public Action<bool> SetHighlighted;
            public Action<int> OnAdjust;
            public Action OnActivate;
        }

        private readonly System.Collections.Generic.List<GamepadSettingEntry> gamepadItems =
            new System.Collections.Generic.List<GamepadSettingEntry>();
        private int gamepadFocusIdx = -1;
        private string currentTag = "wall";
        public IntPtr Hwnd { get; private set; }

        public SettingsWindow(Config config, Action<bool, bool> onApplyCallback, Action requestAppExit = null, string initialTag = "wall", Action<bool> openAiChat = null, Action previewChibi = null)
        {
            cfg = config;
            onApply = onApplyCallback;
            onRequestAppExit = requestAppExit;
            onOpenAiChat = openAiChat;
            onPreviewChibi = previewChibi;
            Title = $"TileDesk v{AppVersion.Text} 设置中心";

            backdrop = AcrylicBackdropHandle.Attach(
                this,
                kind: DesktopAcrylicKind.Thin,
                tintOpacity: 0.36f,
                luminosityOpacity: 0.78f,
                tintR: 26, tintG: 28, tintB: 34);

            var root = new Grid { RequestedTheme = ElementTheme.Dark };

            // 右下角真实柔边 Alpha 羽化叠底哈基米（直接从内嵌资源加载，无需散落 Assets 文件夹）
            var bgImg = new Image
            {
                Stretch = Stretch.Uniform,
                Width = 380,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Opacity = 0.28,
                IsHitTestVisible = false,
                Margin = new Thickness(0, 0, -6, -6)
            };
            root.Children.Add(bgImg);
            _ = LoadFeatheredBgAsync(bgImg);

            pageHost = new StackPanel
            {
                Padding = new Thickness(28, 20, 28, 28),
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            pageScroller = new ScrollViewer { Content = pageHost, UseSystemFocusVisuals = false };

            nav = new NavigationView
            {
                IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
                IsSettingsVisible = false,
                OpenPaneLength = 196,
                PaneDisplayMode = NavigationViewPaneDisplayMode.Left,
                UseSystemFocusVisuals = false,
                Content = pageScroller
            };

            nav.MenuItems.Add(MakeNavItem("wall", "磁贴墙", "\uF0E2"));
            nav.MenuItems.Add(MakeNavItem("material", "外观与材质", "\uE790"));
            nav.MenuItems.Add(MakeNavItem("taskbar", "沉浸任务栏", "\uE75B"));
            nav.MenuItems.Add(MakeNavItem("clock", "时钟与天气", "\uE823"));
            nav.MenuItems.Add(MakeNavItem("player", "迷你播放器", "\uE8D6"));
            nav.MenuItems.Add(MakeNavItem("spectrum", "音频频谱", "\uE9D9"));
            nav.MenuItems.Add(MakeNavItem("ai", "AI 助手", "\uE99A"));
            nav.MenuItems.Add(MakeNavItem("system", "系统与维护", "\uE713"));

            nav.SelectionChanged += (s, e) =>
            {
                if (e.SelectedItem is NavigationViewItem item && item.Tag is string tag)
                    ShowPage(tag);
            };

            root.Children.Add(nav);
            Content = root;

            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            Hwnd = hwnd;
            var appWin = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            string icoPath = TrayIconHost.EnsureAppIconFile();
            if (!string.IsNullOrEmpty(icoPath) && File.Exists(icoPath)) { try { appWin.SetIcon(icoPath); } catch { } }
            double sc = Native.GetWindowScale(hwnd);
            int pxW = (int)Math.Round(860 * sc);
            int pxH = (int)Math.Round(600 * sc);
            var wa = Native.PrimaryWorkingArea();
            appWin.MoveAndResize(new RectInt32(wa.Left + (wa.Width - pxW) / 2, wa.Top + (wa.Height - pxH) / 2, pxW, pxH));
            ExtendsContentIntoTitleBar = true;
            Native.SetImmersiveDarkMode(hwnd, true);

            SelectPage(string.IsNullOrWhiteSpace(initialTag) ? "wall" : initialTag);
        }

        public void SelectPage(string tag)
        {
            foreach (object obj in nav.MenuItems)
            {
                if (obj is NavigationViewItem item && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    if (ReferenceEquals(nav.SelectedItem, item)) ShowPage(tag);
                    else nav.SelectedItem = item;
                    return;
                }
            }
            if (nav.MenuItems.Count > 0) nav.SelectedItem = nav.MenuItems[0];
        }

        private static NavigationViewItem MakeNavItem(string tag, string label, string glyph) =>
            new NavigationViewItem { Tag = tag, Content = label, Icon = new FontIcon { Glyph = glyph }, UseSystemFocusVisuals = false };

        private void ShowPage(string tag)
        {
            currentTag = tag;
            gamepadItems.Clear();
            gamepadFocusIdx = -1;
            pageHost.Children.Clear();
            switch (tag)
            {
                case "wall":
                    AddTitle("磁贴墙");
                    AddSection("尺寸与间距");
                    AddSlider("卡片宽度（高度自动保持 2:3）", cfg.cardWidth, 70, 260, 1, "px", v => { cfg.cardWidth = (int)Math.Round(v); cfg.cardHeight = (int)Math.Round(cfg.cardWidth * 1.495); Apply(false, false); });
                    AddSlider("卡片间距", cfg.gap, 0, 48, 1, "px", v => { cfg.gap = (int)Math.Round(v); Apply(false, false); });
                    AddSlider("墙面边距", cfg.padding, 0, 96, 2, "px", v => { cfg.padding = (int)Math.Round(v); Apply(false, false); });
                    string cornerLabel = DwmBackdropTilePool.IsPerformanceMode(cfg.wallBackdropMode)
                        ? "封面卡片圆角（性能模式无封面卡圆角请在「外观与材质」调节）"
                        : "卡片圆角";
                    AddSlider(cornerLabel, cfg.cornerRadius, 0, 32, 1, "px", v => { cfg.cornerRadius = (int)Math.Round(v); Apply(false, false); });

                    AddSection("排列与排序");
                    AddToggle("自动排列卡片", "关闭时支持自由拖拽到任意网格坐标并记忆落位", cfg.autoArrange, v => { cfg.autoArrange = v; Apply(false, false); });
                    AddComboBox("排序依据",
                        new[] { ("Name", "按名称"), ("Date", "按修改日期"), ("Kind", "按文件类型"), ("Custom", "自定义顺序") },
                        cfg.sortMode,
                        v => { cfg.sortMode = v; cfg.positions.Clear(); Apply(false, true); });
                    AddToggle("倒序排列", "反转当前排序方向", cfg.sortDescending, v => { cfg.sortDescending = v; cfg.positions.Clear(); Apply(false, true); });

                    AddSection("标签与交互动效");
                    AddToggle("始终显示卡片名称", "关闭时仅在鼠标悬停卡片时显示名称", cfg.showLabels, v => { cfg.showLabels = v; Apply(false, false); });
                    AddToggle("悬停显示名称", "未常显名称时，鼠标悬停浮出标题", cfg.labelsOnHover, v => { cfg.labelsOnHover = v; Apply(false, false); });
                    AddToggle("现代 SVG 系统图标集", "开启后将文件夹、文档、代码、影音、压缩包等系统通用图标切换为简洁双色 SVG 风格（右键任意卡片或分组也可单独挑选）", cfg.useModernSvgSystemIcons, v => { cfg.useModernSvgSystemIcons = v; Apply(false, false); });
                    AddToggle("GPU 硬件弹簧动效", "使用 Microsoft.UI.Composition 独立合成线程 120Hz+ 弹簧", cfg.fluentMotion, v => { cfg.fluentMotion = v; Apply(false, false); });
                    AddToggle("Xbox 手柄 / 掌机桌面导航", "支持磁贴墙、分组、菜单、设置页、底部播放器、角落按钮与系统任务栏全区切换，附智能避让操作提示（游戏/应用前台自动放行）", cfg.enableGamepadNav, v => { cfg.enableGamepadNav = v; Apply(false, false); });
                    AddSlider("空闲自动淡出时间（0 = 永不淡出）", cfg.idleHideSeconds, 0, 180, 1, "秒", v => { cfg.idleHideSeconds = Math.Round(v); Apply(false, false); });
                    break;

                case "material":
                    AddTitle("外观与材质");
                    AddSection("主题强调色与封面");
                    AddAccentColorPalette();
                    AddSlider("封面图不透明度（悬停自动变 100% 实色）", cfg.coverOpacity * 100, 15, 100, 1, "%", v => { cfg.coverOpacity = v / 100.0; Apply(false, false); });

                    bool isPerf = DwmBackdropTilePool.IsPerformanceMode(cfg.wallBackdropMode);
                    AddSection("亚克力渲染模式");
                    AddComboBox("卡片与分组底板模式",
                        new[]
                        {
                            ("Acrylic", "经典亚克力（默认 · 绘制壁纸，画质与大圆角最佳）"),
                            ("AcrylicPerformance", "亚克力性能模式（GPU 实时直透，省内存且支持动态壁纸）")
                        },
                        isPerf ? "AcrylicPerformance" : "Acrylic",
                        v =>
                        {
                            int prevFocus = gamepadFocusIdx;
                            cfg.wallBackdropMode = v;
                            Apply(true, false);
                            // 立即刷新当前页，只展示所选模式专属且真正生效的调节滑块；若正处于手柄焦点则保持白框高亮
                            ShowPage("material");
                            if (prevFocus >= 0 && gamepadItems.Count > 0)
                                SetGamepadItemFocus(Math.Clamp(prevFocus, 0, gamepadItems.Count - 1));
                        });

                    if (!isPerf)
                    {
                        AddSection("经典亚克力参数（绘制壁纸 · 独立保存）");
                        AddSlider("卡片整体不透明度", cfg.cardOpacity * 100, 10, 100, 1, "%", v => { cfg.cardOpacity = v / 100.0; Apply(false, false); });
                        AddSlider("壁纸模糊半径（0 = 清晰透明）", cfg.acrylicBlur, 0, 64, 1, "px", v => { cfg.acrylicBlur = (int)Math.Round(v); Apply(true, false); });
                        AddSlider("壁纸色彩饱和度", cfg.acrylicSaturation * 100, 50, 220, 5, "%", v => { cfg.acrylicSaturation = v / 100.0; Apply(true, false); });
                        AddSlider("亚克力着色浓度", cfg.acrylicTintOpacity * 100, 0, 95, 1, "%", v => { cfg.acrylicTintOpacity = v / 100.0; Apply(false, false); });
                        AddSlider("玻璃着色明度（低=炭黑，高=霜白）", cfg.acrylicBrightness * 100, 2, 98, 1, "%", v => { cfg.acrylicBrightness = v / 100.0; Apply(false, false); });
                    }
                    else
                    {
                        AddSection("亚克力性能模式参数（Win11 原生引擎 · 仅保留真实生效项）");
                        AddSlider("压光与通透度（0% 最通透，60%~80% 接近设置页，越高越深沉）", cfg.perfAcrylicLuminosity * 100, 0, 95, 1, "%", v => { cfg.perfAcrylicLuminosity = v / 100.0; Apply(false, false); });
                        AddSlider("玻璃底色明度（低=炭黑暗玻璃，高=霜白浅玻璃）", cfg.perfAcrylicBrightness * 100, 2, 98, 1, "%", v => { cfg.perfAcrylicBrightness = v / 100.0; Apply(false, false); });
                        string curPerfCorner = ((int)DwmBackdropTilePool.NormalizePerfCornerDip(cfg.perfCornerRadius)).ToString();
                        AddComboBox("无封面卡片与分组圆角（Win11 DWM 硬件三档）",
                            new[]
                            {
                                ("8", "标准圆角（8px，默认）"),
                                ("4", "微圆角（4px）"),
                                ("0", "直角（0px）")
                            },
                            curPerfCorner,
                            v => { cfg.perfCornerRadius = int.TryParse(v, out int r) ? r : 8; Apply(false, false); });
                        var perfNote = MakeSettingCard();
                        perfNote.Child = new TextBlock
                        {
                            Text = "说明：性能模式使用 Win11 原生 DesktopAcrylicController（0 壁纸绘制、支持动态壁纸），模糊半径由系统 DWM 固定，拉动「压光与通透度」与「玻璃底色明度」即可实时调节深浅与通透感；如需自定义模糊半径或大圆角，请切换为「经典亚克力」。",
                            FontSize = 12,
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(175, 215, 222, 234))
                        };
                        pageHost.Children.Add(perfNote);
                    }
                    break;

                case "taskbar":
                    AddTitle("沉浸任务栏");
                    AddSection("动态水彩融色");
                    AddToggle("沉浸式动态任务栏（TranslucentTB 融合）", "桌面平时全透明；窗口最大化落位后以水彩浸润动效 96 分区无缝融色", cfg.immersiveTaskbar, v => { cfg.immersiveTaskbar = v; Apply(false, false); });
                    AddComboBox("最大化沉浸风格",
                        new[] { ("AdaptiveAcrylic", "iOS 自适应颜料浸润（推荐）"), ("DarkAcrylic", "经典深邃暗色（可调不透明度）") },
                        string.Equals(cfg.taskbarMaxStyle, "DarkAcrylic", StringComparison.OrdinalIgnoreCase) ? "DarkAcrylic" : "AdaptiveAcrylic",
                        v => { cfg.taskbarMaxStyle = v; Apply(false, false); });
                    AddSlider("经典深邃暗色不透明度", cfg.taskbarMaxOpacity * 100, 40, 100, 2, "%", v => { cfg.taskbarMaxOpacity = v / 100.0; Apply(false, false); });
                    if (ImmersiveTaskbarService.IsExternalTranslucentTBRunning())
                    {
                        pageHost.Children.Add(new TextBlock
                        {
                            Text = "提示：检测到独立的 TranslucentTB 正在运行，建议退出它以免与 TileDesk 内置沉浸任务栏抢占样式。",
                            FontSize = 12,
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(230, 255, 210, 110)),
                            Margin = new Thickness(4, 0, 4, 4)
                        });
                    }

                    AddSection("顶部任务栏守护");
                    AddToggle("顶部任务栏防遮挡窗口标题栏", "任务栏在顶部时自动把钻到任务栏底下的窗口推回可见区（自动放行全屏游戏/视频与拖拽）", cfg.topTaskbarGuard, v => { cfg.topTaskbarGuard = v; Apply(false, false); });
                    break;

                case "clock":
                    AddTitle("时钟与天气");
                    AddSection("显示与外观");
                    AddToggle("显示桌面时钟与实时天气", "右下角常驻透明浮空数字时钟与实时定位天气", cfg.showDeskInfo, v => { cfg.showDeskInfo = v; Apply(false, false); });
                    AddToggle("时钟天气显示柔雾底板", "开启后在文字背后垫一层同步主题色的空气感宽羽化柔雾", cfg.deskInfoGlass, v => { cfg.deskInfoGlass = v; Apply(false, false); });
                    AddToggle("天气栏显示动态小哈基米", "在右下角时钟天气旁常驻纯矢量动态二头身小哈基米，随实时天气与昼夜切换动作", cfg.showWeatherHakimi, v => { cfg.showWeatherHakimi = v; Apply(false, false); });

                    AddSection("定位与底部高度");
                    AddTextBox("自定义天气城市（留空自动 GPS/Wi-Fi 定位）", cfg.weatherCity, v => { cfg.weatherCity = v.Trim(); Apply(false, false); });
                    AddSlider("底部组件上提高度（同步时钟、播放器、频谱与右下角按钮）", cfg.bottomLift, 4, 80, 2, "px", v => { cfg.bottomLift = (int)Math.Round(v); Apply(false, false); });
                    break;

                case "player":
                    AddTitle("迷你播放器");
                    AddSection("媒体控制条");
                    AddToggle("显示迷你正在播放控制条", "SMTC 事件驱动实时专辑封面、进度条，悬停自动展开切歌按钮", cfg.showNowPlaying, v => { cfg.showNowPlaying = v; Apply(false, false); });

                    AddSection("外观与位置");
                    AddSlider("播放器柔雾底板浓度（0 = 纯净悬浮，同步主题色）", cfg.npPanelOpacity * 100, 0, 90, 5, "%", v => { cfg.npPanelOpacity = v / 100.0; Apply(false, false); });
                    AddSlider("播放器宽度", cfg.npWidth, 320, 460, 4, "px", v => { cfg.npWidth = (int)Math.Round(v); Apply(false, false); });
                    AddSlider("播放器左边距", cfg.npMargin, 0, 160, 2, "px", v => { cfg.npMargin = (int)Math.Round(v); Apply(false, false); });
                    break;

                case "spectrum":
                    AddTitle("底部流光音频频谱");
                    AddSection("开关与视觉形态");
                    AddToggle("显示底部流光音频频谱", "WASAPI 全局系统音频实时频谱，无声或最大化遮挡时自动 0% CPU 休眠", cfg.showSpectrum, v => { cfg.showSpectrum = v; Apply(false, false); });
                    AddComboBox("频谱视觉形态",
                        new[] { ("Capsule", "圆角胶囊柱（默认）"), ("Sharp", "利落直角矩形"), ("Wave", "圆润流光波形线") },
                        cfg.spectrumStyle ?? "Capsule",
                        v => { cfg.spectrumStyle = v; Apply(false, false); });
                    AddToggle("融合主题强调色", "开启时柱体/线条由纯白渐变至主题强调色，关闭时为纯净霜白流光", cfg.spectrumFollowAccent, v => { cfg.spectrumFollowAccent = v; Apply(false, false); });
                    AddToggle("常驻峰值悬浮帽", "开启时每段上方始终显示悬浮帽并随峰值重力回落；关闭时彻底隐藏", cfg.spectrumPeakCaps, v => { cfg.spectrumPeakCaps = v; Apply(false, false); });

                    AddSection("尺寸与灵敏度");
                    AddSlider("频谱柱数量（40Hz - 16kHz 对数分布）", cfg.spectrumBars, 16, 128, 1, "根", v => { cfg.spectrumBars = (int)Math.Round(v); Apply(false, false); });
                    AddSlider("频谱最大高度", cfg.spectrumHeight, 24, 160, 2, "px", v => { cfg.spectrumHeight = (int)Math.Round(v); Apply(false, false); });
                    AddSlider("频谱宽度占屏比", cfg.spectrumWidth * 100, 25, 90, 1, "%", v => { cfg.spectrumWidth = v / 100.0; Apply(false, false); });
                    AddSlider("频谱整体不透明度", cfg.spectrumOpacity * 100, 15, 100, 1, "%", v => { cfg.spectrumOpacity = v / 100.0; Apply(false, false); });
                    AddSlider("单柱宽度占比", cfg.spectrumBarWidth * 100, 35, 95, 1, "%", v => { cfg.spectrumBarWidth = v / 100.0; Apply(false, false); });
                    AddSlider("回落时间常数（越小越灵动，越大越柔和）", cfg.spectrumFall, 0.04, 0.40, 0.01, "s", v => { cfg.spectrumFall = Math.Round(v, 2); Apply(false, false); });

                    AddSection("屏幕位置偏移");
                    AddSlider("水平位置偏移（X 轴，负向左 / 正向右，自动不超屏）", cfg.spectrumOffsetX, -800, 800, 4, "px", v => { cfg.spectrumOffsetX = (int)Math.Round(v); Apply(false, false); });
                    AddSlider("垂直位置偏移（Y 轴，正值上移，自动不超屏）", cfg.spectrumOffsetY, -80, 800, 4, "px", v => { cfg.spectrumOffsetY = (int)Math.Round(v); Apply(false, false); });
                    break;

                case "ai":
                    AddTitle("本地 AI 助手");
                    AddSection("边缘拉出入口");
                    AddToggle("启用屏幕边缘拉出 AI 会话", "鼠标靠近触发边缘渐显半透明辅助线，按住往屏幕中心一拉即弹出亚克力聊天窗", cfg.enableAiAssistant, v => { cfg.enableAiAssistant = v; Apply(false, false); });
                    AddComboBox("辅助线边缘位置",
                        new[]
                        {
                            ("Auto", "自动（任务栏对向边缘，默认）"),
                            ("Bottom", "屏幕底部边缘"),
                            ("Top", "屏幕顶部边缘"),
                            ("Left", "屏幕左侧边缘"),
                            ("Right", "屏幕右侧边缘")
                        },
                        cfg.aiTriggerEdge ?? "Auto",
                        v => { cfg.aiTriggerEdge = v; Apply(false, false); });
                    AddComboBox("Chibi 探头方向",
                        new[]
                        {
                            ("FollowTrigger", "跟随辅助线位置（默认）"),
                            ("Auto", "自动（任务栏对向边缘）"),
                            ("Bottom", "屏幕底部向上探头"),
                            ("Top", "屏幕顶部倒挂向下探头"),
                            ("Left", "屏幕左侧斜向上探头"),
                            ("Right", "屏幕右侧斜向上探头")
                        },
                        cfg.aiChibiEdge ?? "FollowTrigger",
                        v => { cfg.aiChibiEdge = v; Apply(false, false); });
                    AddToggle("默认图钉常驻窗口", "开启时聊天窗常驻不因失焦关闭；关闭时点击外部或拖到屏幕任意边缘松手自动收起", cfg.aiWindowPinned, v => { cfg.aiWindowPinned = v; cfg.Save(); });

                    AddSection("接口与会话");
                    var aiBtnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 4, 0, 0) };
                    var openChatBtn = new Button { Content = "打开 AI 会话窗口" };
                    openChatBtn.Click += (s, e) => onOpenAiChat?.Invoke(false);
                    var openProfilesBtn = new Button { Content = "管理 API 接口方案" };
                    openProfilesBtn.Click += (s, e) => onOpenAiChat?.Invoke(true);
                    var previewChibiBtn = new Button { Content = "预览 Chibi 探头提醒" };
                    previewChibiBtn.Click += (s, e) => onPreviewChibi?.Invoke();
                    aiBtnRow.Children.Add(openChatBtn);
                    aiBtnRow.Children.Add(openProfilesBtn);
                    aiBtnRow.Children.Add(previewChibiBtn);
                    pageHost.Children.Add(aiBtnRow);
                    RegisterButtonRowForGamepad(
                        (openChatBtn, () => onOpenAiChat?.Invoke(false)),
                        (openProfilesBtn, () => onOpenAiChat?.Invoke(true)),
                        (previewChibiBtn, () => onPreviewChibi?.Invoke()));

                    var aiNoteCard = MakeSettingCard();
                    aiNoteCard.Child = new TextBlock
                    {
                        Text = $"隐私与存储说明：所有 API 密钥仅通过 Windows DPAPI 绑定当前本机用户加密保存在 {AiDataStore.ProfilesPath}，会话历史与图片附件仅存本机，绝不上传至任何第三方服务器。",
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(175, 215, 222, 234))
                    };
                    pageHost.Children.Add(aiNoteCard);
                    break;

                case "system":
                    AddTitle("系统与维护");
                    AddSection("Windows 桌面集成");
                    AddToggle("隐藏 Windows 原生桌面图标", "由 TileDesk 接管桌面展示，随时可一键还原", SystemIntegration.DesktopIconsHidden, v => SystemIntegration.SetDesktopIcons(v));
                    AddToggle("开机自动启动", "随 Windows 登录静默启动 TileDesk", SystemIntegration.AutoStartEnabled, v => SystemIntegration.SetAutoStart(v));

                    AddSection("同步与封面");
                    AddToggle("自动监听桌面文件与文件夹变更", "在资源管理器增删文件/文件夹时实时同步", cfg.watchDesktop, v => { cfg.watchDesktop = v; Apply(false, false); });
                    AddToggle("自动下载 Steam 游戏竖版海报", "识别桌面 Steam 快捷方式并缓存官方竖版封面", cfg.downloadSteamArt, v => { cfg.downloadSteamArt = v; Apply(false, v); });

                    AddSection("软件更新（GitHub）");
                    AddToggle("启动时自动检查更新", "启动后静默查询 GitHub Releases 是否有新版本", cfg.checkUpdatesOnStart, v => { cfg.checkUpdatesOnStart = v; cfg.Save(); });
                    AddToggle("发现新版本时自动更新", "开启后启动检测到新版本会自动下载单文件 EXE 并重启替换", cfg.autoUpdate, v => { cfg.autoUpdate = v; cfg.Save(); });
                    AddUpdateCard();

                    AddSection("诊断与快捷维护");
                    AddToggle("写入详细运行日志", "排查问题时输出详细状态到 tiledesk-v5.log", cfg.verboseLog, v => { cfg.verboseLog = v; Config.Verbose = v; cfg.Save(); });

                    var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
                    var openData = new Button { Content = "打开数据目录" };
                    openData.Click += (s, e) => Native.OpenFileOrFolder(Config.DataDir);
                    var openLog = new Button { Content = "查看日志" };
                    openLog.Click += (s, e) => Native.OpenFileOrFolder(Config.LogPath);
                    var editCfg = new Button { Content = "编辑 config.json" };
                    editCfg.Click += (s, e) => { try { using var _ = System.Diagnostics.Process.Start("notepad.exe", "\"" + Config.ConfigPath + "\""); } catch { } };
                    var resetBtn = new Button { Content = "恢复默认外观" };
                    resetBtn.Click += (s, e) =>
                    {
                        cfg.ResetVisualDefaultsKeepLayout();
                        Apply(true, false);
                        ShowPage(currentTag);
                    };
                    btnRow.Children.Add(openData);
                    btnRow.Children.Add(openLog);
                    btnRow.Children.Add(editCfg);
                    btnRow.Children.Add(resetBtn);
                    pageHost.Children.Add(btnRow);
                    RegisterButtonRowForGamepad(
                        (openData, () => Native.OpenFileOrFolder(Config.DataDir)),
                        (openLog, () => Native.OpenFileOrFolder(Config.LogPath)),
                        (editCfg, () => { try { using var _ = System.Diagnostics.Process.Start("notepad.exe", "\"" + Config.ConfigPath + "\""); } catch { } }),
                        (resetBtn, () =>
                        {
                            int prevFocus = gamepadFocusIdx;
                            cfg.ResetVisualDefaultsKeepLayout();
                            Apply(true, false);
                            ShowPage(currentTag);
                            if (prevFocus >= 0 && gamepadItems.Count > 0)
                                SetGamepadItemFocus(Math.Clamp(prevFocus, 0, gamepadItems.Count - 1));
                        }));

                    var aboutCard = MakeSettingCard();
                    var aboutSp = new StackPanel { Spacing = 4 };
                    aboutSp.Children.Add(new TextBlock { Text = $"TileDesk v{AppVersion.Text} · WinUI 3 Native GPU", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    aboutSp.Children.Add(new TextBlock
                    {
                        Text = $"数据目录：{Config.DataDir}",
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 215, 222, 234))
                    });
                    aboutCard.Child = aboutSp;
                    pageHost.Children.Add(aboutCard);
                    break;
            }
        }

        private void Apply(bool rebuildBlur, bool reloadItems)
        {
            cfg.Save();
            onApply?.Invoke(rebuildBlur, reloadItems);
        }

        private void AddTitle(string text)
        {
            pageHost.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 22,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });
        }

        private void AddSection(string text)
        {
            pageHost.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(205, 160, 200, 255)),
                Margin = new Thickness(2, pageHost.Children.Count > 1 ? 10 : 2, 0, 0)
            });
        }

        private void AddUpdateCard()
        {
            var card = MakeSettingCard();
            var sp = new StackPanel { Spacing = 8 };

            var statusText = new TextBlock
            {
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(225, 232, 238, 248))
            };
            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Visibility = Visibility.Collapsed
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var checkBtn = new Button { Content = "检查更新" };
            var updateBtn = new Button { Content = "立即更新", Visibility = Visibility.Collapsed };
            var releaseBtn = new Button { Content = "打开发布页" };

            UpdateCheckResult latest = UpdateService.LastResult;

            void RenderStatus(UpdateCheckResult r, string customMsg = null)
            {
                if (!string.IsNullOrEmpty(customMsg))
                {
                    statusText.Text = customMsg;
                    return;
                }
                if (r == null)
                {
                    statusText.Text = $"当前版本：v{AppVersion.Text}（点击「检查更新」获取 GitHub 最新版本）";
                    updateBtn.Visibility = Visibility.Collapsed;
                }
                else if (!r.Success)
                {
                    statusText.Text = $"当前版本：v{AppVersion.Text} · 检查失败：{r.ErrorMessage}";
                    updateBtn.Visibility = Visibility.Collapsed;
                }
                else if (r.HasUpdate)
                {
                    string sizeText = r.ExpectedSize > 0 ? $"（{r.ExpectedSize / 1048576.0:F1} MB）" : "";
                    statusText.Text = $"发现新版本 v{r.LatestVersion}{sizeText}！当前为 v{AppVersion.Text}";
                    updateBtn.Content = $"立即更新到 v{r.LatestVersion}";
                    updateBtn.Visibility = string.IsNullOrEmpty(r.DownloadUrl) ? Visibility.Collapsed : Visibility.Visible;
                }
                else
                {
                    statusText.Text = $"当前已是最新版本 v{AppVersion.Text}";
                    updateBtn.Visibility = Visibility.Collapsed;
                }
            }

            RenderStatus(latest);

            checkBtn.Click += async (s, e) =>
            {
                if (UpdateService.IsUpdating) return;
                checkBtn.IsEnabled = false;
                updateBtn.IsEnabled = false;
                RenderStatus(null, "正在连接 GitHub 检查最新版本…");
                latest = await UpdateService.CheckForUpdateAsync();
                RenderStatus(latest);
                checkBtn.IsEnabled = true;
                updateBtn.IsEnabled = true;
            };

            updateBtn.Click += async (s, e) =>
            {
                if (latest == null || !latest.HasUpdate || UpdateService.IsUpdating) return;
                checkBtn.IsEnabled = false;
                updateBtn.IsEnabled = false;
                progressBar.Visibility = Visibility.Visible;
                progressBar.Value = 0;

                var (ok, err) = await UpdateService.DownloadAndApplyUpdateAsync(
                    latest,
                    (ratio, msg) => DispatcherQueue.TryEnqueue(() =>
                    {
                        progressBar.Value = ratio * 100.0;
                        statusText.Text = msg;
                    }),
                    () => DispatcherQueue.TryEnqueue(() =>
                    {
                        try { Close(); } catch { }
                        onRequestAppExit?.Invoke();
                    }));

                if (!ok)
                {
                    progressBar.Visibility = Visibility.Collapsed;
                    statusText.Text = $"更新失败：{err}";
                    checkBtn.IsEnabled = true;
                    updateBtn.IsEnabled = true;
                }
            };

            releaseBtn.Click += (s, e) =>
            {
                string url = !string.IsNullOrEmpty(latest?.ReleaseUrl) ? latest.ReleaseUrl : UpdateService.ReleasesPageUrl;
                Native.OpenFileOrFolder(url);
            };

            row.Children.Add(checkBtn);
            row.Children.Add(updateBtn);
            row.Children.Add(releaseBtn);
            sp.Children.Add(statusText);
            sp.Children.Add(progressBar);
            sp.Children.Add(row);
            card.Child = sp;
            pageHost.Children.Add(card);
            RegisterButtonRowForGamepad(
                (checkBtn, () => { if (checkBtn.IsEnabled) InvokeButton(checkBtn); }),
                (updateBtn, () => { if (updateBtn.Visibility == Visibility.Visible && updateBtn.IsEnabled) InvokeButton(updateBtn); }),
                (releaseBtn, () => InvokeButton(releaseBtn)));
        }

        private void AddAccentColorPalette()
        {
            string[] presets = { "#4C9AFF", "#60CDFF", "#A78BFA", "#F472B6", "#FB7185", "#34D399", "#FBBF24", "#FFFFFF" };
            var card = MakeSettingCard();
            var rootSp = new StackPanel { Spacing = 10 };
            rootSp.Children.Add(new TextBlock { Text = "主题强调色", FontSize = 14 });
            rootSp.Children.Add(new TextBlock
            {
                Text = "用于卡片悬停边框、拖拽落点高亮、音频频谱与播放器进度条",
                FontSize = 12,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 215, 222, 234))
            });

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var swatchBorders = new System.Collections.Generic.List<(string hex, Border border)>();
            Border autoBorder = null;
            Border autoDot = null;
            Border customBorder = null;

            void RefreshSelection()
            {
                bool isAuto = WallpaperBlurService.IsAutoAccent(cfg.accentColor);
                string cur = (cfg.accentColor ?? "#4C9AFF").Trim().ToUpperInvariant();
                bool matchedPreset = isAuto;
                if (autoBorder != null)
                {
                    autoBorder.BorderBrush = new SolidColorBrush(isAuto ? Colors.White : Windows.UI.Color.FromArgb(65, 255, 255, 255));
                    autoBorder.BorderThickness = new Thickness(isAuto ? 2.2 : 1);
                    if (autoDot != null) autoDot.Background = new SolidColorBrush(WallpaperBlurService.GetAutoAccent());
                }
                foreach (var (hex, bd) in swatchBorders)
                {
                    bool sel = !isAuto && string.Equals(hex, cur, StringComparison.OrdinalIgnoreCase);
                    if (sel) matchedPreset = true;
                    bd.BorderBrush = new SolidColorBrush(sel ? Colors.White : Windows.UI.Color.FromArgb(65, 255, 255, 255));
                    bd.BorderThickness = new Thickness(sel ? 2.4 : 1);
                }
                if (customBorder != null)
                {
                    customBorder.Background = new SolidColorBrush(WallpaperBlurService.ResolveAccent(cfg.accentColor));
                    customBorder.BorderBrush = new SolidColorBrush(!matchedPreset ? Colors.White : Windows.UI.Color.FromArgb(80, 255, 255, 255));
                    customBorder.BorderThickness = new Thickness(!matchedPreset ? 2.4 : 1);
                }
            }

            // 「自动」从当前壁纸取色胶囊按钮（带当前壁纸取色圆点实时预览，换壁纸自动跟随）
            autoDot = new Border
            {
                Width = 12,
                Height = 12,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(WallpaperBlurService.GetAutoAccent())
            };
            var autoInner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            autoInner.Children.Add(autoDot);
            autoInner.Children.Add(new TextBlock { Text = "自动", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            autoBorder = new Border
            {
                Height = 26,
                Padding = new Thickness(9, 0, 10, 0),
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(34, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = autoInner
            };
            ToolTipService.SetToolTip(autoBorder, "自动从当前桌面壁纸提取主色调（更换壁纸自动跟随）");
            autoBorder.Tapped += (s, e) =>
            {
                cfg.accentColor = "Auto";
                RefreshSelection();
                Apply(false, false);
            };
            row.Children.Add(autoBorder);

            foreach (string hex in presets)
            {
                string capHex = hex;
                var bd = new Border
                {
                    Width = 26,
                    Height = 26,
                    CornerRadius = new CornerRadius(13),
                    Background = new SolidColorBrush(ParseHex(capHex)),
                    BorderThickness = new Thickness(1)
                };
                ToolTipService.SetToolTip(bd, capHex);
                bd.Tapped += (s, e) =>
                {
                    cfg.accentColor = capHex;
                    RefreshSelection();
                    Apply(false, false);
                };
                swatchBorders.Add((capHex, bd));
                row.Children.Add(bd);
            }

            // 原生 WinUI 3 ColorPicker 自定义取色按钮
            customBorder = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Margin = new Thickness(4, 0, 0, 0),
                Child = new FontIcon { Glyph = "\uE790", FontSize = 12, Foreground = new SolidColorBrush(Colors.White) }
            };
            ToolTipService.SetToolTip(customBorder, "自定义任意强调色…");

            var picker = new ColorPicker
            {
                Color = WallpaperBlurService.ResolveAccent(cfg.accentColor),
                IsAlphaEnabled = false,
                IsMoreButtonVisible = false,
                IsColorSliderVisible = true,
                IsColorChannelTextInputVisible = false,
                IsHexInputVisible = true
            };
            picker.ColorChanged += (s, e) =>
            {
                var c = e.NewColor;
                cfg.accentColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                RefreshSelection();
                Apply(false, false);
            };
            var flyout = new Flyout { Content = picker };
            customBorder.Tapped += (s, e) =>
            {
                picker.Color = WallpaperBlurService.ResolveAccent(cfg.accentColor);
                flyout.ShowAt(customBorder);
            };
            row.Children.Add(customBorder);

            RefreshSelection();
            rootSp.Children.Add(row);
            card.Child = rootSp;
            pageHost.Children.Add(card);

            // 主题色卡片手柄支持：←/→ 与 A 键可在「自动 + 全部预设主题色」间实时切换
            var allAccentValues = new System.Collections.Generic.List<string>(presets.Length + 1) { "Auto" };
            allAccentValues.AddRange(presets);
            Action<int> stepAccent = dir =>
            {
                int curIdx = 0;
                if (!WallpaperBlurService.IsAutoAccent(cfg.accentColor))
                {
                    string curHex = (cfg.accentColor ?? "").Trim();
                    int found = allAccentValues.FindIndex(1, v => string.Equals(v, curHex, StringComparison.OrdinalIgnoreCase));
                    curIdx = found >= 0 ? found : 0;
                }
                int nextIdx = (curIdx + (dir >= 0 ? 1 : -1) + allAccentValues.Count) % allAccentValues.Count;
                cfg.accentColor = allAccentValues[nextIdx];
                RefreshSelection();
                Apply(false, false);
            };
            RegisterCardForGamepad(card, stepAccent, () => stepAccent(1));
        }

        private static Windows.UI.Color ParseHex(string hex)
        {
            try
            {
                string s = (hex ?? "").Trim().TrimStart('#');
                if (s.Length == 6)
                    return Windows.UI.Color.FromArgb(255,
                        Convert.ToByte(s.Substring(0, 2), 16),
                        Convert.ToByte(s.Substring(2, 2), 16),
                        Convert.ToByte(s.Substring(4, 2), 16));
            }
            catch { }
            return Windows.UI.Color.FromArgb(255, 76, 154, 255);
        }

        private void AddToggle(string title, string desc, bool initial, Action<bool> onChange)
        {
            var card = MakeSettingCard();
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock { Text = title, FontSize = 14 });
            left.Children.Add(new TextBlock { Text = desc, FontSize = 12, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 215, 222, 234)) });
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            var ts = new ToggleSwitch { IsOn = initial, OnContent = "", OffContent = "", MinWidth = 0 };
            ts.Toggled += (s, e) => onChange(ts.IsOn);
            Grid.SetColumn(ts, 1);
            g.Children.Add(ts);

            card.Child = g;
            pageHost.Children.Add(card);
            RegisterCardForGamepad(card, _ => ts.IsOn = !ts.IsOn, () => ts.IsOn = !ts.IsOn);
        }

        private void AddSlider(string title, double initial, double min, double max, double step, string unit, Action<double> onChange)
        {
            string fmt(double v) => step < 1.0 ? $"{v:0.00}{unit}" : $"{Math.Round(v)}{unit}";
            var card = MakeSettingCard();
            var sp = new StackPanel { Spacing = 6 };
            var head = new Grid();
            head.Children.Add(new TextBlock { Text = title, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Left });
            double clampedInit = Math.Clamp(initial, min, max);
            var valLbl = new TextBlock
            {
                Text = fmt(clampedInit),
                FontSize = 13,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(200, 130, 190, 255)),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            head.Children.Add(valLbl);
            sp.Children.Add(head);

            var sl = new Slider { Minimum = min, Maximum = max, StepFrequency = step, Value = clampedInit };
            sl.ValueChanged += (s, e) =>
            {
                valLbl.Text = fmt(e.NewValue);
                onChange(e.NewValue);
            };
            sp.Children.Add(sl);
            card.Child = sp;
            pageHost.Children.Add(card);
            double padStep = (max - min) > 100 ? Math.Max(step, Math.Round((max - min) / 25.0)) : step;
            RegisterCardForGamepad(card,
                dx => sl.Value = Math.Clamp(sl.Value + dx * padStep, min, max),
                () => sl.Value = sl.Value + padStep <= max ? sl.Value + padStep : min);
        }

        private void AddComboBox(string title, (string key, string label)[] options, string currentKey, Action<string> onChange)
        {
            var card = MakeSettingCard();
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock { Text = title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(lbl, 0);
            g.Children.Add(lbl);

            var cb = new ComboBox { MinWidth = 220 };
            int selIdx = 0;
            for (int i = 0; i < options.Length; i++)
            {
                cb.Items.Add(options[i].label);
                if (string.Equals(options[i].key, currentKey, StringComparison.OrdinalIgnoreCase)) selIdx = i;
            }
            cb.SelectedIndex = selIdx;
            cb.SelectionChanged += (s, e) =>
            {
                int idx = cb.SelectedIndex;
                if (idx >= 0 && idx < options.Length) onChange(options[idx].key);
            };
            Grid.SetColumn(cb, 1);
            g.Children.Add(cb);

            card.Child = g;
            pageHost.Children.Add(card);
            RegisterCardForGamepad(card,
                dx =>
                {
                    if (cb.Items.Count <= 0) return;
                    cb.SelectedIndex = (cb.SelectedIndex + (dx >= 0 ? 1 : -1) + cb.Items.Count) % cb.Items.Count;
                },
                () =>
                {
                    if (cb.Items.Count <= 0) return;
                    cb.SelectedIndex = (cb.SelectedIndex + 1) % cb.Items.Count;
                });
        }

        private void RegisterCardForGamepad(Border card, Action<int> onAdjust, Action onActivate, Action onBlur = null)
        {
            gamepadItems.Add(new GamepadSettingEntry
            {
                Visual = card,
                SetHighlighted = focused =>
                {
                    if (focused)
                    {
                        card.BorderBrush = new SolidColorBrush(Colors.White);
                        card.BorderThickness = new Thickness(2.2);
                        card.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(44, 255, 255, 255));
                    }
                    else
                    {
                        card.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255));
                        card.BorderThickness = new Thickness(1);
                        card.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(26, 255, 255, 255));
                        onBlur?.Invoke();
                    }
                },
                OnAdjust = onAdjust,
                OnActivate = onActivate
            });
        }

        private void RegisterButtonRowForGamepad(params (Button Btn, Action Action)[] buttons)
        {
            if (buttons == null || buttons.Length == 0) return;
            int subIdx = 0;
            bool rowFocused = false;

            void PaintButtons()
            {
                for (int i = 0; i < buttons.Length; i++)
                {
                    var b = buttons[i].Btn;
                    bool sel = rowFocused && i == subIdx;
                    b.BorderBrush = new SolidColorBrush(sel ? Colors.White : Windows.UI.Color.FromArgb(55, 255, 255, 255));
                    b.BorderThickness = new Thickness(sel ? 2.2 : 1);
                }
            }

            void MoveSub(int dir)
            {
                int n = buttons.Length;
                for (int step = 1; step <= n; step++)
                {
                    int cand = (subIdx + (dir >= 0 ? step : -step) + n * 4) % n;
                    if (buttons[cand].Btn.Visibility == Visibility.Visible)
                    {
                        subIdx = cand;
                        break;
                    }
                }
                PaintButtons();
            }

            gamepadItems.Add(new GamepadSettingEntry
            {
                Visual = buttons[0].Btn.Parent as FrameworkElement ?? buttons[0].Btn,
                SetHighlighted = focused =>
                {
                    rowFocused = focused;
                    if (focused && (subIdx < 0 || subIdx >= buttons.Length || buttons[subIdx].Btn.Visibility != Visibility.Visible))
                        MoveSub(1);
                    PaintButtons();
                },
                OnAdjust = MoveSub,
                OnActivate = () =>
                {
                    if (subIdx >= 0 && subIdx < buttons.Length && buttons[subIdx].Btn.Visibility == Visibility.Visible)
                        buttons[subIdx].Action?.Invoke();
                }
            });
        }

        private static void InvokeButton(Button btn)
        {
            try
            {
                var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(btn)
                    ?? new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(btn);
                var invoker = peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)
                    as Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider;
                invoker?.Invoke();
            }
            catch { }
        }

        // ================================================================
        //  掌机 / Xbox 手柄设置页导航
        // ================================================================

        public void MoveGamepadCategory(int delta)
        {
            int count = nav.MenuItems.Count;
            if (count == 0) return;
            int cur = 0;
            for (int i = 0; i < count; i++)
            {
                if (ReferenceEquals(nav.MenuItems[i], nav.SelectedItem)) { cur = i; break; }
            }
            int next = (cur + (delta >= 0 ? 1 : -1) + count) % count;
            nav.SelectedItem = nav.MenuItems[next];
            if (gamepadItems.Count > 0) SetGamepadItemFocus(0);
        }

        public void MoveGamepadFocus(int dy)
        {
            if (gamepadItems.Count == 0) return;
            int next;
            if (gamepadFocusIdx < 0) next = dy >= 0 ? 0 : gamepadItems.Count - 1;
            else next = (gamepadFocusIdx + (dy >= 0 ? 1 : -1) + gamepadItems.Count) % gamepadItems.Count;
            SetGamepadItemFocus(next);
        }

        public void AdjustGamepadValue(int dx)
        {
            if (gamepadItems.Count == 0) return;
            if (gamepadFocusIdx < 0 || gamepadFocusIdx >= gamepadItems.Count)
            {
                SetGamepadItemFocus(0);
                return;
            }
            try { gamepadItems[gamepadFocusIdx].OnAdjust?.Invoke(dx); } catch { }
        }

        public void ActivateGamepadFocus()
        {
            if (gamepadItems.Count == 0) return;
            if (gamepadFocusIdx < 0 || gamepadFocusIdx >= gamepadItems.Count)
            {
                SetGamepadItemFocus(0);
                return;
            }
            try { gamepadItems[gamepadFocusIdx].OnActivate?.Invoke(); } catch { }
        }

        public void ScrollByGamepad(double deltaY)
        {
            double target = Math.Clamp(pageScroller.VerticalOffset + deltaY, 0, Math.Max(0, pageScroller.ScrollableHeight));
            pageScroller.ChangeView(null, target, null, true);
        }

        public System.Drawing.Rectangle GetFocusScreenRect()
        {
            if (Hwnd == IntPtr.Zero || !Native.GetWindowRect(Hwnd, out RECT wr))
                return System.Drawing.Rectangle.Empty;
            if (gamepadFocusIdx >= 0 && gamepadFocusIdx < gamepadItems.Count)
            {
                try
                {
                    var vis = gamepadItems[gamepadFocusIdx].Visual;
                    var xform = vis.TransformToVisual(Content);
                    var p = xform.TransformPoint(new Windows.Foundation.Point(0, 0));
                    double sc = Native.GetWindowScale(Hwnd);
                    return new System.Drawing.Rectangle(
                        wr.Left + (int)Math.Round(p.X * sc),
                        wr.Top + (int)Math.Round(p.Y * sc),
                        Math.Max(60, (int)Math.Round(vis.ActualWidth * sc)),
                        Math.Max(36, (int)Math.Round(vis.ActualHeight * sc)));
                }
                catch { }
            }
            return new System.Drawing.Rectangle(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
        }

        private void SetGamepadItemFocus(int idx)
        {
            if (gamepadFocusIdx >= 0 && gamepadFocusIdx < gamepadItems.Count)
                gamepadItems[gamepadFocusIdx].SetHighlighted?.Invoke(false);
            gamepadFocusIdx = (idx >= 0 && idx < gamepadItems.Count) ? idx : -1;
            if (gamepadFocusIdx >= 0)
            {
                var entry = gamepadItems[gamepadFocusIdx];
                entry.SetHighlighted?.Invoke(true);
                try
                {
                    var vis = entry.Visual;
                    var pt = vis.TransformToVisual(pageHost).TransformPoint(new Windows.Foundation.Point(0, 0));
                    double topY = pt.Y;
                    double botY = topY + Math.Max(48, vis.ActualHeight);
                    double curOff = pageScroller.VerticalOffset;
                    double vh = pageScroller.ViewportHeight > 80 ? pageScroller.ViewportHeight : 480;
                    if (topY < curOff + 16) pageScroller.ChangeView(null, Math.Max(0, topY - 24), null, false);
                    else if (botY > curOff + vh - 20) pageScroller.ChangeView(null, Math.Max(0, botY - vh + 32), null, false);
                }
                catch { }
            }
        }

        private void AddTextBox(string title, string initial, Action<string> onChange)
        {
            var card = MakeSettingCard();
            var sp = new StackPanel { Spacing = 6 };
            sp.Children.Add(new TextBlock { Text = title, FontSize = 14 });
            var tb = new TextBox { Text = initial ?? "", PlaceholderText = "如：Beijing / Shanghai（回车或失焦生效，留空自动定位）" };
            string lastSubmitted = initial ?? "";
            Action commitIfChanged = () =>
            {
                string cur = tb.Text ?? "";
                if (!string.Equals(cur, lastSubmitted, StringComparison.Ordinal))
                {
                    lastSubmitted = cur;
                    onChange(cur);
                }
            };
            tb.LostFocus += (s, e) => commitIfChanged();
            tb.KeyDown += (s, e) => { if (e.Key == Windows.System.VirtualKey.Enter) commitIfChanged(); };
            sp.Children.Add(tb);
            card.Child = sp;
            pageHost.Children.Add(card);
            RegisterCardForGamepad(
                card,
                null,
                () =>
                {
                    tb.Focus(FocusState.Programmatic);
                    tb.SelectAll();
                    DispatcherQueue.TryEnqueue(() => Native.ShowTouchKeyboard(Hwnd));
                },
                onBlur: () =>
                {
                    commitIfChanged();
                    if (tb.FocusState != FocusState.Unfocused)
                        pageScroller.Focus(FocusState.Programmatic);
                });
        }

        private static Border MakeSettingCard() => new Border
        {
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(26, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        /// <summary>将内嵌哈基米底图的上边与左边做平滑 Alpha 羽化，完美融入亚克力底板无硬切边。</summary>
        private static async System.Threading.Tasks.Task LoadFeatheredBgAsync(Image target)
        {
            try
            {
                byte[] png = await System.Threading.Tasks.Task.Run(() =>
                {
                    using var resStream = typeof(SettingsWindow).Assembly.GetManifestResourceStream("TileDesk.Assets.settings-bg.jpg");
                    if (resStream == null) return null;
                    using var src = new System.Drawing.Bitmap(resStream);
                    int w = Math.Min(src.Width, 640);
                    int h = Math.Max(1, (int)Math.Round(w * (double)src.Height / src.Width));
                    using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var g = System.Drawing.Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(src, 0, 0, w, h);
                    }
                    var bd = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
                        System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        int stride = Math.Abs(bd.Stride);
                        byte[] px = new byte[stride * h];
                        System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, px, 0, px.Length);
                        float fadeLeft = w * 0.42f;
                        float fadeTop = h * 0.42f;
                        for (int y = 0; y < h; y++)
                        {
                            float ay = y < fadeTop ? (y / fadeTop) : 1f;
                            ay = ay * ay * (3f - 2f * ay);
                            int row = y * stride;
                            for (int x = 0; x < w; x++)
                            {
                                float ax = x < fadeLeft ? (x / fadeLeft) : 1f;
                                ax = ax * ax * (3f - 2f * ax);
                                int idx = row + x * 4 + 3;
                                px[idx] = (byte)Math.Clamp((int)Math.Round(px[idx] * ax * ay), 0, 255);
                            }
                        }
                        System.Runtime.InteropServices.Marshal.Copy(px, 0, bd.Scan0, px.Length);
                    }
                    finally { bmp.UnlockBits(bd); }
                    using var ms = new MemoryStream();
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    return ms.ToArray();
                });

                if (png == null) return;
                var imgSrc = await DesktopScanner.PngToImageSourceAsync(png);
                if (imgSrc != null) target.Source = imgSrc;
            }
            catch { }
        }
    }
}
