using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using DrawingRect = System.Drawing.Rectangle;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace TileDesk
{
    /// <summary>
    /// TileDesk v5.0 完整全 GPU WinUI 3 桌面磁贴墙：
    ///   · 使用 Win32 SetWindowRgn 将窗口精确裁剪为卡片圆角 + 底部生态组件 + 控制按钮并集：
    ///     空白区域物理级不存在 → 100% 真透明露出桌面壁纸 + 100% 跨进程穿透，空白处右键直接唤起 Win11 26H2 原生菜单！
    ///   · 卡片右键弹出 100% 原生 WinUI 3 MenuFlyout（与 Win11 26H2 系统菜单同源 GPU DesktopAcrylic + TintLuminosityOpacity）！
    ///   · 无封面/分组卡片共享全屏物理分辨率（含任务栏）采样的高饱和模糊壁纸 GPU 纹理，按屏幕绝对坐标零误差对齐！
    ///   · 独立 DesktopAcrylicBackdrop 拖拽悬浮卡 + 原生分组浮窗 + 原生设置中心 + 系统托盘 + 三大底部生态组件。
    /// </summary>
    public sealed partial class TileWallWindow : Window
    {
        private readonly Config cfg;
        private readonly bool windowed;
        private readonly IntPtr hwnd;
        private Native.SubclassProc subclassProc;
        private bool placingZOrder;
        private bool wallHidden;
        private bool idleHidden;
        private bool regionClearedForHide;
        private DispatcherTimer fadeTimer;
        private double wallFadeCur = 1.0;
        private double wallFadeTarget = 1.0;

        private readonly List<TileEntry> items = new List<TileEntry>();
        private readonly List<CardSlot> cards = new List<CardSlot>();
        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private long watchDueMs;
        private long suppressWatchUntilMs;

        private int cols = 1;
        private double cardW, cardH, gap, pad, rad;
        private double winLeftDip, winTopDip;
        private Windows.UI.Color accentColor = Windows.UI.Color.FromArgb(255, 76, 154, 255);

        private DragPreviewWindow dragPreview;
        private GroupPopupOverlay groupOverlay;
        private SettingsWindow settingsWin;
        private TrayIconHost trayIcon;
        private DesktopWidgetsBar widgetsBar;
        private CornerButtonsOverlay cornerButtons;
        private ImmersiveTaskbarService taskbarService;
        private DispatcherTimer logicTimer;
        private readonly WallpaperBlurService wallpaperService = new WallpaperBlurService();
        private ImageSource wallpaperRawSource;
        private ImageSource wallpaperBlurSource;
        private ImageSource wallpaperFocusBlurSource;
        private ImageSource wallpaperGroupAcrylicSource;
        private byte[] wallpaperFocusBlurPng;
        private LayeredOverlayHost taskbarFocusOverlay;
        private bool taskbarFocusSurfaceReady;
        private double groupFocusAlpha;
        private double wallDipW = 1920, wallDipH = 1080;
        private bool sysEventsHooked;

        // 拖拽与合并状态机
        private bool dragging;
        private bool externalDragging;
        private TileEntry draggingOutMember;
        private int extDropCol = -1, extDropRow = -1;
        private int dragIdx = -1;
        private Windows.Foundation.Point pressPt;
        private bool pressDown;
        private int pressIdx = -1;
        private int mergeCandidate = -1;
        private int mergeTarget = -1;
        private int lastMergeVisualTarget = -1;
        private long mergeDwellMs;
        private CardSlot springGroupSlot;
        private long springLeaveDueMs;
        private DispatcherTimer dragDwellTimer;
        private Windows.Foundation.Point lastDragCanvasPos;
        private int swapLockedCard = -1;
        private int freeSwapIdx = -1;
        private int dragFromCol, dragFromRow;
        private int pendCol = -1, pendRow = -1;
        private long dropDwellMs;
        private Border dropSlotIndicator;
        private int lastIndicatorCol = -1, lastIndicatorRow = -1;
        private long fullRegionUntilMs;
        private bool regionIsFullOpen;

        private sealed class CardSlot
        {
            public TileEntry Entry;
            public Grid Container;
            public Border MergeHalo;
            public Border LabelPlate;
            public Image CoverImg;
            public Canvas BlurHost;
            public Image BlurBgImg;
            public TranslateTransform BlurBgShift;
            public int Col, Row;
        }

        private readonly Grid RootGrid;
        private readonly Canvas TileCanvas;
        private readonly ScrollViewer WallScroller;
        private readonly Image WallRawBgImg;
        private readonly TranslateTransform WallRawBgShift;

        public TileWallWindow(Config config, bool isWindowed)
        {
            cfg = config;
            windowed = isWindowed;
            Title = "TileDesk v5";

            // 纯代码构建主墙 5 个根控件（与 SettingsWindow/GroupPopupWindow 统一，彻底免除单文件 EXE 的 XBF 解析依赖）
            WallRawBgShift = new TranslateTransform();
            WallRawBgImg = new Image
            {
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                RenderTransform = WallRawBgShift
            };
            var rawBgCanvas = new Canvas { IsHitTestVisible = false };
            rawBgCanvas.Children.Add(WallRawBgImg);

            TileCanvas = new Canvas { Background = new SolidColorBrush(Colors.Transparent) };
            WallScroller = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = TileCanvas
            };

            RootGrid = new Grid
            {
                Background = new SolidColorBrush(Colors.Transparent),
                RequestedTheme = ElementTheme.Dark
            };
            RootGrid.Children.Add(rawBgCanvas);
            RootGrid.Children.Add(WallScroller);
            Content = RootGrid;

            // 关键：主墙不挂 SystemBackdrop（避免与 SetWindowRgn 冲突），由 SetWindowRgn 精确裁出卡片与组件，空白区 100% 真透明穿透！
            SystemBackdrop = null;

            hwnd = WindowNative.GetWindowHandle(this);
            accentColor = WallpaperBlurService.ResolveAccent(cfg.accentColor);

            groupOverlay = new GroupPopupOverlay(this, hwnd)
            {
                OnFocusAlphaChanged = OnGroupFocusAlphaChanged
            };
            RootGrid.Children.Add(groupOverlay.Root);
            if (!windowed) taskbarFocusOverlay = new LayeredOverlayHost(clickThrough: true, topMost: true);

            // 启动三大底部全透明生态组件浮层 + 右下角无硬边径向羽化控制按钮浮层 + 沉浸式动态任务栏
            widgetsBar = new DesktopWidgetsBar(cfg, accentColor, DispatcherQueue);
            taskbarService = new ImmersiveTaskbarService(cfg, DispatcherQueue);
            cornerButtons = new CornerButtonsOverlay(accentColor)
            {
                OnTrashClick = () => Native.OpenFileOrFolder("shell:RecycleBinFolder"),
                OnTrashRightClick = ShowTrashMenuAtCursor,
                OnCtrlClick = ShowControlMenuAtCursor,
                OnCtrlRightClick = ShowControlMenuAtCursor
            };
            widgetsBar.OnCornerRevealChanged = r => cornerButtons?.SetReveal(r);

            ConfigureDesktopWallWindow();
            SyncWidgetsBounds();

            trayIcon = new TrayIconHost(hwnd, $"TileDesk v{AppVersion.Text} — Win11 原生 GPU 磁贴墙");
            SetupWatchers();
            HookSystemEvents();

            WallScroller.ViewChanged += (s, e) => { SyncAllBlurOffsets(); ApplyWindowRegion(); };
            RootGrid.PointerWheelChanged += OnRootPointerWheelChanged;
            RootGrid.SizeChanged += (s, e) => { LayoutCards(animate: false); };

            wallpaperService.BlurReady += (rawPng, blurPng, sw, sh) =>
            {
                DispatcherQueue.TryEnqueue(async () =>
                {
                    var rawImg = await DesktopScanner.PngToImageSourceAsync(rawPng);
                    var blurImg = await DesktopScanner.PngToImageSourceAsync(blurPng);
                    byte[] focusPng = wallpaperService.FocusBlurPng;
                    byte[] groupPng = wallpaperService.GroupAcrylicPng;
                    var focusImg = focusPng != null ? await DesktopScanner.PngToImageSourceAsync(focusPng) : blurImg;
                    var groupImg = groupPng != null ? await DesktopScanner.PngToImageSourceAsync(groupPng) : blurImg;
                    if (rawImg == null || blurImg == null) return;
                    double sc = Native.GetWindowScale(hwnd);
                    wallDipW = sw / sc;
                    wallDipH = sh / sc;
                    wallpaperRawSource = rawImg;
                    wallpaperBlurSource = blurImg;
                    wallpaperFocusBlurSource = focusImg;
                    wallpaperGroupAcrylicSource = groupImg;
                    wallpaperFocusBlurPng = focusPng;
                    taskbarFocusSurfaceReady = false;
                    ApplyWallpaperTextureToCards();

                    // 若强调色为「自动」，切换壁纸后实时同步新的壁纸主题色至卡片边框、频谱、播放器与右下按钮
                    if (WallpaperBlurService.IsAutoAccent(cfg.accentColor))
                    {
                        var next = WallpaperBlurService.GetAutoAccent();
                        if (next != accentColor)
                        {
                            accentColor = next;
                            cornerButtons?.SetAccent(accentColor);
                            widgetsBar?.ApplyConfig();
                            RebuildCardVisuals();
                        }
                    }
                });
            };
            wallpaperService.StartWatching(cfg);
            wallpaperService.TriggerBuild(cfg);

            logicTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            logicTimer.Tick += OnLogicTick;
            logicTimer.Start();

            fadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            fadeTimer.Tick += OnWallFadeTick;

            dragDwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            dragDwellTimer.Tick += OnDragDwellTick;

            Closed += (s, e) =>
            {
                dragDwellTimer?.Stop();
                fadeTimer?.Stop();
                logicTimer?.Stop();
                UnhookSystemEvents();
                DisposeWatchers();
                wallpaperService.Dispose();
                taskbarService?.Dispose();
                widgetsBar?.Dispose();
                cornerButtons?.Dispose();
                trayIcon?.Dispose();
                AcrylicMenuWindow.CloseActive();
                try { groupOverlay?.Close(immediate: true); } catch { }
                try { taskbarFocusOverlay?.Dispose(); } catch { }
                try { settingsWin?.Close(); } catch { }
                try { dragPreview?.Close(); } catch { }
                if (subclassProc != null) Native.RemoveWindowSubclass(hwnd, subclassProc, new UIntPtr(1));
                Config.LogEvent("=== TileDesk v5 正常退出 ===");
            };

            ReloadDesktopAsync();
        }

        private void ConfigureDesktopWallWindow()
        {
            var appWin = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            if (appWin.Presenter is OverlappedPresenter p)
            {
                p.SetBorderAndTitleBar(false, false);
                p.IsResizable = false;
                p.IsMinimizable = false;
                p.IsMaximizable = false;
            }

            if (!windowed)
            {
                try { appWin.IsShownInSwitchers = false; } catch { }
                int style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
                Native.SetWindowLong(hwnd, Native.GWL_STYLE, (style & ~(Native.WS_CAPTION | Native.WS_THICKFRAME | Native.WS_BORDER)) | Native.WS_POPUP);
                int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE,
                    (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE) & ~Native.WS_EX_APPWINDOW);
                SyncWindowToWorkingArea();
            }
            else
            {
                appWin.MoveAndResize(new RectInt32(160, 90, 1400, 860));
                winLeftDip = 160; winTopDip = 90;
            }

            Native.SetImmersiveDarkMode(hwnd, true);
            Native.SetCornerPreference(hwnd, Native.DWMWCP_DONOTROUND);
            Native.SetBorderColorNone(hwnd);

            subclassProc = WallSubclassProc;
            Native.SetWindowSubclass(hwnd, subclassProc, new UIntPtr(1), IntPtr.Zero);

            if (!windowed) PlaceAboveDesktop();
        }

        private void SyncWindowToWorkingArea()
        {
            if (windowed) return;
            DrawingRect wa = Native.PrimaryWorkingArea();
            var appWin = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            appWin.MoveAndResize(new RectInt32(wa.Left, wa.Top, wa.Width, wa.Height));
            double sc = Native.GetWindowScale(hwnd);
            winLeftDip = wa.Left / sc;
            winTopDip = wa.Top / sc;
            taskbarFocusSurfaceReady = false;
            SyncWidgetsBounds();
        }

        private void SyncWidgetsBounds()
        {
            DrawingRect wa = Native.PrimaryWorkingArea();
            double sc = Native.GetWindowScale(hwnd);
            widgetsBar?.SyncBounds(wa, sc, wallHidden || idleHidden);
            cornerButtons?.SetBottomLift(cfg.bottomLift);
            cornerButtons?.SyncBounds(wa, sc);
        }

        private IntPtr WallSubclassProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data)
        {
            if (msg == TrayIconHost.WM_TRAY_CALLBACK)
            {
                int ev = unchecked((int)lParam.ToInt64()) & 0xFFFF;
                if (ev == TrayIconHost.WM_LBUTTONDBLCLK)
                {
                    DispatcherQueue.TryEnqueue(ToggleWallHidden);
                }
                else if (ev == TrayIconHost.WM_RBUTTONUP)
                {
                    DispatcherQueue.TryEnqueue(ShowTrayFlyout);
                }
                return IntPtr.Zero;
            }

            if (msg == Native.WM_WINDOWPOSCHANGING && !windowed && !placingZOrder)
            {
                var wp = Marshal.PtrToStructure<Native.WINDOWPOS>(lParam);
                if ((wp.flags & Native.SWP_NOZORDER) == 0)
                {
                    wp.flags |= Native.SWP_NOZORDER;
                    Marshal.StructureToPtr(wp, lParam, false);
                }
            }
            else if (msg == Native.WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == Native.SC_MINIMIZE)
            {
                return IntPtr.Zero;
            }
            else if ((msg == Native.WM_DISPLAYCHANGE || msg == Native.WM_SETTINGCHANGE) && !windowed)
            {
                if (msg == Native.WM_DISPLAYCHANGE || wParam.ToInt32() == 0x0014)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        SyncWindowToWorkingArea();
                        wallpaperService.TriggerBuild(cfg);
                        LayoutCards(animate: false);
                        PlaceAboveDesktop();
                    });
                }
            }
            return Native.DefSubclassProc(h, msg, wParam, lParam);
        }

        /// <summary>临时敞开全屏画布（供拖拽/卡片飞入/换位/弹簧回弹期间 100% 零裁切），到期自动收紧恢复空白区穿透。</summary>
        private void ExtendFullRegion(long durationMs)
        {
            long until = Environment.TickCount64 + durationMs;
            if (until > fullRegionUntilMs) fullRegionUntilMs = until;
            if (!regionIsFullOpen && !windowed && !regionClearedForHide)
            {
                regionIsFullOpen = true;
                Native.SetWindowRgn(hwnd, IntPtr.Zero, true);
            }
        }

        private void ApplyWindowRegion()
        {
            if (windowed) return;

            if (regionClearedForHide)
            {
                regionIsFullOpen = false;
                IntPtr empty = Native.CreateRectRgn(0, 0, 0, 0);
                Native.SetWindowRgn(hwnd, empty, true);
                return;
            }

            // 拖拽中或位移动效（换位/选择框滑格/松手弹簧回弹）或分组浮层展开期间：全屏敞开零裁切！
            // 底层 1:1 对齐的 WallRawBgImg 高清无损壁纸让空白处肉眼完全透明隐形，任何过冲弹跳都不再被切边！
            if (dragging || externalDragging || (groupOverlay?.IsActive ?? false) || Environment.TickCount64 < fullRegionUntilMs)
            {
                if (!regionIsFullOpen)
                {
                    regionIsFullOpen = true;
                    Native.SetWindowRgn(hwnd, IntPtr.Zero, true);
                }
                return;
            }
            regionIsFullOpen = false;

            double sc = Native.GetWindowScale(hwnd);
            double scrollOff = WallScroller.VerticalOffset;
            double viewH = RootGrid.ActualHeight > 50 ? RootGrid.ActualHeight : (Native.PrimaryWorkingArea().Height / sc);
            IntPtr combined = Native.CreateRectRgn(0, 0, 0, 0);

            // 所有可见卡片精确圆角矩形（四周留 5dip 呼吸边距供悬停放大 1.035x + 上浮 -2dip）
            int padHoverPx = (int)Math.Ceiling(5.0 * sc);
            int rrHover = Math.Max(2, (int)Math.Round((rad + 4.0) * 2.0 * sc));
            for (int i = 0; i < cards.Count; i++)
            {
                CardSlot s = cards[i];
                double x = pad + s.Col * (cardW + gap);
                double y = pad + s.Row * (cardH + gap) - scrollOff;
                if (y + cardH < 0 || y > viewH) continue;

                int x1 = Math.Max(0, (int)Math.Floor(x * sc) - padHoverPx);
                int y1 = Math.Max(0, (int)Math.Floor(y * sc) - padHoverPx);
                int x2 = (int)Math.Ceiling((x + cardW) * sc) + padHoverPx;
                int y2 = (int)Math.Ceiling((y + cardH) * sc) + padHoverPx;
                IntPtr cr = Native.CreateRoundRectRgn(x1, y1, x2 + 1, y2 + 1, rrHover, rrHover);
                if (cr != IntPtr.Zero)
                {
                    Native.CombineRgn(combined, combined, cr, Native.RGN_OR);
                    Native.DeleteObject(cr);
                }
            }

            // SetWindowRgn 成功后系统接管 combined 句柄所有权，不可再 DeleteObject(combined)
            Native.SetWindowRgn(hwnd, combined, true);
        }

        private int logicCounter;
        private void OnLogicTick(object sender, object e)
        {
            logicCounter++;

            // 1) 桌面变动防抖刷新
            if (watchDueMs != 0 && Environment.TickCount64 >= watchDueMs)
            {
                watchDueMs = 0;
                ReloadDesktopAsync();
            }

            // 1.5) 动画期全屏敞开超时后自动收紧回精确卡片区域，恢复空白区 100% 穿透
            if (regionIsFullOpen && !dragging && !externalDragging && !(groupOverlay?.IsActive ?? false) && Environment.TickCount64 >= fullRegionUntilMs)
            {
                ApplyWindowRegion();
            }

            // 2) 空闲自动淡出（带 60fps GPU 平滑过渡动效融入原图壁纸，淡完再置空穿透！）
            if (!windowed && cfg.idleHideSeconds > 0.5 && !dragging && !(groupOverlay?.IsActive ?? false))
            {
                bool shouldHide = Native.SystemIdleMs() >= cfg.idleHideSeconds * 1000.0;
                if (shouldHide != idleHidden)
                {
                    idleHidden = shouldHide;
                    UpdateWallFadeTarget();
                    if (!idleHidden) KeepAboveDesktop();
                }
            }
            else if (idleHidden)
            {
                idleHidden = false;
                UpdateWallFadeTarget();
            }

            // 3) 每 ~2.1s 校准桌面 Z 序（主墙 + 三大透明浮层统一锁在壁纸正上方）
            if (logicCounter % 6 == 0) KeepAboveDesktop();

            // 4) 每 ~30s 极轻量巡检快捷方式目标 exe/ico 更新时间，软件原地更新新图标时自动热刷新
            if (logicCounter % 90 == 0 && watchDueMs == 0 && HasAnyIconSourceUpdated())
                watchDueMs = Environment.TickCount64 + 600;
        }

        private bool HasAnyIconSourceUpdated()
        {
            bool Check(TileEntry e)
            {
                if (string.IsNullOrEmpty(e.IconSourceFile) || e.IconSourceStampUtc == 0) return false;
                try
                {
                    if (!File.Exists(e.IconSourceFile)) return false;
                    return File.GetLastWriteTimeUtc(e.IconSourceFile).Ticks != e.IconSourceStampUtc;
                }
                catch { return false; }
            }
            foreach (var it in items)
            {
                if (Check(it)) return true;
                if (it.GroupMembers != null)
                    foreach (var m in it.GroupMembers)
                        if (Check(m)) return true;
            }
            return false;
        }

        private void UpdateWallFadeTarget()
        {
            bool hide = wallHidden || idleHidden;
            wallFadeTarget = hide ? 0.0 : 1.0;
            if (!hide && regionClearedForHide)
            {
                // 唤醒时先恢复裁剪区域（此时 Opacity=0 底下是 1:1 壁纸，完全无闪烁）再平滑淡入
                regionClearedForHide = false;
                ApplyWindowRegion();
            }
            SyncWidgetsBounds();
            if (!fadeTimer.IsEnabled) fadeTimer.Start();
        }

        private void OnWallFadeTick(object sender, object e)
        {
            double step = wallFadeTarget < wallFadeCur ? 0.055 : 0.085;
            if (Math.Abs(wallFadeTarget - wallFadeCur) <= step)
            {
                wallFadeCur = wallFadeTarget;
                fadeTimer.Stop();
            }
            else
            {
                wallFadeCur += wallFadeTarget > wallFadeCur ? step : -step;
            }

            // 缓动曲线（SmoothStep）让磁贴墙、播放器与右下角按钮同帧 60fps 丝滑淡入淡出
            ApplyVisualFadeState();

            if (wallFadeCur <= 0.001 && (wallHidden || idleHidden) && !regionClearedForHide)
            {
                regionClearedForHide = true;
                ApplyWindowRegion();
            }
        }

        private void ApplyVisualFadeState()
        {
            double wallEased = wallFadeCur * wallFadeCur * (3.0 - 2.0 * wallFadeCur);
            double focus = groupFocusAlpha;
            TileCanvas.Opacity = wallEased * (1.0 - focus * 0.28);
            float widgetFade = (float)(wallEased * (1.0 - focus * 0.42));
            widgetsBar?.SetNowPlayingFade(widgetFade);
            cornerButtons?.SetOpacity(widgetFade);
        }

        private void OnGroupFocusAlphaChanged(double alpha)
        {
            groupFocusAlpha = Math.Clamp(alpha, 0.0, 1.0);
            ApplyVisualFadeState();
            UpdateTaskbarFocusOverlay(groupFocusAlpha);
        }

        private static DrawingRect GetTaskbarStripRect()
        {
            DrawingRect scr = Native.PrimaryScreenBounds();
            DrawingRect wa = Native.PrimaryWorkingArea();
            if (wa.Top > scr.Top) return new DrawingRect(scr.Left, scr.Top, scr.Width, wa.Top - scr.Top);
            if (wa.Bottom < scr.Bottom) return new DrawingRect(scr.Left, wa.Bottom, scr.Width, scr.Bottom - wa.Bottom);
            if (wa.Left > scr.Left) return new DrawingRect(scr.Left, scr.Top, wa.Left - scr.Left, scr.Height);
            if (wa.Right < scr.Right) return new DrawingRect(wa.Right, scr.Top, scr.Right - wa.Right, scr.Height);
            return DrawingRect.Empty;
        }

        private void UpdateTaskbarFocusOverlay(double alpha)
        {
            if (windowed || taskbarFocusOverlay == null) return;
            if (alpha <= 0.004)
            {
                if (taskbarFocusOverlay.Visible) taskbarFocusOverlay.SetVisible(false);
                return;
            }

            DrawingRect tb = GetTaskbarStripRect();
            if (tb.Width <= 0 || tb.Height <= 0)
            {
                if (taskbarFocusOverlay.Visible) taskbarFocusOverlay.SetVisible(false);
                return;
            }

            float targetOpacity = (float)(alpha * 0.78);
            if (!taskbarFocusSurfaceReady || taskbarFocusOverlay.Width != tb.Width || taskbarFocusOverlay.Height != tb.Height)
            {
                DrawingRect scr = Native.PrimaryScreenBounds();
                byte[] focusBytes = wallpaperFocusBlurPng;
                taskbarFocusOverlay.Render(tb.Left, tb.Top, tb.Width, tb.Height, targetOpacity, (g, w, h) =>
                {
                    if (focusBytes != null && focusBytes.Length > 0)
                    {
                        try
                        {
                            using var ms = new MemoryStream(focusBytes);
                            using var img = System.Drawing.Image.FromStream(ms, false, false);
                            float sx = (float)(tb.Left - scr.Left) / Math.Max(1, scr.Width) * img.Width;
                            float sy = (float)(tb.Top - scr.Top) / Math.Max(1, scr.Height) * img.Height;
                            float sw = (float)tb.Width / Math.Max(1, scr.Width) * img.Width;
                            float sh = (float)tb.Height / Math.Max(1, scr.Height) * img.Height;
                            g.DrawImage(img, new DrawingRect(0, 0, w, h), sx, sy, sw, sh, System.Drawing.GraphicsUnit.Pixel);
                        }
                        catch { }
                    }
                    using var dim = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(82, 10, 12, 18));
                    g.FillRectangle(dim, 0, 0, w, h);
                });
                taskbarFocusSurfaceReady = true;
                taskbarFocusOverlay.SetVisible(true);
                Native.SetWindowPos(taskbarFocusOverlay.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            else
            {
                if (!taskbarFocusOverlay.Visible)
                {
                    taskbarFocusOverlay.SetVisible(true);
                    Native.SetWindowPos(taskbarFocusOverlay.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                }
                taskbarFocusOverlay.SetAlpha(targetOpacity);
            }
        }

        private void ToggleWallHidden()
        {
            wallHidden = !wallHidden;
            UpdateWallFadeTarget();
            if (!wallHidden) PlaceAboveDesktop();
        }

        private void ShowTrayFlyout()
        {
            try
            {
                ShowControlMenuAtCursor();
            }
            catch { }
        }

        private void OnRootPointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (!Native.KeyDown(Native.VK_CONTROL)) return;
            e.Handled = true;
            int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
            int step = delta > 0 ? 8 : -8;
            cfg.cardWidth = Math.Clamp(cfg.cardWidth + step, 80, 200);
            cfg.cardHeight = (int)Math.Round(cfg.cardWidth * 1.495);
            cfg.Save();
            RebuildCardVisuals();
        }

        private void PlaceAboveDesktop()
        {
            if (windowed) return;
            IntPtr[] shells = Native.FindDesktopShellWindows();
            if (shells.Length == 0) return;

            IntPtr topShell = IntPtr.Zero;
            Native.EnumWindows((h, lp) =>
            {
                for (int i = 0; i < shells.Length; i++)
                    if (h == shells[i]) { topShell = h; return false; }
                return true;
            }, IntPtr.Zero);
            if (topShell == IntPtr.Zero) topShell = shells[0];

            var ovList = new List<IntPtr>();
            if (cornerButtons != null && cornerButtons.Handle != IntPtr.Zero) ovList.Add(cornerButtons.Handle);
            if (widgetsBar != null) ovList.AddRange(widgetsBar.OverlayHandles);
            IntPtr[] overlays = ovList.ToArray();
            bool IsOwnHandle(IntPtr h)
            {
                if (h == hwnd) return true;
                for (int i = 0; i < overlays.Length; i++) if (h == overlays[i]) return true;
                return false;
            }

            IntPtr aboveAnchor = IntPtr.Zero;
            IntPtr cur = Native.GetWindow(topShell, Native.GW_HWNDPREV);
            for (int g = 0; g < 200 && cur != IntPtr.Zero; g++)
            {
                if (!IsOwnHandle(cur))
                {
                    int ex = Native.GetWindowLong(cur, Native.GWL_EXSTYLE);
                    if ((ex & Native.WS_EX_TOPMOST) == 0) { aboveAnchor = cur; break; }
                }
                cur = Native.GetWindow(cur, Native.GW_HWNDPREV);
            }

            placingZOrder = true;
            try
            {
                uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOREDRAW;
                IntPtr prev = aboveAnchor != IntPtr.Zero ? aboveAnchor : Native.HWND_NOTOPMOST;
                // 浮层在主墙之上，整体紧贴壁纸正上方、所有普通应用窗口下方
                for (int i = 0; i < overlays.Length; i++)
                {
                    if (overlays[i] == IntPtr.Zero) continue;
                    Native.SetWindowPos(overlays[i], prev, 0, 0, 0, 0, flags);
                    prev = overlays[i];
                }
                Native.SetWindowPos(hwnd, prev, 0, 0, 0, 0, flags);
            }
            finally { placingZOrder = false; }
        }

        private void KeepAboveDesktop()
        {
            if (windowed) return;
            DrawingRect wa = Native.PrimaryWorkingArea();
            double sc = Native.GetWindowScale(hwnd);
            if (Math.Abs(winLeftDip - wa.Left / sc) > 1 || Math.Abs(winTopDip - wa.Top / sc) > 1)
            {
                SyncWindowToWorkingArea();
                wallpaperService.TriggerBuild(cfg);
                LayoutCards(animate: false);
            }

            IntPtr[] shells = Native.FindDesktopShellWindows();
            if (shells.Length == 0) return;
            int foundBelow = 0;
            IntPtr h = Native.GetWindow(hwnd, Native.GW_HWNDNEXT);
            for (int i = 0; i < 500 && h != IntPtr.Zero; i++)
            {
                for (int k = 0; k < shells.Length; k++)
                    if (h == shells[k]) { foundBelow++; break; }
                if (foundBelow >= shells.Length) return;
                h = Native.GetWindow(h, Native.GW_HWNDNEXT);
            }
            Config.LogEvent("Z序自愈: 已将 v5 磁贴墙重新置回壁纸上方");
            PlaceAboveDesktop();
        }

        private void HookSystemEvents()
        {
            if (sysEventsHooked) return;
            try
            {
                SystemEvents.DisplaySettingsChanged += OnSysDisplayChanged;
                SystemEvents.SessionSwitch += OnSysSessionSwitch;
                SystemEvents.PowerModeChanged += OnSysPowerChanged;
                sysEventsHooked = true;
            }
            catch { }
        }

        private void UnhookSystemEvents()
        {
            if (!sysEventsHooked) return;
            try
            {
                SystemEvents.DisplaySettingsChanged -= OnSysDisplayChanged;
                SystemEvents.SessionSwitch -= OnSysSessionSwitch;
                SystemEvents.PowerModeChanged -= OnSysPowerChanged;
            }
            catch { }
            sysEventsHooked = false;
        }

        private void OnSysDisplayChanged(object s, EventArgs e) => PostRecover("DisplayChanged");
        private void OnSysSessionSwitch(object s, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect)
                PostRecover("Session:" + e.Reason);
        }
        private void OnSysPowerChanged(object s, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) PostRecover("PowerResume");
        }
        private void PostRecover(string reason)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                Config.LogEvent("系统恢复: " + reason);
                SyncWindowToWorkingArea();
                wallpaperService.TriggerBuild(cfg);
                LayoutCards(animate: false);
                PlaceAboveDesktop();
            });
        }

        // ================================================================
        //  桌面监听与 Steam 封面异步补全
        // ================================================================

        private void SetupWatchers()
        {
            DisposeWatchers();
            if (!cfg.watchDesktop) return;
            var dirs = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            };
            if (cfg.extraFolders != null) dirs.AddRange(cfg.extraFolders);
            foreach (string d in dirs)
            {
                try
                {
                    if (string.IsNullOrEmpty(d) || !Directory.Exists(d)) continue;
                    var w = new FileSystemWatcher(d)
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                        IncludeSubdirectories = true
                    };
                    FileSystemEventHandler onChg = (s, ev) =>
                    {
                        string rel = ev.Name ?? "";
                        if (string.IsNullOrEmpty(rel)) return;
                        int depth = 0;
                        for (int k = 0; k < rel.Length; k++) if (rel[k] == '\\' || rel[k] == '/') depth++;
                        if (depth > 1) return;
                        string fn = Path.GetFileName(rel);
                        if (string.Equals(fn, "desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                            fn.StartsWith("~$") || fn.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return;
                        if (Environment.TickCount64 < suppressWatchUntilMs) return;
                        watchDueMs = Environment.TickCount64 + 600;
                    };
                    w.Created += onChg; w.Deleted += onChg; w.Changed += onChg;
                    w.Renamed += (s, ev) => onChg(s, ev);
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                catch { }
            }
        }

        private void DisposeWatchers()
        {
            foreach (var w in watchers) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } }
            watchers.Clear();
        }

        private async Task<List<TileEntry>> ScanAndDecodeAsync()
        {
            var scanned = await Task.Run(() => DesktopScanner.ScanDesktop(cfg));
            foreach (TileEntry e in scanned)
            {
                if (e.ArtPng != null) e.ArtSource = await DesktopScanner.PngToImageSourceAsync(e.ArtPng);
                if (e.IconPng != null) e.IconSource = await DesktopScanner.PngToImageSourceAsync(e.IconPng);
                if (e.GroupMembers != null)
                {
                    foreach (TileEntry m in e.GroupMembers)
                    {
                        if (m.ArtPng != null) m.ArtSource = await DesktopScanner.PngToImageSourceAsync(m.ArtPng);
                        if (m.IconPng != null) m.IconSource = await DesktopScanner.PngToImageSourceAsync(m.IconPng);
                    }
                }
            }
            return scanned;
        }

        private void ApplyScannedItems(List<TileEntry> scanned)
        {
            items.Clear();
            items.AddRange(scanned);
            RebuildCardVisuals();

            if (groupOverlay != null && groupOverlay.IsOpen)
            {
                var found = items.Find(x => x.IsGroup && string.Equals(x.Path, groupOverlay.GroupPath, StringComparison.OrdinalIgnoreCase));
                groupOverlay.RefreshGroup(found);
            }

            // 后台自动补全缺失的 Steam 竖版封面
            if (cfg.downloadSteamArt) _ = FetchMissingSteamCoversAsync(scanned);
        }

        public async void ReloadDesktopAsync()
        {
            var scanned = await ScanAndDecodeAsync();
            ApplyScannedItems(scanned);
        }

        private async Task FetchMissingSteamCoversAsync(List<TileEntry> list)
        {
            bool anyDownloaded = false;
            var targets = new List<TileEntry>();
            foreach (var e in list)
            {
                if (e.SteamId != null && e.ArtFilePath == null) targets.Add(e);
                if (e.GroupMembers != null)
                    foreach (var m in e.GroupMembers)
                        if (m.SteamId != null && m.ArtFilePath == null) targets.Add(m);
            }
            foreach (var t in targets)
            {
                string downloaded = await DesktopScanner.DownloadSteamPortraitAsync(t.SteamId);
                if (downloaded != null) anyDownloaded = true;
            }
            if (anyDownloaded) DispatcherQueue.TryEnqueue(ReloadDesktopAsync);
        }

        // ================================================================
        //  GPU 磁贴渲染与精确壁纸亚克力对齐
        // ================================================================

        private void RebuildCardVisuals()
        {
            hoveredSlot = null;
            TileCanvas.Children.Clear();
            cards.Clear();

            cardW = cfg.cardWidth;
            cardH = cfg.cardHeight;
            gap = cfg.gap;
            pad = cfg.padding;
            rad = cfg.cornerRadius;

            // 拖拽目的地空位高亮选择框（放于底层，拖拽时跟随目标格）
            dropSlotIndicator = new Border
            {
                Width = cardW,
                Height = cardH,
                CornerRadius = new CornerRadius(rad),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(215, accentColor.R, accentColor.G, accentColor.B)),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(30, accentColor.R, accentColor.G, accentColor.B)),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            TileCanvas.Children.Add(dropSlotIndicator);
            lastIndicatorCol = -1;
            lastIndicatorRow = -1;

            double sc = Native.GetWindowScale(hwnd);
            double viewW = RootGrid.ActualWidth > 200 ? RootGrid.ActualWidth : (Native.PrimaryWorkingArea().Width / sc);
            cols = Math.Max(1, (int)Math.Floor((viewW - pad * 2 + gap) / (cardW + gap)));

            var savedPos = ParseSavedPositions();
            var occupied = new HashSet<long>();
            var assigned = new (int col, int row)[items.Count];

            // 先锁定所有已保存的卡片坐标，再为新卡片找空位，避免排在列表前面的新卡抢占 (0,0) 顶乱已有布局
            for (int i = 0; i < items.Count; i++)
            {
                assigned[i] = (-1, -1);
                if (!cfg.autoArrange && savedPos.TryGetValue(items[i].PosKey, out var xy) && xy[0] >= 0 && xy[1] >= 0 && xy[0] < cols)
                {
                    if (occupied.Add(CellKey(xy[0], xy[1])))
                        assigned[i] = (xy[0], xy[1]);
                }
            }

            bool positionsAdded = false;
            for (int i = 0; i < items.Count; i++)
            {
                TileEntry e = items[i];
                var (col, row) = assigned[i];
                if (col < 0)
                {
                    for (int r = 0; r < 200 && col < 0; r++)
                        for (int c = 0; c < cols; c++)
                            if (occupied.Add(CellKey(c, r))) { col = c; row = r; break; }

                    // 首次落位的新卡片顺手记入 positions，避免后续再增卡片时被挤走
                    if (!cfg.autoArrange && col >= 0 && !savedPos.ContainsKey(e.PosKey))
                    {
                        cfg.positions ??= new List<string>();
                        cfg.positions.Add($"{e.PosKey}|{col}|{row}");
                        savedPos[e.PosKey] = new[] { col, row };
                        positionsAdded = true;
                    }
                }
                e.CellCol = col;
                e.CellRow = row;

                CardSlot slot = CreateCardSlot(e, i, col, row);
                cards.Add(slot);
                TileCanvas.Children.Add(slot.Container);
            }

            if (positionsAdded) cfg.Save();
            LayoutCards(animate: false);
        }

        private CardSlot CreateCardSlot(TileEntry entry, int idx, int col, int row)
        {
            bool hasCover = entry.ArtSource != null;
            bool isNonEmptyGroup = entry.IsGroup && entry.GroupMembers != null && entry.GroupMembers.Count > 0;

            var container = new Grid
            {
                Width = cardW,
                Height = cardH,
                CornerRadius = new CornerRadius(rad),
                // 关键修复：必须设置 Transparent 而非 null，整张无封面/分组卡片每一像素才能响应右键与拖拽命中测试！
                Background = new SolidColorBrush(Colors.Transparent),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(56, 255, 255, 255)),
                BorderThickness = new Thickness(1)
            };

            Image coverImg = null;
            Canvas blurHost = null;
            Image blurBgImg = null;
            TranslateTransform blurBgShift = null;

            if (hasCover)
            {
                coverImg = new Image
                {
                    Source = entry.ArtSource,
                    Stretch = Stretch.UniformToFill,
                    Opacity = Math.Clamp(cfg.coverOpacity, 0.15, 1.0),
                    OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) }
                };
                container.Children.Add(coverImg);
            }
            else
            {
                blurBgShift = new TranslateTransform();
                blurBgImg = new Image
                {
                    Source = wallpaperBlurSource,
                    Width = wallDipW,
                    Height = wallDipH,
                    Stretch = Stretch.Fill,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    RenderTransform = blurBgShift,
                    IsHitTestVisible = false
                };
                // 关键修复：WinUI 3 禁止在同一元素上同时用 OpacityTransition 和 RenderTransform，
                // 将 OpacityTransition 挂在外层无 RenderTransform 的 bgCanvas 上彻底根治 UnauthorizedAccessException！
                blurHost = new Canvas
                {
                    Width = cardW,
                    Height = cardH,
                    Opacity = Math.Clamp(cfg.cardOpacity, 0.1, 1.0),
                    OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) },
                    IsHitTestVisible = false
                };
                blurHost.Children.Add(blurBgImg);
                container.Children.Add(blurHost);

                // 与 v4 100% 一致的玻璃明度 + 浓度公式：acrylicBrightness 决定着色底色明度，acrylicTintOpacity=0 时不压暗
                byte tintV = (byte)Math.Clamp((int)Math.Round(cfg.acrylicBrightness * 255.0), 0, 255);
                byte tintA = (byte)Math.Clamp((int)Math.Round(cfg.acrylicTintOpacity * 255.0 * cfg.cardOpacity), 0, 235);
                if (tintA > 0)
                {
                    container.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(tintA, tintV, tintV, tintV)),
                        IsHitTestVisible = false
                    });
                }

                // 淡淡主题色微光
                container.Children.Add(new Border
                {
                    IsHitTestVisible = false,
                    Background = new RadialGradientBrush
                    {
                        GradientStops =
                        {
                            new GradientStop { Color = Windows.UI.Color.FromArgb(26, entry.Tint.R, entry.Tint.G, entry.Tint.B), Offset = 0 },
                            new GradientStop { Color = Windows.UI.Color.FromArgb(0, entry.Tint.R, entry.Tint.G, entry.Tint.B), Offset = 1 }
                        }
                    }
                });

                if (isNonEmptyGroup)
                {
                    container.Children.Add(TileCardFactory.BuildGroupMiniGrid(entry, draggingOutMember));
                }
                else if (entry.IconSource != null)
                {
                    container.Children.Add(new Image
                    {
                        Source = entry.IconSource,
                        Width = cardW * 0.44,
                        Height = cardW * 0.44,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
            }

            // 悬停标签（统一风格：默认隐藏，悬停渐入）
            var labelPlate = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Padding = new Thickness(6, 4, 6, 7),
                Opacity = cfg.showLabels ? 1.0 : 0.0,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = entry.Name ?? "",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 2
                }
            };
            container.Children.Add(labelPlate);

            var mergeHalo = new Border
            {
                CornerRadius = new CornerRadius(rad),
                BorderThickness = new Thickness(2.4),
                BorderBrush = new SolidColorBrush(accentColor),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(46, accentColor.R, accentColor.G, accentColor.B)),
                Opacity = 0,
                OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(130) },
                IsHitTestVisible = false
            };
            container.Children.Add(mergeHalo);

            // 100% 真·实时 GPU DesktopAcrylic 右键菜单（与 Win11 26H2 原生菜单同源，永不退化成实心灰！）
            container.RightTapped += (s, e) =>
            {
                e.Handled = true;
                AcrylicMenuWindow.ShowAtCursor(BuildTileMenuItems(entry));
            };

            var slot = new CardSlot
            {
                Entry = entry,
                Container = container,
                MergeHalo = mergeHalo,
                LabelPlate = labelPlate,
                CoverImg = coverImg,
                BlurHost = blurHost,
                BlurBgImg = blurBgImg,
                BlurBgShift = blurBgShift,
                Col = col,
                Row = row
            };

            container.PointerEntered += (s, e) =>
            {
                if (dragging) return;
                SetCardHoverVisual(slot, hovered: true);
            };
            container.PointerExited += (s, e) =>
            {
                if (dragging) return;
                SetCardHoverVisual(slot, hovered: false);
            };

            container.PointerPressed += (s, e) => OnCardPointerPressed(slot, e);
            container.PointerMoved += (s, e) => OnCardPointerMoved(slot, e);
            container.PointerReleased += (s, e) => OnCardPointerReleased(slot, e);
            container.PointerCaptureLost += (s, e) =>
            {
                if (!pressDown) return;
                if (dragging && dragIdx >= 0 && dragIdx < cards.Count && ReferenceEquals(cards[dragIdx], slot))
                {
                    pressDown = false;
                    EndDrag(slot, commit: false);
                }
                else if (pressIdx >= 0 && pressIdx < cards.Count && ReferenceEquals(cards[pressIdx], slot))
                {
                    pressDown = false;
                    pressIdx = -1;
                    if (cfg.fluentMotion) TileCardFactory.AnimateSpringScale(slot.Container, 1.0f, 0f);
                }
            };

            return slot;
        }

        private List<AcrylicMenuItem> BuildTileMenuItems(TileEntry entry)
        {
            var list = new List<AcrylicMenuItem>();
            if (entry.IsGroup)
            {
                list.Add(AcrylicMenuItem.Action("展开分组", "\uE8B7", () => OpenGroupPopup(entry)));
                list.Add(AcrylicMenuItem.Action("在资源管理器中打开", "\uE8DA", () => Native.OpenFileOrFolder(entry.Path)));
                list.Add(AcrylicMenuItem.Action("属性", "\uE946", () => Native.ShowProperties(hwnd, entry.Path)));
                list.Add(AcrylicMenuItem.Separator());
                list.Add(AcrylicMenuItem.Action("重命名分组…", "\uE8AC", async () => await RenameEntryAsync(entry)));
                list.Add(AcrylicMenuItem.Action("解散分组（将文件移回桌面）", "\uE89F", () => DissolveFolder(entry.Path)));
                list.Add(AcrylicMenuItem.Separator());
                list.Add(AcrylicMenuItem.Action("设置自定义封面…", "\uE91B", async () => await PickCustomCoverAsync(entry)));
                if (DesktopScanner.FindCustomCover(entry) != null)
                    list.Add(AcrylicMenuItem.Action("清除自定义封面", "\uE74D", () => { DesktopScanner.DeleteCustomCovers(entry); ReloadDesktopAsync(); }));
            }
            else
            {
                list.Add(AcrylicMenuItem.Action("打开", "\uE8A7", () => Native.OpenFileOrFolder(entry.Path)));
                list.Add(AcrylicMenuItem.Action("打开文件所在位置", "\uE8DA", () => Native.ShowInExplorer(entry.Path)));
                list.Add(AcrylicMenuItem.Action("属性", "\uE946", () => Native.ShowProperties(hwnd, entry.Path)));
                list.Add(AcrylicMenuItem.Separator());
                list.Add(AcrylicMenuItem.Action("设置自定义封面…", "\uE91B", async () => await PickCustomCoverAsync(entry)));
                list.Add(AcrylicMenuItem.Action("用 Steam AppID 设置封面…", "\uE91B", async () => await SetCoverBySteamIdAsync(entry)));
                if (DesktopScanner.FindCustomCover(entry) != null)
                    list.Add(AcrylicMenuItem.Action("清除自定义封面", "\uE74D", () => { DesktopScanner.DeleteCustomCovers(entry); ReloadDesktopAsync(); }));
                list.Add(AcrylicMenuItem.Separator());
                list.Add(AcrylicMenuItem.Action("重命名…", "\uE8AC", async () => await RenameEntryAsync(entry)));
            }

            list.Add(AcrylicMenuItem.Action("从磁贴中隐藏", "\uE7B3", () =>
            {
                string fn = entry.PosKey;
                if (!cfg.hidden.Contains(fn)) { cfg.hidden.Add(fn); cfg.Save(); }
                ReloadDesktopAsync();
            }));
            list.Add(AcrylicMenuItem.Separator());
            list.Add(AcrylicMenuItem.Action("删除", "\uE74D", () => { if (Native.SendToRecycleBin(hwnd, entry.Path)) ReloadDesktopAsync(); }));
            list.Add(AcrylicMenuItem.Action("永久删除", "\uE74D", () => DeleteEntryPermanently(entry), danger: true));
            list.Add(AcrylicMenuItem.Separator());
            list.Add(AcrylicMenuItem.Action("设置…", "\uE713", OpenSettings));
            return list;
        }

        private void ShowTrashMenuAtCursor()
        {
            AcrylicMenuWindow.ShowAtCursor(new List<AcrylicMenuItem>
            {
                AcrylicMenuItem.Action("打开回收站", "\uE74D", () => Native.OpenFileOrFolder("shell:RecycleBinFolder")),
                AcrylicMenuItem.Action("清空回收站", "\uE74D", () => Native.EmptyRecycleBin(hwnd), danger: true)
            });
        }

        private void ShowControlMenuAtCursor()
        {
            var items = new List<AcrylicMenuItem>
            {
                AcrylicMenuItem.Action("设置…", "\uE713", OpenSettings),
                AcrylicMenuItem.Action("刷新磁贴", "\uE72C", ReloadDesktopAsync),
                AcrylicMenuItem.Toggle("自动排列卡片", cfg.autoArrange, v => { cfg.autoArrange = v; cfg.Save(); RebuildCardVisuals(); }),
                AcrylicMenuItem.Action("重置卡片位置", "\uE777", () =>
                {
                    cfg.positions.Clear();
                    cfg.Save();
                    RebuildCardVisuals();
                }),
                AcrylicMenuItem.Action("重新载入壁纸", "\uEB9F", () => wallpaperService.TriggerBuild(cfg)),
                AcrylicMenuItem.Separator(),
                AcrylicMenuItem.Toggle("隐藏原生桌面图标", SystemIntegration.DesktopIconsHidden, v => SystemIntegration.SetDesktopIcons(v)),
                AcrylicMenuItem.Toggle("开机自动启动", SystemIntegration.AutoStartEnabled, v => SystemIntegration.SetAutoStart(v)),
                AcrylicMenuItem.Separator(),
                AcrylicMenuItem.Action($"TileDesk v{AppVersion.Text} · {AppVersion.Codename}", "", null, enabled: false),
                AcrylicMenuItem.Action("退出 TileDesk", "\uE711", () => Close())
            };
            AcrylicMenuWindow.ShowAtCursor(items);
        }

        public void OpenSettings()
        {
            if (settingsWin != null)
            {
                try { settingsWin.Activate(); return; } catch { settingsWin = null; }
            }
            settingsWin = new SettingsWindow(cfg, (rebuildBlur, reloadItems) =>
            {
                accentColor = WallpaperBlurService.ResolveAccent(cfg.accentColor);
                cornerButtons?.SetAccent(accentColor);
                cornerButtons?.SetBottomLift(cfg.bottomLift);
                if (rebuildBlur) wallpaperService.TriggerBuild(cfg);
                SetupWatchers();
                taskbarService?.ApplyConfig();
                widgetsBar?.ApplyConfig();
                if (reloadItems) ReloadDesktopAsync();
                else RebuildCardVisuals();
            });
            settingsWin.Closed += (s, e) => settingsWin = null;
            settingsWin.Activate();
        }

        private void LayoutCards(bool animate)
        {
            if (animate) ExtendFullRegion(480);
            int maxRow = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                CardSlot s = cards[i];
                int c = s.Col, r = s.Row;
                if (dragging && !cfg.autoArrange && i == freeSwapIdx)
                {
                    c = dragFromCol; r = dragFromRow;
                }
                if (r > maxRow) maxRow = r;
                double tx = pad + c * (cardW + gap);
                double ty = pad + r * (cardH + gap);

                if (!animate)
                {
                    Canvas.SetLeft(s.Container, tx);
                    Canvas.SetTop(s.Container, ty);
                }
                else
                {
                    AnimateSlotPosition(s.Container, tx, ty);
                }
            }
            TileCanvas.Height = (maxRow + 1) * (cardH + gap) + pad * 2 + 90;
            SyncAllBlurOffsets();
            ApplyWindowRegion();
        }

        private void ApplyWallpaperTextureToCards()
        {
            if (wallpaperRawSource == null || wallpaperBlurSource == null) return;
            ApplyWallpaperTextureToImage(WallRawBgImg, wallpaperRawSource);
            foreach (CardSlot s in cards)
            {
                if (s.BlurBgImg != null)
                {
                    s.BlurBgImg.Width = wallDipW;
                    s.BlurBgImg.Height = wallDipH;
                    s.BlurBgImg.Source = wallpaperBlurSource;
                }
            }
            SyncAllBlurOffsets();
            if (groupOverlay != null && groupOverlay.IsActive)
                groupOverlay.SyncBlurTexture(wallpaperGroupAcrylicSource ?? wallpaperBlurSource, wallpaperFocusBlurSource, wallDipW, wallDipH, winLeftDip, winTopDip);
        }

        private void ApplyWallpaperTextureToImage(Image img, ImageSource src)
        {
            if (img == null || src == null) return;
            img.Width = wallDipW;
            img.Height = wallDipH;
            img.Source = src;
        }

        private void SyncAllBlurOffsets()
        {
            if (WallRawBgShift != null)
            {
                WallRawBgShift.X = -winLeftDip;
                WallRawBgShift.Y = -winTopDip;
            }
            double scrollOff = WallScroller.VerticalOffset;
            for (int i = 0; i < cards.Count; i++)
            {
                CardSlot s = cards[i];
                if (s.BlurBgShift == null) continue;
                int c = s.Col, r = s.Row;
                if (dragging && !cfg.autoArrange && i == freeSwapIdx)
                {
                    c = dragFromCol; r = dragFromRow;
                }
                s.BlurBgShift.X = -(winLeftDip + pad + c * (cardW + gap));
                s.BlurBgShift.Y = -(winTopDip + pad + r * (cardH + gap) - scrollOff);
            }
        }

        private CardSlot hoveredSlot;

        private void SetCardHoverVisual(CardSlot slot, bool hovered)
        {
            if (hovered)
            {
                if (hoveredSlot != null && !ReferenceEquals(hoveredSlot, slot))
                    SetCardHoverVisual(hoveredSlot, false);
                hoveredSlot = slot;
                slot.Container.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(225, accentColor.R, accentColor.G, accentColor.B));
                slot.Container.BorderThickness = new Thickness(1.5);
                // 原生 ScalarTransition 单一真相源：快速滑过任意多次也 100% 稳定变不透明，永不卡在半透明！
                if (slot.CoverImg != null) slot.CoverImg.Opacity = 1.0;
                else if (slot.BlurHost != null)
                {
                    double baseOp = Math.Clamp(cfg.cardOpacity, 0.1, 1.0);
                    slot.BlurHost.Opacity = Math.Min(1.0, baseOp + (1.0 - baseOp) * 0.55);
                }
                if (!cfg.showLabels && cfg.labelsOnHover) slot.LabelPlate.Opacity = 1.0;
                if (cfg.fluentMotion) TileCardFactory.AnimateSpringScale(slot.Container, 1.035f, -2f);
            }
            else
            {
                if (ReferenceEquals(hoveredSlot, slot)) hoveredSlot = null;
                slot.Container.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(56, 255, 255, 255));
                slot.Container.BorderThickness = new Thickness(1);
                if (slot.CoverImg != null) slot.CoverImg.Opacity = Math.Clamp(cfg.coverOpacity, 0.15, 1.0);
                else if (slot.BlurHost != null) slot.BlurHost.Opacity = Math.Clamp(cfg.cardOpacity, 0.1, 1.0);
                if (!cfg.showLabels) slot.LabelPlate.Opacity = 0.0;
                if (cfg.fluentMotion) TileCardFactory.AnimateSpringScale(slot.Container, 1.0f, 0f);
            }
        }

        private static void AnimateSlotPosition(UIElement el, double targetX, double targetY)
            => TileCardFactory.AnimateSlotPosition(el, targetX, targetY, damping: 0.74f, periodMs: 48);

        // ================================================================
        //  GPU DesktopAcrylic 拖拽 + 中心合并文件夹 + 换位锁定防回吸 + 拖入回收站
        // ================================================================

        private void OnCardPointerPressed(CardSlot slot, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(TileCanvas);
            if (!pt.Properties.IsLeftButtonPressed) return;
            pressDown = true;
            pressIdx = cards.IndexOf(slot);
            pressPt = pt.Position;
            dragging = false;
            if (cfg.fluentMotion) TileCardFactory.AnimateSpringScale(slot.Container, 0.96f, 1.5f);
            slot.Container.CapturePointer(e.Pointer);
        }

        private void OnCardPointerMoved(CardSlot slot, PointerRoutedEventArgs e)
        {
            if (!pressDown || pressIdx < 0 || pressIdx >= cards.Count) return;
            var pt = e.GetCurrentPoint(TileCanvas);
            if (!pt.Properties.IsLeftButtonPressed) { EndDrag(slot, commit: true); return; }

            var pos = pt.Position;
            if (!dragging)
            {
                if (Math.Abs(pos.X - pressPt.X) < 10 && Math.Abs(pos.Y - pressPt.Y) < 10) return;
                dragging = true;
                widgetsBar?.SetCardDragging(true);
                dragIdx = pressIdx;
                dragFromCol = slot.Col;
                dragFromRow = slot.Row;
                mergeCandidate = -1; mergeTarget = -1; lastMergeVisualTarget = -1;
                swapLockedCard = -1; freeSwapIdx = -1;
                pendCol = slot.Col; pendRow = slot.Row;
                dropDwellMs = Environment.TickCount64;
                lastDragCanvasPos = pos;

                slot.Container.Opacity = 0.0;
                ApplyWindowRegion();

                dragPreview ??= new DragPreviewWindow();
                double sc = Native.GetWindowScale(hwnd);
                dragPreview.BeginDrag(slot.Entry, cardW, cardH, sc, cfg, accentColor,
                    wallpaperRawSource, wallpaperBlurSource, wallDipW, wallDipH);
                dragDwellTimer?.Start();
            }

            lastDragCanvasPos = pos;
            if (Native.GetCursorPos(out POINT scrPt))
                dragPreview?.MoveToScreenCenter(scrPt.X, scrPt.Y);

            UpdateDragTargets(pos);
        }

        private void OnDragDwellTick(object sender, object e)
        {
            if (!dragging || dragIdx < 0 || dragIdx >= cards.Count) { dragDwellTimer?.Stop(); return; }
            if (!Native.KeyDown(Native.VK_LBUTTON))
            {
                pressDown = false;
                EndDrag(cards[dragIdx], commit: true);
                return;
            }
            if (Native.GetCursorPos(out POINT scrPt))
            {
                dragPreview?.MoveToScreenCenter(scrPt.X, scrPt.Y);
                POINT cl = scrPt;
                Native.ScreenToClient(hwnd, ref cl);
                double sc = Native.GetWindowScale(hwnd);
                lastDragCanvasPos = new Windows.Foundation.Point(cl.X / sc, cl.Y / sc + WallScroller.VerticalOffset);
            }
            UpdateDragTargets(lastDragCanvasPos);
        }

        private void OnCardPointerReleased(CardSlot slot, PointerRoutedEventArgs e)
        {
            if (!pressDown) { slot.Container.ReleasePointerCapture(e.Pointer); return; }
            bool wasDrag = dragging;
            pressDown = false;
            slot.Container.ReleasePointerCapture(e.Pointer);
            if (cfg.fluentMotion) TileCardFactory.AnimateSpringScale(slot.Container, 1.0f, 0f);

            if (!wasDrag)
            {
                if (slot.Entry.IsGroup) OpenGroupPopup(slot.Entry);
                else Native.OpenFileOrFolder(slot.Entry.Path);
                pressIdx = -1;
                return;
            }
            EndDrag(slot, commit: true);
        }

        private bool IsCursorOverTrash()
        {
            try
            {
                return cornerButtons != null && Native.GetCursorPos(out POINT scr) && cornerButtons.IsScreenPointOverTrash(scr);
            }
            catch { return false; }
        }

        private int FindMergeCandidate(Windows.Foundation.Point pos, int excludeDragIdx, int excludeSwapIdx, out bool inCore)
        {
            inCore = false;
            if (excludeDragIdx < 0 || excludeDragIdx >= cards.Count || cards[excludeDragIdx].Entry.IsGroup) return -1;
            for (int i = 0; i < cards.Count; i++)
            {
                if (i == excludeDragIdx || i == excludeSwapIdx) continue;
                CardSlot s = cards[i];
                double sx = pad + s.Col * (cardW + gap);
                double sy = pad + s.Row * (cardH + gap);
                double edge = s.Entry.IsGroup ? 0.12 : 0.17;
                if (pos.X >= sx + cardW * edge && pos.X <= sx + cardW * (1 - edge) &&
                    pos.Y >= sy + cardH * edge && pos.Y <= sy + cardH * (1 - edge))
                {
                    double core = s.Entry.IsGroup ? 0.18 : 0.25;
                    inCore = pos.X >= sx + cardW * core && pos.X <= sx + cardW * (1 - core) &&
                             pos.Y >= sy + cardH * core && pos.Y <= sy + cardH * (1 - core);
                    return i;
                }
            }
            return -1;
        }

        private bool IsCanvasPointNearSlot(Windows.Foundation.Point pos, CardSlot slot, double marginDip)
        {
            if (slot == null) return false;
            double sx = pad + slot.Col * (cardW + gap);
            double sy = pad + slot.Row * (cardH + gap);
            return pos.X >= sx - marginDip && pos.X <= sx + cardW + marginDip &&
                   pos.Y >= sy - marginDip && pos.Y <= sy + cardH + marginDip;
        }

        internal void OnGroupOverlayClosed() => ApplyWindowRegion();

        internal bool IsScreenPointOnGroupCard(string groupPath, int screenX, int screenY)
        {
            if (string.IsNullOrEmpty(groupPath)) return false;
            var slot = cards.Find(c => c.Entry.IsGroup && string.Equals(c.Entry.Path, groupPath, StringComparison.OrdinalIgnoreCase));
            if (slot == null) return false;
            POINT cl = new POINT { X = screenX, Y = screenY };
            Native.ScreenToClient(hwnd, ref cl);
            double sc = Native.GetWindowScale(hwnd);
            double cx = cl.X / sc;
            double cy = cl.Y / sc + WallScroller.VerticalOffset;
            double sx = pad + slot.Col * (cardW + gap);
            double sy = pad + slot.Row * (cardH + gap);
            return cx >= sx && cx <= sx + cardW && cy >= sy && cy <= sy + cardH;
        }

        internal void SetGroupCardReenterHighlight(string groupPath, bool active)
        {
            if (string.IsNullOrEmpty(groupPath)) return;
            var slot = cards.Find(c => c.Entry.IsGroup && string.Equals(c.Entry.Path, groupPath, StringComparison.OrdinalIgnoreCase));
            if (slot == null) return;
            slot.MergeHalo.Opacity = active ? 1.0 : 0.0;
            if (cfg.fluentMotion) TileCardFactory.AnimateSpringScale(slot.Container, active ? 1.06f : 1.0f, 0f);
        }

        /// <summary>组内成员拖出收起分组期间，临时在桌面 2×3 迷你分组卡中隐藏手里正拖着的成员图标。</summary>
        internal void SetGroupDraggingOutMember(string groupPath, TileEntry hiddenMember)
        {
            if (ReferenceEquals(draggingOutMember, hiddenMember)) return;
            draggingOutMember = hiddenMember;
            if (string.IsNullOrEmpty(groupPath)) return;
            var slot = cards.Find(c => c.Entry.IsGroup && string.Equals(c.Entry.Path, groupPath, StringComparison.OrdinalIgnoreCase));
            if (slot != null) ReplaceCardSlotVisual(slot, slot.Entry);
        }

        internal Action<bool> BindGroupSourceVisibility(string groupPath)
        {
            return visible =>
            {
                if (string.IsNullOrEmpty(groupPath)) return;
                var slot = cards.Find(c => c.Entry.IsGroup && string.Equals(c.Entry.Path, groupPath, StringComparison.OrdinalIgnoreCase));
                if (slot != null) slot.Container.Opacity = visible ? 1.0 : 0.0;
            };
        }

        private void OpenGroupOverlayForSlot(TileEntry group, CardSlot groupSlot, bool springLoaded)
        {
            if (group == null || groupOverlay == null) return;
            double sc = Native.GetWindowScale(hwnd);
            double viewW = RootGrid.ActualWidth > 200 ? RootGrid.ActualWidth : (Native.PrimaryWorkingArea().Width / sc);
            double viewH = RootGrid.ActualHeight > 200 ? RootGrid.ActualHeight : (Native.PrimaryWorkingArea().Height / sc);

            double srcLeft, srcTop, srcW = cardW, srcH = cardH;
            if (groupSlot != null)
            {
                srcLeft = pad + groupSlot.Col * (cardW + gap);
                srcTop = pad + groupSlot.Row * (cardH + gap) - WallScroller.VerticalOffset;
            }
            else
            {
                Native.GetCursorPos(out POINT pt);
                POINT cl = pt;
                Native.ScreenToClient(hwnd, ref cl);
                srcLeft = cl.X / sc - cardW * 0.5;
                srcTop = cl.Y / sc - cardH * 0.5;
            }

            string path = group.Path;
            ApplyWindowRegion();
            groupOverlay.Open(
                group, srcLeft, srcTop, srcW, srcH, viewW, viewH,
                wallpaperGroupAcrylicSource ?? wallpaperBlurSource, wallpaperFocusBlurSource, wallDipW, wallDipH, winLeftDip, winTopDip,
                accentColor, springLoaded, BindGroupSourceVisibility(path));
            ApplyWindowRegion();
        }

        private void OpenSpringLoadedGroupPopup(CardSlot targetSlot)
        {
            if (targetSlot?.Entry == null || !targetSlot.Entry.IsGroup) return;
            springGroupSlot = targetSlot;
            springLeaveDueMs = 0;

            // 清掉桌面分组卡片光环与桌面落点框，转由弹开的同窗 GPU 分组浮层承接落点预览
            targetSlot.MergeHalo.Opacity = 0;
            lastMergeVisualTarget = -1;
            dragPreview?.SetMergeHover(false);
            HideDropSlotIndicator();

            OpenGroupOverlayForSlot(targetSlot.Entry, targetSlot, springLoaded: true);

            // 立刻刷新虚拟卡片位置并同步组内插空高亮
            if (Native.GetCursorPos(out POINT scrPt))
            {
                dragPreview?.MoveToScreenCenter(scrPt.X, scrPt.Y);
                groupOverlay.UpdateExternalDropHover(scrPt.X, scrPt.Y, out _, out _);
            }
        }

        private void CloseSpringLoadedPopup()
        {
            springGroupSlot = null;
            springLeaveDueMs = 0;
            if (groupOverlay != null && groupOverlay.IsSpringLoadedMode)
                groupOverlay.Close();
        }

        private void UpdateDragTargets(Windows.Foundation.Point pos)
        {
            if (dragIdx < 0 || dragIdx >= cards.Count) return;
            long now = Environment.TickCount64;

            // 若当前已有悬停弹开的分组浮层：驱动组内实时让位；移出浮层+源分组安全区 280ms 自动缩回关闭
            if (groupOverlay != null && groupOverlay.IsSpringLoadedMode)
            {
                bool inSafe = false;
                if (Native.GetCursorPos(out POINT scr))
                {
                    groupOverlay.UpdateExternalDropHover(scr.X, scr.Y, out _, out _);
                    inSafe = groupOverlay.IsPointInSafeZone(scr.X, scr.Y, 40) || IsCanvasPointNearSlot(pos, springGroupSlot, 24);
                }

                HideDropSlotIndicator();
                dragPreview?.SetMergeHover(false);

                if (inSafe)
                {
                    springLeaveDueMs = 0;
                    return;
                }

                if (springLeaveDueMs == 0)
                {
                    springLeaveDueMs = now + 280;
                    return;
                }
                if (now < springLeaveDueMs) return;

                // 移开满 280ms：自动缩回关闭弹开的分组，恢复正常桌面拖拽
                CloseSpringLoadedPopup();
                mergeCandidate = -1;
                mergeTarget = -1;
                lastMergeVisualTarget = -1;
            }

            int col = Math.Max(0, Math.Min(cols - 1, (int)Math.Floor((pos.X - pad) / (cardW + gap))));
            int row = Math.Max(0, (int)Math.Floor((pos.Y - pad) / (cardH + gap)));

            bool overTrash = IsCursorOverTrash();
            cornerButtons?.SetTrashDragHot(overTrash);

            int mc = overTrash ? -1 : FindMergeCandidate(pos, dragIdx, freeSwapIdx, out _);

            if (swapLockedCard >= 0)
            {
                if (mc == swapLockedCard) mc = -1;
                else if (col != pendCol || row != pendRow) swapLockedCard = -1;
            }

            if (mc >= 0)
            {
                long needMergeMs = cards[mc].Entry.IsGroup ? 80 : 170;
                if (mc != mergeCandidate) { mergeCandidate = mc; mergeDwellMs = now; mergeTarget = -1; }
                else if (now - mergeDwellMs >= needMergeMs) mergeTarget = mc;
                dropDwellMs = now;

                // 悬停在已有分组卡片上满 360ms：自动弹开分组弹窗供选择特定插入位
                if (cards[mc].Entry.IsGroup && now - mergeDwellMs >= 360)
                {
                    OpenSpringLoadedGroupPopup(cards[mc]);
                    return;
                }
            }
            else
            {
                mergeCandidate = -1;
                mergeTarget = -1;
            }

            if (mergeTarget != lastMergeVisualTarget)
            {
                if (lastMergeVisualTarget >= 0 && lastMergeVisualTarget < cards.Count)
                {
                    cards[lastMergeVisualTarget].MergeHalo.Opacity = 0.0;
                    if (lastMergeVisualTarget != dragIdx && cfg.fluentMotion)
                        TileCardFactory.AnimateSpringScale(cards[lastMergeVisualTarget].Container, 1.0f, 0f);
                }
                if (mergeTarget >= 0 && mergeTarget < cards.Count)
                {
                    cards[mergeTarget].MergeHalo.Opacity = 1.0;
                    if (mergeTarget != dragIdx && cfg.fluentMotion)
                        TileCardFactory.AnimateSpringScale(cards[mergeTarget].Container, 1.06f, 0f);
                }
                lastMergeVisualTarget = mergeTarget;
                dragPreview?.SetMergeHover(mergeTarget >= 0);
            }

            bool showDropSlot = !overTrash && mergeTarget < 0 && !cfg.autoArrange && col >= 0 && row >= 0;
            if (dropSlotIndicator != null)
            {
                if (showDropSlot)
                {
                    bool firstShow = dropSlotIndicator.Visibility != Visibility.Visible;
                    dropSlotIndicator.Visibility = Visibility.Visible;
                    if (firstShow || col != lastIndicatorCol || row != lastIndicatorRow)
                    {
                        lastIndicatorCol = col;
                        lastIndicatorRow = row;
                        double ix = pad + col * (cardW + gap);
                        double iy = pad + row * (cardH + gap);
                        if (firstShow)
                        {
                            Canvas.SetLeft(dropSlotIndicator, ix);
                            Canvas.SetTop(dropSlotIndicator, iy);
                        }
                        else
                        {
                            AnimateSlotPosition(dropSlotIndicator, ix, iy);
                        }
                        ApplyWindowRegion();
                    }
                }
                else if (dropSlotIndicator.Visibility == Visibility.Visible)
                {
                    dropSlotIndicator.Visibility = Visibility.Collapsed;
                    lastIndicatorCol = -1;
                    lastIndicatorRow = -1;
                    ApplyWindowRegion();
                }
            }

            if (overTrash || mergeCandidate >= 0 || mergeTarget >= 0) return;

            if (col != pendCol || row != pendRow) { pendCol = col; pendRow = row; dropDwellMs = now; }
            int occ = FindCardAtCell(pendCol, pendRow, dragIdx);
            long needMs = occ >= 0 ? 240 : 70;
            if (now - dropDwellMs >= needMs)
            {
                if (occ != freeSwapIdx)
                {
                    freeSwapIdx = occ;
                    if (freeSwapIdx >= 0) swapLockedCard = freeSwapIdx;
                    LayoutCards(animate: true);
                }
            }
        }

        private void EndDrag(CardSlot draggedSlot, bool commit)
        {
            dragDwellTimer?.Stop();
            bool onTrash = IsCursorOverTrash();
            cornerButtons?.SetTrashDragHot(false);
            widgetsBar?.SetCardDragging(false);
            if (dropSlotIndicator != null) dropSlotIndicator.Visibility = Visibility.Collapsed;
            lastIndicatorCol = -1;
            lastIndicatorRow = -1;

            // 先记下松手瞬间手中拖拽卡在 TileCanvas 中的精确坐标，用于无缝接管飞入/弹簧落位
            double sc = Native.GetWindowScale(hwnd);
            double releaseX = pad + draggedSlot.Col * (cardW + gap);
            double releaseY = pad + draggedSlot.Row * (cardH + gap);
            Windows.Foundation.Point releaseCenter = lastDragCanvasPos;
            if (Native.GetCursorPos(out POINT scrPt))
            {
                POINT cl = scrPt;
                Native.ScreenToClient(hwnd, ref cl);
                double cx = cl.X / sc;
                double cy = cl.Y / sc + WallScroller.VerticalOffset;
                releaseCenter = new Windows.Foundation.Point(cx, cy);
                releaseX = cx - cardW * 0.5;
                releaseY = cy - cardH * 0.5;
            }

            int curDragIdx = dragIdx;
            int prevCandidate = mergeCandidate;
            int prevSwapLocked = swapLockedCard;
            int swapIdx = freeSwapIdx;
            int mTarget = mergeTarget;
            long now = Environment.TickCount64;

            // 先检查是否正在悬停弹开的分组浮层内松手选位插入
            GroupPopupOverlay activeSpring = (groupOverlay != null && groupOverlay.IsSpringLoadedMode) ? groupOverlay : null;
            CardSlot activeSpringSlot = springGroupSlot;
            bool dropInsideSpring = false;
            int springInsertIdx = -1;
            if (activeSpring != null)
            {
                if (commit && !onTrash && Native.GetCursorPos(out POINT endScr))
                    activeSpring.UpdateExternalDropHover(endScr.X, endScr.Y, out dropInsideSpring, out springInsertIdx);

                if (!dropInsideSpring || springInsertIdx < 0 || activeSpringSlot == null || draggedSlot.Entry.IsGroup)
                    CloseSpringLoadedPopup();
                else
                {
                    springGroupSlot = null;
                    springLeaveDueMs = 0;
                }
            }

            // 兜底即时判定：拖到分组上快甩松手或快速拖到单卡正中央松手时，不再因未等满 dwell 而合并失败
            if (!dropInsideSpring && commit && !onTrash && mTarget < 0 && !draggedSlot.Entry.IsGroup && curDragIdx >= 0)
            {
                int liveMc = FindMergeCandidate(releaseCenter, curDragIdx, swapIdx, out bool inCore);
                if (liveMc >= 0 && liveMc != prevSwapLocked)
                {
                    bool isGroupTarget = cards[liveMc].Entry.IsGroup;
                    if (isGroupTarget || (liveMc != swapIdx && (inCore || (liveMc == prevCandidate && now - mergeDwellMs >= 100))))
                        mTarget = liveMc;
                }
            }

            for (int i = 0; i < cards.Count; i++)
            {
                cards[i].MergeHalo.Opacity = 0;
                if (cfg.fluentMotion && i != mTarget) TileCardFactory.AnimateSpringScale(cards[i].Container, 1.0f, 0f);
            }

            int destCol = pendCol, destRow = pendRow;
            dragging = false; dragIdx = -1; pressIdx = -1;
            mergeCandidate = -1; mergeTarget = -1; lastMergeVisualTarget = -1; freeSwapIdx = -1; swapLockedCard = -1;

            if (!commit)
            {
                dragPreview?.EndDrag();
                draggedSlot.Container.Opacity = 1.0;
                ExtendFullRegion(460);
                LayoutCards(animate: true);
                return;
            }

            if (dropInsideSpring && activeSpring != null && activeSpringSlot != null && springInsertIdx >= 0)
            {
                CommitInsertIntoSpringPopup(draggedSlot, activeSpringSlot, activeSpring, springInsertIdx, releaseX, releaseY);
                return;
            }

            if (onTrash)
            {
                dragPreview?.EndDrag();
                draggedSlot.Container.Opacity = 1.0;
                if (Native.SendToRecycleBin(hwnd, draggedSlot.Entry.Path)) ReloadDesktopAsync();
                else { ExtendFullRegion(460); LayoutCards(animate: true); }
                return;
            }

            if (mTarget >= 0 && mTarget < cards.Count && !draggedSlot.Entry.IsGroup)
            {
                _ = CommitMergeWithAnimationAsync(draggedSlot, cards[mTarget], releaseX, releaseY);
                return;
            }

            if (!cfg.autoArrange && destCol >= 0 && destRow >= 0)
            {
                if (swapIdx >= 0 && swapIdx < cards.Count)
                {
                    cards[swapIdx].Col = dragFromCol;
                    cards[swapIdx].Row = dragFromRow;
                    cards[swapIdx].Entry.CellCol = dragFromCol;
                    cards[swapIdx].Entry.CellRow = dragFromRow;
                }
                draggedSlot.Col = destCol;
                draggedSlot.Row = destRow;
                draggedSlot.Entry.CellCol = destCol;
                draggedSlot.Entry.CellRow = destRow;
                SaveAllPositions();
            }

            // 无缝物理接管：保持全屏区域敞开 480ms，让卡片和换位卡的完整弹簧回弹轨迹 100% 零裁切！
            ExtendFullRegion(480);
            Canvas.SetLeft(draggedSlot.Container, releaseX);
            Canvas.SetTop(draggedSlot.Container, releaseY);
            draggedSlot.Container.Opacity = 1.0;
            LayoutCards(animate: true);
            dragPreview?.EndDrag();
        }

        private void CommitInsertIntoSpringPopup(CardSlot draggedSlot, CardSlot groupSlot, GroupPopupOverlay popup, int insertIdx, double releaseX, double releaseY)
        {
            TileEntry dragged = draggedSlot.Entry;
            TileEntry target = groupSlot.Entry;
            suppressWatchUntilMs = Environment.TickCount64 + 1400;

            if (!Directory.Exists(target.Path) || !MoveEntrySafe(dragged.Path, target.Path, out string movedPath))
            {
                suppressWatchUntilMs = 0;
                popup.Close();
                ExtendFullRegion(480);
                Canvas.SetLeft(draggedSlot.Container, releaseX);
                Canvas.SetTop(draggedSlot.Container, releaseY);
                draggedSlot.Container.Opacity = 1.0;
                LayoutCards(animate: true);
                dragPreview?.EndDrag();
                return;
            }

            string oldKey = dragged.PosKey;
            dragged.Path = movedPath;
            target.GroupMembers ??= new List<TileEntry>();
            int clampedIdx = Math.Clamp(insertIdx, 0, target.GroupMembers.Count);
            target.GroupMembers.Insert(clampedIdx, dragged);

            cfg.positions?.RemoveAll(p => p.StartsWith(oldKey + "|", StringComparison.OrdinalIgnoreCase));
            SaveGroupMemberOrder(target);
            cfg.Save();

            // 原地刷新桌面分组缩略图并移除已入组的桌面卡片（零全墙重绘）
            dragPreview?.EndDrag();
            RemoveCardSlot(draggedSlot);
            ReplaceCardSlotVisual(groupSlot, target);
            ApplyWindowRegion();

            // 浮层切换为正常可交互态，新插入的卡片在指定格清脆弹性落定
            popup.CommitExternalDrop(target, clampedIdx, BindGroupSourceVisibility(target.Path));
        }

        private void SaveGroupMemberOrder(TileEntry group)
        {
            if (group?.GroupMembers == null) return;
            string fk = group.PosKey;
            var gCfg = cfg.groups.Find(g => string.Equals(g.id, fk, StringComparison.OrdinalIgnoreCase));
            if (gCfg == null) { gCfg = new TileGroupConfig { id = fk, name = group.Name }; cfg.groups.Add(gCfg); }
            gCfg.items = new List<string>(group.GroupMembers.Count);
            foreach (var m in group.GroupMembers) gCfg.items.Add(m.PosKey);
        }

        private async Task CommitMergeWithAnimationAsync(CardSlot draggedSlot, CardSlot targetSlot, double releaseX, double releaseY)
        {
            // 先执行真实文件移动；失败则退回原位，成功则直接从松手位置飞入目标卡片，杜绝弹回原位
            suppressWatchUntilMs = Environment.TickCount64 + 1400;
            bool ok = MergeIntoFolder(draggedSlot.Entry, targetSlot.Entry, out TileEntry updatedGroupEntry);
            if (!ok || updatedGroupEntry == null)
            {
                suppressWatchUntilMs = 0;
                ExtendFullRegion(480);
                Canvas.SetLeft(draggedSlot.Container, releaseX);
                Canvas.SetTop(draggedSlot.Container, releaseY);
                draggedSlot.Container.Opacity = 1.0;
                if (cfg.fluentMotion) TileCardFactory.AnimateSpringScale(targetSlot.Container, 1.0f, 0f);
                LayoutCards(animate: true);
                dragPreview?.EndDrag();
                return;
            }

            double targetX = pad + targetSlot.Col * (cardW + gap);
            double targetY = pad + targetSlot.Row * (cardH + gap);

            // 1) 从松手坐标直接以 0.92x 无缝接管手中悬浮卡，纯 GPU 185ms 飞入目标中心缩小淡出（零全盘扫描阻塞 UI 线程！）
            ExtendFullRegion(520);
            Canvas.SetLeft(draggedSlot.Container, releaseX);
            Canvas.SetTop(draggedSlot.Container, releaseY);
            Canvas.SetZIndex(draggedSlot.Container, 99);
            draggedSlot.Container.IsHitTestVisible = false;
            draggedSlot.Container.Opacity = 1.0;
            dragPreview?.EndDrag();

            TileCardFactory.AnimateAbsorbIntoTarget(draggedSlot.Container, (float)(targetX - releaseX), (float)(targetY - releaseY), 185, 0.92f);

            // 2) 等卡片刚好飞入目标中心那一刻（150ms），原地只刷新目标分组这一张卡的缩略图并弹跳接住
            await Task.Delay(150);
            CardSlot newTargetSlot = ReplaceCardSlotVisual(targetSlot, updatedGroupEntry);
            if (newTargetSlot != null && cfg.fluentMotion)
            {
                ExtendFullRegion(420);
                TileCardFactory.AnimatePopBounce(newTargetSlot.Container, 0.91f, (float)cardW, (float)cardH);
            }

            // 3) 等吸入尾帧走完再移出已完全淡出的被拖卡片，桌面其余卡片 0 重绘 0 闪烁
            await Task.Delay(45);
            RemoveCardSlot(draggedSlot);
            ApplyWindowRegion();
        }

        private CardSlot ReplaceCardSlotVisual(CardSlot oldSlot, TileEntry updatedEntry)
        {
            int idx = cards.IndexOf(oldSlot);
            if (idx < 0) return null;
            int col = oldSlot.Col, row = oldSlot.Row;
            updatedEntry.CellCol = col;
            updatedEntry.CellRow = row;

            TileCanvas.Children.Remove(oldSlot.Container);
            if (ReferenceEquals(hoveredSlot, oldSlot)) hoveredSlot = null;

            int itemIdx = items.IndexOf(oldSlot.Entry);
            if (itemIdx >= 0) items[itemIdx] = updatedEntry;

            CardSlot next = CreateCardSlot(updatedEntry, idx, col, row);
            cards[idx] = next;
            TileCanvas.Children.Add(next.Container);
            Canvas.SetLeft(next.Container, pad + col * (cardW + gap));
            Canvas.SetTop(next.Container, pad + row * (cardH + gap));
            SyncAllBlurOffsets();
            return next;
        }

        private void RemoveCardSlot(CardSlot slot)
        {
            if (slot == null) return;
            if (ReferenceEquals(hoveredSlot, slot)) hoveredSlot = null;
            TileCanvas.Children.Remove(slot.Container);
            cards.Remove(slot);
            items.Remove(slot.Entry);
        }

        private void ShowDropSlotIndicatorAt(int col, int row)
        {
            if (dropSlotIndicator == null) return;
            bool firstShow = dropSlotIndicator.Visibility != Visibility.Visible;
            dropSlotIndicator.Visibility = Visibility.Visible;
            if (firstShow || col != lastIndicatorCol || row != lastIndicatorRow)
            {
                lastIndicatorCol = col;
                lastIndicatorRow = row;
                double ix = pad + col * (cardW + gap);
                double iy = pad + row * (cardH + gap);
                if (firstShow)
                {
                    Canvas.SetLeft(dropSlotIndicator, ix);
                    Canvas.SetTop(dropSlotIndicator, iy);
                }
                else
                {
                    AnimateSlotPosition(dropSlotIndicator, ix, iy);
                }
            }
        }

        private void HideDropSlotIndicator()
        {
            if (dropSlotIndicator != null && dropSlotIndicator.Visibility == Visibility.Visible)
                dropSlotIndicator.Visibility = Visibility.Collapsed;
            lastIndicatorCol = -1;
            lastIndicatorRow = -1;
        }

        private (int col, int row) FindNearestFreeCell(int prefCol, int prefRow)
        {
            if (FindCardAtCell(prefCol, prefRow, -1) < 0) return (prefCol, prefRow);
            int bestC = -1, bestR = -1;
            double bestDist = double.MaxValue;
            int maxR = Math.Max(prefRow + 6, 20);
            for (int r = 0; r < maxR; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (FindCardAtCell(c, r, -1) >= 0) continue;
                    double d = (c - prefCol) * (c - prefCol) + (r - prefRow) * (r - prefRow);
                    if (d < bestDist) { bestDist = d; bestC = c; bestR = r; }
                }
            }
            return bestC >= 0 ? (bestC, bestR) : (prefCol, prefRow);
        }

        /// <summary>分组弹窗拖出成员时调用：唤起桌面同款虚拟卡片，并实时敞开画布用于显示落点指示框。</summary>
        internal void BeginExternalMemberDrag(TileEntry member, int screenX, int screenY)
        {
            if (member == null) return;
            externalDragging = true;
            extDropCol = -1;
            extDropRow = -1;
            widgetsBar?.SetCardDragging(true);
            ApplyWindowRegion();

            dragPreview ??= new DragPreviewWindow();
            double sc = Native.GetWindowScale(hwnd);
            dragPreview.BeginDrag(member, cardW, cardH, sc, cfg, accentColor,
                wallpaperRawSource, wallpaperBlurSource, wallDipW, wallDipH);
            dragPreview.MoveToScreenCenter(screenX, screenY);
        }

        /// <summary>分组弹窗拖出成员移动中：同步虚拟卡片位置，并在桌面网格高亮松手后的精确落点格。</summary>
        internal void UpdateExternalMemberDrag(int screenX, int screenY, bool showDesktopDropTarget)
        {
            if (!externalDragging) return;
            dragPreview?.MoveToScreenCenter(screenX, screenY);

            if (!showDesktopDropTarget)
            {
                extDropCol = -1;
                extDropRow = -1;
                HideDropSlotIndicator();
                return;
            }

            POINT cl = new POINT { X = screenX, Y = screenY };
            Native.ScreenToClient(hwnd, ref cl);
            double sc = Native.GetWindowScale(hwnd);
            int rawC = Math.Max(0, Math.Min(cols - 1, (int)Math.Floor((cl.X / sc - pad) / (cardW + gap))));
            int rawR = Math.Max(0, (int)Math.Floor((cl.Y / sc + WallScroller.VerticalOffset - pad) / (cardH + gap)));
            var (dc, dr) = cfg.autoArrange ? (rawC, rawR) : FindNearestFreeCell(rawC, rawR);
            extDropCol = dc;
            extDropRow = dr;
            if (!cfg.autoArrange) ShowDropSlotIndicatorAt(dc, dr);
        }

        /// <summary>结束分组弹窗拖出：若松手在桌面，立即从松手处弹簧落位到高亮格，并原地刷新原分组缩略图（零全墙卡顿重绘）。</summary>
        internal bool EndExternalMemberDrag(string folderDir, TileEntry member, bool commitToDesktop, int screenX, int screenY)
        {
            bool wasExt = externalDragging;
            int targetCol = extDropCol, targetRow = extDropRow;
            externalDragging = false;
            draggingOutMember = null;
            extDropCol = -1;
            extDropRow = -1;
            widgetsBar?.SetCardDragging(false);
            HideDropSlotIndicator();

            if (!wasExt || !commitToDesktop || member == null)
            {
                dragPreview?.EndDrag();
                if (!string.IsNullOrEmpty(folderDir))
                {
                    var gSlot = cards.Find(c => c.Entry.IsGroup && string.Equals(c.Entry.Path, folderDir, StringComparison.OrdinalIgnoreCase));
                    if (gSlot != null) ReplaceCardSlotVisual(gSlot, gSlot.Entry);
                }
                ApplyWindowRegion();
                return false;
            }

            double sc = Native.GetWindowScale(hwnd);
            POINT cl = new POINT { X = screenX, Y = screenY };
            Native.ScreenToClient(hwnd, ref cl);
            double releaseX = cl.X / sc - cardW * 0.5;
            double releaseY = cl.Y / sc + WallScroller.VerticalOffset - cardH * 0.5;

            if (targetCol < 0 || targetRow < 0)
            {
                int rawC = Math.Max(0, Math.Min(cols - 1, (int)Math.Floor((cl.X / sc - pad) / (cardW + gap))));
                int rawR = Math.Max(0, (int)Math.Floor((cl.Y / sc + WallScroller.VerticalOffset - pad) / (cardH + gap)));
                (targetCol, targetRow) = FindNearestFreeCell(rawC, rawR);
            }

            suppressWatchUntilMs = Environment.TickCount64 + 1400;
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!MoveEntrySafe(member.Path, desk, out string movedPath))
            {
                suppressWatchUntilMs = 0;
                dragPreview?.EndDrag();
                ApplyWindowRegion();
                return false;
            }

            member.Path = movedPath;
            TryRemoveIfEmpty(folderDir);

            // 更新原分组卡片（空了则原地移除，未空则原地刷新 2x3 缩略图）
            var groupSlot = cards.Find(c => c.Entry.IsGroup && string.Equals(c.Entry.Path, folderDir, StringComparison.OrdinalIgnoreCase));
            if (groupSlot != null)
            {
                groupSlot.Entry.GroupMembers?.Remove(member);
                if (!Directory.Exists(folderDir) || groupSlot.Entry.GroupMembers == null || groupSlot.Entry.GroupMembers.Count == 0)
                {
                    cfg.positions?.RemoveAll(p => p.StartsWith(groupSlot.Entry.PosKey + "|", StringComparison.OrdinalIgnoreCase));
                    RemoveCardSlot(groupSlot);
                }
                else
                {
                    ReplaceCardSlotVisual(groupSlot, groupSlot.Entry);
                }
            }

            // 记入拖出卡片的新桌面坐标
            if (!cfg.autoArrange)
            {
                string key = member.PosKey;
                cfg.positions ??= new List<string>();
                cfg.positions.RemoveAll(p => p.StartsWith(key + "|", StringComparison.OrdinalIgnoreCase));
                cfg.positions.Add($"{key}|{targetCol}|{targetRow}");
                cfg.Save();

                // 原地插入新卡片，并从松手位置无缝接管虚拟卡做 120Hz GPU 弹簧落位！
                member.CellCol = targetCol;
                member.CellRow = targetRow;
                items.Add(member);
                CardSlot newSlot = CreateCardSlot(member, cards.Count, targetCol, targetRow);
                cards.Add(newSlot);
                TileCanvas.Children.Add(newSlot.Container);
                ExtendFullRegion(480);
                Canvas.SetLeft(newSlot.Container, releaseX);
                Canvas.SetTop(newSlot.Container, releaseY);
                dragPreview?.EndDrag();
                LayoutCards(animate: true);
            }
            else
            {
                dragPreview?.EndDrag();
                ReloadDesktopAsync();
            }

            return true;
        }

        private int FindCardAtCell(int c, int r, int exclude)
        {
            for (int i = 0; i < cards.Count; i++)
                if (i != exclude && cards[i].Col == c && cards[i].Row == r) return i;
            return -1;
        }

        // ================================================================
        //  真实桌面文件夹与封面操作
        // ================================================================

        private void OpenGroupPopup(TileEntry group)
        {
            if (group == null) return;
            var groupSlot = cards.Find(c => ReferenceEquals(c.Entry, group) || string.Equals(c.Entry.Path, group.Path, StringComparison.OrdinalIgnoreCase));
            OpenGroupOverlayForSlot(group, groupSlot, springLoaded: false);
        }

        internal async Task PickCustomCoverAsync(TileEntry entry)
        {
            try
            {
                var picker = new FileOpenPicker();
                InitializeWithWindow.Initialize(picker, hwnd);
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".bmp");
                picker.FileTypeFilter.Add(".gif");
                var file = await picker.PickSingleFileAsync();
                if (file != null && DesktopScanner.SaveCustomCover(entry, file.Path))
                    ReloadDesktopAsync();
            }
            catch { }
        }

        internal async Task SetCoverBySteamIdAsync(TileEntry entry)
        {
            string input = await InputDialogWindow.AskAsync("Steam AppID 封面", "输入 Steam 商店数字 AppID（如 413150、730）：", entry.SteamId ?? "");
            if (string.IsNullOrWhiteSpace(input)) return;
            string id = input.Trim();
            string downloaded = await DesktopScanner.DownloadSteamPortraitAsync(id);
            if (downloaded != null && DesktopScanner.SaveCustomCover(entry, downloaded))
                ReloadDesktopAsync();
        }

        internal async Task RenameEntryAsync(TileEntry entry)
        {
            bool isDir = Directory.Exists(entry.Path);
            string ext = isDir ? "" : (Path.GetExtension(entry.Path) ?? "");
            string input = await InputDialogWindow.AskAsync(isDir ? "重命名文件夹" : "重命名磁贴",
                isDir ? "输入新的文件夹名称：" : $"输入新名称（保留扩展名 {ext}）：", entry.Name);
            if (string.IsNullOrWhiteSpace(input)) return;
            string clean = input.Trim();
            if (clean == entry.Name || clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;

            if (isDir)
            {
                RenameFolder(entry.Path, clean, out _);
                return;
            }

            string dst = Path.Combine(Path.GetDirectoryName(entry.Path), clean + ext);
            if (File.Exists(dst) || Directory.Exists(dst)) return;
            try { File.Move(entry.Path, dst); }
            catch { if (!Native.ShellMove(hwnd, entry.Path, dst)) return; }
            RenameConfigKey(entry.PosKey, Path.GetFileName(dst));
            cfg.Save();
            ReloadDesktopAsync();
        }

        private void DeleteEntryPermanently(TileEntry entry)
        {
            try
            {
                if (Directory.Exists(entry.Path)) Directory.Delete(entry.Path, true);
                else if (File.Exists(entry.Path)) File.Delete(entry.Path);
                ReloadDesktopAsync();
            }
            catch { }
        }

        private bool MergeIntoFolder(TileEntry dragged, TileEntry target, out TileEntry updatedGroupEntry)
        {
            updatedGroupEntry = null;
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (target.IsGroup && Directory.Exists(target.Path))
            {
                if (!MoveEntrySafe(dragged.Path, target.Path, out string movedDragged)) return false;
                string oldDraggedKey = dragged.PosKey;
                dragged.Path = movedDragged;
                target.GroupMembers ??= new List<TileEntry>();
                target.GroupMembers.Add(dragged);
                cfg.positions?.RemoveAll(p => p.StartsWith(oldDraggedKey + "|", StringComparison.OrdinalIgnoreCase));
                cfg.Save();
                updatedGroupEntry = target;
                return true;
            }

            string baseName = (dragged.SteamId != null && target.SteamId != null) ? "游戏合集" : "新建文件夹";
            string newDir = UniquePath(desk, baseName, "");
            try { Directory.CreateDirectory(newDir); } catch { return false; }
            string oldTargetKey = target.PosKey;
            string oldDraggedKey2 = dragged.PosKey;
            bool okTarget = MoveEntrySafe(target.Path, newDir, out string movedTarget);
            bool okDragged = MoveEntrySafe(dragged.Path, newDir, out string movedDragged2);
            if (!okTarget && !okDragged)
            {
                TryRemoveIfEmpty(newDir);
                return false;
            }
            if (okTarget) target.Path = movedTarget;
            if (okDragged) dragged.Path = movedDragged2;

            string folderKey = Path.GetFileName(newDir);
            cfg.positions ??= new List<string>();
            cfg.positions.RemoveAll(p =>
                p.StartsWith(folderKey + "|", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith(oldTargetKey + "|", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith(oldDraggedKey2 + "|", StringComparison.OrdinalIgnoreCase));
            cfg.positions.Add($"{folderKey}|{target.CellCol}|{target.CellRow}");
            cfg.Save();

            var members = new List<TileEntry>();
            if (okTarget) members.Add(target);
            if (okDragged) members.Add(dragged);
            updatedGroupEntry = new TileEntry
            {
                Path = newDir,
                Name = folderKey,
                Kind = "folder",
                Stamp = DateTime.Now,
                Tint = target.Tint,
                GroupMembers = members,
                CellCol = target.CellCol,
                CellRow = target.CellRow
            };
            return true;
        }

        public bool RenameFolder(string oldDir, string newName, out string newPath)
        {
            newPath = null;
            if (string.IsNullOrWhiteSpace(oldDir) || string.IsNullOrWhiteSpace(newName) || !Directory.Exists(oldDir)) return false;
            string clean = newName.Trim();
            if (clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            string parent = Path.GetDirectoryName(oldDir);
            string dst = Path.Combine(parent, clean);
            if (Directory.Exists(dst) || File.Exists(dst)) return false;
            try { Directory.Move(oldDir, dst); }
            catch { if (!Native.ShellMove(hwnd, oldDir, dst) || !Directory.Exists(dst)) return false; }
            RenameConfigKey(Path.GetFileName(oldDir), clean);
            cfg.Save();
            newPath = dst;
            ReloadDesktopAsync();
            return true;
        }

        internal bool MoveOutOfFolder(string folderDir, string memberPath, POINT? dropScreenPt)
        {
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!MoveEntrySafe(memberPath, desk, out string movedPath)) return false;

            if (dropScreenPt.HasValue && !cfg.autoArrange && !string.IsNullOrEmpty(movedPath))
            {
                POINT client = dropScreenPt.Value;
                Native.ScreenToClient(hwnd, ref client);
                double sc = Native.GetWindowScale(hwnd);
                int c = Math.Max(0, Math.Min(cols - 1, (int)Math.Floor((client.X / sc - pad) / (cardW + gap))));
                int r = Math.Max(0, (int)Math.Floor((client.Y / sc + WallScroller.VerticalOffset - pad) / (cardH + gap)));
                if (FindCardAtCell(c, r, -1) < 0)
                {
                    string key = Path.GetFileName(movedPath);
                    cfg.positions.RemoveAll(p => p.StartsWith(key + "|", StringComparison.OrdinalIgnoreCase));
                    cfg.positions.Add($"{key}|{c}|{r}");
                    cfg.Save();
                }
            }

            TryRemoveIfEmpty(folderDir);
            ReloadDesktopAsync();
            return true;
        }

        internal void ReorderFolderMember(TileEntry group, int fromIdx, int toIdx)
        {
            if (group?.GroupMembers == null || fromIdx == toIdx) return;
            var moving = group.GroupMembers[fromIdx];
            group.GroupMembers.RemoveAt(fromIdx);
            group.GroupMembers.Insert(toIdx, moving);

            SaveGroupMemberOrder(group);
            cfg.Save();

            var groupSlot = cards.Find(c => c.Entry.IsGroup && string.Equals(c.Entry.Path, group.Path, StringComparison.OrdinalIgnoreCase));
            if (groupSlot != null) ReplaceCardSlotVisual(groupSlot, group);
        }

        public void DissolveFolder(string folderDir)
        {
            if (string.IsNullOrEmpty(folderDir) || !Directory.Exists(folderDir)) return;
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            try
            {
                foreach (string entry in Directory.GetFileSystemEntries(folderDir))
                {
                    if (string.Equals(Path.GetFileName(entry), "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    MoveEntrySafe(entry, desk, out _);
                }
                TryRemoveIfEmpty(folderDir);
            }
            catch { }
            ReloadDesktopAsync();
        }

        private bool MoveEntrySafe(string src, string destDir, out string movedPath)
        {
            movedPath = null;
            bool isDir = Directory.Exists(src);
            if (!isDir && !File.Exists(src)) return false;
            string name = isDir ? Path.GetFileName(src) : Path.GetFileNameWithoutExtension(src);
            string ext = isDir ? "" : (Path.GetExtension(src) ?? "");
            string dst = UniquePath(destDir, name, ext);
            try
            {
                if (isDir) Directory.Move(src, dst);
                else File.Move(src, dst);
                movedPath = dst;
                return true;
            }
            catch
            {
                if (Native.ShellMove(hwnd, src, dst) && (File.Exists(dst) || Directory.Exists(dst)))
                {
                    movedPath = dst;
                    return true;
                }
                return false;
            }
        }

        private void RenameConfigKey(string oldKey, string newKey)
        {
            for (int i = 0; i < cfg.positions.Count; i++)
            {
                int bar = cfg.positions[i].IndexOf('|');
                if (bar > 0 && string.Equals(cfg.positions[i].Substring(0, bar), oldKey, StringComparison.OrdinalIgnoreCase))
                {
                    cfg.positions[i] = newKey + cfg.positions[i].Substring(bar);
                    break;
                }
            }
            for (int i = 0; i < cfg.groups.Count; i++)
            {
                if (string.Equals(cfg.groups[i].id, oldKey, StringComparison.OrdinalIgnoreCase))
                    cfg.groups[i].id = newKey;
            }
        }

        private static string UniquePath(string dir, string baseName, string ext)
        {
            string c = Path.Combine(dir, baseName + ext);
            if (!File.Exists(c) && !Directory.Exists(c)) return c;
            for (int n = 2; n < 500; n++)
            {
                string next = Path.Combine(dir, $"{baseName} ({n}){ext}");
                if (!File.Exists(next) && !Directory.Exists(next)) return next;
            }
            return Path.Combine(dir, $"{baseName}_{Guid.NewGuid():N}{ext}");
        }

        private static void TryRemoveIfEmpty(string dir)
        {
            try
            {
                foreach (string e in Directory.GetFileSystemEntries(dir))
                    if (!string.Equals(Path.GetFileName(e), "desktop.ini", StringComparison.OrdinalIgnoreCase)) return;
                string ini = Path.Combine(dir, "desktop.ini");
                if (File.Exists(ini)) { File.SetAttributes(ini, FileAttributes.Normal); File.Delete(ini); }
                Directory.Delete(dir, false);
            }
            catch { }
        }

        private Dictionary<string, int[]> ParseSavedPositions()
        {
            var map = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            if (cfg.positions == null) return map;
            foreach (string s in cfg.positions)
            {
                string[] p = s?.Split('|');
                if (p != null && p.Length == 3 && int.TryParse(p[1], out int c) && int.TryParse(p[2], out int r))
                    map[p[0]] = new[] { c, r };
            }
            return map;
        }

        private void SaveAllPositions()
        {
            var list = new List<string>(cards.Count);
            foreach (var s in cards) list.Add($"{s.Entry.PosKey}|{s.Col}|{s.Row}");
            cfg.positions = list;
            cfg.Save();
        }

        private static long CellKey(int c, int r) => ((long)c << 16) | (uint)r;

        private static Windows.UI.Color ParseHexColor(string hex)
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
    }
}
