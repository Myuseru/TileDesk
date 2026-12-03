using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TileDesk
{
    /// <summary>
    /// TileDesk 4.0 磁贴墙主窗口：
    /// 彻底告别 4648 行上帝类，职责聚焦于：窗口消息与层级管理、物理动画驱动、脏区协调与桌面项同步。
    /// 布局委托 TileLayoutEngine，绘制委托 TileCardRenderer，菜单/托盘委托 TileWallMenus。
    /// </summary>
    public sealed partial class TileWallForm : Form
    {
        private readonly Config cfg;
        private readonly bool windowed;
        private readonly TileLayoutEngine lay = new TileLayoutEngine();
        private readonly TileCardRenderer renderer = new TileCardRenderer();
        private readonly LayerSurface surface = new LayerSurface();
        private readonly PerfMonitor perf = new PerfMonitor();

        private readonly object dataLock = new object();
        private List<TileItem> allItems = new List<TileItem>();
        private List<TileItem> view = new List<TileItem>();
        private readonly List<TileItem> disposeQueue = new List<TileItem>();

        private float scale = 1f;
        private Color accent;
        private Color shadowCol;

        // ---- 滚动（物理惯性 + 橡皮筋微阻尼）----
        private float scroll, scrollTarget;
        private float scrollBarAlpha;
        private int lastScrollMs;

        // ---- 交互与悬停 ----
        private int hoverIndex = -1, selIndex = -1;
        private int hotButton, pressedButton; // 0 无 / 1 垃圾桶 / 2 齿轮
        private Spring1D ctrlHover = new Spring1D(0, 380, 0.78f);
        private Spring1D trashHover = new Spring1D(0, 380, 0.78f);
        private Spring1D ctrlPress = new Spring1D(0, 520, 0.80f);
        private Spring1D trashPress = new Spring1D(0, 520, 0.80f);
        private bool recycleNonEmpty;

        // ---- 拖拽状态机 ----
        private bool pressCandidate, dragging, edgeArmed;
        private int pressStamp, pressIndex = -1, dragIndex = -1;
        private Point pressAt, dragPos;
        private int[] dragPreview;
        private int dropIndex = -1, dropCol = -1, dropRow = -1;
        private int pendDropCol = -2, pendDropRow = -2, pendDropIndex = -2;
        private int dropDwellStart, dragFromCol = -1, dragFromRow = -1, freeSwapIndex = -1;
        private int mergeCandidate = -1, mergeTarget = -1, mergeDwellStart, dragHoverCard = -1, swapLockedCard = -1;
        private Rectangle lastDropOutline = Rectangle.Empty;
        private const int DropDwellEmptyMs = 70;
        private const int SwapDwellMs = 300;
        private const int MergeDwellNewGroupMs = 240;
        private const int MergeDwellAddGroupMs = 120;

        private int TapSlop => (int)Math.Round(14 * scale);
        private int EdgeZone => (int)Math.Round(6 * scale);
        private int SwipeDist => (int)Math.Round(40 * scale);

        // ---- 空闲淡出 ----
        private float fadeLevel = 1f;
        private int fadeTarget = 1;
        private const float FadeSec = 0.42f;
        private const float FadeDead = 0.04f;
        private bool wallHidden;

        // ---- 壁纸与预览 ----
        private Bitmap wallpaperBlur, pendingBlur, previewBackdrop, pendingPreview;
        private DibSurface wallpaperBlurSat;
        private int wpScreenW, wpScreenH, pendingBlurW, pendingBlurH;
        private string wallpaperSig = "", pendingBlurSig = "";
        private volatile bool acrylicDirty = true, blurReady, acrylicBuilding, previewReady, previewBuilding;
        private FileSystemWatcher wallpaperWatcher;
        private int lastWpWatchMs;
        private float wpCrossfade = 1f;          // 0..1 壁纸切换平滑交叉渐变进度
        private const float WpCrossfadeSec = 0.55f; // 与 Windows 11 幻灯片淡入时长同频

        // ---- 脏区与缓存 ----
        private int cacheEpoch;
        private volatile bool dirty = true;
        private bool dirtyFull = true;
        private Rectangle dirtyRect = Rectangle.Empty;

        // ---- 帧循环与定时任务 ----
        private FrameClock clock;
        private System.Windows.Forms.Timer logicTimer;
        private double lastFrameTime;
        private int animUntilMs;
        private int logicTick;
        private int saveDueMs, watchDueMs, loadVersion;
        private volatile bool reloadPending, artPending;
        private bool isFirstLoad = true;
        private bool covered;
        private int lastCoveredCheck;

        // ---- 窗口层级与外部组件 ----
        private bool stickBottom = true;
        private bool placingZOrder;
        private bool sysEventsHooked;
        private IntPtr desktopParent = IntPtr.Zero;
        private int pinRetries;
        private int demoHover = -1;
        private bool trackingLeave;
        private bool loggedFirstFrame;

        private NotifyIcon tray;
        private NowPlayingMonitor nowPlaying;
        private NowPlayingWindow npWindow;
        private SpectrumWindow specWindow;
        private DeskInfoWindow deskInfo;
        private DragPreviewWindow dragPreviewWin;
        private SettingsWindow settingsWin;
        private GroupPopupWindow groupPopup;

        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private readonly List<ArtUpdate> pendingArt = new List<ArtUpdate>();
        private readonly object pendingArtLock = new object();

        private sealed class ArtUpdate { public TileItem Item; public string Path; public Bitmap Art; public Bitmap Header; }

        // ---- Win32 消息常量 ----
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int WM_MOUSELEAVE = 0x02A3;
        private const int WM_CAPTURECHANGED = 0x0215;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_THEMECHANGED = 0x031A;
        private const int WM_DWMCOMPOSITIONCHANGED = 0x031E;

        public Config Config => cfg;
        public float UiScale => scale;
        public Color AccentColor => accent;
        public NowPlayingMonitor NowPlaying => nowPlaying;

        public TileWallForm(Config config, bool asWindow)
        {
            cfg = config;
            windowed = asWindow;
            accent = ColorUtils.FromHex(cfg.accentColor, Color.FromArgb(76, 154, 255));
            shadowCol = ColorUtils.FromHex(cfg.shadowColor, Color.Black);

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = windowed;
            TopMost = windowed;
            Text = "TileDesk";
            try { Icon = WpfHost.LoadAppDrawingIcon(32); } catch { }
            StartPosition = FormStartPosition.Manual;
            KeyPreview = false;
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            if (windowed)
            {
                int w = Math.Min(1560, wa.Width - 60);
                int h = Math.Min(960, wa.Height - 60);
                Bounds = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);
            }
            else
            {
                Bounds = wa;
            }

            string dh = Environment.GetEnvironmentVariable("TILEDESK_DEMO_HOVER");
            if (!string.IsNullOrEmpty(dh) && int.TryParse(dh, out int v)) demoHover = v;

            BuildTray();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED;
                if (!windowed)
                {
                    cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                    cp.ExStyle &= ~Native.WS_EX_APPWINDOW;
                }
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            clock = new FrameClock(Handle, "TileDesk-WallClock");
            Config.Log($"帧时钟就绪: HighRes={clock.HighResolution} TargetFps={TargetFps()}");

            logicTimer = new System.Windows.Forms.Timer { Interval = 250 };
            logicTimer.Tick += delegate { OnLogicTick(); };
            logicTimer.Start();

            nowPlaying = new NowPlayingMonitor();
            nowPlaying.Start();

            try { npWindow = new NowPlayingWindow(nowPlaying, cfg, scale); }
            catch (Exception ex) { Config.Log("创建播放器窗失败: " + ex.Message); }

            try { specWindow = new SpectrumWindow(cfg, scale); }
            catch (Exception ex) { Config.Log("创建频谱窗失败: " + ex.Message); }

            RecomputeMetrics(true);
            MigrateLegacyVirtualGroups();
            StartLoad();
            SetupWatchers();
            SetupWallpaperWatcher();
            HookSystemEvents();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (windowed)
            {
                stickBottom = false;
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }
            else
            {
                BeginInvoke((MethodInvoker)delegate { ApplyWindowMode(cfg.windowMode); });
            }
            MarkDirtyAll();
            Wake(400);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!IsHandleCreated) return;
            RecomputeMetrics(true);
            MarkDirtyAll();
            Wake(350);
        }

        private int TargetFps() => cfg.highRefreshRate ? Native.GetDisplayRefreshRate() : 60;

        // ================================================================
        //  尺寸 / 布局 / 增量设置应用
        // ================================================================

        private void RecomputeMetrics(bool invalidateCards)
        {
            int dpi = Native.GetWindowDpi(IsHandleCreated ? Handle : IntPtr.Zero);
            float newScale = cfg.uiScale > 0 ? (float)cfg.uiScale : dpi / 96f;
            if (newScale <= 0.1f) newScale = 1f;
            bool scaleChanged = Math.Abs(newScale - scale) > 0.001f;
            scale = newScale;

            lay.ComputeMetrics(cfg, scale, ClientSize.Width, ClientSize.Height);
            renderer.EnsureFonts(cfg, scale, lay.CardW);
            if (scaleChanged)
            {
                renderer.InvalidateShadows();
                npWindow?.UpdateMetrics(scale);
            }

            EnsureDeskInfo();
            Relayout(allowNudge: true);
            if (invalidateCards) InvalidateAllCards();
        }

        private void Relayout(bool allowNudge)
        {
            List<TileItem> snap;
            lock (dataLock) snap = view;

            Rectangle diRect = CurrentDeskInfoRect();
            lay.LayoutItems(cfg, snap, diRect, allowNudge, out bool posChanged);
            scrollTarget = ClampF(scrollTarget, 0, lay.MaxScroll);
            scroll = ClampF(scroll, 0, lay.MaxScroll);

            // 同步各卡片弹簧网格目标位置
            for (int i = 0; i < snap.Count && i < lay.CellCol.Length; i++)
            {
                TileItem it = snap[i];
                if (!it.PosSpringInit)
                {
                    it.PosSpring.Snap(lay.CellCol[i], lay.CellRow[i]);
                    it.PosSpringInit = true;
                }
                else
                {
                    it.PosSpring.SetTarget(lay.CellCol[i], lay.CellRow[i]);
                }
            }
            if (posChanged)
            {
                TileLayoutEngine.SavePositions(cfg, snap, lay.CellCol, lay.CellRow);
                ScheduleSave();
            }
        }

        private void EnsureDeskInfo()
        {
            try
            {
                if (!cfg.showDeskInfo)
                {
                    if (deskInfo != null) { deskInfo.Dispose(); deskInfo = null; }
                    return;
                }
                if (deskInfo == null || deskInfo.IsDisposed)
                {
                    deskInfo = new DeskInfoWindow(cfg, scale);
                    if (wallpaperBlur != null) deskInfo.SetWallpaperBlur(wallpaperBlur);
                }
                else
                {
                    deskInfo.ApplyConfig(scale);
                }
            }
            catch (Exception ex) { Config.Log("同步信息条失败: " + ex.Message); }
        }

        private Rectangle CurrentDeskInfoRect()
        {
            if (!cfg.showDeskInfo || deskInfo == null || deskInfo.IsDisposed) return Rectangle.Empty;
            int barCy = (npWindow != null && !npWindow.IsDisposed && npWindow.Visible) ? npWindow.BarCenterY : -1;
            return lay.DeskInfoRect(cfg, deskInfo.WantW(), deskInfo.WantH(), barCy);
        }

        /// <summary>增量分类应用设置：彻底杜绝改一个开关就全屏重模糊壁纸与重烤全墙！</summary>
        public void ApplySettings(SettingChangeFlags flags)
        {
            if (flags == SettingChangeFlags.None) return;

            if ((flags & SettingChangeFlags.Accent) != 0)
                accent = ColorUtils.FromHex(cfg.accentColor, Color.FromArgb(76, 154, 255));
            if ((flags & SettingChangeFlags.Shadow) != 0)
            {
                shadowCol = ColorUtils.FromHex(cfg.shadowColor, Color.Black);
                renderer.InvalidateShadows();
            }
            if ((flags & SettingChangeFlags.Blur) != 0)
            {
                acrylicDirty = true;
                EnsureAcrylic(true);
            }
            if ((flags & SettingChangeFlags.System) != 0)
            {
                Config.Verbose = cfg.verboseLog;
                SetupWatchers();
            }
            if ((flags & SettingChangeFlags.Layout) != 0)
            {
                RecomputeMetrics(true);
                ApplyFilter(triggerEntrance: false);
            }
            else if ((flags & (SettingChangeFlags.Material | SettingChangeFlags.Shadow | SettingChangeFlags.Accent)) != 0)
            {
                lay.ComputeMetrics(cfg, scale, ClientSize.Width, ClientSize.Height);
                if ((flags & SettingChangeFlags.Material) != 0) RebuildWallpaperBlurSat();
                InvalidateAllCards();
            }

            if ((flags & SettingChangeFlags.Widgets) != 0)
            {
                lay.ComputeMetrics(cfg, scale, ClientSize.Width, ClientSize.Height);
                EnsureDeskInfo();
                npWindow?.UpdateMetrics(scale);
                Relayout(allowNudge: false);
                MarkDirtyAll();
            }
            if ((flags & SettingChangeFlags.Spectrum) != 0)
            {
                AudioSpectrum.FallSec = (float)Math.Max(0.03, cfg.spectrumFall);
                SyncOverlays();
            }

            ScheduleSave();
            MarkDirtyAll();
            Wake(450);
        }

        // ================================================================
        //  亚克力壁纸异步生成
        // ================================================================

        private void EnsureAcrylic(bool force)
        {
            Size scr = Screen.PrimaryScreen.Bounds.Size;
            if (!force)
            {
                if (wallpaperBlur != null && !acrylicDirty &&
                    wpScreenW == scr.Width && wpScreenH == scr.Height) return;
                // 若文件签名未变且尺寸一致，跳过重复构建（避免 TranscodedWallpaper + WM_SETTINGCHANGE 重复做两遍）
                if (wallpaperBlur != null && wpScreenW == scr.Width && wpScreenH == scr.Height)
                {
                    string curSig = AcrylicBackdrop.GetWallpaperSignature(out _);
                    if (!string.IsNullOrEmpty(curSig) && curSig == wallpaperSig)
                    {
                        acrylicDirty = false;
                        return;
                    }
                }
            }
            if (acrylicBuilding)
            {
                // 构建途中又触发了新一轮壁纸切换，记下待补建标记
                acrylicDirty = true;
                return;
            }
            acrylicDirty = false;
            acrylicBuilding = true;

            int w = scr.Width, h = scr.Height;
            double blur = cfg.acrylicBlur;
            float sc = scale;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Bitmap b = null;
                string sig = "";
                try { b = AcrylicBackdrop.BuildWallpaperBlur(w, h, blur, sc, out sig); }
                catch (Exception ex) { Config.Log("构建模糊壁纸失败: " + ex.Message); }
                pendingBlur = b;
                pendingBlurW = w;
                pendingBlurH = h;
                pendingBlurSig = sig ?? "";
                blurReady = true;

                // 0ms 瞬时推回 UI 线程采纳，彻底告别干等 250ms logicTimer！
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                        BeginInvoke((MethodInvoker)AdoptPendingBlur);
                }
                catch { }
            });
        }

        private void AdoptPendingBlur()
        {
            if (!blurReady) return;
            blurReady = false;
            acrylicBuilding = false;
            Bitmap old = wallpaperBlur;
            wallpaperBlur = pendingBlur;
            pendingBlur = null;
            wpScreenW = pendingBlurW;
            wpScreenH = pendingBlurH;
            wallpaperSig = pendingBlurSig;
            if (old != null) { lock (Gdi.Lock) old.Dispose(); }

            RebuildWallpaperBlurSat();
            deskInfo?.SetWallpaperBlur(wallpaperBlur);
            npWindow?.SetWallpaperBlur(wallpaperBlur);

            // 一次性齐刷刷同步重烤屏幕可见的无封面亚克力卡：
            // 若已有旧壁纸，保留旧卡到 CacheOldNormal 并启动 0.55s 60fps 交叉渐变，完美跟上 Windows 幻灯片渐变！
            bool hadOldWallpaper = old != null && cfg.fluentMotion;
            List<TileItem> snap;
            lock (dataLock) snap = view;
            int h = ClientSize.Height;
            bool rebuiltVisible = false;
            bool anyCrossfade = false;
            for (int i = 0; i < snap.Count; i++)
            {
                TileItem it = snap[i];
                if (it == null || it.Art != null) continue;
                Rectangle b = AnimatedTileBounds(it, i);
                if (!b.IsEmpty && b.Bottom >= 0 && b.Top <= h && i < lay.CellCol.Length)
                {
                    try
                    {
                        if (hadOldWallpaper && it.CacheNormal != null && it.CacheNormal.Ready)
                        {
                            // 零拷贝将旧壁纸卡片移交给 CacheOldNormal，新卡写入全新的 DibSurface
                            if (it.CacheOldNormal != null) { try { it.CacheOldNormal.Dispose(); } catch { } }
                            it.CacheOldNormal = it.CacheNormal;
                            it.CacheNormal = null;
                            anyCrossfade = true;
                        }
                        renderer.BuildNormal(it, i, cfg, lay, wallpaperBlur, Left, Top, accent, shadowCol, cacheEpoch);
                        rebuiltVisible = true;
                    }
                    catch { it.CacheEpoch = cacheEpoch - 1; }
                }
                else
                {
                    if (it.CacheOldNormal != null) { try { it.CacheOldNormal.Dispose(); } catch { } it.CacheOldNormal = null; }
                    it.CacheEpoch = cacheEpoch - 1;
                }
            }

            if (anyCrossfade)
            {
                wpCrossfade = 0.04f; // 从微起始进度丝滑渐入，避免首帧停滞感
                MarkDirtyAll();
                Wake((int)(WpCrossfadeSec * 1000) + 250);
            }
            else
            {
                wpCrossfade = 1f;
                MarkDirtyAll();
                if (rebuiltVisible && IsHandleCreated && Visible && !wallHidden)
                    Render(Rectangle.Empty, Clock.Now);
                Wake(400);
            }

            // 若构建期间又发生了新一次壁纸轮换，立即续跑下一轮
            if (acrylicDirty) EnsureAcrylic(false);
        }

        private void ReleaseWallpaperCrossfadeCaches()
        {
            List<TileItem> snap;
            lock (dataLock) snap = view;
            for (int i = 0; i < snap.Count; i++)
            {
                TileItem it = snap[i];
                if (it != null && it.CacheOldNormal != null)
                {
                    try { it.CacheOldNormal.Dispose(); } catch { }
                    it.CacheOldNormal = null;
                }
            }
        }

        private void RebuildWallpaperBlurSat()
        {
            if (wallpaperBlur == null) return;
            try
            {
                if (wallpaperBlurSat == null) wallpaperBlurSat = new DibSurface();
                wallpaperBlurSat.LoadSaturated(wallpaperBlur, (float)cfg.acrylicSaturation);
            }
            catch (Exception ex) { Config.Log("预饱和壁纸 DIB 失败: " + ex.Message); }
        }

        private void EnsurePreviewBackdrop()
        {
            if (!windowed || previewBackdrop != null || previewBuilding) return;
            previewBuilding = true;
            int w = Math.Max(1, ClientSize.Width), h = Math.Max(1, ClientSize.Height);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Bitmap b = null;
                try
                {
                    string wp = Native.GetWallpaperPath();
                    if (!string.IsNullOrEmpty(wp) && File.Exists(wp))
                    {
                        byte[] bytes = File.ReadAllBytes(wp);
                        lock (Gdi.Lock)
                        {
                            using (var ms = new MemoryStream(bytes))
                            using (Image raw = Image.FromStream(ms, false, false))
                                b = ImageFx.CoverFit(raw, w, h);
                        }
                    }
                }
                catch { }
                pendingPreview = b;
                previewReady = true;
            });
        }

        private void AdoptPendingPreview()
        {
            if (!previewReady) return;
            previewReady = false;
            previewBuilding = false;
            previewBackdrop?.Dispose();
            previewBackdrop = pendingPreview;
            pendingPreview = null;
            MarkDirtyAll();
            Wake(250);
        }

        // ================================================================
        //  脏区与增量烘焙
        // ================================================================

        private void MarkDirtyAll() { dirty = true; dirtyFull = true; dirtyRect = Rectangle.Empty; }

        private void MarkDirty(Rectangle r)
        {
            dirty = true;
            if (dirtyFull || r.Width <= 0 || r.Height <= 0) return;
            r.Intersect(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height));
            if (r.Width <= 0 || r.Height <= 0) return;
            dirtyRect = dirtyRect.IsEmpty ? r : Rectangle.Union(dirtyRect, r);
        }

        private void MarkDirtyGrid()
        {
            dirty = true;
            if (dirtyFull) return;
            Rectangle band = lay.GridBand();
            dirtyRect = dirtyRect.IsEmpty ? band : Rectangle.Union(dirtyRect, band);
        }

        private Rectangle AnimatedTileBounds(TileItem it, int i)
        {
            RectangleF cr = it.PosSpringInit
                ? lay.CellRectF(it.PosSpring.X.Value, it.PosSpring.Y.Value, scroll)
                : lay.CardRect(i, scroll);
            if (cr.IsEmpty) return Rectangle.Empty;
            int extra = (int)Math.Ceiling(Math.Max(lay.CardW, lay.CardH) * TileCardRenderer.HoverGrow * 0.65f)
                      + (int)Math.Ceiling(24 * scale) + lay.ShadowPadPx;
            var r = Rectangle.Round(cr);
            r.Inflate(extra, extra);
            return r;
        }

        private void Wake(int ms)
        {
            int until = Clock.NowMs + ms;
            if (unchecked(until - animUntilMs) > 0) animUntilMs = until;
            if (clock != null)
            {
                bool wasIdle = clock.Rate == 0;
                clock.SetRate(TargetFps());
                // 仅从完全空闲刚唤醒时 Kick 实现零首帧延迟；运行中严禁随 1000Hz 鼠标事件洪水反复 Kick！
                if (wasIdle) clock.Kick();
            }
        }

        private void InvalidateAllCards()
        {
            cacheEpoch++;
            renderer.InvalidateShadows();
            MarkDirtyAll();
        }

        private void InvalidateAcrylicCards()
        {
            List<TileItem> snap;
            lock (dataLock) snap = view;
            foreach (TileItem it in snap)
                if (it != null && it.Art == null) it.CacheEpoch = cacheEpoch - 1;
            MarkDirtyAll();
        }

        private bool CacheStale(TileItem it, int index)
        {
            if (it.CacheNormal == null || it.CacheEpoch != cacheEpoch) return true;
            if (it.Art == null && !dragging && index >= 0 && index < lay.CellCol.Length &&
                (it.CacheCol != lay.CellCol[index] || it.CacheRow != lay.CellRow[index]))
                return true;
            return false;
        }
        private bool HoverCacheStale(TileItem it) => it.CacheHover == null || it.CacheEpoch != cacheEpoch;

        private bool NormalCachesIncomplete()
        {
            List<TileItem> snap;
            lock (dataLock) snap = view;
            for (int i = 0; i < snap.Count; i++)
                if (snap[i] != null && CacheStale(snap[i], i)) return true;
            return false;
        }

        private bool CachesIncomplete()
        {
            List<TileItem> snap;
            lock (dataLock) snap = view;
            for (int i = 0; i < snap.Count; i++)
                if (snap[i] != null && (CacheStale(snap[i], i) || HoverCacheStale(snap[i]))) return true;
            return false;
        }

        private void EnsureCaches(int budgetMs)
        {
            List<TileItem> snap;
            lock (dataLock) snap = view;
            int t0 = Clock.NowMs;

            // 阶段 1（高优先级）：构建全部常态缓存
            bool builtAnyNormal = false;
            for (int i = 0; i < snap.Count; i++)
            {
                TileItem it = snap[i];
                if (it == null || !CacheStale(it, i)) continue;
                try
                {
                    renderer.BuildNormal(it, i, cfg, lay, wallpaperBlur, Left, Top, accent, shadowCol, cacheEpoch);
                    MarkDirty(AnimatedTileBounds(it, i));
                    builtAnyNormal = true;
                }
                catch (Exception ex) { Config.Log($"烤卡失败 {it.Name}: {ex.Message}"); }
                if (unchecked(Clock.NowMs - t0) >= budgetMs) return;
            }
            if (builtAnyNormal) return;

            // 阶段 2（空闲后台预烘焙）：在非拖拽、非快速滚动时预先烤好全部悬停缓存，
            // 彻底消除鼠标首次滑过卡片时同步烤卡引发的 15ms 级卡顿！
            if (dragging || Math.Abs(scrollTarget - scroll) > 1f) return;
            int hoverBudget = Math.Max(3, budgetMs - 2);
            for (int i = 0; i < snap.Count; i++)
            {
                TileItem it = snap[i];
                if (it == null || !HoverCacheStale(it)) continue;
                try
                {
                    renderer.BuildHover(it, i, cfg, lay, wallpaperBlur, Left, Top, accent, shadowCol, cacheEpoch);
                }
                catch (Exception ex) { Config.Log($"预烤悬停卡失败 {it.Name}: {ex.Message}"); }
                if (unchecked(Clock.NowMs - t0) >= hoverBudget) return;
            }
        }

        private void DrainDisposeQueue()
        {
            TileItem[] batch;
            lock (disposeQueue)
            {
                if (disposeQueue.Count == 0) return;
                batch = disposeQueue.ToArray();
                disposeQueue.Clear();
            }
            foreach (TileItem it in batch) { try { it.Dispose(); } catch { } }
        }

        // ================================================================
        //  主帧循环（物理弹簧推进 + 精准脏区合成）
        // ================================================================

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        private void OnFrame()
        {
            clock?.FrameConsumed();
            if (!IsHandleCreated || IsDisposed) return;

            double now = Clock.Now;
            float dt = lastFrameTime == 0 ? 0.016f : (float)(now - lastFrameTime);
            lastFrameTime = now;
            if (dt <= 0f || dt > 0.08f) dt = 0.016f;

            bool need = false;
            bool fadeChanged = false;
            bool motion = cfg.fluentMotion;

            // 1) 惯性平滑滚动 + 滚动条渐隐
            float diff = scrollTarget - scroll;
            if (Math.Abs(diff) > 0.35f)
            {
                scroll += diff * (motion ? Math.Min(1f, 18f * dt) : 1f);
                if (Math.Abs(scrollTarget - scroll) < 0.35f) scroll = scrollTarget;
                need = true;
                MarkDirtyGrid();
            }
            else if (scroll != scrollTarget)
            {
                scroll = scrollTarget;
                need = true;
                MarkDirtyGrid();
            }

            float wantSb = (lay.MaxScroll > 1f && !Clock.Passed(lastScrollMs, 1100)) ? 1f : 0f;
            if (Math.Abs(scrollBarAlpha - wantSb) > 0.005f)
            {
                scrollBarAlpha = Ease.Toward(scrollBarAlpha, wantSb, wantSb > scrollBarAlpha ? 18f : 4.5f, dt);
                MarkDirty(new Rectangle(ClientSize.Width - (int)(16 * scale), 0, (int)(16 * scale), ClientSize.Height));
                need = true;
            }

            List<TileItem> snap;
            lock (dataLock) snap = view;

            if (demoHover >= 0 && demoHover < snap.Count) hoverIndex = demoHover;

            // 2) 全卡片独立物理动效步进（多卡波浪悬停 / 错峰弹入 / 按下回弹 / 弹簧让位 / 波纹 / 启动脉冲）
            int swapBakeStart = Clock.NowMs;
            for (int i = 0; i < snap.Count; i++)
            {
                TileItem it = snap[i];
                if (it == null) continue;
                bool tileMoved = false;
                Rectangle before = Rectangle.Empty;

                // 错峰入场倒计时
                if (!it.EnterStarted)
                {
                    it.EnterDelay -= dt;
                    if (it.EnterDelay <= 0f)
                    {
                        it.EnterStarted = true;
                        it.EnterSpring.Target = 1f;
                    }
                    need = true;
                }
                if (it.EnterStarted && it.EnterSpring.IsActive)
                {
                    if (before.IsEmpty) before = AnimatedTileBounds(it, i);
                    if (it.EnterSpring.Step(dt, motion)) tileMoved = true;
                }

                // 悬停弹簧（每张卡独立进退场，解决切卡闪切）
                float hovTarget = (!dragging && i == hoverIndex) ? 1f : 0f;
                if (it.HoverSpring.Target != hovTarget) it.HoverSpring.Target = hovTarget;
                if (it.HoverSpring.IsActive)
                {
                    if (before.IsEmpty) before = AnimatedTileBounds(it, i);
                    if (it.HoverSpring.Step(dt, motion)) tileMoved = true;
                }

                // 按下弹性回缩
                float pressTarget = (!dragging && pressCandidate && i == pressIndex) ? 1f : 0f;
                if (it.PressSpring.Target != pressTarget) it.PressSpring.Target = pressTarget;
                if (it.PressSpring.IsActive)
                {
                    if (before.IsEmpty) before = AnimatedTileBounds(it, i);
                    if (it.PressSpring.Step(dt, motion)) tileMoved = true;
                }

                // 拖拽停留合并目标弹性放大与呼吸光环
                float mergeWant = (dragging && i == mergeTarget) ? 1f : 0f;
                if (it.MergeSpring.Target != mergeWant) it.MergeSpring.Target = mergeWant;
                if (it.MergeSpring.IsActive)
                {
                    if (before.IsEmpty) before = AnimatedTileBounds(it, i);
                    if (it.MergeSpring.Step(dt, motion)) tileMoved = true;
                }

                // 网格二维弹簧让位（支持自动排列与自由排列统一动画！）
                if (it.PosSpringInit)
                {
                    float tc = i < lay.CellCol.Length ? lay.CellCol[i] : 0;
                    float tr = i < lay.CellRow.Length ? lay.CellRow[i] : 0;
                    if (dragging && cfg.autoArrange && dragPreview != null)
                    {
                        int slot = Array.IndexOf(dragPreview, i);
                        if (slot >= 0) { tc = slot % lay.Cols; tr = slot / lay.Cols; }
                    }
                    else if (dragging && !cfg.autoArrange && i == freeSwapIndex)
                    {
                        tc = dragFromCol; tr = dragFromRow;
                    }

                    if (!dragging || i != dragIndex)
                    {
                        it.PosSpring.SetTarget(tc, tr);
                        if (it.PosSpring.IsActive)
                        {
                            if (before.IsEmpty) before = AnimatedTileBounds(it, i);
                            if (it.PosSpring.Step(dt, motion)) tileMoved = true;
                        }

                        // 拖拽换位/让位期间：凡目标网格坐标发生变化的无封面亚克力卡，
                        // 在每帧 5ms 预算内即时按新网格坐标重烤背景，彻底告别“换位卡顶着旧背景”！
                        if (dragging && it.Art == null && (it.CacheCol != (int)tc || it.CacheRow != (int)tr) &&
                            unchecked(Clock.NowMs - swapBakeStart) < 5)
                        {
                            try
                            {
                                renderer.BuildNormalAtCell(it, (int)tc, (int)tr, cfg, lay, wallpaperBlur, Left, Top, accent, shadowCol, cacheEpoch);
                                tileMoved = true;
                            }
                            catch { }
                        }
                    }
                }

                // 波纹与启动流光脉冲
                if (it.Ripple >= 0f)
                {
                    if (before.IsEmpty) before = AnimatedTileBounds(it, i);
                    it.Ripple += dt / 0.42f;
                    if (it.Ripple >= 1f) it.Ripple = -1f;
                    tileMoved = true;
                }
                if (it.LaunchAnim > 0f)
                {
                    if (before.IsEmpty) before = AnimatedTileBounds(it, i);
                    it.LaunchAnim = Math.Max(0f, it.LaunchAnim - dt / 0.48f);
                    tileMoved = true;
                }

                if (tileMoved)
                {
                    Rectangle after = AnimatedTileBounds(it, i);
                    MarkDirty(before.IsEmpty ? after : Rectangle.Union(before, after));
                    need = true;
                }
            }

            // 3) 拖拽中：中心区停留触发合并建组/进组，边缘区流畅互换/挤位，独立悬浮层负责 60fps 丝滑跟手
            if (dragging)
            {
                UpdateMergeCandidate(snap, dragPos);

                int pc, pr;
                lay.CellAt(dragPos, scroll, lay.ObstacleRects(cfg, CurrentDeskInfoRect()), out pc, out pr);
                if (pc != pendDropCol || pr != pendDropRow) { pendDropCol = pc; pendDropRow = pr; dropDwellStart = Clock.NowMs; }
                int pi = lay.InsertIndexAt(dragPos, scroll, snap.Count);
                if (pi != pendDropIndex) { pendDropIndex = pi; dropDwellStart = Clock.NowMs; }
                ApplyPendingDrop(false);

                if (dragIndex >= 0 && dragIndex < snap.Count && dragPreviewWin != null && !dragPreviewWin.IsDisposed)
                {
                    Point scrCenter = PointToScreen(dragPos);
                    dragPreviewWin.UpdateDrag(renderer, snap[dragIndex], scrCenter, DragOverTrash(),
                        cfg, lay, wallpaperBlurSat, accent, shadowCol, fromClock: true);
                }

                // 仅当落点虚线框发生位置变动时才标脏主画布，避免主 4K 画布每帧白重绘！
                Rectangle dropRect = CurrentDropOutlineRect();
                Rectangle infDrop = dropRect.IsEmpty ? Rectangle.Empty : Rectangle.Inflate(dropRect, (int)(10 * scale), (int)(10 * scale));
                if (infDrop != lastDropOutline)
                {
                    if (!lastDropOutline.IsEmpty) MarkDirty(lastDropOutline);
                    if (!infDrop.IsEmpty) MarkDirty(infDrop);
                    lastDropOutline = infDrop;
                    need = true;
                }
            }
            else if (!lastDropOutline.IsEmpty)
            {
                MarkDirty(lastDropOutline);
                lastDropOutline = Rectangle.Empty;
                need = true;
            }

            // 4) 右下角圆形按钮物理动效
            if (cfg.showControlButton || dragging)
            {
                ctrlHover.Target = hotButton == 2 ? 1f : 0f;
                trashHover.Target = (hotButton == 1 || DragOverTrash()) ? 1f : 0f;
                ctrlPress.Target = pressedButton == 2 ? 1f : 0f;
                trashPress.Target = pressedButton == 1 ? 1f : 0f;

                if (ctrlHover.Step(dt, motion) || ctrlPress.Step(dt, motion))
                {
                    MarkDirty(Rectangle.Inflate(lay.CtrlRect, (int)(14 * scale), (int)(14 * scale)));
                    need = true;
                }
                if (trashHover.Step(dt, motion) || trashPress.Step(dt, motion))
                {
                    MarkDirty(Rectangle.Inflate(lay.TrashRect, (int)(16 * scale), (int)(16 * scale)));
                    need = true;
                }
            }

            // 5) 空闲整体淡出（纯恒定 Alpha 通道提交，零像素重画）
            float prevFade = fadeLevel;
            if (Math.Abs(fadeLevel - fadeTarget) > 0.0015f)
            {
                fadeLevel = Ease.Toward(fadeLevel, fadeTarget, 1f / FadeSec * 2.4f, dt);
                if (Math.Abs(fadeLevel - fadeTarget) < 0.002f) fadeLevel = fadeTarget;
                fadeChanged = true;
            }
            else if (fadeLevel != fadeTarget) { fadeLevel = fadeTarget; fadeChanged = true; }
            if (prevFade < FadeDead && fadeLevel >= FadeDead && !windowed && stickBottom)
                KeepAboveDesktop();

            // 5.5) 壁纸幻灯片 60fps 同步交叉渐变推进（渐变完成立刻释放全部旧壁纸 DIB 零残留）
            if (wpCrossfade < 1f)
            {
                wpCrossfade = Math.Min(1f, wpCrossfade + dt / WpCrossfadeSec);
                MarkDirtyGrid();
                need = true;
                if (wpCrossfade >= 1f) ReleaseWallpaperCrossfadeCaches();
            }

            // 6) 时间片增量烘焙
            if (CachesIncomplete()) EnsureCaches(7);
            if (dirty) { dirty = false; need = true; }

            // 7) 渲染与提交
            if (need)
            {
                Rectangle region = dirtyFull ? Rectangle.Empty : dirtyRect;
                dirtyRect = Rectangle.Empty;
                dirtyFull = false;
                dirty = false;
                Render(region, now);
            }
            else if (fadeChanged)
            {
                long p0 = Stopwatch.GetTimestamp();
                // 恒定 Alpha 变化时使用整窗提交（IntPtr.Zero），避免切屏/缓存变动后局部 prcDirty 漏刷导致全透明
                surface.Present(Handle, Left, Top, Rectangle.Empty, fadeLevel);
                perf.Fade((Stopwatch.GetTimestamp() - p0) * 1000.0 / Stopwatch.Frequency);
                perf.Tick();
            }

            bool animating = need || fadeChanged || CachesIncomplete() || AnyTileAnimating(snap);
            if (animating)
            {
                int until = Clock.NowMs + 140;
                if (unchecked(until - animUntilMs) > 0) animUntilMs = until;
            }
            if (clock != null)
            {
                int rem = unchecked(animUntilMs - Clock.NowMs);
                clock.SetRate(rem > 0 ? TargetFps() : 0);
            }
        }

        private bool AnyTileAnimating(List<TileItem> snap)
        {
            if (dragging || wpCrossfade < 1f) return true;
            for (int i = 0; i < snap.Count; i++)
                if (snap[i] != null && snap[i].IsAnimating) return true;
            return false;
        }

        private Rectangle CurrentDropOutlineRect()
        {
            if (!dragging || DragOverTrash() || mergeTarget >= 0 || mergeCandidate >= 0) return Rectangle.Empty;
            if (cfg.autoArrange && dragPreview != null)
            {
                int slot = Array.IndexOf(dragPreview, dragIndex);
                return slot >= 0 ? lay.CellRect(slot % lay.Cols, slot / lay.Cols, scroll) : Rectangle.Empty;
            }
            DropCell(out int tc, out int tr);
            return lay.CellRect(tc, tr, scroll);
        }

        private void Render(Rectangle region, double nowSec)
        {
            if (!IsHandleCreated || !Visible) return;
            int w = ClientSize.Width, h = ClientSize.Height;
            if (!surface.Ensure(w, h)) return;
            EnsureAcrylic(false);

            long t0 = Stopwatch.GetTimestamp();
            bool full = region.IsEmpty;

            try
            {
                List<TileItem> snap;
                lock (dataLock) snap = view;

                Graphics g = surface.G;
                if (full) surface.ClearAll();
                else surface.ClearRect(region);

                GraphicsState clipState = null;
                if (!full)
                {
                    clipState = g.Save();
                    g.SetClip(region, CombineMode.Intersect);
                }

                try
                {
                    bool gdiPlusDirty = false;
                    Rectangle clipRect = full ? Rectangle.Empty : region;

                    // 右边缘隐形命中条（支持右边缘左滑唤起通知中心）
                    if (cfg.edgeSwipeNotify && (full || region.IntersectsWith(new Rectangle(w - EdgeZone, 0, EdgeZone, h))))
                    {
                        using (var hit = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                            g.FillRectangle(hit, new Rectangle(w - EdgeZone, 0, EdgeZone, h));
                        gdiPlusDirty = true;
                    }

                    if (!wallHidden)
                    {
                        if (windowed)
                        {
                            EnsurePreviewBackdrop();
                            if (previewBackdrop != null)
                            {
                                g.DrawImage(previewBackdrop, 0, 0, w, h);
                                gdiPlusDirty = true;
                            }
                        }

                        // 收集可见且触及脏区的卡片，并按悬停深度排序（让悬停浮起卡片始终在最顶层！）
                        var drawList = new List<int>(snap.Count);
                        for (int i = 0; i < snap.Count; i++)
                        {
                            if (dragging && i == dragIndex) continue;
                            TileItem it = snap[i];
                            if (it == null || it.CacheNormal == null) continue;
                            Rectangle bounds = AnimatedTileBounds(it, i);
                            if (bounds.Bottom < 0 || bounds.Top > h) continue;
                            if (!full && !bounds.IntersectsWith(region)) continue;

                            // 兜底：若预烘焙尚未轮到该卡，即时构建其悬停缓存
                            if (it.HoverSpring.Value > 0.01f && it.CacheHover == null)
                            {
                                try { renderer.BuildHover(it, i, cfg, lay, wallpaperBlur, Left, Top, accent, shadowCol, cacheEpoch); }
                                catch { }
                            }
                            drawList.Add(i);
                        }

                        drawList.Sort((a, b) => snap[a].HoverSpring.Value.CompareTo(snap[b].HoverSpring.Value));

                        float wpFadeEase = wpCrossfade >= 1f ? 1f : Ease.InOutSine(wpCrossfade);
                        foreach (int idx in drawList)
                        {
                            TileItem it = snap[idx];
                            RectangleF cr = it.PosSpringInit
                                ? lay.CellRectF(it.PosSpring.X.Value, it.PosSpring.Y.Value, scroll)
                                : lay.CardRect(idx, scroll);
                            renderer.DrawTileLive(surface, clipRect, it, cr, cfg, lay, accent, idx == selIndex, wpFadeEase, ref gdiPlusDirty);
                        }

                        if (dragging && dragIndex >= 0 && dragIndex < snap.Count)
                        {
                            Rectangle dropR = CurrentDropOutlineRect();
                            if (!dropR.IsEmpty)
                                renderer.DrawDropOutline(g, dropR, lay.RadiusPx, accent, scale, nowSec);
                        }

                        // 右侧极细悬浮圆角滚动条
                        if (scrollBarAlpha > 0.01f && lay.MaxScroll > 1f)
                            DrawScrollBar(g, w, h);

                        // 右下角按钮
                        DrawControlButtons(g, region, full);
                    }
                }
                finally
                {
                    if (clipState != null) g.Restore(clipState);
                }
            }
            catch (Exception ex) { Config.Log("主渲染异常: " + ex.Message); }

            double drawMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            long p0 = Stopwatch.GetTimestamp();
            surface.Present(Handle, Left, Top, region, fadeLevel);
            double presentMs = (Stopwatch.GetTimestamp() - p0) * 1000.0 / Stopwatch.Frequency;

            perf.Frame(full, drawMs, presentMs);
            perf.Tick();

            if (!loggedFirstFrame)
            {
                loggedFirstFrame = true;
                Config.Log($"首帧完成: 绘 {drawMs:0.0}ms + 传 {presentMs:0.0}ms 画布 {surface.Width}x{surface.Height}");
            }
        }

        private void DrawScrollBar(Graphics g, int w, int h)
        {
            float totalH = lay.ContentHeight() + lay.PadPx * 2;
            float thumbH = Math.Max(36f * scale, h * (h / Math.Max(h + 1f, totalH)));
            float ratio = lay.MaxScroll > 0 ? scroll / lay.MaxScroll : 0f;
            float trackTop = 18f * scale, trackH = Math.Max(20f, h - 36f * scale - thumbH);
            float y = trackTop + trackH * ratio;
            float bw = Math.Max(3.5f, 4.2f * scale);
            var r = new RectangleF(w - bw - 5f * scale, y, bw, thumbH);
            Shapes.FillRounded(g, r, bw * 0.5f, Color.FromArgb((int)(140 * scrollBarAlpha), 255, 255, 255));
        }

        private void DrawControlButtons(Graphics g, Rectangle region, bool full)
        {
            bool showTrash = dragging || cfg.showControlButton;
            if (showTrash && !lay.TrashRect.IsEmpty && (full || Rectangle.Inflate(lay.TrashRect, (int)(16 * scale), (int)(16 * scale)).IntersectsWith(region)))
            {
                renderer.DrawRoundButton(g, lay.TrashRect, Ease.Clamp01(trashHover.Value), Ease.Clamp01(trashPress.Value),
                    "\uE74D", dragging, 0f, recycleNonEmpty, accent, scale);
            }
            if (cfg.showControlButton && !lay.CtrlRect.IsEmpty && (full || Rectangle.Inflate(lay.CtrlRect, (int)(16 * scale), (int)(16 * scale)).IntersectsWith(region)))
            {
                float rot = Ease.Clamp01(ctrlHover.Value) * 45f;
                renderer.DrawRoundButton(g, lay.CtrlRect, Ease.Clamp01(ctrlHover.Value), Ease.Clamp01(ctrlPress.Value),
                    "\uE713", false, rot, false, accent, scale);
            }
        }

        // ================================================================
        //  低频逻辑节拍（250ms）与浮层同步
        // ================================================================

        private void OnLogicTick()
        {
            if (IsDisposed || !IsHandleCreated) return;
            logicTick++;

            // 1) 空闲淡出判断
            int idleMs = Native.SystemIdleMs();
            int sinceStart = (int)(Clock.Now * 1000);
            if (sinceStart >= 0 && sinceStart < idleMs) idleMs = sinceStart;
            fadeTarget = (cfg.idleHideSeconds > 0.1 && idleMs >= cfg.idleHideSeconds * 1000.0) ? 0 : 1;
            if (Math.Abs(fadeLevel - fadeTarget) > 0.002f) Wake((int)(FadeSec * 1000) + 350);

            // 2) 异步后台资源采纳
            if (blurReady) AdoptPendingBlur();
            if (previewReady) AdoptPendingPreview();
            DrainDisposeQueue();

            if (reloadPending) { reloadPending = false; ApplyFilter(triggerEntrance: isFirstLoad); isFirstLoad = false; }
            if (artPending) { artPending = false; ApplyPendingArt(); }

            if (saveDueMs != 0 && Clock.Passed(saveDueMs, 0)) { saveDueMs = 0; cfg.Save(); }
            if (watchDueMs != 0 && Clock.Passed(watchDueMs, 0)) { watchDueMs = 0; RefreshItems(); }

            // 3) 回收站徽标检测（每 5 秒一次）
            if (logicTick % 20 == 1)
            {
                bool nonEmpty = Native.QueryRecycleBin(out long items, out _) && items > 0;
                if (nonEmpty != recycleNonEmpty)
                {
                    recycleNonEmpty = nonEmpty;
                    MarkDirty(Rectangle.Inflate(lay.TrashRect, (int)(12 * scale), (int)(12 * scale)));
                    Wake(150);
                }
            }

            // 4) 遮挡采样（每 500ms）与三大独立浮层同步
            if (logicTick % 2 == 0)
            {
                int nowMs = Clock.NowMs;
                if (unchecked(nowMs - lastCoveredCheck) > 500)
                {
                    lastCoveredCheck = nowMs;
                    covered = !windowed && WallCovered();
                }
            }
            SyncOverlays();
            if (logicTick % 16 == 0) nowPlaying?.DrainRetired();

            // 5) 窗口层级低频校准（2 秒一次）
            if (logicTick % 8 == 0) EnsurePinned();
            if (logicTick % 8 == 4) KeepAboveDesktop();

            // 6) 幽灵拖拽自愈
            if ((pressCandidate || dragging || edgeArmed) && !Native.KeyDown(Native.VK_LBUTTON))
            {
                pressCandidate = false; pressIndex = -1; edgeArmed = false; pressedButton = 0;
                if (dragging) EndDrag(true);
                try { Native.ReleaseCapture(); } catch { }
            }

            // 调试用：TILEDESK_DUMP_SURFACE=1 稳态导出渲染表面 PNG（含真实 Alpha 通道）
            if (!surfaceDumped && logicTick >= 10 && !NormalCachesIncomplete() &&
                Environment.GetEnvironmentVariable("TILEDESK_DUMP_SURFACE") == "1")
            {
                surfaceDumped = true;
                try
                {
                    if (surface.Ready)
                    {
                        string path = Path.Combine(Config.DataDir, "surface-v4.png");
                        lock (Gdi.Lock)
                        {
                            using (var copy = new Bitmap(surface.Bitmap))
                                copy.Save(path, ImageFormat.Png);
                        }
                        Config.Log("已导出渲染面: " + path);
                    }
                }
                catch (Exception ex) { Config.Log("导出渲染面失败: " + ex.Message); }
            }

            if (Config.Verbose && logicTick % 20 == 0)
            {
                Config.Log($"心跳: tick={logicTick} clockRate={clock?.Rate} frames={perf.Frames} fade={fadeLevel:0.##}/{fadeTarget} cacheInc={CachesIncomplete()} specAct={AudioSpectrum.Active} specLv={AudioSpectrum.Level:0.####}");
            }
        }

        private bool surfaceDumped;

        private void SyncOverlays()
        {
            if (npWindow != null && !npWindow.IsDisposed)
            {
                Rectangle npLocal = lay.NowPlayingRect(cfg);
                Point npScr = PointToScreen(npLocal.Location);
                npWindow.Sync(new Rectangle(npScr, npLocal.Size), fadeLevel, cfg.showNowPlaying);
            }

            if (deskInfo != null && !deskInfo.IsDisposed)
            {
                Rectangle dr = CurrentDeskInfoRect();
                if (!dr.IsEmpty) deskInfo.Sync(PointToScreen(dr.Location));
            }

            if (specWindow != null && !specWindow.IsDisposed)
            {
                bool wasVis = specWindow.Visible;
                Rectangle sr = lay.SpectrumRect(cfg);
                Color spAccent = (npWindow != null && !npWindow.IsDisposed && npWindow.Visible)
                    ? npWindow.CurrentAccent : accent;
                Point spScr = PointToScreen(sr.Location);
                specWindow.Sync(new Rectangle(spScr, sr.Size), scale, spAccent, covered);
                if (!wasVis && specWindow.Visible && !windowed && stickBottom)
                    PlaceAboveDesktop();
            }
        }

        private bool WallCovered()
        {
            try
            {
                uint me = (uint)Process.GetCurrentProcess().Id;
                int y = Math.Max(1, ClientSize.Height - (int)(40 * scale));
                int[] xs = { ClientSize.Width / 4, ClientSize.Width / 2, ClientSize.Width * 3 / 4 };
                foreach (int x in xs)
                {
                    if (!Native.IsPointCoveredByOtherApp(PointToScreen(new Point(x, y)), me))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }

        // ================================================================
        //  桌面项目加载、封面补全与过滤排序
        // ================================================================

        public void StartLoad()
        {
            int ver = Interlocked.Increment(ref loadVersion);
            ThreadPool.QueueUserWorkItem(_ => LoadWorker(ver));
        }

        public void RefreshItems() => StartLoad();

        private List<string> CollectPaths()
        {
            var dirs = new List<string>();
            string user = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string pub = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (!string.IsNullOrEmpty(user) && Directory.Exists(user)) dirs.Add(user);
            if (!string.IsNullOrEmpty(pub) && Directory.Exists(pub)) dirs.Add(pub);
            foreach (string extra in cfg.extraFolders)
                try { if (!string.IsNullOrEmpty(extra) && Directory.Exists(extra)) dirs.Add(extra); } catch { }

            var files = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs)
            {
                try
                {
                    foreach (string f in Directory.GetFileSystemEntries(dir))
                    {
                        string name = Path.GetFileName(f);
                        if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                        if ((File.GetAttributes(f) & FileAttributes.Hidden) != 0)
                        {
                            string ext = Path.GetExtension(f).ToLowerInvariant();
                            if (ext != ".lnk" && ext != ".url") continue;
                        }
                        if (IsExcluded(name) || cfg.hidden.Contains(name)) continue;
                        if (seen.Add(name)) files.Add(f);
                    }
                }
                catch { }
            }
            return files;
        }

        private bool IsExcluded(string name)
        {
            foreach (string pat in cfg.exclude)
            {
                if (string.IsNullOrEmpty(pat)) continue;
                if (string.Equals(pat, name, StringComparison.OrdinalIgnoreCase)) return true;
                if (pat.StartsWith("*") && name.EndsWith(pat.Substring(1), StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private List<string> CollectFolderEntries(string folderPath)
        {
            var files = new List<string>();
            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath)) return files;
            try
            {
                foreach (string f in Directory.GetFileSystemEntries(folderPath))
                {
                    string name = Path.GetFileName(f);
                    if (string.IsNullOrEmpty(name) || string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if ((File.GetAttributes(f) & FileAttributes.Hidden) != 0)
                        {
                            string ext = Path.GetExtension(f).ToLowerInvariant();
                            if (ext != ".lnk" && ext != ".url") continue;
                        }
                    }
                    catch { }
                    if (IsExcluded(name) || cfg.hidden.Contains(name)) continue;
                    files.Add(f);
                }
            }
            catch { }
            return files;
        }

        private TileItem BuildItemFromPath(string p, Dictionary<string, TileItem> oldByPath)
        {
            bool isDir = Directory.Exists(p);
            var it = new TileItem
            {
                Path = p,
                Name = isDir ? Path.GetFileName(p) : Path.GetFileNameWithoutExtension(p),
                Kind = isDir ? "folder" : KindOf(p),
                Stamp = isDir ? Directory.GetLastWriteTime(p) : File.GetLastWriteTime(p)
            };

            if (oldByPath.TryGetValue(p, out TileItem prev) && prev.Stamp == it.Stamp)
            {
                it.Icon = prev.Icon; it.Art = prev.Art; it.Header = prev.Header;
                it.Tint = prev.Tint; it.ArtPath = prev.ArtPath; it.SteamId = prev.SteamId;
                it.IconSource = prev.IconSource;
                it.CellCol = prev.CellCol; it.CellRow = prev.CellRow;
                prev.Icon = null; prev.Art = null; prev.Header = null;
            }
            else if (oldByPath.TryGetValue(p, out TileItem prevPos))
            {
                it.CellCol = prevPos.CellCol; it.CellRow = prevPos.CellRow;
            }

            if ((it.Kind == "url" || it.Kind == "lnk") && it.SteamId == null)
            {
                SteamArt.ParseShortcutInfo(p, it.Kind, out string appId, out string iconFile);
                if (appId != null) it.SteamId = appId;
                if (iconFile != null) it.IconSource = iconFile;
            }
            if (it.IconSource == null) it.IconSource = it.Path;
            return it;
        }

        private static readonly HashSet<string> DirectImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff"
        };

        private static readonly HashSet<string> ShellThumbImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".webp", ".heic", ".heif", ".avif", ".jxl", ".ico", ".svg", ".psd", ".raw", ".cr2", ".nef", ".arw", ".dng"
        };

        private void EnsureItemVisualAssets(TileItem it, bool isGroupMember = false)
        {
            if (it == null) return;
            try
            {
                if (it.Icon == null)
                {
                    it.Icon = ShellIcons.GetCloned(it.IconSource, 256);
                    it.Tint = ColorUtils.Dominant(it.Icon, Color.FromArgb(62, 74, 102));
                }
                if (it.Art == null)
                {
                    string art = ResolveLocalArt(it);
                    if (art != null)
                    {
                        it.ArtPath = art;
                        it.Art = TileCardRenderer.LoadArtScaled(art, isGroupMember ? 180 : lay.CardW);
                        if (it.Art == null) it.ArtPath = null;
                        else it.Tint = ColorUtils.Dominant(it.Art, it.Tint);
                    }
                    else if (it.Kind != "folder" && !string.IsNullOrEmpty(it.Path) && File.Exists(it.Path))
                    {
                        string ext = Path.GetExtension(it.Path);
                        if (!string.IsNullOrEmpty(ext))
                        {
                            Bitmap thumb = null;
                            if (DirectImageExts.Contains(ext))
                            {
                                long len = 0;
                                try { len = new FileInfo(it.Path).Length; } catch { }
                                if (len > 0 && len <= 25L * 1024 * 1024)
                                    thumb = TileCardRenderer.LoadArtScaled(it.Path, isGroupMember ? 180 : lay.CardW);
                                if (thumb == null)
                                    thumb = ShellIcons.GetThumbnailCloned(it.Path, isGroupMember ? 200 : 256);
                            }
                            else if (ShellThumbImageExts.Contains(ext))
                            {
                                thumb = ShellIcons.GetThumbnailCloned(it.Path, isGroupMember ? 200 : 256);
                            }

                            if (thumb != null)
                            {
                                it.ArtPath = it.Path;
                                it.Art = thumb;
                                it.Tint = ColorUtils.Dominant(thumb, it.Tint);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void LoadWorker(int ver)
        {
            List<TileItem> old;
            lock (dataLock) old = allItems;

            var oldByPath = new Dictionary<string, TileItem>(StringComparer.OrdinalIgnoreCase);
            if (old != null)
            {
                foreach (TileItem o in old)
                {
                    if (o == null) continue;
                    if (!string.IsNullOrEmpty(o.Path)) oldByPath[o.Path] = o;
                    if (o.GroupMembers != null)
                    {
                        foreach (TileItem m in o.GroupMembers)
                            if (m != null && !string.IsNullOrEmpty(m.Path)) oldByPath[m.Path] = m;
                    }
                }
            }

            var list = new List<TileItem>();
            foreach (string p in CollectPaths())
            {
                try
                {
                    TileItem it = BuildItemFromPath(p, oldByPath);
                    if (it.Kind == "folder")
                    {
                        it.GroupId = it.Path;
                        var members = new List<TileItem>();
                        foreach (string cp in CollectFolderEntries(p))
                        {
                            try { members.Add(BuildItemFromPath(cp, oldByPath)); }
                            catch { }
                        }
                        it.GroupMembers = members;
                    }
                    list.Add(it);
                }
                catch { }
            }

            if (ver != loadVersion) return;

            foreach (TileItem it in list)
            {
                if (ver != loadVersion) return;
                EnsureItemVisualAssets(it);
                if (it.GroupMembers != null)
                {
                    foreach (TileItem m in it.GroupMembers)
                    {
                        if (ver != loadVersion) return;
                        EnsureItemVisualAssets(m, isGroupMember: true);
                    }
                    if (it.GroupMembers.Count > 0 && it.Art == null)
                        it.Tint = it.GroupMembers[0].Tint;
                }
            }

            if (ver != loadVersion) return;

            lock (dataLock) allItems = list;
            if (old != null)
            {
                lock (disposeQueue)
                    foreach (TileItem o in old)
                        if (o != null && !list.Contains(o)) disposeQueue.Add(o);
            }
            reloadPending = true;
            artPending = true;

            if (cfg.downloadSteamArt)
            {
                var need = new List<TileItem>();
                foreach (TileItem it in list)
                {
                    if (it.SteamId != null && it.Art == null) need.Add(it);
                    if (it.GroupMembers != null)
                    {
                        foreach (TileItem m in it.GroupMembers)
                            if (m != null && m.SteamId != null && m.Art == null) need.Add(m);
                    }
                }
                int next = 0, workers = Math.Min(3, need.Count);
                for (int w = 0; w < workers; w++)
                {
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        while (true)
                        {
                            TileItem cap;
                            lock (need) { if (next >= need.Count) return; cap = need[next++]; }
                            try { FetchRemoteArt(cap); } catch { }
                        }
                    });
                }
            }
        }

        private void FetchRemoteArt(TileItem it)
        {
            string file = SteamArt.CachedPortrait(it.SteamId) ?? SteamArt.DownloadPortrait(it.SteamId);
            if (file != null)
            {
                Bitmap b = TileCardRenderer.LoadArtScaled(file, lay.CardW);
                if (b != null) QueueArt(it, file, b, null);
                return;
            }
            string hdr = SteamArt.DownloadHeader(it.SteamId);
            if (hdr != null)
            {
                Bitmap portrait = TileCardRenderer.CropHeaderToPortrait(hdr);
                if (portrait != null) QueueArt(it, hdr, portrait, null);
            }
        }

        private void QueueArt(TileItem it, string path, Bitmap art, Bitmap header)
        {
            lock (pendingArtLock) pendingArt.Add(new ArtUpdate { Item = it, Path = path, Art = art, Header = header });
            artPending = true;
        }

        private void ApplyPendingArt()
        {
            List<ArtUpdate> batch;
            lock (pendingArtLock)
            {
                if (pendingArt.Count == 0) return;
                batch = new List<ArtUpdate>(pendingArt);
                pendingArt.Clear();
            }
            foreach (var u in batch)
            {
                if (u.Art != null)
                {
                    if (u.Item.Art != null && !ReferenceEquals(u.Item.Art, u.Art))
                        lock (Gdi.Lock) { try { u.Item.Art.Dispose(); } catch { } }
                    u.Item.ArtPath = u.Path;
                    u.Item.Art = u.Art;
                    u.Item.Tint = ColorUtils.Dominant(u.Art, u.Item.Tint);
                }
                if (u.Header != null) u.Item.Header = u.Header;
                u.Item.DropCache();
            }

            // 若异步拉取到封面的卡片属于某个分组，同步清空该分组卡片缓存以即时刷新 2x3 缩略图及已展开浮窗
            List<TileItem> curView;
            lock (dataLock) curView = view;
            foreach (TileItem g in curView)
            {
                if (g == null || !g.IsGroup) continue;
                foreach (var u in batch)
                {
                    if (g.GroupMembers.Contains(u.Item))
                    {
                        g.DropCache();
                        if (groupPopup != null && string.Equals(groupPopup.GroupId, g.GroupId, StringComparison.OrdinalIgnoreCase))
                            groupPopup.RefreshMembers(g);
                        break;
                    }
                }
            }

            MarkDirtyAll();
            Wake(350);
        }

        private void ApplyFilter(bool triggerEntrance, bool invalidateAll = true)
        {
            List<TileItem> src;
            lock (dataLock) src = new List<TileItem>(allItems);

            // 按 cfg.groups 中保存的自定义子项顺序对真实桌面文件夹内成员排序（无配置时按文件名自然排序）
            foreach (TileItem it in src)
            {
                if (it == null || !it.IsGroup || it.GroupMembers == null || it.GroupMembers.Count <= 1) continue;
                SortFolderMembers(it);
            }

            string mode = cfg.sortMode ?? "Name";
            Comparison<TileItem> cmp;
            if (string.Equals(mode, "Date", StringComparison.OrdinalIgnoreCase))
                cmp = (a, b) => b.Stamp.CompareTo(a.Stamp);
            else if (string.Equals(mode, "Kind", StringComparison.OrdinalIgnoreCase))
                cmp = (a, b) => { int k = string.Compare(a.Kind, b.Kind, StringComparison.OrdinalIgnoreCase); return k != 0 ? k : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture); };
            else
                cmp = (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);

            src.Sort(cmp);
            if (cfg.sortDescending) src.Reverse();

            if (string.Equals(mode, "Custom", StringComparison.OrdinalIgnoreCase) && cfg.order.Count > 0)
            {
                var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < cfg.order.Count; i++) rank[cfg.order[i]] = i;
                src.Sort((a, b) =>
                {
                    bool ha = rank.TryGetValue(TileLayoutEngine.PosKey(a), out int ra);
                    bool hb = rank.TryGetValue(TileLayoutEngine.PosKey(b), out int rb);
                    if (ha && hb) return ra.CompareTo(rb);
                    if (ha) return -1;
                    if (hb) return 1;
                    return string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
                });
            }

            lock (dataLock) view = src;
            Relayout(allowNudge: true);

            // 错峰对角线波浪弹簧入场
            if (triggerEntrance && cfg.fluentMotion && cfg.entranceStagger)
            {
                for (int i = 0; i < src.Count && i < lay.CellCol.Length; i++)
                {
                    TileItem it = src[i];
                    it.EnterSpring.Snap(0f);
                    it.EnterSpring.Target = 1f;
                    float delay = Math.Min(0.42f, lay.CellCol[i] * 0.020f + lay.CellRow[i] * 0.035f);
                    it.EnterDelay = delay;
                    it.EnterStarted = delay <= 0.001f;
                }
            }

            if (invalidateAll) InvalidateAllCards();
            if (groupPopup != null)
            {
                TileItem activeGrp = FindGroupTile(groupPopup.GroupId);
                if (activeGrp != null) groupPopup.RefreshMembers(activeGrp);
                else CloseGroupPopup();
            }
            MarkDirtyAll();
            Wake(700);
        }

        private void SortFolderMembers(TileItem folderTile)
        {
            if (folderTile == null || folderTile.GroupMembers == null || folderTile.GroupMembers.Count <= 1) return;
            string key = TileLayoutEngine.PosKey(folderTile);
            TileGroupConfig orderCfg = cfg.groups?.Find(g => string.Equals(g.id, key, StringComparison.OrdinalIgnoreCase));
            if (orderCfg != null && orderCfg.items != null && orderCfg.items.Count > 0)
            {
                var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < orderCfg.items.Count; i++)
                    if (!string.IsNullOrEmpty(orderCfg.items[i]) && !rank.ContainsKey(orderCfg.items[i]))
                        rank[orderCfg.items[i]] = i;

                folderTile.GroupMembers.Sort((a, b) =>
                {
                    bool ha = rank.TryGetValue(TileLayoutEngine.PosKey(a), out int ra);
                    bool hb = rank.TryGetValue(TileLayoutEngine.PosKey(b), out int rb);
                    if (ha && hb) return ra.CompareTo(rb);
                    if (ha) return -1;
                    if (hb) return 1;
                    return string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
                });
            }
            else
            {
                folderTile.GroupMembers.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));
            }
        }

        private static string KindOf(string p)
        {
            if (Directory.Exists(p)) return "folder";
            string ext = Path.GetExtension(p).ToLowerInvariant();
            if (ext == ".lnk") return "lnk";
            if (ext == ".url") return "url";
            if (ext == ".exe") return "exe";
            return "file";
        }

        private static readonly string[] CoverExts = { ".jpg", ".jpeg", ".png", ".bmp", ".gif" };

        private static string ArtKey(TileItem it)
        {
            if (!string.IsNullOrEmpty(it.SteamId)) return "app_" + it.SteamId;
            string n = it.Name ?? "item";
            var sb = new StringBuilder();
            char[] bad = Path.GetInvalidFileNameChars();
            foreach (char c in n) sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            return "name_" + sb;
        }

        private static string FindCustomCover(TileItem it)
        {
            try
            {
                string key = ArtKey(it);
                foreach (string ext in CoverExts)
                {
                    string p = Path.Combine(Config.CustomCoverDir, key + ext);
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            return null;
        }

        private static void DeleteCustomCoverFiles(TileItem it)
        {
            try
            {
                string key = ArtKey(it);
                foreach (string ext in CoverExts)
                {
                    string p = Path.Combine(Config.CustomCoverDir, key + ext);
                    if (File.Exists(p)) File.Delete(p);
                }
            }
            catch { }
        }

        private static string ResolveLocalArt(TileItem it)
        {
            string custom = FindCustomCover(it);
            if (custom != null) return custom;
            if (it.SteamId != null) return SteamArt.LocalPortrait(it.SteamId) ?? SteamArt.CachedPortrait(it.SteamId);
            return SteamArt.FindCustomCoverInDir(it.Path, it.Name);
        }

        // ================================================================
        //  鼠标交互与拖拽
        // ================================================================

        private Point MouseClient()
        {
            if (Native.GetCursorPos(out Native.POINT p))
            {
                Native.ScreenToClient(Handle, ref p);
                return new Point(p.X, p.Y);
            }
            return Point.Empty;
        }

        private void HandleMouseMove(Point pt, bool leftDown)
        {
            if (!trackingLeave)
            {
                var tme = new Native.TRACKMOUSEEVENT
                {
                    cbSize = Marshal.SizeOf(typeof(Native.TRACKMOUSEEVENT)),
                    dwFlags = Native.TME_LEAVE,
                    hwndTrack = Handle
                };
                if (Native.TrackMouseEvent(ref tme)) trackingLeave = true;
            }

            if (dragging)
            {
                if (!leftDown) { EndDrag(true); return; }
                dragPos = pt;

                // 即时零延迟驱动独立拖拽悬浮层（封面卡 0.05ms 纯 GPU 跟手，亚克力卡 <0.8ms 实时采样）
                List<TileItem> dsnap;
                lock (dataLock) dsnap = view;
                if (dragPreviewWin != null && !dragPreviewWin.IsDisposed && dragIndex >= 0 && dragIndex < dsnap.Count)
                {
                    dragPreviewWin.UpdateDrag(renderer, dsnap[dragIndex], PointToScreen(pt), DragOverTrash(),
                        cfg, lay, wallpaperBlurSat, accent, shadowCol, fromClock: false);
                }

                UpdateMergeCandidate(dsnap, pt);

                int hoverCard = lay.IndexAt(pt, scroll);
                if (hoverCard != dragHoverCard)
                {
                    dragHoverCard = hoverCard;
                    dropDwellStart = Clock.NowMs;
                }

                if (cfg.autoArrange)
                {
                    int pi = lay.InsertIndexAt(pt, scroll, dsnap.Count);
                    if (pi != pendDropIndex) { pendDropIndex = pi; dropDwellStart = Clock.NowMs; }
                    ApplyPendingDrop(false);
                }
                else
                {
                    lay.CellAt(pt, scroll, lay.ObstacleRects(cfg, CurrentDeskInfoRect()), out int c, out int r);
                    if (c != pendDropCol || r != pendDropRow) { pendDropCol = c; pendDropRow = r; dropDwellStart = Clock.NowMs; }
                    ApplyPendingDrop(false);
                }
                Wake(420);
                return;
            }

            int btn = 0;
            if (cfg.showControlButton)
            {
                if (!lay.CtrlRect.IsEmpty && lay.CtrlRect.Contains(pt)) btn = 2;
                else if (!lay.TrashRect.IsEmpty && lay.TrashRect.Contains(pt)) btn = 1;
            }
            if (btn != hotButton) { hotButton = btn; Wake(280); }

            if (btn != 0)
            {
                if (hoverIndex != -1) { hoverIndex = -1; Wake(350); }
                Cursor = Cursors.Hand;
                return;
            }

            if (edgeArmed && leftDown)
            {
                if (pressAt.X - pt.X >= SwipeDist)
                {
                    edgeArmed = false;
                    try { Native.ReleaseCapture(); } catch { }
                    Native.OpenNotificationCenter();
                }
                return;
            }

            if (pressCandidate && pressIndex >= 0 && leftDown)
            {
                if (Math.Abs(pt.X - pressAt.X) > TapSlop || Math.Abs(pt.Y - pressAt.Y) > TapSlop)
                {
                    StartDrag(pressIndex, pt);
                    return;
                }
            }

            int hit = lay.IndexAt(pt, scroll);
            if (hit != hoverIndex)
            {
                hoverIndex = hit;
                Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
                Wake(450);
            }

            // 更新当前悬停卡的指针归一化局部坐标（用于镜面扫光与 Reveal 边框追踪）
            if (hit >= 0 && cfg.hoverSpecular)
            {
                List<TileItem> snap;
                lock (dataLock) snap = view;
                if (hit < snap.Count)
                {
                    TileItem it = snap[hit];
                    Rectangle cr = lay.CardRect(hit, scroll);
                    if (cr.Width > 0 && cr.Height > 0)
                    {
                        float nx = ClampF((pt.X - cr.X) / (float)cr.Width * 2f - 1f, -1f, 1f);
                        float ny = ClampF((pt.Y - cr.Y) / (float)cr.Height * 2f - 1f, -1f, 1f);
                        if (Math.Abs(nx - it.PointerX) > 0.035f || Math.Abs(ny - it.PointerY) > 0.035f)
                        {
                            it.PointerX = nx;
                            it.PointerY = ny;
                            it.PointerInside = true;
                            MarkDirty(AnimatedTileBounds(it, hit));
                            Wake(220);
                        }
                    }
                }
            }
        }

        private void ClearHover()
        {
            trackingLeave = false;
            if (hoverIndex != -1) { hoverIndex = -1; Cursor = Cursors.Default; Wake(450); }
            if (hotButton != 0) { hotButton = 0; Wake(280); }
        }

        private void StartDrag(int index, Point pt)
        {
            CloseGroupPopup();
            dragging = true;
            dragIndex = index;
            dragPos = pt;
            selIndex = -1;
            hoverIndex = -1;
            mergeCandidate = -1;
            mergeTarget = -1;
            dragHoverCard = -1;
            swapLockedCard = -1;
            mergeDwellStart = Clock.NowMs;

            if (cfg.autoArrange)
            {
                dropIndex = lay.InsertIndexAt(pt, scroll, ViewCount());
                pendDropIndex = dropIndex;
                RebuildDragPreview();
            }
            else
            {
                dragPreview = null;
                dragFromCol = index < lay.CellCol.Length ? lay.CellCol[index] : 0;
                dragFromRow = index < lay.CellRow.Length ? lay.CellRow[index] : 0;
                lay.CellAt(pt, scroll, lay.ObstacleRects(cfg, CurrentDeskInfoRect()), out dropCol, out dropRow);
                pendDropCol = dropCol; pendDropRow = dropRow;
                freeSwapIndex = -1;
            }

            Cursor = Cursors.SizeAll;
            try { Native.SetCapture(Handle); } catch { }

            // 隐藏主画布上被拖起的原卡并启动独立拖拽浮层
            List<TileItem> snap;
            lock (dataLock) snap = view;
            if (index >= 0 && index < snap.Count)
            {
                MarkDirty(AnimatedTileBounds(snap[index], index));
                if (dragPreviewWin == null || dragPreviewWin.IsDisposed) dragPreviewWin = new DragPreviewWindow();
                dragPreviewWin.Begin(renderer, snap[index], cfg, lay, accent, shadowCol, windowed, Handle);
                dragPreviewWin.UpdateDrag(renderer, snap[index], PointToScreen(pt), false,
                    cfg, lay, wallpaperBlurSat, accent, shadowCol, fromClock: true);
            }
            MarkDirty(Rectangle.Inflate(lay.TrashRect, (int)(16 * scale), (int)(16 * scale)));
            Wake(600);
        }

        /// <summary>
        /// 判定拖拽中心合并候选：单卡停在已有分组中心 74% 区满 120ms、或普通卡中心 64% 区满 240ms 即亮起合并光环；
        /// 若某张目标卡已触发换位/挤位（swapLockedCard），则不再对其判定分组动作，直至光标完全移开该卡片或切换到别的卡片后才重新判定。
        /// </summary>
        private void UpdateMergeCandidate(List<TileItem> snap, Point pt)
        {
            if (!dragging || DragOverTrash() || dragIndex < 0 || dragIndex >= snap.Count || snap[dragIndex].IsGroup)
            {
                mergeCandidate = -1;
                mergeTarget = -1;
                return;
            }

            int mc = cfg.autoArrange
                ? lay.CoreMergeTargetAt(pt, scroll, dragIndex, snap, dragPreview)
                : lay.CoreMergeTargetAt(pt, scroll, dragIndex, snap, null, freeSwapIndex, dragFromCol, dragFromRow);

            // 若目标卡已通过换位等待时间进入换位态，持续免疫该卡的分组判定，
            // 直到光标完全离开该卡（含其原格与换位后的视觉格）或切到另一张卡片后才重新判定
            if (swapLockedCard >= 0)
            {
                if (mc == swapLockedCard)
                {
                    mergeCandidate = -1;
                    mergeTarget = -1;
                    return;
                }
                if (!PointNearCard(pt, swapLockedCard))
                {
                    swapLockedCard = -1;
                }
            }

            if (mc < 0 || mc >= snap.Count)
            {
                mergeCandidate = -1;
                mergeTarget = -1;
                return;
            }

            if (mc != mergeCandidate)
            {
                mergeCandidate = mc;
                mergeDwellStart = Clock.NowMs;
                mergeTarget = -1;
            }
            else
            {
                int needMs = snap[mc].IsGroup ? MergeDwellAddGroupMs : MergeDwellNewGroupMs;
                if (Clock.Passed(mergeDwellStart, needMs))
                    mergeTarget = mc;
            }
        }

        /// <summary>判断光标是否仍在指定卡片的原静态格或当前换位/挤位后的视觉格范围内。</summary>
        private bool PointNearCard(Point pt, int idx)
        {
            if (idx < 0) return false;
            Rectangle origR = lay.CardRect(idx, scroll);
            if (!origR.IsEmpty && origR.Contains(pt)) return true;
            if (cfg.autoArrange && dragPreview != null)
            {
                int slot = Array.IndexOf(dragPreview, idx);
                if (slot >= 0 && lay.Cols > 0)
                {
                    Rectangle visR = lay.CellRect(slot % lay.Cols, slot / lay.Cols, scroll);
                    if (!visR.IsEmpty && visR.Contains(pt)) return true;
                }
            }
            else if (!cfg.autoArrange && idx == freeSwapIndex && dragFromCol >= 0 && dragFromRow >= 0)
            {
                Rectangle visR = lay.CellRect(dragFromCol, dragFromRow, scroll);
                if (!visR.IsEmpty && visR.Contains(pt)) return true;
            }
            return false;
        }

        private void ApplyPendingDrop(bool force)
        {
            if (!dragging) return;
            // 鼠标位于目标卡中心合并核心区时，锁住目标卡并重置换位计时，彻底防止目标卡提前逃跑让位！
            if (!force && (mergeCandidate >= 0 || mergeTarget >= 0))
            {
                freeSwapIndex = -1;
                dropDwellStart = Clock.NowMs;
                return;
            }

            if (cfg.autoArrange)
            {
                bool swapOk = force || Clock.Passed(dropDwellStart, SwapDwellMs);
                if (swapOk)
                {
                    int prevDrop = dropIndex;
                    if (pendDropIndex >= 0) dropIndex = pendDropIndex;
                    if (!force && dropIndex != prevDrop && dragHoverCard >= 0 && dragHoverCard != dragIndex)
                        swapLockedCard = dragHoverCard;
                    RebuildDragPreview();
                }
            }
            else
            {
                bool hasOccupant = pendDropCol >= 0 &&
                    lay.CellOwner.TryGetValue(TileLayoutEngine.CellKey(pendDropCol, pendDropRow), out int own) &&
                    own != dragIndex;
                int needMs = hasOccupant ? SwapDwellMs : DropDwellEmptyMs;
                bool dwellOk = force || Clock.Passed(dropDwellStart, needMs);

                if (dwellOk)
                {
                    if (pendDropCol >= 0) { dropCol = pendDropCol; dropRow = pendDropRow; }
                    freeSwapIndex = (dropCol >= 0 && lay.CellOwner.TryGetValue(TileLayoutEngine.CellKey(dropCol, dropRow), out int curOwn) &&
                                     curOwn != dragIndex) ? curOwn : -1;
                    if (!force && freeSwapIndex >= 0)
                        swapLockedCard = freeSwapIndex;
                }
                else if (hasOccupant)
                {
                    // 在目标卡边缘尚未停够 SwapDwellMs 之前，不提前触发换位预览
                    freeSwapIndex = -1;
                }
            }
        }

        private void RebuildDragPreview()
        {
            int n = ViewCount();
            if (n <= 0 || dragIndex < 0 || dragIndex >= n) { dragPreview = null; return; }
            var seq = new List<int>(n);
            for (int i = 0; i < n; i++) if (i != dragIndex) seq.Add(i);
            int ins = Math.Max(0, Math.Min(seq.Count, dragIndex < dropIndex ? dropIndex - 1 : dropIndex));
            seq.Insert(ins, dragIndex);
            dragPreview = seq.ToArray();
        }

        private void DropCell(out int col, out int row)
        {
            col = dropCol; row = dropRow;
            if (col < 0 || row < 0)
            {
                if (dragIndex >= 0 && dragIndex < lay.CellCol.Length) { col = lay.CellCol[dragIndex]; row = lay.CellRow[dragIndex]; }
                else lay.CellAt(dragPos, scroll, lay.ObstacleRects(cfg, CurrentDeskInfoRect()), out col, out row);
            }
        }

        private bool DragOverTrash() => dragging && !lay.TrashRect.IsEmpty && Rectangle.Inflate(lay.TrashRect, (int)(10 * scale), (int)(10 * scale)).Contains(dragPos);

        private void EndDrag(bool commit)
        {
            int from = dragIndex;
            int mergedInto = mergeTarget;
            if (dragging && !DragOverTrash())
            {
                lay.CellAt(dragPos, scroll, lay.ObstacleRects(cfg, CurrentDeskInfoRect()), out pendDropCol, out pendDropRow);
                pendDropIndex = lay.InsertIndexAt(dragPos, scroll, ViewCount());
            }
            ApplyPendingDrop(true);
            int to = dropIndex;
            bool onTrash = DragOverTrash();

            List<TileItem> snap;
            lock (dataLock) snap = new List<TileItem>(view);

            TileItem movedItem = (from >= 0 && from < snap.Count) ? snap[from] : null;
            TileItem mergeTargetItem = (commit && !onTrash && mergedInto >= 0 && mergedInto < snap.Count &&
                mergedInto != from && movedItem != null && !movedItem.IsGroup) ? snap[mergedInto] : null;

            // 让被拖卡片从光标位置优雅弹簧滑入最终落位（合并进组时不需要滑回）
            if (movedItem != null && !onTrash && mergeTargetItem == null)
            {
                lay.CellAtF(dragPos, scroll, out float fc, out float fr);
                movedItem.PosSpring.Snap(fc, fr);
                movedItem.PosSpringInit = true;
            }

            bool freeMoved = false;
            List<TileItem> reordered = null;
            if (commit && movedItem != null && !onTrash && mergeTargetItem == null)
            {
                if (!cfg.autoArrange)
                {
                    DropCell(out int fc, out int fr);
                    if (lay.CellOwner.TryGetValue(TileLayoutEngine.CellKey(fc, fr), out int other) &&
                        other >= 0 && other < snap.Count && other != from)
                    {
                        snap[other].CellCol = lay.CellCol[from];
                        snap[other].CellRow = lay.CellRow[from];
                    }
                    movedItem.CellCol = fc;
                    movedItem.CellRow = fr;
                    freeMoved = true;
                    Relayout(allowNudge: false);
                    TileLayoutEngine.SavePositions(cfg, snap, lay.CellCol, lay.CellRow);
                }
                else if (to >= 0 && !(to == from || to == from + 1))
                {
                    snap.RemoveAt(from);
                    int ins = Math.Max(0, Math.Min(snap.Count, to > from ? to - 1 : to));
                    snap.Insert(ins, movedItem);
                    reordered = snap;
                }
            }

            dragging = false; dragIndex = -1; dropIndex = -1; dragPreview = null;
            dropCol = -1; dropRow = -1; freeSwapIndex = -1;
            mergeCandidate = -1; mergeTarget = -1; dragHoverCard = -1; swapLockedCard = -1;
            pressCandidate = false; pressIndex = -1;
            Cursor = Cursors.Default;
            try { Native.ReleaseCapture(); } catch { }

            if (mergeTargetItem != null)
            {
                MergeTileIntoTarget(movedItem, mergeTargetItem, mergedInto);
            }
            else if (reordered != null)
            {
                cfg.order = new List<string>();
                foreach (TileItem it in reordered) cfg.order.Add(TileLayoutEngine.PosKey(it));
                cfg.sortMode = "Custom";
                cfg.sortDescending = false;
                // 传 invalidateAll: false 保留未换位卡片及封面卡缓存，仅同步重烤真正换了格子的无封面亚克力卡
                ApplyFilter(triggerEntrance: false, invalidateAll: false);
                SyncMovedAcrylicCards(Clock.Now);
                cfg.Save();
            }
            else if (freeMoved)
            {
                SyncMovedAcrylicCards(Clock.Now);
                cfg.Save();
            }
            else if (movedItem != null && !onTrash)
            {
                // 取消/拖回原位时，把拖拽期间曾让位重烤过的其他亚克力卡也立即同步烤回原格背景
                SyncMovedAcrylicCards(Clock.Now);
            }

            dragPreviewWin?.End();

            MarkDirty(Rectangle.Inflate(lay.TrashRect, (int)(16 * scale), (int)(16 * scale)));
            Wake(550);

            if (commit && onTrash && movedItem != null)
            {
                DeleteTileToRecycleBin(movedItem, null);
            }
        }

        // ================================================================
        //  真实桌面文件夹分组操作（直接同步桌面真实文件夹，与 Windows 原生桌面完全一致）
        // ================================================================

        private static string UserDesktopDir() =>
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        /// <summary>
        /// 一次性无损迁移：若 config.json 中存在旧版虚拟分组（id 非现有桌面文件夹名，且其 items 仍在桌面根目录），
        /// 自动在用户桌面创建真实文件夹并迁入对应文件，保留原网格位置与组内排序，使所有分组与桌面完全对齐。
        /// </summary>
        private void MigrateLegacyVirtualGroups()
        {
            if (cfg.groups == null || cfg.groups.Count == 0) return;

            string userDesk = UserDesktopDir();
            string pubDesk = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            var searchDirs = new List<string>();
            if (!string.IsNullOrEmpty(userDesk) && Directory.Exists(userDesk)) searchDirs.Add(userDesk);
            if (!string.IsNullOrEmpty(pubDesk) && Directory.Exists(pubDesk)) searchDirs.Add(pubDesk);
            foreach (string ex in cfg.extraFolders)
                if (!string.IsNullOrEmpty(ex) && Directory.Exists(ex)) searchDirs.Add(ex);

            bool changed = false;
            var keep = new List<TileGroupConfig>(cfg.groups.Count);

            foreach (TileGroupConfig g in cfg.groups)
            {
                if (g == null || string.IsNullOrWhiteSpace(g.id)) { changed = true; continue; }

                // 已是对应桌面真实文件夹的排序记录，直接保留
                bool isExistingFolder = false;
                foreach (string d in searchDirs)
                {
                    if (Directory.Exists(Path.Combine(d, g.id))) { isExistingFolder = true; break; }
                }
                if (isExistingFolder)
                {
                    keep.Add(g);
                    continue;
                }

                // 收集旧虚拟分组中当前仍在桌面根目录的真实条目
                var toMove = new List<string>();
                if (g.items != null)
                {
                    foreach (string fn in g.items)
                    {
                        if (string.IsNullOrWhiteSpace(fn)) continue;
                        foreach (string d in searchDirs)
                        {
                            string full = Path.Combine(d, fn);
                            if (File.Exists(full) || Directory.Exists(full))
                            {
                                toMove.Add(full);
                                break;
                            }
                        }
                    }
                }

                if (toMove.Count == 0)
                {
                    changed = true;
                    continue;
                }

                // 清理非法文件名字符后在用户桌面创建真实文件夹
                string rawName = string.IsNullOrWhiteSpace(g.name) ? "新建文件夹" : g.name.Trim();
                foreach (char bad in Path.GetInvalidFileNameChars()) rawName = rawName.Replace(bad, '_');
                if (string.IsNullOrWhiteSpace(rawName)) rawName = "新建文件夹";

                string newDir = UniquePathInDir(userDesk, rawName, "", true);
                try { Directory.CreateDirectory(newDir); }
                catch (Exception ex)
                {
                    Config.Log($"迁移旧虚拟分组「{rawName}」建目录失败: {ex.Message}");
                    continue;
                }

                var movedNames = new List<string>(toMove.Count);
                foreach (string src in toMove)
                {
                    if (MoveEntryToDir(src, newDir, out string dst, out _))
                        movedNames.Add(Path.GetFileName(dst));
                }

                if (movedNames.Count == 0)
                {
                    TryDeleteEmptyFolder(newDir);
                    changed = true;
                    continue;
                }

                string folderKey = Path.GetFileName(newDir);
                string legacyKey = "group:" + g.id;
                RenameConfigKey(legacyKey, folderKey);

                keep.Add(new TileGroupConfig { id = folderKey, name = folderKey, items = movedNames });
                changed = true;
                Config.Log($"已将旧虚拟分组「{g.name}」自动迁移为真实桌面文件夹: {newDir} ({movedNames.Count} 项)");
            }

            if (changed)
            {
                cfg.groups = keep;
                cfg.Save();
            }
        }

        private static string UniquePathInDir(string dir, string baseName, string ext, bool isDir)
        {
            string candidate = Path.Combine(dir, baseName + ext);
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            for (int n = 2; n < 500; n++)
            {
                string next = Path.Combine(dir, $"{baseName} ({n}){ext}");
                if (!File.Exists(next) && !Directory.Exists(next)) return next;
            }
            return Path.Combine(dir, $"{baseName}_{Guid.NewGuid().ToString("N").Substring(0, 4)}{ext}");
        }

        private bool MoveEntryToDir(string srcPath, string destDir, out string movedPath, out string error)
        {
            movedPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(srcPath) || string.IsNullOrWhiteSpace(destDir)) { error = "路径无效。"; return false; }
            bool isDir = Directory.Exists(srcPath);
            if (!isDir && !File.Exists(srcPath)) { error = "源文件不存在。"; return false; }

            try { if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir); }
            catch (Exception ex) { error = ex.Message; return false; }

            string srcParent = Path.GetDirectoryName(srcPath) ?? "";
            if (string.Equals(srcParent.TrimEnd('\\'), destDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                movedPath = srcPath;
                return true;
            }

            string baseName = isDir ? Path.GetFileName(srcPath) : Path.GetFileNameWithoutExtension(srcPath);
            string ext = isDir ? "" : (Path.GetExtension(srcPath) ?? "");
            string destPath = UniquePathInDir(destDir, baseName, ext, isDir);

            try
            {
                if (isDir) Directory.Move(srcPath, destPath);
                else File.Move(srcPath, destPath);
                movedPath = destPath;
                return true;
            }
            catch (Exception ex)
            {
                // 跨卷或源在公共桌面需要提权时，自动回退到 Windows Shell FO_MOVE（触发原生 UAC 且支持撤销）
                if (Native.ShellMove(Handle, srcPath, destPath) && (File.Exists(destPath) || Directory.Exists(destPath)))
                {
                    movedPath = destPath;
                    return true;
                }
                error = ex.Message;
                return false;
            }
        }

        private static bool IsFolderEffectivelyEmpty(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return true;
            try
            {
                foreach (string entry in Directory.GetFileSystemEntries(dir))
                {
                    string name = Path.GetFileName(entry);
                    if (!string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }

        private void TryDeleteEmptyFolder(string dir)
        {
            if (!IsFolderEffectivelyEmpty(dir)) return;
            try
            {
                string ini = Path.Combine(dir, "desktop.ini");
                if (File.Exists(ini))
                {
                    try { File.SetAttributes(ini, FileAttributes.Normal); File.Delete(ini); } catch { }
                }
                Directory.Delete(dir, false);
            }
            catch
            {
                try { Native.SendToRecycleBin(Handle, dir); } catch { }
            }
        }

        private void SetPositionKey(string key, int col, int row)
        {
            if (string.IsNullOrEmpty(key) || col < 0 || row < 0) return;
            cfg.positions.RemoveAll(p =>
            {
                int bar = p.IndexOf('|');
                return bar > 0 && string.Equals(p.Substring(0, bar), key, StringComparison.OrdinalIgnoreCase);
            });
            cfg.positions.Add($"{key}|{col}|{row}");
        }

        private void RenameConfigKey(string oldKey, string newKey)
        {
            if (string.IsNullOrEmpty(oldKey) || string.IsNullOrEmpty(newKey)) return;
            for (int i = 0; i < cfg.positions.Count; i++)
            {
                int bar = cfg.positions[i].IndexOf('|');
                if (bar > 0 && string.Equals(cfg.positions[i].Substring(0, bar), oldKey, StringComparison.OrdinalIgnoreCase))
                {
                    cfg.positions[i] = newKey + cfg.positions[i].Substring(bar);
                    break;
                }
            }
            for (int i = 0; i < cfg.order.Count; i++)
            {
                if (string.Equals(cfg.order[i], oldKey, StringComparison.OrdinalIgnoreCase))
                    cfg.order[i] = newKey;
            }
            if (cfg.groups != null)
            {
                foreach (var g in cfg.groups)
                {
                    if (g == null) continue;
                    if (string.Equals(g.id, oldKey, StringComparison.OrdinalIgnoreCase)) g.id = newKey;
                    if (g.items != null)
                    {
                        for (int k = 0; k < g.items.Count; k++)
                            if (string.Equals(g.items[k], oldKey, StringComparison.OrdinalIgnoreCase))
                                g.items[k] = newKey;
                    }
                }
            }
        }

        private void MergeTileIntoTarget(TileItem dragged, TileItem target, int targetViewIdx)
        {
            if (dragged == null || target == null || dragged.IsGroup) return;
            if (string.Equals(dragged.Path, target.Path, StringComparison.OrdinalIgnoreCase)) return;

            int targetCol = targetViewIdx >= 0 && targetViewIdx < lay.CellCol.Length ? lay.CellCol[targetViewIdx] : target.CellCol;
            int targetRow = targetViewIdx >= 0 && targetViewIdx < lay.CellRow.Length ? lay.CellRow[targetViewIdx] : target.CellRow;
            string draggedKey = TileLayoutEngine.PosKey(dragged);

            if (target.IsGroup && Directory.Exists(target.Path))
            {
                if (!MoveEntryToDir(dragged.Path, target.Path, out _, out string err))
                {
                    MessageBox.Show($"无法将「{dragged.Name}」移入文件夹「{target.Name}」：\n{err}",
                        "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                target.LaunchAnim = 0.85f;
                cfg.positions.RemoveAll(p => p.StartsWith(draggedKey + "|", StringComparison.OrdinalIgnoreCase));
                cfg.Save();
                RefreshItems();
                return;
            }

            // 两张普通卡片合体：直接在用户桌面新建真实文件夹并将两张卡片移入
            string desktop = UserDesktopDir();
            string baseName = (dragged.SteamId != null && target.SteamId != null) ? "游戏合集" : "新建文件夹";
            string newDir = UniquePathInDir(desktop, baseName, "", true);

            try { Directory.CreateDirectory(newDir); }
            catch (Exception ex)
            {
                MessageBox.Show("创建桌面文件夹失败：" + ex.Message, "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool ok1 = MoveEntryToDir(target.Path, newDir, out _, out string err1);
            bool ok2 = MoveEntryToDir(dragged.Path, newDir, out _, out string err2);
            if (!ok1 && !ok2)
            {
                TryDeleteEmptyFolder(newDir);
                MessageBox.Show($"合并文件夹失败：\n{err1 ?? err2}", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string folderKey = Path.GetFileName(newDir);
            string targetKey = TileLayoutEngine.PosKey(target);
            if (!cfg.autoArrange && targetCol >= 0 && targetRow >= 0)
            {
                SetPositionKey(folderKey, targetCol, targetRow);
            }
            else if (cfg.autoArrange && string.Equals(cfg.sortMode, "Custom", StringComparison.OrdinalIgnoreCase))
            {
                int idx = cfg.order.FindIndex(x => string.Equals(x, targetKey, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) cfg.order[idx] = folderKey;
                cfg.order.RemoveAll(x => string.Equals(x, draggedKey, StringComparison.OrdinalIgnoreCase));
            }
            cfg.Save();
            RefreshItems();
        }

        public void OpenGroupPopup(int viewIndex)
        {
            TileItem grp;
            lock (dataLock)
            {
                if (viewIndex < 0 || viewIndex >= view.Count) return;
                grp = view[viewIndex];
            }
            if (grp == null || !grp.IsGroup) return;

            Rectangle cardR = lay.CardRect(viewIndex, scroll);
            Point anchorScreen = PointToScreen(new Point(cardR.X + cardR.Width / 2, cardR.Y + cardR.Height / 2));

            try
            {
                CloseGroupPopup();
                WpfHost.EnsureApplication();
                groupPopup = new GroupPopupWindow(this, grp, anchorScreen, accent);
                groupPopup.Closed += (s, e) => { if (ReferenceEquals(groupPopup, s)) groupPopup = null; };
                groupPopup.ShowPopup();
            }
            catch (Exception ex) { Config.Log("打开分组浮层失败: " + ex.Message); }
        }

        public void CloseGroupPopup()
        {
            var gp = groupPopup;
            groupPopup = null;
            if (gp != null)
            {
                try { gp.SafeClose(); } catch { }
            }
        }

        public void RenameGroup(string groupId, string newName)
        {
            if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(newName) || !Directory.Exists(groupId)) return;
            string clean = newName.Trim();
            if (clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                MessageBox.Show("文件夹名称包含非法字符。", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string parent = Path.GetDirectoryName(groupId);
            string oldKey = Path.GetFileName(groupId);
            if (string.Equals(oldKey, clean, StringComparison.Ordinal)) return;

            string newDir = Path.Combine(parent, clean);
            if (!string.Equals(groupId, newDir, StringComparison.OrdinalIgnoreCase) &&
                (Directory.Exists(newDir) || File.Exists(newDir)))
            {
                MessageBox.Show("桌面已存在同名文件夹或文件。", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                Directory.Move(groupId, newDir);
            }
            catch (Exception ex)
            {
                if (!Native.ShellMove(Handle, groupId, newDir) || !Directory.Exists(newDir))
                {
                    MessageBox.Show("重命名文件夹失败：" + ex.Message, "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            RenameConfigKey(oldKey, clean);
            cfg.Save();

            TileItem curGrp = FindGroupTile(groupId);
            if (curGrp != null)
            {
                curGrp.Path = newDir;
                curGrp.GroupId = newDir;
                curGrp.Name = clean;
                curGrp.FittedLabel = null;
                curGrp.DropCache();
            }
            groupPopup?.UpdateGroupId(newDir);
            RefreshItems();
        }

        public void DissolveGroup(string groupId)
        {
            if (string.IsNullOrWhiteSpace(groupId) || !Directory.Exists(groupId)) return;
            CloseGroupPopup();

            int oldCol = -1, oldRow = -1;
            TileItem curGrp = FindGroupTile(groupId);
            if (curGrp != null) { oldCol = curGrp.CellCol; oldRow = curGrp.CellRow; }

            string desktop = UserDesktopDir();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(groupId); }
            catch (Exception ex)
            {
                MessageBox.Show("读取文件夹失败：" + ex.Message, "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool inheritedSlot = false;
            int failCount = 0;
            foreach (string entry in entries)
            {
                string fn = Path.GetFileName(entry);
                if (string.Equals(fn, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                if (MoveEntryToDir(entry, desktop, out string movedPath, out _))
                {
                    if (!inheritedSlot && !cfg.autoArrange && oldCol >= 0 && oldRow >= 0 && !string.IsNullOrEmpty(movedPath))
                    {
                        SetPositionKey(Path.GetFileName(movedPath), oldCol, oldRow);
                        inheritedSlot = true;
                    }
                }
                else
                {
                    failCount++;
                }
            }

            if (failCount == 0) TryDeleteEmptyFolder(groupId);
            else MessageBox.Show($"有 {failCount} 个项目未能移回桌面，已保留原文件夹。", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            string oldKey = Path.GetFileName(groupId);
            cfg.groups?.RemoveAll(g => string.Equals(g.id, oldKey, StringComparison.OrdinalIgnoreCase));
            cfg.Save();
            RefreshItems();
        }

        public void RemoveFromGroup(string groupId, TileItem member, Point? dropScreenPt)
        {
            if (string.IsNullOrWhiteSpace(groupId) || member == null) return;
            string desktop = UserDesktopDir();
            if (!MoveEntryToDir(member.Path, desktop, out string movedPath, out string err))
            {
                MessageBox.Show($"无法将「{member.Name}」移回桌面：\n{err}", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // 若是从分组浮窗直接拖到桌面某空格子松手（自由排列），把该文件落到对应格子
            if (dropScreenPt.HasValue && !cfg.autoArrange && !string.IsNullOrEmpty(movedPath))
            {
                Point clientPt = PointToClient(dropScreenPt.Value);
                lay.CellAt(clientPt, scroll, lay.ObstacleRects(cfg, CurrentDeskInfoRect()), out int dc, out int dr);
                if (!lay.CellOwner.ContainsKey(TileLayoutEngine.CellKey(dc, dr)))
                    SetPositionKey(Path.GetFileName(movedPath), dc, dr);
            }

            // 文件夹完全清空（0 项）时自动删除空文件夹并收起浮窗
            bool becameEmpty = IsFolderEffectivelyEmpty(groupId);
            if (becameEmpty)
            {
                TryDeleteEmptyFolder(groupId);
                string oldKey = Path.GetFileName(groupId);
                cfg.groups?.RemoveAll(g => string.Equals(g.id, oldKey, StringComparison.OrdinalIgnoreCase));
                CloseGroupPopup();
            }

            cfg.Save();
            RefreshItems();
        }

        public void ReorderGroupMember(string groupId, int fromIdx, int toIdx)
        {
            if (string.IsNullOrWhiteSpace(groupId) || fromIdx == toIdx) return;
            TileItem curGrp = FindGroupTile(groupId);
            if (curGrp == null || curGrp.GroupMembers == null) return;
            if (fromIdx < 0 || fromIdx >= curGrp.GroupMembers.Count || toIdx < 0 || toIdx >= curGrp.GroupMembers.Count) return;

            TileItem moving = curGrp.GroupMembers[fromIdx];
            curGrp.GroupMembers.RemoveAt(fromIdx);
            curGrp.GroupMembers.Insert(toIdx, moving);

            if (cfg.groups == null) cfg.groups = new List<TileGroupConfig>();
            string folderKey = TileLayoutEngine.PosKey(curGrp);
            TileGroupConfig orderCfg = cfg.groups.Find(x => string.Equals(x.id, folderKey, StringComparison.OrdinalIgnoreCase));
            if (orderCfg == null)
            {
                orderCfg = new TileGroupConfig { id = folderKey, name = curGrp.Name };
                cfg.groups.Add(orderCfg);
            }
            orderCfg.items = new List<string>(curGrp.GroupMembers.Count);
            foreach (TileItem m in curGrp.GroupMembers)
                orderCfg.items.Add(TileLayoutEngine.PosKey(m));
            cfg.Save();

            curGrp.DropCache();
            SyncMovedAcrylicCards(Clock.Now);
            MarkDirtyAll();
            Wake(350);
            groupPopup?.RefreshMembers(curGrp);
        }

        private TileItem FindGroupTile(string groupId)
        {
            List<TileItem> cur;
            lock (dataLock) cur = view;
            foreach (var it in cur)
                if (it.IsGroup && string.Equals(it.GroupId, groupId, StringComparison.OrdinalIgnoreCase)) return it;
            return null;
        }

        /// <summary>同步重烤全部当前格子坐标与缓存坐标不一致的无封面亚克力卡，并在主画布立刻落盘一帧。</summary>
        private void SyncMovedAcrylicCards(double nowSec)
        {
            List<TileItem> cur;
            lock (dataLock) cur = view;
            Rectangle handoff = Rectangle.Empty;

            for (int i = 0; i < cur.Count && i < lay.CellCol.Length; i++)
            {
                TileItem it = cur[i];
                if (it == null) continue;
                bool cellChanged = it.Art == null && (it.CacheCol != lay.CellCol[i] || it.CacheRow != lay.CellRow[i] || it.CacheEpoch != cacheEpoch);
                if (cellChanged)
                {
                    try { renderer.BuildNormal(it, i, cfg, lay, wallpaperBlur, Left, Top, accent, shadowCol, cacheEpoch); }
                    catch { }
                    Rectangle b = AnimatedTileBounds(it, i);
                    handoff = handoff.IsEmpty ? b : Rectangle.Union(handoff, b);
                    Rectangle tr = lay.CardRect(i, scroll);
                    if (!tr.IsEmpty)
                    {
                        tr.Inflate(lay.ShadowPadPx + (int)(24 * scale), lay.ShadowPadPx + (int)(24 * scale));
                        handoff = Rectangle.Union(handoff, tr);
                    }
                }
            }
            if (!lastDropOutline.IsEmpty)
            {
                handoff = handoff.IsEmpty ? lastDropOutline : Rectangle.Union(handoff, lastDropOutline);
                lastDropOutline = Rectangle.Empty;
            }
            if (!handoff.IsEmpty)
            {
                handoff.Intersect(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height));
                if (handoff.Width > 0 && handoff.Height > 0) Render(handoff, nowSec);
            }
        }

        private void StartRipple(int index, Point pt)
        {
            List<TileItem> snap;
            lock (dataLock) snap = view;
            if (index < 0 || index >= snap.Count) return;
            Rectangle cr = lay.CardRect(index, scroll);
            TileItem it = snap[index];
            it.RippleX = pt.X - cr.X;
            it.RippleY = pt.Y - cr.Y;
            it.Ripple = 0.001f;
            Wake(500);
        }

        private void ZoomCards(int dir)
        {
            int step = Math.Max(2, (int)Math.Round(cfg.cardWidth * 0.03));
            int w = Math.Max(70, Math.Min(340, cfg.cardWidth + dir * step));
            if (w == cfg.cardWidth) return;
            cfg.cardWidth = w;
            cfg.cardHeight = (int)Math.Round(w * 1.5);
            RecomputeMetrics(true);
            ScheduleSave();
            Wake(450);
        }

        private int ViewCount() { lock (dataLock) return view.Count; }
        private void ScheduleSave() => saveDueMs = Clock.NowMs + 900;
        private static float ClampF(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);

        // ================================================================
        //  窗口层级管理（保留全部已验证 Win32 铁律）
        // ================================================================

        public bool ApplyWindowMode(string mode)
        {
            if (windowed) return false;
            string wanted = string.Equals(mode, "Desktop", StringComparison.OrdinalIgnoreCase) ? "Desktop" : "Bottom";
            cfg.windowMode = wanted;
            bool wasPinned = desktopParent != IntPtr.Zero;
            Unpin();

            bool appliedWanted = true;
            if (wanted == "Desktop")
            {
                IntPtr parent = DesktopHost.FindDesktopHost();
                if (parent != IntPtr.Zero && PinTo(parent))
                {
                    desktopParent = parent;
                    stickBottom = false;
                }
                else
                {
                    cfg.windowMode = "Bottom";
                    appliedWanted = false;
                }
            }

            if (string.Equals(cfg.windowMode, "Bottom", StringComparison.OrdinalIgnoreCase))
            {
                stickBottom = true;
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                if (Bounds != wa) Bounds = wa;
                if (wasPinned)
                {
                    // 从子窗口恢复为顶层分层窗口后，必须重置 Layered 表面与显示状态，防止画面残留为空
                    surface.Release();
                    Native.SetWindowPos(Handle, IntPtr.Zero, wa.X, wa.Y, wa.Width, wa.Height,
                        Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED | Native.SWP_SHOWWINDOW);
                }
                PlaceAboveDesktop();
            }

            if (!Visible) Visible = true;
            fadeLevel = 1f;
            fadeTarget = 1;
            MarkDirtyAll();
            Render(Rectangle.Empty, Clock.Now);
            Wake(400);
            return appliedWanted;
        }

        private void PlaceAboveDesktop()
        {
            IntPtr[] shells = DesktopHost.FindDesktopShellWindows();
            if (shells.Length == 0) return;

            uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOREDRAW;
            IntPtr np = (npWindow != null && !npWindow.IsDisposed && npWindow.IsHandleCreated) ? npWindow.Handle : IntPtr.Zero;
            IntPtr di = (deskInfo != null && !deskInfo.IsDisposed && deskInfo.IsHandleCreated) ? deskInfo.Handle : IntPtr.Zero;
            IntPtr sp = (specWindow != null && !specWindow.IsDisposed && specWindow.IsHandleCreated) ? specWindow.Handle : IntPtr.Zero;

            // 找出全部桌面壳层窗口（Progman / 顶层 WorkerW）中 Z 序最靠前的 topShell
            IntPtr topShell = IntPtr.Zero;
            Native.EnumWindows((h, lp) =>
            {
                for (int i = 0; i < shells.Length; i++)
                {
                    if (h == shells[i]) { topShell = h; return false; }
                }
                return true;
            }, IntPtr.Zero);
            if (topShell == IntPtr.Zero) topShell = shells[0];

            // 沿 GW_HWNDPREV 向上寻找紧贴 topShell 正上方、且不属于本进程且非 Topmost 的窗口 aboveAnchor：
            // 将本进程窗口链 [di, np, sp, Handle] 直接插在 aboveAnchor 正下方（即 topShell 正上方）。
            // 全程仅重排本进程自有窗口的 Z 序，永不依赖跨进程操作 explorer.exe 的 Progman，彻底根治掉到壁纸后面的问题！
            IntPtr aboveAnchor = IntPtr.Zero;
            IntPtr cur = Native.GetWindow(topShell, Native.GW_HWNDPREV);
            for (int guard = 0; guard < 200 && cur != IntPtr.Zero; guard++)
            {
                if (cur != Handle && cur != di && cur != np && cur != sp)
                {
                    int ex = Native.GetWindowLong(cur, Native.GWL_EXSTYLE);
                    if ((ex & Native.WS_EX_TOPMOST) == 0)
                    {
                        aboveAnchor = cur;
                        break;
                    }
                }
                cur = Native.GetWindow(cur, Native.GW_HWNDPREV);
            }

            var ownChain = new List<IntPtr>(4);
            if (di != IntPtr.Zero) ownChain.Add(di);
            if (np != IntPtr.Zero) ownChain.Add(np);
            if (sp != IntPtr.Zero) ownChain.Add(sp);
            ownChain.Add(Handle);

            placingZOrder = true;
            try
            {
                IntPtr prev = aboveAnchor != IntPtr.Zero ? aboveAnchor : Native.HWND_NOTOPMOST;
                for (int i = 0; i < ownChain.Count; i++)
                {
                    Native.SetWindowPos(ownChain[i], prev, 0, 0, 0, 0, flags);
                    prev = ownChain[i];
                }
            }
            finally { placingZOrder = false; }
        }

        private void KeepAboveDesktop()
        {
            if (windowed || !stickBottom) return;

            // 自愈 1：防止意外被系统隐藏或工作区尺寸切屏失同步
            if (!Visible)
            {
                Config.LogEvent("自愈: 检测到磁贴墙 Visible=False，已强制恢复显示");
                Visible = true;
                MarkDirtyAll();
                Wake(300);
            }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            if (wa.Width >= 200 && wa.Height >= 200 && Bounds != wa)
            {
                Config.LogEvent($"自愈: 工作区变化 {Bounds.Width}x{Bounds.Height} -> {wa.Width}x{wa.Height}");
                Bounds = wa;
                RecomputeMetrics(true);
                acrylicDirty = true;
                EnsureAcrylic(false);
                MarkDirtyAll();
                Wake(400);
            }

            IntPtr[] shells = DesktopHost.FindDesktopShellWindows();
            if (shells.Length == 0) return;

            // 自愈 2：检查是否所有桌面壳层窗口都在 Handle 之后（即 Handle 稳居所有壁纸/桌面层之上）
            int foundBelow = 0;
            IntPtr h = Native.GetWindow(Handle, Native.GW_HWNDNEXT);
            for (int i = 0; i < 500 && h != IntPtr.Zero; i++)
            {
                for (int k = 0; k < shells.Length; k++)
                {
                    if (h == shells[k]) { foundBelow++; break; }
                }
                if (foundBelow >= shells.Length) return;
                h = Native.GetWindow(h, Native.GW_HWNDNEXT);
            }
            Config.LogEvent($"Z序自愈: 磁贴墙未位于全部桌面壳层之上 (foundBelow={foundBelow}/{shells.Length})，已重新置回壁纸上方");
            PlaceAboveDesktop();
        }

        private void HookSystemEvents()
        {
            if (sysEventsHooked) return;
            try
            {
                SystemEvents.DisplaySettingsChanged += OnSystemDisplayChanged;
                SystemEvents.SessionSwitch += OnSystemSessionSwitch;
                SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
                sysEventsHooked = true;
            }
            catch { }
        }

        private void UnhookSystemEvents()
        {
            if (!sysEventsHooked) return;
            try
            {
                SystemEvents.DisplaySettingsChanged -= OnSystemDisplayChanged;
                SystemEvents.SessionSwitch -= OnSystemSessionSwitch;
                SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
            }
            catch { }
            sysEventsHooked = false;
        }

        private void OnSystemDisplayChanged(object sender, EventArgs e) => PostRecover("DisplaySettingsChanged");

        private void OnSystemSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect ||
                e.Reason == SessionSwitchReason.RemoteConnect)
                PostRecover("SessionSwitch:" + e.Reason);
        }

        private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) PostRecover("PowerResume");
        }

        private void PostRecover(string reason)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated)
                    BeginInvoke((MethodInvoker)delegate { RecoverDisplayAndZOrder(reason); });
            }
            catch { }
        }

        private void RecoverDisplayAndZOrder(string reason)
        {
            if (IsDisposed || !IsHandleCreated) return;
            Config.LogEvent($"系统事件恢复 ({reason}): Bounds={Bounds.Width}x{Bounds.Height} fade={fadeLevel:0.##}");
            if (!windowed && stickBottom)
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                if (wa.Width >= 200 && wa.Height >= 200 && Bounds != wa)
                {
                    Bounds = wa;
                    RecomputeMetrics(true);
                }
                if (!Visible) Visible = true;
                PlaceAboveDesktop();
            }
            acrylicDirty = true;
            EnsureAcrylic(false);
            MarkDirtyAll();
            Render(Rectangle.Empty, Clock.Now);
            Wake(500);
        }

        private bool PinTo(IntPtr parent)
        {
            try
            {
                int style0 = Native.GetWindowLong(Handle, Native.GWL_STYLE);
                Native.SetParent(Handle, parent);
                if (Native.GetParent(Handle) != parent) return false;
                Native.SetWindowLong(Handle, Native.GWL_STYLE, (style0 & ~Native.WS_POPUP) | Native.WS_CHILD);
                if (!Native.GetWindowRect(parent, out RECT pr) || pr.Width < 200 || pr.Height < 200) { Unpin(); return false; }
                Bounds = new Rectangle(pr.Left, pr.Top, pr.Width, pr.Height);
                Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, pr.Width, pr.Height,
                    Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED | Native.SWP_SHOWWINDOW);
                return true;
            }
            catch { return false; }
        }

        private void Unpin()
        {
            if (desktopParent != IntPtr.Zero)
            {
                Native.SetParent(Handle, IntPtr.Zero);
                int style = Native.GetWindowLong(Handle, Native.GWL_STYLE);
                Native.SetWindowLong(Handle, Native.GWL_STYLE, (style & ~Native.WS_CHILD) | Native.WS_POPUP);
                int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
                Native.SetWindowLong(Handle, Native.GWL_EXSTYLE,
                    ex | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                desktopParent = IntPtr.Zero;
            }
        }

        private void EnsurePinned()
        {
            if (windowed || !string.Equals(cfg.windowMode, "Desktop", StringComparison.OrdinalIgnoreCase) || desktopParent == IntPtr.Zero) return;
            if (Native.GetParent(Handle) == desktopParent || pinRetries >= 8) return;
            pinRetries++;
            if (!PinTo(desktopParent)) { cfg.windowMode = "Bottom"; desktopParent = IntPtr.Zero; stickBottom = true; PlaceAboveDesktop(); }
        }

        // ================================================================
        //  桌面监听与窗口消息路由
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
            dirs.AddRange(cfg.extraFolders);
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
                        // 仅监听桌面根目录与一级文件夹内的增删改，过滤深层子目录与临时文件避免抖动
                        int depth = 0;
                        for (int k = 0; k < rel.Length; k++)
                            if (rel[k] == '\\' || rel[k] == '/') depth++;
                        if (depth > 1) return;
                        string fn = Path.GetFileName(rel);
                        if (string.Equals(fn, "desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                            fn.StartsWith("~$", StringComparison.Ordinal) ||
                            fn.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return;
                        watchDueMs = Clock.NowMs + 550;
                    };
                    w.Created += onChg; w.Deleted += onChg; w.Changed += onChg;
                    w.Renamed += (s, ev) => onChg(s, ev);
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                catch { }
            }
        }

        private void SetupWallpaperWatcher()
        {
            DisposeWallpaperWatcher();
            try
            {
                // 监听 Windows 幻灯片落盘文件 TranscodedWallpaper：比 WM_SETTINGCHANGE 提前 100~200ms 抢跑重烤，零空闲 CPU！
                string themesDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Windows", "Themes");
                if (!Directory.Exists(themesDir)) return;

                var w = new FileSystemWatcher(themesDir, "TranscodedWallpaper*")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false
                };
                FileSystemEventHandler onWp = (s, ev) =>
                {
                    int now = Clock.NowMs;
                    if (unchecked(now - lastWpWatchMs) < 40) return;
                    lastWpWatchMs = now;
                    acrylicDirty = true;
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke((MethodInvoker)delegate { EnsureAcrylic(false); });
                    }
                    catch { }
                };
                w.Changed += onWp;
                w.Created += onWp;
                w.Renamed += (s, ev) => onWp(s, ev);
                w.EnableRaisingEvents = true;
                wallpaperWatcher = w;
            }
            catch { }
        }

        private void DisposeWallpaperWatcher()
        {
            if (wallpaperWatcher != null)
            {
                try { wallpaperWatcher.EnableRaisingEvents = false; wallpaperWatcher.Dispose(); } catch { }
                wallpaperWatcher = null;
            }
        }

        private void DisposeWatchers()
        {
            foreach (var w in watchers) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } }
            watchers.Clear();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)FrameClock.WM_APP_FRAME) { OnFrame(); return; }

            if (m.Msg == Native.WM_SETTINGCHANGE || m.Msg == WM_THEMECHANGED || m.Msg == WM_DWMCOMPOSITIONCHANGED || m.Msg == WM_DISPLAYCHANGE)
            {
                bool layoutChanged = false;
                if (!windowed && stickBottom && (m.Msg == Native.WM_SETTINGCHANGE || m.Msg == WM_DISPLAYCHANGE))
                {
                    Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                    if (Bounds != wa) { Bounds = wa; RecomputeMetrics(true); layoutChanged = true; }
                }
                // 仅当确实为壁纸变更（SPI_SETDESKWALLPAPER=20）、主题/显示变更，或壁纸签名已变化时才触发重建
                bool isWallpaperMsg = m.Msg != Native.WM_SETTINGCHANGE || m.WParam.ToInt32() == 0x0014 || m.WParam.ToInt32() == 0;
                if (isWallpaperMsg || layoutChanged)
                {
                    acrylicDirty = true;
                    EnsureAcrylic(false);
                }
                if (layoutChanged)
                {
                    MarkDirtyAll();
                    Wake(350);
                }
            }

            if (fadeLevel < FadeDead && (m.Msg == WM_LBUTTONDOWN || m.Msg == WM_LBUTTONUP ||
                m.Msg == WM_LBUTTONDBLCLK || m.Msg == WM_RBUTTONUP || m.Msg == WM_MOUSEWHEEL))
                return;

            if (m.Msg == WM_MOUSEMOVE)
            {
                HandleMouseMove(MouseClient(), (m.WParam.ToInt32() & 0x0001) != 0);
                return;
            }
            if (m.Msg == WM_MOUSELEAVE) { ClearHover(); return; }

            if (m.Msg == WM_CAPTURECHANGED && dragging)
            {
                if (Native.KeyDown(Native.VK_LBUTTON)) { try { Native.SetCapture(Handle); } catch { } }
                else { EndDrag(true); return; }
            }

            if (m.Msg == WM_LBUTTONDOWN)
            {
                Point pt = MouseClient();
                pressCandidate = false; pressIndex = -1; pressedButton = 0;

                if (cfg.showControlButton && !lay.CtrlRect.IsEmpty && lay.CtrlRect.Contains(pt))
                {
                    pressedButton = 2; Wake(200);
                    Point menuPt = pt;
                    BeginInvoke((MethodInvoker)delegate
                    {
                        ShowControlMenu(menuPt);
                        pressedButton = 0; Wake(200);
                    });
                    return;
                }
                if (cfg.showControlButton && !lay.TrashRect.IsEmpty && lay.TrashRect.Contains(pt))
                {
                    pressedButton = 1; Wake(200);
                    OpenRecycleBin();
                    pressedButton = 0; Wake(200);
                    return;
                }
                if (cfg.edgeSwipeNotify && pt.X >= ClientSize.Width - EdgeZone)
                {
                    edgeArmed = true; pressAt = pt; Native.SetCapture(Handle);
                    return;
                }
                int i = lay.IndexAt(pt, scroll);
                if (i >= 0) { pressCandidate = true; pressAt = pt; pressIndex = i; pressStamp = Clock.NowMs; Wake(260); }
                return;
            }

            if (m.Msg == WM_LBUTTONUP)
            {
                pressedButton = 0;
                if (dragging) { EndDrag(true); return; }
                if (edgeArmed) { edgeArmed = false; try { Native.ReleaseCapture(); } catch { } return; }
                if (pressCandidate && pressIndex >= 0)
                {
                    Point up = MouseClient();
                    bool quick = Clock.Passed(pressStamp, 0) && unchecked(Clock.NowMs - pressStamp) <= 900;
                    if (quick && Math.Abs(up.X - pressAt.X) <= TapSlop && Math.Abs(up.Y - pressAt.Y) <= TapSlop &&
                        lay.IndexAt(up, scroll) == pressIndex)
                    {
                        StartRipple(pressIndex, up);
                        int clickedIdx = pressIndex;
                        bool isGrp = false;
                        lock (dataLock) { isGrp = clickedIdx >= 0 && clickedIdx < view.Count && view[clickedIdx].IsGroup; }
                        if (isGrp)
                            BeginInvoke((MethodInvoker)delegate { OpenGroupPopup(clickedIdx); });
                        else
                            Launch(clickedIdx);
                    }
                }
                pressCandidate = false; pressIndex = -1;
                Wake(300);
                return;
            }

            if (m.Msg == WM_LBUTTONDBLCLK)
            {
                if (dragging) EndDrag(false);
                pressCandidate = false; pressIndex = -1;
                return;
            }

            if (m.Msg == WM_RBUTTONDOWN)
            {
                // 严禁落入 WinForms base.WndProc 触发隐式 SetCapture，否则后续 WM_RBUTTONUP 弹出 WPF 菜单时
                // 鼠标移动与左键点击全会被 TileWallForm 劫持（表现为菜单无高亮、点击穿透）！
                return;
            }

            if (m.Msg == WM_RBUTTONUP)
            {
                try { Native.ReleaseCapture(); } catch { }
                Point pt = MouseClient();
                if (cfg.showControlButton && !lay.CtrlRect.IsEmpty && lay.CtrlRect.Contains(pt))
                {
                    BeginInvoke((MethodInvoker)delegate { ShowControlMenu(pt); });
                    return;
                }
                if (cfg.showControlButton && !lay.TrashRect.IsEmpty && lay.TrashRect.Contains(pt))
                {
                    BeginInvoke((MethodInvoker)delegate { ShowTrashMenu(pt); });
                    return;
                }
                int i = lay.IndexAt(pt, scroll);
                if (i >= 0)
                {
                    selIndex = i;
                    MarkDirty(AnimatedTileBounds(view[i], i));
                    Wake(150);
                    BeginInvoke((MethodInvoker)delegate { ShowItemMenu(i, pt); });
                }
                return;
            }

            if (m.Msg == WM_MOUSEWHEEL)
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (Native.CtrlPressed) { ZoomCards(delta > 0 ? 1 : -1); return; }
                // 修复旧版误调 MarkDirtyAll()，只标脏网格条带！
                scrollTarget = ClampF(scrollTarget - delta * 0.62f * scale, 0, lay.MaxScroll);
                lastScrollMs = Clock.NowMs;
                MarkDirtyGrid();
                Wake(500);
                return;
            }

            if (m.Msg == Native.WM_WINDOWPOSCHANGING && stickBottom && !windowed && !placingZOrder)
            {
                // 禁止系统/WinForms 意外把磁贴墙提到前台或压到 Progman 壁纸下面（旧版写 hwndInsertAfter=progman 会亲手把自己塞进壁纸背后！）
                var wp = (Native.WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(Native.WINDOWPOS));
                if ((wp.flags & Native.SWP_NOZORDER) == 0)
                {
                    wp.flags |= Native.SWP_NOZORDER;
                    Marshal.StructureToPtr(wp, m.LParam, false);
                }
            }
            else if (m.Msg == Native.WM_SYSCOMMAND && ((int)m.WParam & 0xFFF0) == Native.SC_MINIMIZE) return;
            else if (m.Msg == Native.WM_MOUSEACTIVATE && !windowed) { m.Result = new IntPtr(Native.MA_NOACTIVATE); return; }

            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                logicTimer?.Stop(); logicTimer?.Dispose(); logicTimer = null;
                clock?.Dispose(); clock = null;
                if (tray != null)
                {
                    tray.Visible = false;
                    var ti = tray.Icon;
                    tray.Dispose();
                    tray = null;
                    try { ti?.Dispose(); } catch { }
                }
                try { CloseGroupPopup(); } catch { }
                try { settingsWin?.Close(); } catch { }
                surface.Dispose();
                renderer.Dispose();
                wallpaperBlur?.Dispose(); wallpaperBlur = null;
                wallpaperBlurSat?.Dispose(); wallpaperBlurSat = null;
                previewBackdrop?.Dispose(); previewBackdrop = null;
                DisposeWatchers();
                DisposeWallpaperWatcher();
                UnhookSystemEvents();
                lock (dataLock)
                {
                    foreach (var it in allItems) it?.Dispose();
                    allItems.Clear(); view.Clear();
                }
                DrainDisposeQueue();
                specWindow?.Dispose(); specWindow = null;
                dragPreviewWin?.Dispose(); dragPreviewWin = null;
                npWindow?.Dispose(); npWindow = null;
                deskInfo?.Dispose(); deskInfo = null;
                nowPlaying?.Dispose(); nowPlaying = null;
            }
            base.Dispose(disposing);
        }
    }
}
