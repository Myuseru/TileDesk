using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace TileDesk
{
    /// <summary>
    /// Win11 原生 Fluent 风格现代设置中心（WPF + DWM Mica Alt/Acrylic）：
    ///   · 彻底替换旧版 WinForms 手工布局，零 GDI+ 字体/路径泄漏、完美自适应任意高 DPI；
    ///   · 左侧 6 大分类导航 + 平滑主题色指示条 + 右侧卡片式分组页面切换动效；
    ///   · 增量分类应用（SettingChangeFlags），改开关/滑块零卡顿，强调色即时同步自身 UI；
    ///   · 彻底连通 spectrumFall、天气城市即时重拉、恢复默认含全部字段。
    /// </summary>
    internal sealed class SettingsWindow : Window
    {
        private readonly Config cfg;
        private readonly TileWallForm wall;
        private readonly List<Action<Brush, Brush>> accentBinders = new List<Action<Brush, Brush>>();
        private readonly List<Border> navItems = new List<Border>();
        private readonly List<Border> navIndicators = new List<Border>();
        private readonly List<UIElement> pages = new List<UIElement>();

        private readonly ContentControl pageHost;
        private readonly TextBlock pageTitleText;
        private readonly TextBlock pageSubText;
        private readonly DispatcherTimer applyDebounce;
        private SettingChangeFlags pendingFlags = SettingChangeFlags.None;

        private Brush curAccentBrush;
        private Brush curOnAccentBrush;
        private int activePage = -1;

        private static readonly FontFamily UiFont = new FontFamily("Microsoft YaHei UI");
        private static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        private static readonly Brush CardBg = WpfHost.FrozenBrush(0x22, 0x14, 0x16, 0x22);
        private static readonly Brush CardBorder = WpfHost.FrozenBrush(0x24, 0xFF, 0xFF, 0xFF);
        private static readonly Brush TextPrimary = WpfHost.FrozenBrush(0xF5, 0xF5, 0xF7, 0xFA);
        private static readonly Brush TextSecondary = WpfHost.FrozenBrush(0xA8, 0xB8, 0xC2, 0xD2);
        private static readonly Brush NavHoverBg = WpfHost.FrozenBrush(0x16, 0xFF, 0xFF, 0xFF);
        private static readonly Brush NavSelBg = WpfHost.FrozenBrush(0x22, 0xFF, 0xFF, 0xFF);

        private readonly string[] pageTitles = { "布局与排序", "材质与外观", "现代动效", "桌面组件", "音频频谱", "系统与关于" };
        private readonly string[] pageSubs =
        {
            "调整磁贴网格尺寸、圆角与排列逻辑",
            "定制 Win11 亚克力玻璃质感、阴影与主题色",
            "控制物理弹簧弹性、指针高光追踪与高刷屏支持",
            "管理左下角播放器、右下角时钟天气与空闲自动隐藏",
            "定制底部独立流光胶囊音频频谱与物理峰值帽",
            "桌面监听、自启、窗口层级、配置文件与版本信息"
        };
        private readonly string[] pageGlyphs = { "\uF0E2", "\uE790", "\uE945", "\uE7F4", "\uE8D6", "\uE713" };

        public SettingsWindow(Config config, TileWallForm ownerWall, bool topMost)
        {
            cfg = config;
            wall = ownerWall;
            RefreshAccentBrushes();

            Title = "TileDesk 设置";
            try { Icon = WpfHost.AppIconImage; } catch { }
            Width = 840;
            Height = 620;
            MinWidth = 720;
            MinHeight = 520;
            ResizeMode = ResizeMode.CanMinimize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
            Topmost = topMost;
            WpfHost.PrepareFluentWindow(this, captionHeight: 42);

            applyDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
            applyDebounce.Tick += (s, e) => FlushPending();

            // ---- 整体双栏布局（与右键菜单同源通透亚克力 + 右下角哈基米角色柔光叠底）----
            var shell = new Grid { Background = WpfHost.FrozenBrush(0x1C, 0x10, 0x12, 0x1A) };
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // 左侧导航栏（极简品牌排版，不放小图标）
            var navPanel = new DockPanel { Background = WpfHost.FrozenBrush(0x26, 0x0A, 0x0C, 0x14) };
            var brand = new StackPanel { Margin = new Thickness(22, 20, 16, 16) };
            brand.Children.Add(new TextBlock
            {
                Text = "TileDesk",
                FontFamily = UiFont,
                FontSize = 18.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary
            });
            brand.Children.Add(new TextBlock
            {
                Text = $"v{AppVersion.Text} · {AppVersion.Codename}",
                FontFamily = UiFont,
                FontSize = 11.2,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 3, 0, 8)
            });
            var accentBar = new Border
            {
                Height = 2.2,
                Width = 36,
                CornerRadius = new CornerRadius(1.1),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = curAccentBrush
            };
            accentBinders.Add((ab, ob) => accentBar.Background = ab);
            brand.Children.Add(accentBar);
            DockPanel.SetDock(brand, Dock.Top);
            navPanel.Children.Add(brand);

            // 左侧底部快捷操作
            var footer = new StackPanel { Margin = new Thickness(14, 8, 14, 16) };
            var btnReset = MakeFlatButton("恢复默认设置", false);
            btnReset.Margin = new Thickness(0, 0, 0, 8);
            btnReset.Click += (s, e) =>
            {
                if (System.Windows.Forms.MessageBox.Show("确定恢复所有外观与组件参数为默认值？（你的卡片位置与排序会保留）",
                        "TileDesk", System.Windows.Forms.MessageBoxButtons.YesNo, System.Windows.Forms.MessageBoxIcon.Question) == System.Windows.Forms.DialogResult.Yes)
                {
                    cfg.ResetVisualDefaultsKeepLayout();
                    cfg.Save();
                    wall.ApplySettings(SettingChangeFlags.All);
                    Close();
                    wall.BeginInvoke((System.Windows.Forms.MethodInvoker)delegate { wall.OpenSettings(); });
                }
            };
            var btnOpenJson = MakeFlatButton("编辑 config.json", false);
            btnOpenJson.Click += (s, e) => { try { Process.Start("notepad.exe", "\"" + Config.ConfigPath + "\""); } catch { } };
            footer.Children.Add(btnReset);
            footer.Children.Add(btnOpenJson);
            DockPanel.SetDock(footer, Dock.Bottom);
            navPanel.Children.Add(footer);

            var navList = new StackPanel { Margin = new Thickness(10, 4, 10, 8) };
            for (int i = 0; i < pageTitles.Length; i++)
            {
                int idx = i;
                var row = new Border { Height = 38, CornerRadius = new CornerRadius(7), Margin = new Thickness(0, 2, 0, 2), Background = Brushes.Transparent, Cursor = Cursors.Hand };
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var ind = new Border { Width = 3.2, Height = 18, CornerRadius = new CornerRadius(2), Background = curAccentBrush, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Opacity = 0 };
                accentBinders.Add((ab, ob) => ind.Background = ab);
                Grid.SetColumn(ind, 0);
                g.Children.Add(ind);

                var ic = new TextBlock { Text = pageGlyphs[i], FontFamily = IconFont, FontSize = 14, Foreground = TextPrimary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(ic, 1);
                g.Children.Add(ic);

                var tx = new TextBlock { Text = pageTitles[i], FontFamily = UiFont, FontSize = 13.2, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(tx, 2);
                g.Children.Add(tx);

                row.Child = g;
                row.MouseEnter += (s, e) => { if (activePage != idx) row.Background = NavHoverBg; };
                row.MouseLeave += (s, e) => { if (activePage != idx) row.Background = Brushes.Transparent; };
                row.MouseLeftButtonUp += (s, e) => SelectPage(idx);

                navItems.Add(row);
                navIndicators.Add(ind);
                navList.Children.Add(row);
            }
            navPanel.Children.Add(navList);
            Grid.SetColumn(navPanel, 0);
            shell.Children.Add(navPanel);

            // 右侧主内容区底层：哈基米猫娘柔光羽化叠底背景（绝不拦截点击、不抢文字焦点）
            ImageSource bgImg = WpfHost.SettingsBgImage;
            if (bgImg != null)
            {
                var bgMask = new RadialGradientBrush
                {
                    Center = new Point(0.76, 0.74),
                    GradientOrigin = new Point(0.76, 0.74),
                    RadiusX = 0.74,
                    RadiusY = 0.74
                };
                bgMask.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.0));
                bgMask.GradientStops.Add(new GradientStop(Color.FromArgb(0xD8, 0, 0, 0), 0.48));
                bgMask.GradientStops.Add(new GradientStop(Color.FromArgb(0x52, 0, 0, 0), 0.78));
                bgMask.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 1.0));
                bgMask.Freeze();

                var backdropArt = new Image
                {
                    Source = bgImg,
                    Width = 460,
                    Height = 460,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Stretch = Stretch.UniformToFill,
                    Opacity = 0.30,
                    OpacityMask = bgMask,
                    IsHitTestVisible = false
                };
                RenderOptions.SetBitmapScalingMode(backdropArt, BitmapScalingMode.HighQuality);
                Grid.SetColumn(backdropArt, 1);
                shell.Children.Add(backdropArt);
            }

            // 右侧主内容区
            var rightDock = new DockPanel();

            // 顶部标题与关闭按钮栏
            var topBar = new Grid { Height = 72, Margin = new Thickness(28, 10, 16, 4) };
            topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            pageTitleText = new TextBlock { FontFamily = UiFont, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary };
            pageSubText = new TextBlock { FontFamily = UiFont, FontSize = 12.2, Foreground = TextSecondary, Margin = new Thickness(0, 3, 0, 0) };
            titleStack.Children.Add(pageTitleText);
            titleStack.Children.Add(pageSubText);
            topBar.Children.Add(titleStack);

            var closeBtn = new Button
            {
                Content = "\uE8BB",
                FontFamily = IconFont,
                FontSize = 11.5,
                Width = 36,
                Height = 32,
                VerticalAlignment = VerticalAlignment.Top,
                Foreground = TextPrimary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
            closeBtn.Template = MakeCloseBtnTemplate();
            closeBtn.Click += (s, e) => Close();
            Grid.SetColumn(closeBtn, 1);
            topBar.Children.Add(closeBtn);

            DockPanel.SetDock(topBar, Dock.Top);
            rightDock.Children.Add(topBar);

            pageHost = new ContentControl { Margin = new Thickness(24, 2, 20, 18) };
            rightDock.Children.Add(pageHost);
            Grid.SetColumn(rightDock, 1);
            shell.Children.Add(rightDock);

            Content = shell;

            BuildAllPages();
            SelectPage(0);

            Loaded += (s, e) =>
            {
                // 与右键菜单统一采用 Win11 实时通透系统亚克力材质（TransientWindow Acrylic）
                WpfHost.ApplySystemBackdrop(this, Native.DWMSBT_TRANSIENTWINDOW, forceForeground: true);
                if (Environment.GetEnvironmentVariable("TILEDESK_DUMP_SETTINGS") == "1")
                {
                    var dt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
                    dt.Tick += (s2, e2) =>
                    {
                        dt.Stop();
                        try
                        {
                            double dpi = Native.GetWindowDpi(IntPtr.Zero);
                            int pw = (int)Math.Round(ActualWidth * dpi / 96.0);
                            int ph = (int)Math.Round(ActualHeight * dpi / 96.0);
                            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(pw, ph, dpi, dpi, PixelFormats.Pbgra32);
                            // 在深色桌面模拟底上渲染，清晰预览 Mica 质感下的文字对比度
                            var dv = new DrawingVisual();
                            using (var dc = dv.RenderOpen())
                            {
                                dc.DrawRectangle(WpfHost.FrozenBrush(0xFF, 0x1A, 0x1E, 0x28), null, new Rect(0, 0, ActualWidth, ActualHeight));
                                dc.DrawRectangle(new VisualBrush(shell), null, new Rect(0, 0, ActualWidth, ActualHeight));
                            }
                            rtb.Render(dv);
                            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                            string outPath = System.IO.Path.Combine(Config.DataDir, "settings-v4.png");
                            using (var fs = System.IO.File.Create(outPath)) enc.Save(fs);
                            Config.Log("已导出设置页预览: " + outPath);
                        }
                        catch (Exception ex) { Config.Log("导出设置页预览失败: " + ex.Message); }
                    };
                    dt.Start();
                }
            };
            Closing += (s, e) => FlushPending();
            KeyDown += (s, e) => { if (e.Key == Key.Escape) Close(); };
        }

        private void RefreshAccentBrushes()
        {
            var c = ColorUtils.FromHex(cfg.accentColor, System.Drawing.Color.FromArgb(76, 154, 255));
            curAccentBrush = WpfHost.FrozenBrush(c);
            curOnAccentBrush = WpfHost.OnAccentBrush(c);
            WpfHost.ApplyFluentControlsTheme(this, c);
            foreach (var b in accentBinders) b(curAccentBrush, curOnAccentBrush);
        }

        private void QueueApply(SettingChangeFlags flags)
        {
            pendingFlags |= flags;
            applyDebounce.Stop();
            applyDebounce.Start();
        }

        private void FlushPending()
        {
            applyDebounce.Stop();
            if (pendingFlags == SettingChangeFlags.None) return;
            var f = pendingFlags;
            pendingFlags = SettingChangeFlags.None;
            wall.ApplySettings(f);
        }

        private void SelectPage(int idx)
        {
            if (idx == activePage || idx < 0 || idx >= pages.Count) return;
            for (int i = 0; i < navItems.Count; i++)
            {
                bool sel = i == idx;
                navItems[i].Background = sel ? NavSelBg : Brushes.Transparent;
                navIndicators[i].BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(sel ? 1 : 0, TimeSpan.FromMilliseconds(150)));
            }
            activePage = idx;
            pageTitleText.Text = pageTitles[idx];
            pageSubText.Text = pageSubs[idx];

            var page = pages[idx];
            var tt = new TranslateTransform(0, 10);
            page.RenderTransform = tt;
            page.Opacity = 0;
            pageHost.Content = page;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            page.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        }

        private void BuildAllPages()
        {
            pages.Add(BuildLayoutPage());
            pages.Add(BuildMaterialPage());
            pages.Add(BuildMotionPage());
            pages.Add(BuildWidgetsPage());
            pages.Add(BuildSpectrumPage());
            pages.Add(BuildSystemPage());
        }

        // ================================================================
        //  六大设置页
        // ================================================================

        private UIElement BuildLayoutPage()
        {
            var sp = NewPageStack();
            sp.Children.Add(Section("尺寸与比例",
                SliderRow("卡片宽度", "高度自动保持 2:3 竖版比例", 70, 320, 1, cfg.cardWidth, "px", v =>
                {
                    cfg.cardWidth = (int)Math.Round(v);
                    cfg.cardHeight = (int)Math.Round(cfg.cardWidth * 1.5);
                    QueueApply(SettingChangeFlags.Layout);
                }),
                SliderRow("卡片间距", "相邻磁贴间的留白像素", 0, 80, 1, cfg.gap, "px", v => { cfg.gap = (int)Math.Round(v); QueueApply(SettingChangeFlags.Layout); }),
                SliderRow("屏幕边距", "网格与屏幕边缘的最小留空", 0, 160, 1, cfg.padding, "px", v => { cfg.padding = (int)Math.Round(v); QueueApply(SettingChangeFlags.Layout); }),
                SliderRow("圆角半径", "卡片与悬停边框的圆角弧度", 0, 48, 1, cfg.cornerRadius, "px", v => { cfg.cornerRadius = (int)Math.Round(v); QueueApply(SettingChangeFlags.Material | SettingChangeFlags.Shadow); })
            ));
            sp.Children.Add(Section("排列与排序",
                ToggleRow("自动排列卡片", "关闭后可自由拖放任意网格位置并记忆落位", cfg.autoArrange, v => { cfg.autoArrange = v; QueueApply(SettingChangeFlags.Layout); }),
                SegmentRow("排序依据", new[] { "名称", "日期", "类型", "自定义" }, new[] { "Name", "Date", "Kind", "Custom" }, cfg.sortMode, v => { cfg.sortMode = v; QueueApply(SettingChangeFlags.Layout); }),
                ToggleRow("倒序排列", "反转当前排序方向", cfg.sortDescending, v => { cfg.sortDescending = v; QueueApply(SettingChangeFlags.Layout); })
            ));
            return WrapScroll(sp);
        }

        private UIElement BuildMaterialPage()
        {
            var sp = NewPageStack();
            sp.Children.Add(Section("主题强调色与标签",
                ColorPaletteRow("强调色", "用于悬停边框、Reveal 追光、启动光环与界面高亮", cfg.accentColor,
                    new[] { "#4C9AFF", "#60CDFF", "#A78BFA", "#F472B6", "#FB7185", "#34D399", "#FBBF24", "#FFFFFF" }, hex =>
                    {
                        cfg.accentColor = hex;
                        RefreshAccentBrushes();
                        QueueApply(SettingChangeFlags.Accent);
                    }),
                ToggleRow("常显卡片名称", "始终在卡片底部显示名称标签", cfg.showLabels, v => { cfg.showLabels = v; QueueApply(SettingChangeFlags.Material); }),
                ToggleRow("悬停时浮出名称", "鼠标移上卡片时平滑上滑显示名称", cfg.labelsOnHover, v => { cfg.labelsOnHover = v; QueueApply(SettingChangeFlags.Material); })
            ));

            sp.Children.Add(Section("亚克力玻璃与透明度",
                SliderRow("封面不透明度", "常态封面透明程度（悬停自动变为 100% 实色）", 0.10, 1.0, 0.01, cfg.coverOpacity, "", v => { cfg.coverOpacity = v; QueueApply(SettingChangeFlags.Material); }),
                SliderRow("玻璃不透明度", "无封面亚克力卡片的整体不透明度", 0.10, 1.0, 0.01, cfg.cardOpacity, "", v => { cfg.cardOpacity = v; QueueApply(SettingChangeFlags.Material); }),
                SliderRow("着色层浓度", "Win11 亚克力着色覆盖占比（推荐 0.80）", 0.0, 0.95, 0.01, cfg.acrylicTintOpacity, "", v => { cfg.acrylicTintOpacity = v; QueueApply(SettingChangeFlags.Material); }),
                SliderRow("玻璃明度", "0.12 偏深炭黑，0.92 偏浅霜白", 0.02, 0.98, 0.01, cfg.acrylicBrightness, "", v => { cfg.acrylicBrightness = v; QueueApply(SettingChangeFlags.Material); }),
                SliderRow("背景模糊半径", "预模糊壁纸的扩散强度", 0, 120, 2, cfg.acrylicBlur, "px", v => { cfg.acrylicBlur = (int)Math.Round(v); QueueApply(SettingChangeFlags.Blur | SettingChangeFlags.Material); }),
                SliderRow("背景饱和度", "透过玻璃的壁纸色彩鲜艳度", 0.50, 2.50, 0.05, cfg.acrylicSaturation, "×", v => { cfg.acrylicSaturation = v; QueueApply(SettingChangeFlags.Material); }),
                SliderRow("磨砂颗粒强度", "细腻噪点纹理浓度（0 = 纯净光滑）", 0, 120, 1, cfg.acrylicNoise, "", v => { cfg.acrylicNoise = v; QueueApply(SettingChangeFlags.Material); }),
                SliderRow("磨砂颗粒粗细", "噪点放大倍率", 1.0, 4.0, 0.5, cfg.acrylicNoiseScale, "×", v => { cfg.acrylicNoiseScale = v; QueueApply(SettingChangeFlags.Material); })
            ));

            sp.Children.Add(Section("双层真实投影",
                SliderRow("投影浓度", "接触阴影 + 环境软影的深浅", 0.0, 1.0, 0.02, cfg.shadowOpacity, "", v => { cfg.shadowOpacity = v; QueueApply(SettingChangeFlags.Shadow); }),
                SliderRow("投影扩散半径", "阴影模糊扩散范围", 0, 60, 1, cfg.shadowSize, "px", v => { cfg.shadowSize = (int)Math.Round(v); QueueApply(SettingChangeFlags.Shadow); }),
                ColorPaletteRow("投影颜色", "深色壁纸推荐纯黑，浅色壁纸可选柔和冷灰", cfg.shadowColor,
                    new[] { "#000000", "#0F172A", "#1E1B4B", "#1F2937", "#3B0764" }, hex =>
                    {
                        cfg.shadowColor = hex;
                        QueueApply(SettingChangeFlags.Shadow);
                    })
            ));
            return WrapScroll(sp);
        }

        private UIElement BuildMotionPage()
        {
            var sp = NewPageStack();
            sp.Children.Add(Section("Win11 Fluent 物理动效",
                ToggleRow("启用物理弹簧动效", "二阶阻尼弹簧驱动悬停、按下、拖拽倾斜与让位动画", cfg.fluentMotion, v => { cfg.fluentMotion = v; QueueApply(SettingChangeFlags.Motion); }),
                ToggleRow("指针镜面高光与 Reveal 边框", "悬停卡片时柔和光斑与边框微光实时跟随鼠标流转", cfg.hoverSpecular, v => { cfg.hoverSpecular = v; QueueApply(SettingChangeFlags.Motion); }),
                ToggleRow("错峰波浪入场动画", "启动或刷新磁贴墙时按对角线波浪轻盈弹入", cfg.entranceStagger, v => { cfg.entranceStagger = v; QueueApply(SettingChangeFlags.Motion); }),
                ToggleRow("高刷新率自适应（最高 120Hz）", "自动匹配高刷显示器帧率，空闲依然完全停摆 0% CPU", cfg.highRefreshRate, v => { cfg.highRefreshRate = v; QueueApply(SettingChangeFlags.Motion); })
            ));
            return WrapScroll(sp);
        }

        private UIElement BuildWidgetsPage()
        {
            var sp = NewPageStack();
            sp.Children.Add(Section("磁贴墙自动淡出与按钮",
                SliderRow("空闲淡出时间", "无操作指定秒数后淡出磁贴墙（0 = 永不隐藏）", 0, 60, 1, cfg.idleHideSeconds, "秒", v => { cfg.idleHideSeconds = v; QueueApply(SettingChangeFlags.Widgets); }),
                ToggleRow("右下角控制按钮", "在屏幕右下角常驻悬浮设置与回收站按钮", cfg.showControlButton, v => { cfg.showControlButton = v; QueueApply(SettingChangeFlags.Widgets); }),
                SliderRow("底部组件上提高度", "微调时钟与右下按钮距任务栏的距离", 0, 80, 2, cfg.bottomLift, "px", v => { cfg.bottomLift = (int)Math.Round(v); QueueApply(SettingChangeFlags.Widgets | SettingChangeFlags.Layout); })
            ));
            sp.Children.Add(Section("左下角「正在播放」控件",
                ToggleRow("显示正在播放控件", "自动对接系统 SMTC（QQ音乐 / 网易云 / Spotify 等）", cfg.showNowPlaying, v => { cfg.showNowPlaying = v; QueueApply(SettingChangeFlags.Widgets); }),
                SliderRow("玻璃底板不透明度", "0 = 纯透明极简文字悬浮，调高呈现亚克力胶囊底板", 0.0, 0.95, 0.05, cfg.npPanelOpacity, "", v => { cfg.npPanelOpacity = v; QueueApply(SettingChangeFlags.Widgets); })
            ));
            sp.Children.Add(Section("右下角时钟与天气",
                ToggleRow("显示时钟与天气", "常驻显示等宽翻页时钟、日期与实时天气", cfg.showDeskInfo, v => { cfg.showDeskInfo = v; QueueApply(SettingChangeFlags.Widgets); }),
                ToggleRow("时钟亚克力玻璃底板", "为时钟天气垫一层 Win11 亚克力玻璃胶囊", cfg.deskInfoGlass, v => { cfg.deskInfoGlass = v; QueueApply(SettingChangeFlags.Widgets); }),
                ToggleRow("矢量天气动效图标", "局部脏区 18fps 矢量动效（晴/云/雨/雪/雷/雾）", cfg.weatherAnim, v => { cfg.weatherAnim = v; QueueApply(SettingChangeFlags.Widgets); }),
                TextRow("手动指定天气城市", "留空自动使用 Windows 位置服务，填入如 Shanghai 立即生效", cfg.weatherCity, v => { cfg.weatherCity = v.Trim(); QueueApply(SettingChangeFlags.Widgets); })
            ));
            return WrapScroll(sp);
        }

        private UIElement BuildSpectrumPage()
        {
            var sp = NewPageStack();
            sp.Children.Add(Section("独立底部音频频谱",
                ToggleRow("显示流光音频频谱", "全系统音频通用，无声或被遮挡时自动休眠 0% CPU", cfg.showSpectrum, v =>
                {
                    cfg.showSpectrum = v;
                    if (v) { try { AudioSpectrum.Start(); } catch { } }
                    QueueApply(SettingChangeFlags.Spectrum);
                }),
                ToggleRow("融合专辑主色 / 主题色", "频谱柱自动染色为当前专辑氛围色或主题强调色", cfg.spectrumFollowAccent, v => { cfg.spectrumFollowAccent = v; QueueApply(SettingChangeFlags.Spectrum); }),
                ToggleRow("物理峰值悬浮帽", "频谱柱顶部增加重力回落的悬浮微光帽", cfg.spectrumPeakCaps, v => { cfg.spectrumPeakCaps = v; QueueApply(SettingChangeFlags.Spectrum); }),
                SliderRow("频谱柱数量", "对数频段分布（40Hz - 16kHz）", 16, 128, 1, cfg.spectrumBars, "根", v => { cfg.spectrumBars = (int)Math.Round(v); QueueApply(SettingChangeFlags.Spectrum); }),
                SliderRow("频谱最大高度", "独立窗口动态自适应，彻底不截断", 32, 320, 4, cfg.spectrumHeight, "px", v => { cfg.spectrumHeight = (int)Math.Round(v); QueueApply(SettingChangeFlags.Spectrum); }),
                SliderRow("宽度占屏比", "频谱区域占屏幕工作区宽度的比例", 0.20, 1.00, 0.02, cfg.spectrumWidth, "", v => { cfg.spectrumWidth = v; QueueApply(SettingChangeFlags.Spectrum); }),
                SliderRow("不透明度倍率", "频谱整体亮度与透明度", 0.15, 2.00, 0.05, cfg.spectrumOpacity, "", v => { cfg.spectrumOpacity = v; QueueApply(SettingChangeFlags.Spectrum); }),
                SliderRow("柱宽占比", "单根柱子相对间距的宽度比例", 0.20, 1.00, 0.05, cfg.spectrumBarWidth, "", v => { cfg.spectrumBarWidth = v; QueueApply(SettingChangeFlags.Spectrum); }),
                SliderRow("回落时间常数", "越小越灵动跳跃，越大越柔和沉稳", 0.04, 0.40, 0.01, cfg.spectrumFall, "s", v => { cfg.spectrumFall = v; QueueApply(SettingChangeFlags.Spectrum); })
            ));
            return WrapScroll(sp);
        }

        private UIElement BuildSystemPage()
        {
            var sp = NewPageStack();
            sp.Children.Add(Section("同步与系统集成",
                ToggleRow("自动同步桌面图标", "监视桌面目录增删改名并自动刷新磁贴", cfg.watchDesktop, v => { cfg.watchDesktop = v; QueueApply(SettingChangeFlags.System); }),
                ToggleRow("自动联网补全 Steam 封面", "本地缺失时自动从 Steam CDN 获取 2:3 竖版封面", cfg.downloadSteamArt, v => { cfg.downloadSteamArt = v; QueueApply(SettingChangeFlags.System); }),
                ToggleRow("右边缘左滑唤起通知中心", "按住屏幕最右边缘向左拖动快速呼出通知栏", cfg.edgeSwipeNotify, v => { cfg.edgeSwipeNotify = v; QueueApply(SettingChangeFlags.System); }),
                ToggleRow("开机自动启动", "随 Windows 登录自动启动 TileDesk", SystemIntegration.AutoStartEnabled, v =>
                {
                    SystemIntegration.SetAutoStart(v);
                    cfg.autoStartWithWindows = SystemIntegration.AutoStartEnabled;
                    cfg.Save();
                }),
                SegmentRow("窗口层级模式", new[] { "桌面底层（推荐）", "壁纸层（WorkerW）" }, new[] { "Bottom", "Desktop" }, cfg.windowMode, (Func<string, bool>)(v =>
                {
                    bool ok = wall.ApplyWindowMode(v);
                    cfg.Save();
                    if (!ok && string.Equals(v, "Desktop", StringComparison.OrdinalIgnoreCase))
                    {
                        System.Windows.Forms.MessageBox.Show(
                            "当前 Windows 11 (24H2/26H2+) 新桌面架构不支持跨进程分层窗挂载到壁纸层 WorkerW（会导致卡片被系统壁纸遮挡），已自动保持在「桌面底层（推荐）」模式以确保卡片稳定显示。",
                            "TileDesk", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Information);
                        return false;
                    }
                    return true;
                })),
                ToggleRow("记录详细诊断日志", "仅在排查问题时开启，默认静默不写磁盘", cfg.verboseLog, v => { cfg.verboseLog = v; QueueApply(SettingChangeFlags.System); })
            ));

            var aboutBody = new StackPanel { Margin = new Thickness(16, 12, 16, 14) };
            aboutBody.Children.Add(new TextBlock
            {
                Text = $"TileDesk v{AppVersion.Text} ({AppVersion.Codename})",
                FontFamily = UiFont, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary
            });
            aboutBody.Children.Add(new TextBlock
            {
                Text = $"运行环境：{Native.DescribeEnvironment()}\n数据目录：{Config.DataDir}",
                FontFamily = UiFont, FontSize = 12, Foreground = TextSecondary, Margin = new Thickness(0, 6, 0, 10), TextWrapping = TextWrapping.Wrap
            });
            var btnRow = new StackPanel { Orientation = Orientation.Horizontal };
            var bDir = MakeFlatButton("打开数据目录", false);
            bDir.Margin = new Thickness(0, 0, 10, 0);
            bDir.Click += (s, e) => Native.ShowInExplorer(Config.DataDir);
            var bLog = MakeFlatButton("打开日志文件", false);
            bLog.Click += (s, e) => { try { Process.Start("notepad.exe", "\"" + Config.LogPath + "\""); } catch { } };
            btnRow.Children.Add(bDir);
            btnRow.Children.Add(bLog);
            aboutBody.Children.Add(btnRow);

            var aboutCard = new Border { Background = CardBg, BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Child = aboutBody };
            sp.Children.Add(aboutCard);
            return WrapScroll(sp);
        }

        // ================================================================
        //  Fluent 控件工厂
        // ================================================================

        private static StackPanel NewPageStack() => new StackPanel { Margin = new Thickness(0, 0, 8, 12) };

        private static ScrollViewer WrapScroll(UIElement content) => new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly
        };

        private static UIElement Section(string title, params UIElement[] rows)
        {
            var outer = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
            outer.Children.Add(new TextBlock
            {
                Text = title, FontFamily = UiFont, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = TextSecondary, Margin = new Thickness(4, 0, 0, 8)
            });
            var card = new Border
            {
                Background = CardBg, BorderBrush = CardBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10)
            };
            var list = new StackPanel();
            for (int i = 0; i < rows.Length; i++)
            {
                list.Children.Add(rows[i]);
                if (i < rows.Length - 1)
                    list.Children.Add(new Border { Height = 1, Background = WpfHost.FrozenBrush(0x14, 0xFF, 0xFF, 0xFF), Margin = new Thickness(16, 0, 16, 0) });
            }
            card.Child = list;
            outer.Children.Add(card);
            return outer;
        }

        private Grid BaseRow(string title, string desc, UIElement rightControl)
        {
            var g = new Grid { Margin = new Thickness(16, 12, 16, 12) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            left.Children.Add(new TextBlock { Text = title, FontFamily = UiFont, FontSize = 13.5, Foreground = TextPrimary });
            if (!string.IsNullOrEmpty(desc))
                left.Children.Add(new TextBlock { Text = desc, FontFamily = UiFont, FontSize = 11.4, Foreground = TextSecondary, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
            g.Children.Add(left);

            Grid.SetColumn(rightControl, 1);
            if (rightControl is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(rightControl);
            return g;
        }

        private UIElement ToggleRow(string title, string desc, bool initial, Action<bool> onChanged)
        {
            bool state = initial;
            var track = new Border
            {
                Width = 44, Height = 24, CornerRadius = new CornerRadius(12), Cursor = Cursors.Hand,
                Background = state ? curAccentBrush : WpfHost.FrozenBrush(0x28, 0xFF, 0xFF, 0xFF),
                BorderBrush = state ? Brushes.Transparent : WpfHost.FrozenBrush(0x55, 0xFF, 0xFF, 0xFF),
                BorderThickness = new Thickness(1)
            };
            var thumb = new Ellipse
            {
                Width = 16, Height = 16,
                Fill = state ? curOnAccentBrush : Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0),
                RenderTransform = new TranslateTransform(state ? 20 : 0, 0)
            };
            track.Child = thumb;

            Action updateVisual = () =>
            {
                track.Background = state ? curAccentBrush : WpfHost.FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
                track.BorderBrush = state ? Brushes.Transparent : WpfHost.FrozenBrush(0x55, 0xFF, 0xFF, 0xFF);
                thumb.Fill = state ? curOnAccentBrush : Brushes.White;
                ((TranslateTransform)thumb.RenderTransform).BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(state ? 20 : 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            };
            accentBinders.Add((ab, ob) => { if (state) { track.Background = ab; thumb.Fill = ob; } });
            track.MouseLeftButtonUp += (s, e) => { state = !state; updateVisual(); onChanged(state); };
            return BaseRow(title, desc, track);
        }

        private UIElement SliderRow(string title, string desc, double min, double max, double step, double initial, string unit, Action<double> onChanged)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string fmt = step >= 1 ? "0" : (step >= 0.1 ? "0.0" : "0.00");
            var valText = new TextBlock
            {
                Text = initial.ToString(fmt) + (string.IsNullOrEmpty(unit) ? "" : " " + unit),
                FontFamily = UiFont, FontSize = 12.2, Foreground = TextPrimary,
                Width = 54, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0)
            };

            var slider = new Slider
            {
                Minimum = min, Maximum = max, Value = Math.Max(min, Math.Min(max, initial)),
                TickFrequency = step, IsSnapToTickEnabled = true, Width = 175,
                VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand
            };
            slider.ValueChanged += (s, e) =>
            {
                double v = Math.Round(e.NewValue / step) * step;
                valText.Text = v.ToString(fmt) + (string.IsNullOrEmpty(unit) ? "" : " " + unit);
                onChanged(v);
            };
            panel.Children.Add(valText);
            panel.Children.Add(slider);
            return BaseRow(title, desc, panel);
        }

        private UIElement SegmentRow(string title, string[] labels, string[] values, string current, Action<string> onChanged) =>
            SegmentRow(title, labels, values, current, (Func<string, bool>)(v => { onChanged(v); return true; }));

        private UIElement SegmentRow(string title, string[] labels, string[] values, string current, Func<string, bool> onTryChange)
        {
            var wrap = new Border
            {
                Background = WpfHost.FrozenBrush(0x1E, 0x00, 0x00, 0x00),
                BorderBrush = CardBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7), Padding = new Thickness(3)
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            var btns = new List<Border>();
            int selIdx = Math.Max(0, Array.FindIndex(values, v => string.Equals(v, current, StringComparison.OrdinalIgnoreCase)));

            Action refresh = () =>
            {
                for (int i = 0; i < btns.Count; i++)
                {
                    bool sel = i == selIdx;
                    btns[i].Background = sel ? curAccentBrush : Brushes.Transparent;
                    ((TextBlock)btns[i].Child).Foreground = sel ? curOnAccentBrush : TextPrimary;
                }
            };
            accentBinders.Add((ab, ob) => refresh());

            for (int i = 0; i < labels.Length; i++)
            {
                int idx = i;
                var b = new Border
                {
                    CornerRadius = new CornerRadius(5), Padding = new Thickness(11, 5, 11, 5), Cursor = Cursors.Hand,
                    Child = new TextBlock { Text = labels[i], FontFamily = UiFont, FontSize = 12.2 }
                };
                b.MouseLeftButtonUp += (s, e) =>
                {
                    int prev = selIdx;
                    selIdx = idx;
                    refresh();
                    if (!onTryChange(values[idx]))
                    {
                        selIdx = prev;
                        refresh();
                    }
                };
                btns.Add(b);
                sp.Children.Add(b);
            }
            refresh();
            wrap.Child = sp;
            return BaseRow(title, null, wrap);
        }

        private UIElement ColorPaletteRow(string title, string desc, string currentHex, string[] presets, Action<string> onChanged)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            var curPreview = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                Background = WpfHost.FrozenBrush(ColorUtils.FromHex(currentHex, System.Drawing.Color.White)),
                BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5),
                Margin = new Thickness(0, 0, 10, 0), Cursor = Cursors.Hand, ToolTip = "自定义颜色…"
            };
            curPreview.MouseLeftButtonUp += (s, e) =>
            {
                using (var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true, Color = ColorUtils.FromHex(currentHex, System.Drawing.Color.DodgerBlue) })
                {
                    if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    {
                        currentHex = ColorUtils.ToHex(dlg.Color);
                        curPreview.Background = WpfHost.FrozenBrush(dlg.Color);
                        onChanged(currentHex);
                    }
                }
            };
            sp.Children.Add(curPreview);

            foreach (string hex in presets)
            {
                string h = hex;
                var col = ColorUtils.FromHex(h, System.Drawing.Color.White);
                var dot = new Border
                {
                    Width = 20, Height = 20, CornerRadius = new CornerRadius(10),
                    Background = WpfHost.FrozenBrush(col),
                    BorderBrush = WpfHost.FrozenBrush(0x66, 0xFF, 0xFF, 0xFF),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(3, 0, 3, 0), Cursor = Cursors.Hand, ToolTip = h
                };
                dot.MouseLeftButtonUp += (s, e) =>
                {
                    currentHex = h;
                    curPreview.Background = WpfHost.FrozenBrush(col);
                    onChanged(h);
                };
                sp.Children.Add(dot);
            }
            return BaseRow(title, desc, sp);
        }

        private UIElement TextRow(string title, string desc, string initial, Action<string> onChanged)
        {
            var box = new Border
            {
                Width = 180, Background = WpfHost.FrozenBrush(0x20, 0xFF, 0xFF, 0xFF),
                BorderBrush = WpfHost.FrozenBrush(0x40, 0xFF, 0xFF, 0xFF),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 4)
            };
            var tb = new TextBox
            {
                Text = initial ?? "", FontFamily = UiFont, FontSize = 12.8,
                Foreground = Brushes.White, CaretBrush = Brushes.White, Background = Brushes.Transparent, BorderThickness = new Thickness(0)
            };
            tb.TextChanged += (s, e) => onChanged(tb.Text);
            box.Child = tb;
            return BaseRow(title, desc, box);
        }

        private Button MakeFlatButton(string text, bool primary)
        {
            var b = new Button
            {
                Content = text, Height = 32, Padding = new Thickness(14, 0, 14, 0),
                FontFamily = UiFont, FontSize = 12.5,
                Foreground = primary ? curOnAccentBrush : TextPrimary,
                Background = primary ? curAccentBrush : WpfHost.FrozenBrush(0x1C, 0xFF, 0xFF, 0xFF),
                BorderBrush = CardBorder, BorderThickness = new Thickness(1), Cursor = Cursors.Hand
            };
            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            bd.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
            bd.SetBinding(Border.BorderBrushProperty, new Binding("BorderBrush") { RelativeSource = RelativeSource.TemplatedParent });
            bd.SetBinding(Border.BorderThicknessProperty, new Binding("BorderThickness") { RelativeSource = RelativeSource.TemplatedParent });
            bd.SetBinding(Border.PaddingProperty, new Binding("Padding") { RelativeSource = RelativeSource.TemplatedParent });
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;
            b.Template = tpl;
            return b;
        }

        private static ControlTemplate MakeCloseBtnTemplate()
        {
            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.Name = "bd";
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;
            var trig = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            trig.Setters.Add(new Setter(Border.BackgroundProperty, WpfHost.FrozenBrush(0xCC, 0xE8, 0x11, 0x23), "bd"));
            tpl.Triggers.Add(trig);
            return tpl;
        }
    }
}
