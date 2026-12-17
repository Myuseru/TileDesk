using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TileDesk
{
    /// <summary>
    /// 内嵌于 TileWallWindow 顶层的纯真透明 GPU 合成玻璃分组浮层（背景 0 绘制）：
    ///   · 彻底消除独立 Win32 DesktopAcrylic 窗口开关时的满尺寸黑框闪烁；
    ///   · 纯半透明深色玻璃面板直接透出底层真实静态/动态壁纸，整块面板作为单一 Visual
    ///     从源分组卡片 120Hz 弹簧绽放展开、收缩合拢回源卡片；
    ///   · 完整保留组内 120Hz 弹簧让位排序、拖出弹窗显示虚拟卡片与桌面落点框、悬停自动开组选位、右键菜单与重命名。
    /// </summary>
    internal sealed class GroupPopupOverlay
    {
        private readonly TileWallWindow wall;
        private readonly IntPtr wallHwnd;

        private readonly Grid rootOverlay;
        private readonly Border scrim;
        private readonly Grid scrimBlurHost;
        private readonly Image focusBlurImg;
        private readonly TranslateTransform focusBlurShift;
        private readonly Border scrimDimHost;
        private readonly Canvas panelCanvas;
        private readonly Grid panelRoot;
        private readonly Canvas blurClipCanvas;
        private readonly Image blurBgImg;
        private readonly TranslateTransform blurBgShift;
        private readonly Border crispBorder;
        private readonly Border glassTint;
        private readonly Border accentGlowBorder;
        private bool performanceMode;
        private double perfCornerDip = 8.0;
        private readonly TextBlock titleText;
        private readonly TextBlock countBadge;
        private readonly TextBlock hintText;
        private readonly ScrollViewer itemsScroller;
        private readonly Canvas itemsCanvas;
        private readonly Border memberDropSlot;
        private readonly List<Grid> memberCards = new List<Grid>();

        private const double CardW = 94, CardH = 138, StepX = 104, StepY = 148, PadXY = 5;
        private int gridCols = 2;

        private TileEntry group;
        private double panelLeft, panelTop, panelW, panelH;
        private float animStartDx, animStartDy, animStartSx = 0.45f, animStartSy = 0.45f;
        private Action<bool> setSourceCardVisible;

        private bool isOpen;
        private bool isClosing;
        private bool springLoadedMode;
        private bool suppressDismiss;
        private long openedTick;
        private readonly DispatcherTimer dismissTimer;
        private DispatcherTimer closeRevealTimer;
        private DispatcherTimer closeFinishTimer;
        private bool prevAnyMouseDown;

        // 鼠标在分组内时渐入柔雾变暗、移出时渐出恢复清晰的 VSync 插值状态
        private double focusCur;
        private double focusTarget;
        private bool focusAnimating;
        private Stopwatch focusWatch;
        private double lastFocusTickMs;
        public Action<double> OnFocusAlphaChanged;
        public Action OnMaskDirty;

        // 外部拖入（Spring-Loaded）选位状态
        private int externalInsertIdx = -1;
        private int lastDropSlotIdx = -1;
        private int gamepadFocusIdx = -1;
        private Windows.UI.Color panelAccent = Windows.UI.Color.FromArgb(255, 76, 154, 255);

        // 组内排序 / 拖出到桌面状态
        private bool pressDown;
        private bool draggingMember;
        private int dragIdx = -1;
        private int dropIdx = -1;
        private bool dragOutside;
        private bool collapsedForDesktopDrop;
        private long reenterGroupDwellMs;
        private bool reenterHighlighted;
        private bool externalPreviewActive;
        private Windows.Foundation.Point pressStart;

        public UIElement Root => rootOverlay;
        public bool IsOpen => isOpen;
        public bool IsActive => isOpen || isClosing;
        public bool IsSpringLoadedMode => isOpen && !isClosing && springLoadedMode;
        public string GroupPath => group?.Path;

        public bool TryGetMaskRect(out double x, out double y, out double w, out double h, out double rad, out double opacity)
        {
            if (isOpen && !isClosing && !collapsedForDesktopDrop && panelW > 2 && panelH > 2)
            {
                x = panelLeft; y = panelTop; w = panelW; h = panelH; rad = perfCornerDip; opacity = 1.0;
                return true;
            }
            x = y = w = h = rad = opacity = 0;
            return false;
        }

        public GroupPopupOverlay(TileWallWindow wall, IntPtr wallHwnd)
        {
            this.wall = wall;
            this.wallHwnd = wallHwnd;

            scrim = new Border
            {
                Background = new SolidColorBrush(Colors.Transparent)
            };
            scrim.PointerPressed += (s, e) =>
            {
                if (!springLoadedMode && !suppressDismiss && Environment.TickCount64 - openedTick > 140)
                {
                    e.Handled = true;
                    Close();
                }
            };

            // 经典亚克力：全屏柔和散景 + 微暗幕（仅鼠标位于分组面板内时 120Hz VSync 渐入，移出分组即渐出清晰）
            focusBlurShift = new TranslateTransform();
            focusBlurImg = new Image
            {
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = focusBlurShift,
                IsHitTestVisible = false
            };
            var focusBlurCanvas = new Canvas { IsHitTestVisible = false };
            focusBlurCanvas.Children.Add(focusBlurImg);
            var focusDimLayer = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(82, 10, 12, 18)),
                IsHitTestVisible = false
            };
            scrimBlurHost = new Grid
            {
                Opacity = 0,
                IsHitTestVisible = false
            };
            scrimBlurHost.Children.Add(focusBlurCanvas);
            scrimBlurHost.Children.Add(focusDimLayer);

            // 亚克力性能模式：零绘制纯半透明压光幕
            scrimDimHost = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(105, 8, 10, 18)),
                Opacity = 0,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };

            // 经典亚克力分组面板底图（1:1 物理对齐磨砂壁纸）
            blurBgShift = new TranslateTransform();
            blurBgImg = new Image
            {
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = blurBgShift,
                IsHitTestVisible = false
            };
            blurClipCanvas = new Canvas { IsHitTestVisible = false };
            blurClipCanvas.Children.Add(blurBgImg);

            glassTint = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(136, 20, 23, 30)),
                IsHitTestVisible = false
            };

            accentGlowBorder = new Border
            {
                IsHitTestVisible = false
            };

            var contentGrid = new Grid
            {
                Padding = new Thickness(16, 14, 16, 12),
                RowSpacing = 10,
                RequestedTheme = ElementTheme.Dark
            };
            contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // 顶部标题栏
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            titleText = new TextBlock
            {
                Text = "新建文件夹",
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var titleBtn = new Button
            {
                Content = titleText,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 3, 6, 3)
            };
            ToolTipService.SetToolTip(titleBtn, "点击重命名文件夹");
            titleBtn.Click += async (s, e) =>
            {
                if (group == null) return;
                suppressDismiss = true;
                try
                {
                    string oldPath = group.Path;
                    await wall.RenameEntryAsync(group);
                    if (group != null && !string.Equals(group.Path, oldPath, StringComparison.OrdinalIgnoreCase))
                        titleText.Text = group.Name ?? "新建文件夹";
                }
                finally { suppressDismiss = false; }
            };

            countBadge = new TextBlock
            {
                FontSize = 12,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(190, 220, 226, 238)),
                VerticalAlignment = VerticalAlignment.Center
            };

            left.Children.Add(titleBtn);
            left.Children.Add(countBadge);
            Grid.SetColumn(left, 0);
            header.Children.Add(left);

            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            right.Children.Add(MakeIconBtn("\uE8DA", "在资源管理器中打开", () =>
            {
                string p = group?.Path;
                Close();
                if (!string.IsNullOrEmpty(p)) Native.OpenFileOrFolder(p);
            }));
            right.Children.Add(MakeIconBtn("\uE89F", "解散分组（将文件移回桌面）", () =>
            {
                string p = group?.Path;
                Close();
                if (!string.IsNullOrEmpty(p)) wall.DissolveFolder(p);
            }));
            right.Children.Add(MakeIconBtn("\uE8BB", "关闭 (Esc)", () => Close()));
            Grid.SetColumn(right, 1);
            header.Children.Add(right);

            Grid.SetRow(header, 0);
            contentGrid.Children.Add(header);

            itemsCanvas = new Canvas { Background = new SolidColorBrush(Colors.Transparent) };
            memberDropSlot = new Border
            {
                Width = CardW,
                Height = CardH,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(225, 110, 178, 255)),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(34, 110, 178, 255)),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };

            itemsScroller = new ScrollViewer
            {
                Content = itemsCanvas,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = 460
            };
            Grid.SetRow(itemsScroller, 1);
            contentGrid.Children.Add(itemsScroller);

            hintText = new TextBlock
            {
                Text = "拖出弹窗可移回桌面 · 组内拖拽可排序 · 点击标题重命名",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 212, 220, 234)),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Grid.SetRow(hintText, 2);
            contentGrid.Children.Add(hintText);

            // 边框单独叠在最顶层且 panelRoot 自身 BorderThickness=0，彻底避免内缩 1px 导致毛玻璃底板与边线错位
            crispBorder = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(46, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false
            };

            panelRoot = new Grid
            {
                CornerRadius = new CornerRadius(14),
                RequestedTheme = ElementTheme.Dark
            };
            panelRoot.Children.Add(blurClipCanvas);
            panelRoot.Children.Add(glassTint);
            panelRoot.Children.Add(accentGlowBorder);
            panelRoot.Children.Add(contentGrid);
            panelRoot.Children.Add(crispBorder);
            panelRoot.PointerPressed += (s, e) => e.Handled = true;

            panelCanvas = new Canvas();
            panelCanvas.Children.Add(panelRoot);

            rootOverlay = new Grid
            {
                Visibility = Visibility.Collapsed,
                RequestedTheme = ElementTheme.Dark
            };
            rootOverlay.Children.Add(scrimBlurHost);
            rootOverlay.Children.Add(scrimDimHost);
            rootOverlay.Children.Add(scrim);
            rootOverlay.Children.Add(panelCanvas);

            // 监听 Esc 键与点击其他应用/任务栏，及时丝滑收起分组
            dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
            dismissTimer.Tick += OnDismissTick;
        }

        private static bool IsAnyMouseButtonDown() =>
            Native.KeyDown(Native.VK_LBUTTON) || Native.KeyDown(Native.VK_RBUTTON) || Native.KeyDown(Native.VK_MBUTTON);

        private void SetFocusTarget(double target)
        {
            target = Math.Clamp(target, 0.0, 1.0);
            if (Math.Abs(focusTarget - target) < 0.001) return;
            focusTarget = target;
            if (!focusAnimating)
            {
                focusAnimating = true;
                focusWatch = Stopwatch.StartNew();
                lastFocusTickMs = 0;
                CompositionTarget.Rendering += OnFocusAnimFrame;
            }
        }

        private void StopFocusAnim(bool resetToZero)
        {
            if (focusAnimating)
            {
                focusAnimating = false;
                CompositionTarget.Rendering -= OnFocusAnimFrame;
            }
            if (resetToZero)
            {
                focusTarget = 0.0;
                if (focusCur > 0.0001)
                {
                    focusCur = 0.0;
                    scrimBlurHost.Opacity = 0.0;
                    scrimDimHost.Opacity = 0.0;
                    OnFocusAlphaChanged?.Invoke(0.0);
                }
            }
        }

        private void OnFocusAnimFrame(object sender, object e)
        {
            double nowMs = focusWatch?.Elapsed.TotalMilliseconds ?? 0;
            double dt = Math.Clamp((nowMs - lastFocusTickMs) / 1000.0, 0.001, 0.05);
            lastFocusTickMs = nowMs;

            // 渐入 210ms / 渐出 185ms，SmoothStep 曲线柔和呼吸不生硬
            double rate = focusTarget > focusCur ? (1.0 / 0.21) : (1.0 / 0.185);
            double delta = focusTarget - focusCur;
            double step = rate * dt;
            if (Math.Abs(delta) <= step)
            {
                focusCur = focusTarget;
                focusAnimating = false;
                CompositionTarget.Rendering -= OnFocusAnimFrame;
            }
            else
            {
                focusCur += Math.Sign(delta) * step;
            }

            double eased = focusCur * focusCur * (3.0 - 2.0 * focusCur);
            if (performanceMode)
            {
                scrimBlurHost.Opacity = 0.0;
                scrimDimHost.Opacity = eased * 0.85;
            }
            else
            {
                scrimDimHost.Opacity = 0.0;
                scrimBlurHost.Opacity = eased * 0.78;
            }
            OnFocusAlphaChanged?.Invoke(eased);
        }

        private void OnDismissTick(object sender, object e)
        {
            if (!isOpen || isClosing) { dismissTimer.Stop(); return; }
            if (collapsedForDesktopDrop && reenterHighlighted && Environment.TickCount64 - reenterGroupDwellMs >= 260)
            {
                ReopenPanelFromDesktopDrop();
                return;
            }
            if (springLoadedMode || suppressDismiss || draggingMember || collapsedForDesktopDrop) return;

            // 仅在非拖拽且分组面板处于展开态时，实时感知鼠标是否在面板内以切换景深虚化
            if (Native.GetCursorPos(out POINT hoverPt))
            {
                bool inPanel = IsScreenPointInPanel(hoverPt.X, hoverPt.Y, marginDip: 0);
                SetFocusTarget(inPanel ? 1.0 : 0.0);
            }

            if (Environment.TickCount64 - openedTick < 180)
            {
                prevAnyMouseDown = IsAnyMouseButtonDown();
                return;
            }

            if (Native.KeyDown(0x1B)) // VK_ESCAPE
            {
                Close();
                return;
            }

            bool down = IsAnyMouseButtonDown();
            if (down && !prevAnyMouseDown)
            {
                if (Native.GetCursorPos(out POINT cur) && !IsScreenPointInPanel(cur.X, cur.Y, marginDip: 2))
                {
                    Close();
                    return;
                }
            }
            prevAnyMouseDown = down;
        }

        private static Button MakeIconBtn(string glyph, string tip, Action onClick)
        {
            var btn = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 13 },
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(btn, tip);
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        public void SyncBlurTexture(ImageSource blurSource, ImageSource focusBlurSource, double wallDipW, double wallDipH, double winLeftDip, double winTopDip)
        {
            if (performanceMode)
            {
                focusBlurImg.Source = null;
                scrimBlurHost.Visibility = Visibility.Collapsed;
                scrimDimHost.Visibility = Visibility.Visible;
                // 性能模式分组弹窗使用打开瞬间的局部屏幕采样轻模糊底图 + 柔暗玻璃层：
                // 彻底避免新增 BackdropHostWindow 与底层卡片重叠产生 DWM 黑块，同时优雅柔化遮蔽底层卡片。
                glassTint.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(148, 18, 21, 28));
                glassTint.Visibility = Visibility.Visible;
                blurClipCanvas.Visibility = blurBgImg.Source != null ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            glassTint.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(136, 20, 23, 30));
            blurClipCanvas.Visibility = Visibility.Visible;
            glassTint.Visibility = Visibility.Visible;
            scrimBlurHost.Visibility = Visibility.Visible;
            scrimDimHost.Visibility = Visibility.Collapsed;

            if (blurSource != null)
            {
                blurBgImg.Width = wallDipW;
                blurBgImg.Height = wallDipH;
                blurBgImg.Source = blurSource;
            }
            blurBgShift.X = -(winLeftDip + panelLeft);
            blurBgShift.Y = -(winTopDip + panelTop);

            ImageSource bgFocus = focusBlurSource ?? blurSource;
            if (bgFocus != null)
            {
                focusBlurImg.Width = wallDipW;
                focusBlurImg.Height = wallDipH;
                focusBlurImg.Source = bgFocus;
            }
            focusBlurShift.X = -winLeftDip;
            focusBlurShift.Y = -winTopDip;
        }

        /// <summary>从源分组卡片的位置和尺寸 120Hz 丝滑绽放展开（同一 GPU 合成树，彻底零黑框闪烁）。</summary>
        public void Open(
            TileEntry groupEntry,
            double srcLeft, double srcTop, double srcW, double srcH,
            double viewW, double viewH,
            ImageSource blurSource, ImageSource focusBlurSource, double wallDipW, double wallDipH, double winLeftDip, double winTopDip,
            Windows.UI.Color accent,
            bool isPerformanceMode = false,
            double performanceCornerDip = 8.0,
            bool springLoaded = false,
            Action<bool> onSourceCardVisible = null)
        {
            if (groupEntry == null) return;
            performanceMode = isPerformanceMode;
            perfCornerDip = DwmBackdropTilePool.NormalizePerfCornerDip(performanceCornerDip);
            double pr = performanceMode ? perfCornerDip : 14.0;
            panelRoot.CornerRadius = new CornerRadius(pr);
            crispBorder.CornerRadius = new CornerRadius(pr);

            // 若上次正在收起，先立刻复位
            CancelPendingCloseTimers();
            if (setSourceCardVisible != null)
            {
                setSourceCardVisible(true);
                setSourceCardVisible = null;
            }

            group = groupEntry;
            panelAccent = accent;
            gamepadFocusIdx = -1;
            springLoadedMode = springLoaded;
            externalInsertIdx = -1;
            lastDropSlotIdx = -1;
            collapsedForDesktopDrop = false;
            reenterGroupDwellMs = 0;
            reenterHighlighted = false;
            suppressDismiss = false;
            isClosing = false;
            isOpen = true;
            openedTick = Environment.TickCount64;
            setSourceCardVisible = onSourceCardVisible;

            titleText.Text = group.Name ?? "新建文件夹";
            hintText.Text = springLoaded
                ? "拖到组内任意位置松手插入 · 移出弹窗外自动关闭"
                : "拖出弹窗可移回桌面 · 组内拖拽可排序 · 点击标题重命名";

            accentGlowBorder.Background = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop { Color = Windows.UI.Color.FromArgb(30, accent.R, accent.G, accent.B), Offset = 0 },
                    new GradientStop { Color = Windows.UI.Color.FromArgb(0, accent.R, accent.G, accent.B), Offset = 1 }
                }
            };
            memberDropSlot.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(225, accent.R, accent.G, accent.B));
            memberDropSlot.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(36, accent.R, accent.G, accent.B));

            int n = group.GroupMembers?.Count ?? 0;
            int layoutN = springLoaded ? n + 1 : n;
            int cols = layoutN == 0 ? 1 : (layoutN <= 6 ? Math.Max(2, Math.Min(3, layoutN)) : 4);
            int rows = layoutN == 0 ? 1 : Math.Min(3, (int)Math.Ceiling(layoutN / (double)cols));
            panelW = layoutN == 0 ? 310 : cols * StepX + 36;
            panelH = layoutN == 0 ? 195 : rows * StepY + 96;

            double srcCx = srcLeft + srcW * 0.5;
            double srcCy = srcTop + srcH * 0.5;
            double safeViewW = Math.Max(panelW + 32, viewW);
            double safeViewH = Math.Max(panelH + 124, viewH);
            panelLeft = Math.Clamp(srcCx - panelW * 0.5, 16, safeViewW - panelW - 16);
            panelTop = Math.Clamp(srcCy - panelH * 0.5, 16, Math.Max(16, safeViewH - panelH - 108));

            panelRoot.Width = panelW;
            panelRoot.Height = panelH;
            blurClipCanvas.Width = panelW;
            blurClipCanvas.Height = panelH;
            Canvas.SetLeft(panelRoot, panelLeft);
            Canvas.SetTop(panelRoot, panelTop);
            if (performanceMode)
                CapturePerfPanelBlurSnapshot();
            SyncBlurTexture(blurSource, focusBlurSource, wallDipW, wallDipH, winLeftDip, winTopDip);

            double dstCx = panelLeft + panelW * 0.5;
            double dstCy = panelTop + panelH * 0.5;
            animStartDx = (float)(srcCx - dstCx);
            animStartDy = (float)(srcCy - dstCy);
            animStartSx = (float)Math.Clamp(srcW / panelW, 0.34, 0.85);
            animStartSy = (float)Math.Clamp(srcH / panelH, 0.34, 0.85);

            PopulateMembers();

            // 悬停弹开态下不拦鼠标穿透（交由主墙拖拽状态机），普通打开态启用透明遮罩点击即关
            scrim.IsHitTestVisible = !springLoaded;
            panelRoot.IsHitTestVisible = !springLoaded;
            rootOverlay.Visibility = Visibility.Visible;

            setSourceCardVisible?.Invoke(false);
            PlayOpenAnimation();
            OnMaskDirty?.Invoke();

            // 打开瞬间若鼠标已在面板内，立刻渐入柔和景深虚化；否则保持清晰直至鼠标移入
            bool cursorInside = Native.GetCursorPos(out POINT openPt) && IsScreenPointInPanel(openPt.X, openPt.Y, marginDip: 0);
            SetFocusTarget(cursorInside ? 1.0 : 0.0);

            prevAnyMouseDown = IsAnyMouseButtonDown();
            if (!springLoaded) dismissTimer.Start();
        }

        private void PlayOpenAnimation()
        {
            try
            {
                Visual v = ElementCompositionPreview.GetElementVisual(panelRoot);
                Compositor comp = v.Compositor;
                ElementCompositionPreview.SetIsTranslationEnabled(panelRoot, true);
                v.CenterPoint = new Vector3((float)(panelW * 0.5), (float)(panelH * 0.5), 0f);

                var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));

                var scale = comp.CreateSpringVector3Animation();
                scale.Target = "Scale";
                scale.InitialValue = new Vector3(animStartSx, animStartSy, 1f);
                scale.FinalValue = Vector3.One;
                scale.DampingRatio = 0.82f;
                scale.Period = TimeSpan.FromMilliseconds(42);
                v.StartAnimation("Scale", scale);

                var trans = comp.CreateSpringVector3Animation();
                trans.Target = "Translation";
                trans.InitialValue = new Vector3(animStartDx, animStartDy, 0f);
                trans.FinalValue = Vector3.Zero;
                trans.DampingRatio = 0.84f;
                trans.Period = TimeSpan.FromMilliseconds(42);
                v.StartAnimation("Translation", trans);

                var op = comp.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 0.20f);
                op.InsertKeyFrame(1f, 1f, ease);
                op.Duration = TimeSpan.FromMilliseconds(115);
                v.StartAnimation("Opacity", op);

                int staggerCount = Math.Min(memberCards.Count, 12);
                for (int i = 0; i < staggerCount; i++)
                {
                    if (draggingMember && i == dragIdx) continue;
                    Visual cv = ElementCompositionPreview.GetElementVisual(memberCards[i]);
                    var cOp = comp.CreateScalarKeyFrameAnimation();
                    cOp.InsertKeyFrame(0f, 0f);
                    cOp.InsertKeyFrame(1f, 1f, ease);
                    cOp.DelayTime = TimeSpan.FromMilliseconds(20 + 14 * i);
                    cOp.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                    cOp.Duration = TimeSpan.FromMilliseconds(130);
                    cv.StartAnimation("Opacity", cOp);
                }
            }
            catch { }
        }

        public void Close(bool immediate = false)
        {
            if (!isOpen && !isClosing) return;
            if (isClosing)
            {
                if (immediate) FinishCloseNow();
                return;
            }

            if (externalPreviewActive)
            {
                externalPreviewActive = false;
                wall.EndExternalMemberDrag(group?.Path, null, commitToDesktop: false, 0, 0);
            }

            isOpen = false;
            isClosing = true;
            springLoadedMode = false;
            OnMaskDirty?.Invoke();
            dismissTimer.Stop();
            scrim.IsHitTestVisible = false;
            panelRoot.IsHitTestVisible = false;

            if (immediate)
            {
                StopFocusAnim(resetToZero: true);
                FinishCloseNow();
                return;
            }

            SetFocusTarget(0.0);
            try
            {
                Visual v = ElementCompositionPreview.GetElementVisual(panelRoot);
                Compositor comp = v.Compositor;
                ElementCompositionPreview.SetIsTranslationEnabled(panelRoot, true);
                v.CenterPoint = new Vector3((float)(panelW * 0.5), (float)(panelH * 0.5), 0f);

                var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(0.2f, 1f));
                var dur = TimeSpan.FromMilliseconds(180);

                var scale = comp.CreateVector3KeyFrameAnimation();
                scale.InsertKeyFrame(1f, new Vector3(animStartSx, animStartSy, 1f), ease);
                scale.Duration = dur;
                v.StartAnimation("Scale", scale);

                var trans = comp.CreateVector3KeyFrameAnimation();
                trans.InsertKeyFrame(1f, new Vector3(animStartDx, animStartDy, 0f), ease);
                trans.Duration = dur;
                v.StartAnimation("Translation", trans);

                var op = comp.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 1f);
                op.InsertKeyFrame(0.55f, 0.92f);
                op.InsertKeyFrame(1f, 0f, ease);
                op.Duration = dur;
                v.StartAnimation("Opacity", op);
            }
            catch { }

            CancelPendingCloseTimers();
            closeRevealTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(125) };
            closeRevealTimer.Tick += (s, e) =>
            {
                closeRevealTimer?.Stop();
                setSourceCardVisible?.Invoke(true);
            };
            closeRevealTimer.Start();

            closeFinishTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(190) };
            closeFinishTimer.Tick += (s, e) => FinishCloseNow();
            closeFinishTimer.Start();
        }

        private void CancelPendingCloseTimers()
        {
            closeRevealTimer?.Stop();
            closeRevealTimer = null;
            closeFinishTimer?.Stop();
            closeFinishTimer = null;
        }

        private void FinishCloseNow()
        {
            CancelPendingCloseTimers();
            dismissTimer.Stop();
            StopFocusAnim(resetToZero: true);
            isOpen = false;
            isClosing = false;
            springLoadedMode = false;
            externalInsertIdx = -1;
            lastDropSlotIdx = -1;
            gamepadFocusIdx = -1;
            rootOverlay.Visibility = Visibility.Collapsed;
            if (performanceMode)
            {
                blurBgImg.Source = null;
                blurClipCanvas.Visibility = Visibility.Collapsed;
            }

            try
            {
                Visual v = ElementCompositionPreview.GetElementVisual(panelRoot);
                v.Scale = Vector3.One;
                v.Opacity = 1f;
                ElementCompositionPreview.SetIsTranslationEnabled(panelRoot, true);
                v.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch { }

            setSourceCardVisible?.Invoke(true);
            setSourceCardVisible = null;
            OnMaskDirty?.Invoke();
            wall.OnGroupOverlayClosed();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);
        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr ho);
        [DllImport("gdi32.dll")]
        private static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")]
        private static extern bool StretchBlt(
            IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
            IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(
            IntPtr hdc, IntPtr hbm, uint start, uint cLines,
            byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        /// <summary>
        /// 仅在性能模式打开分组的一瞬间采集弹窗覆盖区域的 1/4 缩略快照并执行极速盒式模糊（~1ms，关闭即释放），
        /// 既完美柔化底层壁纸与卡片，又 100% 消除 DWM 双层 DesktopAcrylic 重叠黑块。
        /// </summary>
        private void CapturePerfPanelBlurSnapshot()
        {
            blurBgImg.Source = null;
            if (!Native.GetWindowRect(wallHwnd, out RECT winRc)) return;
            double sc = Native.GetWindowScale(wallHwnd);
            int srcX = winRc.Left + (int)Math.Round(panelLeft * sc);
            int srcY = winRc.Top + (int)Math.Round(panelTop * sc);
            int srcW = Math.Max(16, (int)Math.Round(panelW * sc));
            int srcH = Math.Max(16, (int)Math.Round(panelH * sc));
            int dstW = Math.Clamp(srcW / 4, 24, 180);
            int dstH = Math.Clamp(srcH / 4, 24, 160);

            IntPtr scrDc = IntPtr.Zero, memDc = IntPtr.Zero, hBmp = IntPtr.Zero, oldObj = IntPtr.Zero;
            try
            {
                scrDc = GetDC(IntPtr.Zero);
                if (scrDc == IntPtr.Zero) return;
                memDc = CreateCompatibleDC(scrDc);
                if (memDc == IntPtr.Zero) return;
                hBmp = CreateCompatibleBitmap(scrDc, dstW, dstH);
                if (hBmp == IntPtr.Zero) return;
                oldObj = SelectObject(memDc, hBmp);

                SetStretchBltMode(memDc, 4); // HALFTONE
                if (!StretchBlt(memDc, 0, 0, dstW, dstH, scrDc, srcX, srcY, srcW, srcH, 0x00CC0020)) return;

                // MSDN 约束：调用 GetDIBits 前必须先将 HBITMAP 从 DC 中取消选中
                SelectObject(memDc, oldObj);
                oldObj = IntPtr.Zero;

                byte[] bgra = new byte[dstW * dstH * 4];
                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = dstW,
                        biHeight = -dstH, // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0
                    }
                };
                if (GetDIBits(memDc, hBmp, 0, (uint)dstH, bgra, ref bmi, 0) == 0) return;

                // 强制 Alpha=255 并执行 2 遍 3px 半径快速分离盒式模糊，呈现出细腻均匀的亚克力柔雾
                for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
                BoxBlurBgra(bgra, dstW, dstH, radius: 4, passes: 2);

                var wb = new WriteableBitmap(dstW, dstH);
                using (Stream st = wb.PixelBuffer.AsStream())
                    st.Write(bgra, 0, bgra.Length);

                blurBgImg.Width = panelW;
                blurBgImg.Height = panelH;
                blurBgShift.X = 0;
                blurBgShift.Y = 0;
                blurBgImg.Source = wb;
            }
            catch { blurBgImg.Source = null; }
            finally
            {
                if (memDc != IntPtr.Zero && oldObj != IntPtr.Zero) SelectObject(memDc, oldObj);
                if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (scrDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, scrDc);
            }
        }

        private static void BoxBlurBgra(byte[] buf, int w, int h, int radius, int passes)
        {
            byte[] tmp = new byte[buf.Length];
            int div = radius * 2 + 1;
            for (int p = 0; p < passes; p++)
            {
                // 水平方向
                for (int y = 0; y < h; y++)
                {
                    int row = y * w * 4;
                    int sb = 0, sg = 0, sr = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int xk = Math.Clamp(k, 0, w - 1);
                        int o = row + xk * 4;
                        sb += buf[o]; sg += buf[o + 1]; sr += buf[o + 2];
                    }
                    for (int x = 0; x < w; x++)
                    {
                        int o = row + x * 4;
                        tmp[o] = (byte)(sb / div);
                        tmp[o + 1] = (byte)(sg / div);
                        tmp[o + 2] = (byte)(sr / div);
                        tmp[o + 3] = 255;

                        int xAdd = Math.Clamp(x + radius + 1, 0, w - 1);
                        int xRem = Math.Clamp(x - radius, 0, w - 1);
                        int oA = row + xAdd * 4, oR = row + xRem * 4;
                        sb += buf[oA] - buf[oR];
                        sg += buf[oA + 1] - buf[oR + 1];
                        sr += buf[oA + 2] - buf[oR + 2];
                    }
                }
                // 垂直方向
                for (int x = 0; x < w; x++)
                {
                    int sb = 0, sg = 0, sr = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int yk = Math.Clamp(k, 0, h - 1);
                        int o = (yk * w + x) * 4;
                        sb += tmp[o]; sg += tmp[o + 1]; sr += tmp[o + 2];
                    }
                    for (int y = 0; y < h; y++)
                    {
                        int o = (y * w + x) * 4;
                        buf[o] = (byte)(sb / div);
                        buf[o + 1] = (byte)(sg / div);
                        buf[o + 2] = (byte)(sr / div);
                        buf[o + 3] = 255;

                        int yAdd = Math.Clamp(y + radius + 1, 0, h - 1);
                        int yRem = Math.Clamp(y - radius, 0, h - 1);
                        int oA = (yAdd * w + x) * 4, oR = (yRem * w + x) * 4;
                        sb += tmp[oA] - tmp[oR];
                        sg += tmp[oA + 1] - tmp[oR + 1];
                        sr += tmp[oA + 2] - tmp[oR + 2];
                    }
                }
            }
        }

        public void RefreshGroup(TileEntry updated)
        {
            if (!isOpen || isClosing) return;
            if (updated == null) { Close(); return; }
            group = updated;
            titleText.Text = group.Name ?? "新建文件夹";
            PopulateMembers();
        }

        private bool IsScreenPointInPanel(int screenX, int screenY, double marginDip)
        {
            POINT cl = new POINT { X = screenX, Y = screenY };
            Native.ScreenToClient(wallHwnd, ref cl);
            double sc = Native.GetWindowScale(wallHwnd);
            double dipX = cl.X / sc;
            double dipY = cl.Y / sc;
            return dipX >= panelLeft - marginDip && dipX <= panelLeft + panelW + marginDip &&
                   dipY >= panelTop - marginDip && dipY <= panelTop + panelH + marginDip;
        }

        public bool IsPointInSafeZone(int screenX, int screenY, double marginDip = 40)
            => isOpen && !isClosing && IsScreenPointInPanel(screenX, screenY, marginDip);

        // ================================================================
        //  掌机 / Xbox 手柄组内导航
        // ================================================================

        public void MoveGamepadFocus(int dx, int dy)
        {
            if (!isOpen || isClosing || memberCards.Count == 0) return;
            int count = memberCards.Count;
            int cols = Math.Max(1, gridCols);
            int next;
            if (gamepadFocusIdx < 0 || gamepadFocusIdx >= count)
            {
                next = 0;
            }
            else
            {
                int curCol = gamepadFocusIdx % cols;
                int curRow = gamepadFocusIdx / cols;
                int targetCol = Math.Clamp(curCol + dx, 0, cols - 1);
                int targetRow = Math.Max(0, curRow + dy);
                next = targetRow * cols + targetCol;
                if (next >= count)
                {
                    if (dx > 0) next = Math.Min(count - 1, gamepadFocusIdx + 1);
                    else if (dx < 0) next = Math.Max(0, gamepadFocusIdx - 1);
                    else next = count - 1;
                }
            }
            SetGamepadFocusIndex(next);
        }

        private void SetGamepadFocusIndex(int nextIdx)
        {
            if (gamepadFocusIdx >= 0 && gamepadFocusIdx < memberCards.Count)
            {
                var prev = memberCards[gamepadFocusIdx];
                prev.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255));
                prev.BorderThickness = new Thickness(1);
                TileCardFactory.AnimateSpringScale(prev, 1.0f, 0f);
            }
            gamepadFocusIdx = (nextIdx >= 0 && nextIdx < memberCards.Count) ? nextIdx : -1;
            if (gamepadFocusIdx >= 0)
            {
                var cur = memberCards[gamepadFocusIdx];
                cur.BorderBrush = new SolidColorBrush(Colors.White);
                cur.BorderThickness = new Thickness(2.2);
                TileCardFactory.AnimateSpringScale(cur, 1.055f, -2f);

                int row = gamepadFocusIdx / Math.Max(1, gridCols);
                double topY = PadXY + row * StepY;
                double botY = topY + CardH + PadXY;
                double curOff = itemsScroller.VerticalOffset;
                double vh = itemsScroller.ViewportHeight > 40 ? itemsScroller.ViewportHeight : 420;
                if (topY < curOff) itemsScroller.ChangeView(null, Math.Max(0, topY - 8), null, false);
                else if (botY > curOff + vh) itemsScroller.ChangeView(null, Math.Max(0, botY - vh + 8), null, false);
            }
        }

        public bool ActivateGamepadFocus()
        {
            var list = group?.GroupMembers;
            if (!isOpen || isClosing || list == null || list.Count == 0) return false;
            if (gamepadFocusIdx < 0 || gamepadFocusIdx >= list.Count)
            {
                SetGamepadFocusIndex(0);
                return false;
            }
            string path = list[gamepadFocusIdx]?.Path;
            Close();
            if (!string.IsNullOrEmpty(path)) Native.OpenFileOrFolder(path);
            return true;
        }

        public System.Drawing.Rectangle GetPanelScreenRect()
        {
            if (!isOpen || isClosing || !Native.GetWindowRect(wallHwnd, out RECT wr))
                return System.Drawing.Rectangle.Empty;
            double sc = Native.GetWindowScale(wallHwnd);
            return new System.Drawing.Rectangle(
                wr.Left + (int)Math.Round(panelLeft * sc),
                wr.Top + (int)Math.Round(panelTop * sc),
                Math.Max(100, (int)Math.Round(panelW * sc)),
                Math.Max(80, (int)Math.Round(panelH * sc)));
        }

        public void OpenGamepadContextMenu()
        {
            var list = group?.GroupMembers;
            if (!isOpen || isClosing || list == null || list.Count == 0) return;
            if (gamepadFocusIdx < 0 || gamepadFocusIdx >= list.Count) SetGamepadFocusIndex(0);
            if (gamepadFocusIdx < 0 || gamepadFocusIdx >= list.Count) return;

            TileEntry m = list[gamepadFocusIdx];
            if (!Native.GetWindowRect(wallHwnd, out RECT winRc)) return;
            double sc = Native.GetWindowScale(wallHwnd);
            int c = gamepadFocusIdx % Math.Max(1, gridCols);
            int r = gamepadFocusIdx / Math.Max(1, gridCols);
            double dipX = panelLeft + 16 + PadXY + c * StepX + CardW * 0.5;
            double dipY = panelTop + 56 + PadXY + r * StepY - itemsScroller.VerticalOffset + CardH * 0.5;
            int scrX = winRc.Left + (int)Math.Round(dipX * sc);
            int scrY = winRc.Top + (int)Math.Round(dipY * sc);
            suppressDismiss = true;
            AcrylicMenuWindow.ShowAt(scrX, scrY, BuildMemberMenuItems(m), () => suppressDismiss = false, selectFirst: true);
        }

        public void ScrollByGamepad(double deltaY)
        {
            if (!isOpen || isClosing) return;
            double target = Math.Clamp(itemsScroller.VerticalOffset + deltaY, 0, Math.Max(0, itemsScroller.ScrollableHeight));
            itemsScroller.ChangeView(null, target, null, true);
        }

        /// <summary>外部卡片拖入分组中：实时计算目标插入位并驱动组内卡片 120Hz 弹簧退让。</summary>
        public void UpdateExternalDropHover(int screenX, int screenY, out bool insidePopup, out int insertIdx)
        {
            insidePopup = false;
            insertIdx = -1;
            if (!isOpen || isClosing) return;

            POINT cl = new POINT { X = screenX, Y = screenY };
            Native.ScreenToClient(wallHwnd, ref cl);
            double sc = Native.GetWindowScale(wallHwnd);
            double dipX = cl.X / sc;
            double dipY = cl.Y / sc;

            insidePopup = dipX >= panelLeft - 8 && dipX <= panelLeft + panelW + 8 &&
                          dipY >= panelTop - 8 && dipY <= panelTop + panelH + 8;

            int nextIdx = -1;
            if (insidePopup)
            {
                double canvasX = dipX - panelLeft - 16.0;
                double canvasY = dipY - panelTop - 56.0 + itemsScroller.VerticalOffset;
                int count = memberCards.Count;
                int c = Math.Clamp((int)Math.Floor(canvasX / StepX), 0, Math.Max(0, gridCols - 1));
                int r = Math.Max(0, (int)Math.Floor(canvasY / StepY));
                nextIdx = Math.Clamp(r * gridCols + c, 0, count);
                hintText.Text = $"松手插入第 {nextIdx + 1} 位 · 移出弹窗外自动关闭";
            }
            else
            {
                hintText.Text = "移回弹窗内可选择插入位置 · 继续移开将关闭分组";
            }

            insertIdx = nextIdx;
            SetFocusTarget(insidePopup ? 1.0 : 0.0);
            if (nextIdx != externalInsertIdx)
            {
                externalInsertIdx = nextIdx;
                LayoutMembers(animate: true);
            }
        }

        /// <summary>外部卡片松手插入后：转为正常可交互打开态，并对新插入卡片播放弹性落定。</summary>
        public void CommitExternalDrop(TileEntry updatedGroup, int insertedIndex, Action<bool> updatedSourceVisibility)
        {
            if (!isOpen || isClosing) return;
            springLoadedMode = false;
            externalInsertIdx = -1;
            lastDropSlotIdx = -1;
            group = updatedGroup ?? group;
            openedTick = Environment.TickCount64;
            setSourceCardVisible = updatedSourceVisibility;
            setSourceCardVisible?.Invoke(false);

            scrim.IsHitTestVisible = true;
            panelRoot.IsHitTestVisible = true;
            hintText.Text = "拖出弹窗可移回桌面 · 组内拖拽可排序 · 点击标题重命名";

            PopulateMembers();
            if (insertedIndex >= 0 && insertedIndex < memberCards.Count)
                TileCardFactory.AnimatePopBounce(memberCards[insertedIndex], 0.84f, (float)CardW, (float)CardH);

            bool inPanelNow = Native.GetCursorPos(out POINT pNow) && IsScreenPointInPanel(pNow.X, pNow.Y, marginDip: 0);
            SetFocusTarget(inPanelNow ? 1.0 : 0.0);

            prevAnyMouseDown = IsAnyMouseButtonDown();
            if (!dismissTimer.IsEnabled) dismissTimer.Start();
        }

        public void PopulateMembers()
        {
            itemsCanvas.Children.Clear();
            memberCards.Clear();
            lastDropSlotIdx = -1;
            gamepadFocusIdx = -1;
            memberDropSlot.Visibility = Visibility.Collapsed;

            var list = group?.GroupMembers ?? new List<TileEntry>();
            countBadge.Text = list.Count + " 项";
            int layoutN = springLoadedMode ? list.Count + 1 : list.Count;
            gridCols = layoutN == 0 ? 1 : (layoutN <= 6 ? Math.Max(2, Math.Min(3, layoutN)) : 4);

            itemsCanvas.Children.Add(memberDropSlot);

            if (list.Count == 0 && !springLoadedMode)
            {
                itemsCanvas.Width = 260;
                itemsCanvas.Height = 110;
                var emptyTxt = new TextBlock
                {
                    Text = "空文件夹（可将桌面磁贴拖入）",
                    Width = 260,
                    FontSize = 13,
                    TextAlignment = TextAlignment.Center,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(170, 220, 225, 235))
                };
                Canvas.SetLeft(emptyTxt, 0);
                Canvas.SetTop(emptyTxt, 44);
                itemsCanvas.Children.Add(emptyTxt);
                return;
            }

            for (int idx = 0; idx < list.Count; idx++)
            {
                TileEntry m = list[idx];
                int capIdx = idx;
                var card = new Grid
                {
                    Width = CardW,
                    Height = CardH,
                    CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255)),
                    BorderThickness = new Thickness(1)
                };

                if (m.ArtSource != null)
                {
                    card.Children.Add(new Image { Source = m.ArtSource, Stretch = Stretch.UniformToFill });
                    card.Children.Add(new Border
                    {
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Height = 36,
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new Windows.Foundation.Point(0.5, 0),
                            EndPoint = new Windows.Foundation.Point(0.5, 1),
                            GradientStops =
                            {
                                new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 0 },
                                new GradientStop { Color = Windows.UI.Color.FromArgb(205, 0, 0, 0), Offset = 1 }
                            }
                        }
                    });
                }
                else if (m.IconSource != null)
                {
                    card.Children.Add(new Image
                    {
                        Source = m.IconSource,
                        Width = 44,
                        Height = 44,
                        Margin = new Thickness(0, 0, 0, 24),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                card.Children.Add(new TextBlock
                {
                    Text = m.Name ?? "",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(6, 0, 6, 6),
                    MaxLines = 2
                });

                card.RightTapped += (s, e) =>
                {
                    e.Handled = true;
                    suppressDismiss = true;
                    AcrylicMenuWindow.ShowAtCursor(BuildMemberMenuItems(m), () => suppressDismiss = false);
                };

                card.PointerEntered += (s, e) => { if (!draggingMember && !springLoadedMode) TileCardFactory.AnimateSpringScale(card, 1.045f, -2f); };
                card.PointerExited += (s, e) => { if (!draggingMember && !springLoadedMode) TileCardFactory.AnimateSpringScale(card, 1.0f, 0f); };

                card.PointerPressed += (s, e) =>
                {
                    if (springLoadedMode) return;
                    var pt = e.GetCurrentPoint(itemsCanvas);
                    if (!pt.Properties.IsLeftButtonPressed) return;
                    e.Handled = true;
                    pressDown = true;
                    draggingMember = false;
                    dragIdx = capIdx;
                    dropIdx = capIdx;
                    dragOutside = false;
                    pressStart = pt.Position;
                    card.CapturePointer(e.Pointer);
                };

                card.PointerMoved += (s, e) =>
                {
                    if (!pressDown || dragIdx != capIdx) return;
                    var pt = e.GetCurrentPoint(itemsCanvas);
                    if (!pt.Properties.IsLeftButtonPressed) { ResetMemberDrag(card, e.Pointer); return; }

                    if (!draggingMember)
                    {
                        if (Math.Abs(pt.Position.X - pressStart.X) < 8 && Math.Abs(pt.Position.Y - pressStart.Y) < 8) return;
                        draggingMember = true;
                        card.Opacity = 0.0;
                        Native.GetCursorPos(out POINT startScr);
                        externalPreviewActive = true;
                        wall.BeginExternalMemberDrag(m, startScr.X, startScr.Y);
                        LayoutMembers(animate: true);
                    }

                    Native.GetCursorPos(out POINT scrPt);
                    if (!collapsedForDesktopDrop)
                    {
                        bool inside = IsScreenPointInPanel(scrPt.X, scrPt.Y, marginDip: 14);
                        if (!inside)
                        {
                            // 明确拖出分组外：先在桌面迷你分组卡中隐藏手中成员，再将分组面板丝滑缩回原分组卡片
                            collapsedForDesktopDrop = true;
                            dragOutside = true;
                            dropIdx = -1;
                            SetFocusTarget(0.0);
                            wall.SetGroupDraggingOutMember(group.Path, m);
                            CollapsePanelForDesktopDrop();
                            OnMaskDirty?.Invoke();
                            wall.UpdateExternalMemberDrag(scrPt.X, scrPt.Y, showDesktopDropTarget: true);
                        }
                        else
                        {
                            dragOutside = false;
                            wall.UpdateExternalMemberDrag(scrPt.X, scrPt.Y, showDesktopDropTarget: false);
                            SetFocusTarget(1.0);
                            int hit = CalcSlotIndexFromCanvasPos(pt.Position, memberCards.Count - 1);
                            if (hit != dropIdx)
                            {
                                dropIdx = hit;
                                LayoutMembers(animate: true);
                            }
                            hintText.Text = hit != dragIdx
                                ? $"松手调整到第 {hit + 1} 位 · 拖出弹窗外可放回桌面"
                                : "继续拖出弹窗外可移回桌面 · 拖到其他位置可实时让位排序";
                        }
                    }
                    else
                    {
                        // 已收起准备放桌面时：若拖回原分组卡片上，亮起光环并在悬停 260ms 后重新绽放展开供反悔选位
                        bool onSourceGroup = wall.IsScreenPointOnGroupCard(group.Path, scrPt.X, scrPt.Y);
                        if (onSourceGroup)
                        {
                            if (!reenterHighlighted)
                            {
                                reenterHighlighted = true;
                                reenterGroupDwellMs = Environment.TickCount64;
                                wall.SetGroupCardReenterHighlight(group.Path, true);
                            }
                            wall.UpdateExternalMemberDrag(scrPt.X, scrPt.Y, showDesktopDropTarget: false);
                            if (Environment.TickCount64 - reenterGroupDwellMs >= 260)
                            {
                                ReopenPanelFromDesktopDrop();
                                int hit = CalcSlotIndexFromCanvasPos(pt.Position, memberCards.Count - 1);
                                dropIdx = hit;
                                LayoutMembers(animate: true);
                            }
                        }
                        else
                        {
                            if (reenterHighlighted)
                            {
                                reenterHighlighted = false;
                                reenterGroupDwellMs = 0;
                                wall.SetGroupCardReenterHighlight(group.Path, false);
                            }
                            wall.UpdateExternalMemberDrag(scrPt.X, scrPt.Y, showDesktopDropTarget: true);
                        }
                    }
                };

                card.PointerReleased += (s, e) =>
                {
                    if (!pressDown || dragIdx != capIdx) return;
                    e.Handled = true;
                    bool wasDrag = draggingMember;
                    bool outWin = dragOutside || collapsedForDesktopDrop;
                    int targetI = dropIdx;
                    Native.GetCursorPos(out POINT scrPt);
                    ResetMemberDrag(card, e.Pointer, keepExternalUntilHandled: wasDrag && outWin, keepHiddenIfCollapsed: outWin);

                    if (!wasDrag)
                    {
                        Close();
                        Native.OpenFileOrFolder(m.Path);
                        return;
                    }

                    if (outWin)
                    {
                        externalPreviewActive = false;
                        // 若拖出后又直接放回原分组卡片上，视为取消移出
                        bool droppedBackOnGroup = wall.IsScreenPointOnGroupCard(group.Path, scrPt.X, scrPt.Y);
                        if (droppedBackOnGroup)
                        {
                            wall.EndExternalMemberDrag(group.Path, null, commitToDesktop: false, 0, 0);
                            Close(immediate: true);
                        }
                        else if (wall.EndExternalMemberDrag(group.Path, m, commitToDesktop: true, scrPt.X, scrPt.Y))
                        {
                            group.GroupMembers?.Remove(m);
                            Close(immediate: true);
                        }
                        else
                        {
                            Close(immediate: true);
                        }
                    }
                    else if (targetI >= 0 && targetI != capIdx && group.GroupMembers != null && targetI < group.GroupMembers.Count)
                    {
                        wall.ReorderFolderMember(group, capIdx, targetI);
                        setSourceCardVisible = wall.BindGroupSourceVisibility(group.Path);
                        setSourceCardVisible?.Invoke(false);
                        PopulateMembers();
                        if (targetI < memberCards.Count)
                            TileCardFactory.AnimatePopBounce(memberCards[targetI], 0.90f, (float)CardW, (float)CardH);
                    }
                    else
                    {
                        LayoutMembers(animate: true);
                    }
                };

                card.PointerCaptureLost += (s, e) =>
                {
                    if (pressDown && dragIdx == capIdx)
                    {
                        bool wasCollapsed = collapsedForDesktopDrop;
                        ResetMemberDrag(card, e.Pointer, keepHiddenIfCollapsed: wasCollapsed);
                        if (wasCollapsed) Close(immediate: true);
                    }
                };

                memberCards.Add(card);
                itemsCanvas.Children.Add(card);
            }

            LayoutMembers(animate: false);
        }

        private int CalcSlotIndexFromCanvasPos(Windows.Foundation.Point pos, int maxSlot)
        {
            if (maxSlot <= 0) return 0;
            int c = Math.Clamp((int)Math.Floor(pos.X / StepX), 0, Math.Max(0, gridCols - 1));
            int r = Math.Max(0, (int)Math.Floor(pos.Y / StepY));
            return Math.Clamp(r * gridCols + c, 0, maxSlot);
        }

        /// <summary>统一 120Hz 弹簧网格排版：支持组内拖拽实时退让、拖出自动补位，以及外部卡片拖入实时插空让位。</summary>
        private void LayoutMembers(bool animate)
        {
            int n = memberCards.Count;
            int totalSlots = n;
            int highlightSlot = -1;

            if (externalInsertIdx >= 0)
            {
                totalSlots = n + 1;
                highlightSlot = Math.Clamp(externalInsertIdx, 0, n);
            }
            else if (draggingMember && dragIdx >= 0 && dragIdx < n)
            {
                if (dragOutside)
                {
                    totalSlots = Math.Max(1, n - 1);
                }
                else
                {
                    highlightSlot = Math.Clamp(dropIdx >= 0 ? dropIdx : dragIdx, 0, n - 1);
                }
            }

            int rows = Math.Max(1, (int)Math.Ceiling(Math.Max(1, totalSlots) / (double)gridCols));
            itemsCanvas.Width = gridCols * StepX;
            itemsCanvas.Height = rows * StepY;

            for (int i = 0; i < n; i++)
            {
                Grid card = memberCards[i];
                int slot = i;

                if (externalInsertIdx >= 0)
                {
                    if (i >= highlightSlot) slot = i + 1;
                }
                else if (draggingMember && dragIdx >= 0 && dragIdx < n)
                {
                    if (i == dragIdx) continue;
                    if (dragOutside)
                    {
                        if (i > dragIdx) slot = i - 1;
                    }
                    else
                    {
                        if (dragIdx < highlightSlot && i > dragIdx && i <= highlightSlot) slot = i - 1;
                        else if (dragIdx > highlightSlot && i >= highlightSlot && i < dragIdx) slot = i + 1;
                    }
                }

                double tx = (slot % gridCols) * StepX + PadXY;
                double ty = (slot / gridCols) * StepY + PadXY;
                if (animate) TileCardFactory.AnimateSlotPosition(card, tx, ty, damping: 0.78f, periodMs: 42);
                else { Canvas.SetLeft(card, tx); Canvas.SetTop(card, ty); }
            }

            if (highlightSlot >= 0)
            {
                bool firstShow = memberDropSlot.Visibility != Visibility.Visible;
                memberDropSlot.Visibility = Visibility.Visible;
                double hx = (highlightSlot % gridCols) * StepX + PadXY;
                double hy = (highlightSlot / gridCols) * StepY + PadXY;
                if (firstShow || lastDropSlotIdx < 0)
                {
                    Canvas.SetLeft(memberDropSlot, hx);
                    Canvas.SetTop(memberDropSlot, hy);
                }
                else if (highlightSlot != lastDropSlotIdx)
                {
                    TileCardFactory.AnimateSlotPosition(memberDropSlot, hx, hy, damping: 0.80f, periodMs: 38);
                }
                lastDropSlotIdx = highlightSlot;
            }
            else
            {
                memberDropSlot.Visibility = Visibility.Collapsed;
                lastDropSlotIdx = -1;
            }
        }

        /// <summary>拖出分组外时：将分组面板 160ms 丝滑缩回原分组卡片并完全隐去（不销毁视觉树以保持 PointerCapture）。</summary>
        private void CollapsePanelForDesktopDrop()
        {
            scrim.IsHitTestVisible = false;
            setSourceCardVisible?.Invoke(true);
            try
            {
                Visual v = ElementCompositionPreview.GetElementVisual(panelRoot);
                Compositor comp = v.Compositor;
                ElementCompositionPreview.SetIsTranslationEnabled(panelRoot, true);
                v.CenterPoint = new Vector3((float)(panelW * 0.5), (float)(panelH * 0.5), 0f);

                var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(0.2f, 1f));
                var dur = TimeSpan.FromMilliseconds(160);

                var scale = comp.CreateVector3KeyFrameAnimation();
                scale.InsertKeyFrame(1f, new Vector3(animStartSx, animStartSy, 1f), ease);
                scale.Duration = dur;
                v.StartAnimation("Scale", scale);

                var trans = comp.CreateVector3KeyFrameAnimation();
                trans.InsertKeyFrame(1f, new Vector3(animStartDx, animStartDy, 0f), ease);
                trans.Duration = dur;
                v.StartAnimation("Translation", trans);

                var op = comp.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(1f, 0f, ease);
                op.Duration = dur;
                v.StartAnimation("Opacity", op);
            }
            catch { }
        }

        /// <summary>拖出后又拖回源分组卡片悬停 260ms：丝滑重新绽放展开分组面板，支持随时反悔回到组内排序。</summary>
        private void ReopenPanelFromDesktopDrop()
        {
            if (reenterHighlighted)
            {
                reenterHighlighted = false;
                reenterGroupDwellMs = 0;
                wall.SetGroupCardReenterHighlight(group?.Path, false);
            }
            wall.SetGroupDraggingOutMember(group?.Path, null);
            collapsedForDesktopDrop = false;
            dragOutside = false;
            scrim.IsHitTestVisible = true;
            setSourceCardVisible?.Invoke(false);
            PlayOpenAnimation();
            OnMaskDirty?.Invoke();
            SetFocusTarget(1.0);
        }

        private void ResetMemberDrag(Grid card, Pointer ptr, bool keepExternalUntilHandled = false, bool keepHiddenIfCollapsed = false)
        {
            if (reenterHighlighted)
            {
                reenterHighlighted = false;
                reenterGroupDwellMs = 0;
                wall.SetGroupCardReenterHighlight(group?.Path, false);
            }
            pressDown = false;
            draggingMember = false;
            dragIdx = -1;
            dropIdx = -1;
            dragOutside = false;
            collapsedForDesktopDrop = false;
            try { card.ReleasePointerCapture(ptr); } catch { }
            if (!keepHiddenIfCollapsed)
            {
                try { ElementCompositionPreview.GetElementVisual(panelRoot).Opacity = 1.0f; } catch { }
            }
            if (!keepExternalUntilHandled && externalPreviewActive)
            {
                externalPreviewActive = false;
                wall.EndExternalMemberDrag(group?.Path, null, commitToDesktop: false, 0, 0);
            }
            hintText.Text = "拖出弹窗可移回桌面 · 组内拖拽可排序 · 点击标题重命名";
            for (int k = 0; k < memberCards.Count; k++)
            {
                memberCards[k].Opacity = 1.0;
                memberCards[k].BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255));
                memberCards[k].BorderThickness = new Thickness(1);
            }
            if (!keepHiddenIfCollapsed) LayoutMembers(animate: true);
        }

        private List<AcrylicMenuItem> BuildMemberMenuItems(TileEntry member)
        {
            var items = new List<AcrylicMenuItem>
            {
                AcrylicMenuItem.Action("打开", "\uE8A7", () => { Close(); Native.OpenFileOrFolder(member.Path); }),
                AcrylicMenuItem.Action("移出分组（放回桌面）", "\uE89E", () =>
                {
                    if (wall.MoveOutOfFolder(group.Path, member.Path, null))
                    {
                        group.GroupMembers?.Remove(member);
                        if (group.GroupMembers == null || group.GroupMembers.Count == 0) Close();
                        else PopulateMembers();
                    }
                }),
                AcrylicMenuItem.Separator(),
                AcrylicMenuItem.Action("打开文件所在位置", "\uE8DA", () => { Close(); Native.ShowInExplorer(member.Path); }),
                AcrylicMenuItem.Action("属性", "\uE946", () => Native.ShowProperties(wallHwnd, member.Path)),
                AcrylicMenuItem.Separator(),
                AcrylicMenuItem.Action("设置自定义封面…", "\uE91B", async () => { suppressDismiss = true; await wall.PickCustomCoverAsync(member); suppressDismiss = false; }),
                AcrylicMenuItem.Action("用 Steam AppID 设置封面…", "\uE91B", async () => { suppressDismiss = true; await wall.SetCoverBySteamIdAsync(member); suppressDismiss = false; })
            };

            if (DesktopScanner.FindCustomCover(member) != null)
                items.Add(AcrylicMenuItem.Action("清除自定义封面", "\uE74D", () => { DesktopScanner.DeleteCustomCovers(member); wall.ReloadDesktopAsync(); }));

            items.Add(AcrylicMenuItem.Separator());
            items.Add(AcrylicMenuItem.Action("重命名…", "\uE8AC", async () => { suppressDismiss = true; await wall.RenameEntryAsync(member); suppressDismiss = false; }));
            items.Add(AcrylicMenuItem.Action("删除", "\uE74D", () =>
            {
                if (Native.SendToRecycleBin(wallHwnd, member.Path))
                {
                    group.GroupMembers?.Remove(member);
                    wall.ReloadDesktopAsync();
                    if (group.GroupMembers == null || group.GroupMembers.Count == 0) Close();
                    else PopulateMembers();
                }
            }));
            return items;
        }
    }
}
