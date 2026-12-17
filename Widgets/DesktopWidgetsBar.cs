using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.Devices.Geolocation;

namespace TileDesk
{
    /// <summary>
    /// TileDesk v5 底部三大生态组件（独立 Per-Pixel Alpha 真透明分层浮层，彻底零黑框）：
    ///   1. 左下角：SMTC 迷你正在播放控制条（默认 npPanelOpacity=0 零底框悬浮，支持专辑封面、进度条、悬停交互切歌）；
    ///   2. 底部居中：WASAPI 72 段流光胶囊音频频谱 + Peak Hold 悬浮帽（全透明点击穿透，静音/全屏遮挡自动休眠 0% CPU）；
    ///   3. 右下角：时钟 + 日期星期 + wttr.in 实时天气（默认 deskInfoGlass=false 纯净浮空投影字，可选轻薄玻璃底板）。
    /// </summary>
    internal sealed class DesktopWidgetsBar : IDisposable
    {
        private readonly Config cfg;
        private readonly DispatcherQueue uiQueue;
        private readonly uint selfPid;
        private Color accentColor;

        private readonly NowPlayingMonitor npMon = new NowPlayingMonitor();
        private readonly DispatcherTimer uiTimer;
        private readonly DispatcherTimer specTimer;
        private readonly DispatcherTimer hoverPollTimer;
        private readonly DispatcherTimer hakimiTimer;
        private readonly System.Diagnostics.Stopwatch animClock = System.Diagnostics.Stopwatch.StartNew();
        private bool renderLoopActive;
        private double lastAnimSec;

        private readonly LayeredOverlayHost specHost;
        private readonly LayeredOverlayHost clockHost;
        private readonly LayeredOverlayHost npHost;

        private Rectangle workArea;
        private double dpiScale = 1.0;
        private float npFadeOpacity = 1.0f;

        // 悬停动态让位状态（0 = 按钮隐藏且面板/文字舒展覆盖，1 = 面板让出空间且按钮渐显）
        private float cornerReveal;
        private float targetCornerReveal;
        private float npCtrlReveal;
        private float targetNpCtrlReveal;
        private bool cardDragging;
        private int clockCurW, clockCurH, clockCurY, clockExpandedX, clockRestX;
        private Rectangle npVisualBounds;
        public Action<float> OnCornerRevealChanged;

        // 缓存宽羽化主题色云雾底图，彻底消除动画期间每帧 7 万像素 LockBits 导致的掉帧！
        private Bitmap npCloudBmp;
        private string npCloudSig = "";

        // 仅在主屏存在最大化窗口时淡出隐藏频谱（每 ~220ms 检测，配合平滑淡入淡出）
        private bool specMaximized;
        private float specFade;
        private long lastCoverCheckMs;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int val, int size);

        // 时钟天气状态（支持 Windows 原生定位 + Nominatim 中文反查 + 全中文天气词典）
        private string weatherText = "";
        private string weatherDescEn = "";
        private string weatherDescZh = "";
        private DateTime nextWeatherAt = DateTime.MinValue;
        private string lastWeatherCity;
        private string lastClockSig = "";
        private Bitmap clockStaticBmp;
        private float hakimiDrawX, hakimiDrawY, hakimiDrawSize;
        private bool geoResolved;
        private double geoLat, geoLon;
        private string geoCityZh;
        private static readonly HttpClient WeatherHttp = CreateWeatherClient();

        private static HttpClient CreateWeatherClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            try { c.DefaultRequestHeaders.UserAgent.ParseAdd($"TileDesk/{AppVersion.Text}"); } catch { }
            return c;
        }

        // 迷你播放器状态与热区（物理像素，相对于 npHost 左上角）
        private Bitmap npCoverBmp;
        private string lastCoverKey = "";
        private string lastNpSig = "";
        private int npPushQueued;
        private RectangleF prevRect, playRect, nextRect;
        private int hoverBtn = -1; // 0=prev, 1=play, 2=next
        private int gamepadMediaFocus = -1; // -1=无, 0=prev, 1=play, 2=next
        private bool gamepadCornerReveal;
        private volatile bool disposed;

        public bool IsNowPlayingGamepadSelectable =>
            cfg.showNowPlaying && npHost.Visible && npFadeOpacity > 0.08f && (npMon.Latest?.HasSession ?? false);

        public Rectangle GetNowPlayingScreenRect() => npVisualBounds;

        public void SetGamepadMediaFocus(int btnIndex)
        {
            int next = (btnIndex >= 0 && btnIndex <= 2) ? btnIndex : -1;
            if (gamepadMediaFocus == next) return;
            gamepadMediaFocus = next;
            if (next >= 0)
            {
                targetNpCtrlReveal = 1f;
                npCtrlReveal = Math.Max(npCtrlReveal, 0.99f);
            }
            lastNpSig = "";
            RenderNowPlayingIfNeeded();
            StartHoverRenderLoop();
        }

        public void SetGamepadCornerReveal(bool reveal)
        {
            if (gamepadCornerReveal == reveal) return;
            gamepadCornerReveal = reveal;
            if (reveal) targetCornerReveal = 1f;
            StartHoverRenderLoop();
        }

        public void TriggerGamepadMedia(int btnIndex)
        {
            if (btnIndex == 0) npMon.Previous();
            else if (btnIndex == 1) npMon.TogglePlayPause();
            else if (btnIndex == 2) npMon.Next();
        }

        public IntPtr[] OverlayHandles => new[] { clockHost.Handle, npHost.Handle, specHost.Handle };

        public DesktopWidgetsBar(Config config, Windows.UI.Color accent, DispatcherQueue queue)
        {
            cfg = config;
            uiQueue = queue;
            selfPid = (uint)Environment.ProcessId;
            accentColor = Color.FromArgb(255, accent.R, accent.G, accent.B);
            workArea = Native.PrimaryWorkingArea();

            specHost = new LayeredOverlayHost(clickThrough: true);
            clockHost = new LayeredOverlayHost(clickThrough: true);
            npHost = new LayeredOverlayHost(clickThrough: false);

            npHost.OnMouseMove = OnNpMouseMove;
            npHost.OnMouseLeave = OnNpMouseLeave;
            npHost.OnClick = OnNpClick;

            npMon.Changed += OnNowPlayingChanged;
            npMon.Start();
            ApplyAudioSettings();

            uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            uiTimer.Tick += (s, e) => TickUi();
            uiTimer.Start();

            specTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            specTimer.Tick += (s, e) => TickSpectrum();
            specTimer.Start();

            // 40ms 极轻量悬停探测（仅 2 次矩形命中，0% CPU），命中时挂载 CompositionTarget.Rendering 全高刷 VSync 动画！
            hoverPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            hoverPollTimer.Tick += (s, e) => PollHoverZones();
            hoverPollTimer.Start();

            // ~16.7fps 轻量驱动右下角动态小哈基米（底图云雾与文字全缓存，柔和低耗，遮挡时自动休眠 0% CPU）
            hakimiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            hakimiTimer.Tick += (s, e) => TickHakimiWeather();
            if (cfg.showDeskInfo && cfg.showWeatherHakimi) hakimiTimer.Start();

            TickUi();
        }

        private void StartHoverRenderLoop()
        {
            if (renderLoopActive) return;
            renderLoopActive = true;
            lastAnimSec = animClock.Elapsed.TotalSeconds;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnCompositionRendering;
        }

        private void StopHoverRenderLoop()
        {
            if (!renderLoopActive) return;
            renderLoopActive = false;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnCompositionRendering;
        }

        private void OnCompositionRendering(object sender, object e)
        {
            double nowSec = animClock.Elapsed.TotalSeconds;
            float dt = (float)Math.Clamp(nowSec - lastAnimSec, 0.001, 0.05);
            lastAnimSec = nowSec;
            TickHoverAnim(dt);
        }

        public void SetCardDragging(bool isDragging)
        {
            if (cardDragging == isDragging) return;
            cardDragging = isDragging;
            PollHoverZones();
        }

        private void PollHoverZones()
        {
            bool overRight = cardDragging;
            bool overNp = false;
            if (Native.GetCursorPos(out POINT cur))
            {
                float sc = (float)dpiScale;
                int margin = (int)Math.Round(12 * sc);

                // 右下角热区：包含天气面板（含已左移后的位置）+ 右下角两个按钮
                int rightLeft = clockCurW > 0
                    ? Math.Min(clockExpandedX, workArea.Right - (int)Math.Round(148 * sc)) - margin
                    : workArea.Right - (int)Math.Round(152 * sc);
                int rightTop = clockCurH > 0
                    ? Math.Min(clockCurY, workArea.Bottom - (int)Math.Round(80 * sc)) - margin
                    : workArea.Bottom - (int)Math.Round(84 * sc);
                if (!overRight && cur.X >= rightLeft && cur.X <= workArea.Right && cur.Y >= rightTop && cur.Y <= workArea.Bottom)
                    overRight = true;

                // 左下角播放器热区
                if (npHost.Visible && npFadeOpacity > 0.1f && npVisualBounds.Width > 0)
                {
                    if (cur.X >= npVisualBounds.Left - margin && cur.X <= npVisualBounds.Right + margin &&
                        cur.Y >= npVisualBounds.Top - margin && cur.Y <= npVisualBounds.Bottom + margin)
                        overNp = true;
                }
            }

            if (gamepadCornerReveal) overRight = true;
            if (gamepadMediaFocus >= 0) overNp = true;

            float nextCorner = overRight ? 1f : 0f;
            float nextNp = overNp ? 1f : 0f;
            if (Math.Abs(nextCorner - targetCornerReveal) > 0.001f || Math.Abs(nextNp - targetNpCtrlReveal) > 0.001f)
            {
                targetCornerReveal = nextCorner;
                targetNpCtrlReveal = nextNp;
                StartHoverRenderLoop();
            }
        }

        private void TickHoverAnim(float dt)
        {
            bool moving = false;
            // 基于真实流逝时间的 120Hz/144Hz+ 全高刷过渡（总时长 ~220ms，帧帧顺滑无跳格）
            float step = dt / 0.22f;

            float dc = targetCornerReveal - cornerReveal;
            if (Math.Abs(dc) > 0.001f)
            {
                if (Math.Abs(dc) <= step) cornerReveal = targetCornerReveal;
                else { cornerReveal += Math.Sign(dc) * step; moving = true; }

                float easedC = cornerReveal * cornerReveal * (3f - 2f * cornerReveal);
                OnCornerRevealChanged?.Invoke(easedC);
                if (clockHost.Visible && clockCurW > 0)
                {
                    int curX = (int)Math.Round(clockRestX + (clockExpandedX - clockRestX) * easedC);
                    Native.SetWindowPos(clockHost.Handle, IntPtr.Zero, curX, clockCurY, 0, 0,
                        Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOREDRAW);
                }
            }

            float dn = targetNpCtrlReveal - npCtrlReveal;
            if (Math.Abs(dn) > 0.001f)
            {
                if (Math.Abs(dn) <= step) npCtrlReveal = targetNpCtrlReveal;
                else { npCtrlReveal += Math.Sign(dn) * step; moving = true; }
                RenderNowPlayingIfNeeded();
            }

            if (!moving) StopHoverRenderLoop();
        }

        public void SyncBounds(Rectangle wa, double scale, bool isWallHidden)
        {
            bool changed = workArea != wa || Math.Abs(dpiScale - scale) > 0.01;
            workArea = wa;
            dpiScale = Math.Max(1.0, scale);
            if (changed)
            {
                lastClockSig = "";
                lastNpSig = "";
                TickUi();
            }
        }

        /// <summary>与磁贴墙 60fps SmoothStep 淡入淡出完全同帧同步播放器不透明度。</summary>
        public void SetNowPlayingFade(float opacity)
        {
            float clamped = Math.Clamp(opacity, 0f, 1f);
            if (Math.Abs(clamped - npFadeOpacity) < 0.004f) return;
            npFadeOpacity = clamped;
            if (npFadeOpacity <= 0.008f)
            {
                npHost.SetVisible(false);
                return;
            }
            NowPlayingState st = npMon.Latest;
            if (!cfg.showNowPlaying || st == null || !st.HasSession)
            {
                npHost.SetVisible(false);
                return;
            }
            if (!npHost.Visible)
            {
                lastNpSig = "";
                RenderNowPlayingIfNeeded();
            }
            else
            {
                npHost.SetAlpha(npFadeOpacity);
            }
        }

        public void ApplyConfig()
        {
            var ac = WallpaperBlurService.ResolveAccent(cfg.accentColor);
            accentColor = Color.FromArgb(255, ac.R, ac.G, ac.B);
            ApplyAudioSettings();
            if (!string.Equals(lastWeatherCity, cfg.weatherCity ?? "", StringComparison.OrdinalIgnoreCase))
                nextWeatherAt = DateTime.MinValue;
            lastClockSig = "";
            lastNpSig = "";
            TickUi();
        }

        private void ApplyAudioSettings()
        {
            AudioSpectrum.FallSec = (float)Math.Clamp(cfg.spectrumFall, 0.04, 0.6);
            if (cfg.showSpectrum)
            {
                try { AudioSpectrum.Start(); } catch { }
            }
            else
            {
                AudioSpectrum.SetConsumerActive(false);
                specHost.SetVisible(false);
            }
        }

        // ================================================================
        //  1) 时钟天气 + 迷你播放器低频刷新（500ms）
        // ================================================================

        private void OnNowPlayingChanged(NowPlayingState _)
        {
            if (disposed) return;
            if (System.Threading.Interlocked.Exchange(ref npPushQueued, 1) != 0) return;
            uiQueue.TryEnqueue(() =>
            {
                System.Threading.Interlocked.Exchange(ref npPushQueued, 0);
                if (!disposed) RenderNowPlayingIfNeeded();
            });
        }

        private void TickUi()
        {
            RenderClockIfNeeded();
            RenderNowPlayingIfNeeded();
        }

        private void RenderClockIfNeeded()
        {
            if (!cfg.showDeskInfo)
            {
                hakimiTimer.Stop();
                clockHost.SetVisible(false);
                return;
            }

            if (cfg.showWeatherHakimi)
            {
                if (!hakimiTimer.IsEnabled) hakimiTimer.Start();
            }
            else if (hakimiTimer.IsEnabled)
            {
                hakimiTimer.Stop();
            }

            DateTime now = DateTime.Now;
            if (now >= nextWeatherAt)
            {
                nextWeatherAt = now.AddMinutes(20);
                lastWeatherCity = cfg.weatherCity ?? "";
                _ = FetchWeatherAsync(lastWeatherCity);
            }

            string timeStr = now.ToString("HH:mm");
            string dateStr = FormatDate(now);
            string wthStr = weatherText ?? "";
            string sig = $"{timeStr}|{dateStr}|{wthStr}|{cfg.deskInfoGlass}|{cfg.showWeatherHakimi}|{cfg.bottomLift}|{accentColor.ToArgb():X8}|{workArea.Right}x{workArea.Bottom}@{dpiScale:0.00}";
            if (sig == lastClockSig && clockHost.Visible) return;
            lastClockSig = sig;

            float sc = (float)dpiScale;
            // 超宽椭圆羽化留白：给四周留足大范围空气感渐隐空间，且开关「毛玻璃底板」时文字位置一像素都不跳动！
            int padX = (int)Math.Round(52 * sc);
            int padY = (int)Math.Round(28 * sc);

            // 与 v4 一致的纤雅大时钟 + 清爽舒展中文副标题（纯 AntiAlias + 单层克制微影）
            using var fTime = new Font("Segoe UI Variable Display", 38f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
            using var fMeta = new Font("Microsoft YaHei UI", 13.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
            using var tmpBmp = new Bitmap(1, 1);
            using var tmpG = Graphics.FromImage(tmpBmp);
            tmpG.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;

            SizeF szTime = tmpG.MeasureString(timeStr, fTime);
            SizeF szDate = tmpG.MeasureString(dateStr, fMeta);
            SizeF szWth = string.IsNullOrEmpty(wthStr)
                ? SizeF.Empty
                : tmpG.MeasureString(wthStr, fMeta);

            float gap = 8f * sc;
            float metaW = Math.Max(szDate.Width, szWth.Width);
            float hakimiGap = cfg.showWeatherHakimi ? 4f * sc : 0f;
            float hakimiSz = cfg.showWeatherHakimi ? 68f * sc : 0f;
            int w = (int)Math.Ceiling(padX * 2 + szTime.Width + gap + metaW + hakimiGap + hakimiSz + 4 * sc);
            int coreH = Math.Max((int)Math.Round(44 * sc), (int)Math.Ceiling(Math.Max(szTime.Height, szDate.Height + (string.IsNullOrEmpty(wthStr) ? 0 : szWth.Height + 2 * sc))));
            int h = coreH + padY * 2;

            // 常态（按钮隐去）右移覆盖右下角；悬停时顺滑左移让出 102dip 空间给回收站与设置按钮（小哈基米一起顺滑移位！）
            int rightReserveExpanded = (int)Math.Round(102 * sc);
            int rightEdgeNudge = cfg.showWeatherHakimi ? (int)Math.Round(22 * sc) : 0;
            int bottomLiftPx = (int)Math.Round(Math.Clamp(cfg.bottomLift, 4, 80) * sc);
            clockExpandedX = workArea.Right - rightReserveExpanded - w + rightEdgeNudge;
            clockRestX = workArea.Right - w + rightEdgeNudge;
            clockCurW = w;
            clockCurH = h;
            // 视觉核心底边精确对齐 workArea.Bottom - bottomLiftPx，4~80px 每 1px 实时响应无死区
            clockCurY = workArea.Bottom - bottomLiftPx - coreH - padY;

            // 重建并缓存静态底图层（柔雾底板 + 时钟日期天气文字），动画帧直接复用 0 重算！
            clockStaticBmp?.Dispose();
            clockStaticBmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var bg = Graphics.FromImage(clockStaticBmp))
            {
                bg.SmoothingMode = SmoothingMode.AntiAlias;
                bg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                bg.TextContrast = 0;

                if (cfg.deskInfoGlass)
                {
                    // 空气感椭圆柔雾底板（鲜明同步主题强调色光晕，大范围平滑消融至 0 透明）
                    DrawFeatheredGlassCloud(bg, w, h, 112f, accentColor);
                }

                float tx = padX;
                float ty = (h - szTime.Height) * 0.5f - 1f * sc;
                DrawShadowText(bg, timeStr, fTime, tx, ty, Color.FromArgb(248, 255, 255, 255), sc);

                float mx = tx + szTime.Width + gap;
                if (string.IsNullOrEmpty(wthStr))
                {
                    float my = (h - szDate.Height) * 0.5f;
                    DrawShadowText(bg, dateStr, fMeta, mx, my, Color.FromArgb(232, 240, 248, 255), sc);
                }
                else
                {
                    float totalMetaH = szDate.Height + 3f * sc + szWth.Height;
                    float my = (h - totalMetaH) * 0.5f;
                    DrawShadowText(bg, dateStr, fMeta, mx, my, Color.FromArgb(235, 242, 248, 255), sc);
                    DrawShadowText(bg, wthStr, fMeta, mx, my + szDate.Height + 3f * sc, Color.FromArgb(220, 210, 232, 255), sc);
                }

                hakimiDrawX = mx + metaW + hakimiGap;
                hakimiDrawY = (h - hakimiSz) * 0.5f - 1f * sc;
                hakimiDrawSize = hakimiSz;
            }

            CompositeClockFrame();
            clockHost.SetVisible(true);
        }

        private void CompositeClockFrame()
        {
            if (clockStaticBmp == null || clockCurW <= 0 || clockCurH <= 0) return;
            float easedC = cornerReveal * cornerReveal * (3f - 2f * cornerReveal);
            int curX = (int)Math.Round(clockRestX + (clockExpandedX - clockRestX) * easedC);
            double animSec = animClock.Elapsed.TotalSeconds;
            var wKind = HakimiWeatherRenderer.ResolveWeatherKind(weatherDescEn, weatherDescZh, DateTime.Now);

            clockHost.Render(curX, clockCurY, clockCurW, clockCurH, 1.0f, (g, cw, ch) =>
            {
                g.DrawImageUnscaled(clockStaticBmp, 0, 0);
                if (cfg.showWeatherHakimi && hakimiDrawSize > 4f)
                    HakimiWeatherRenderer.Draw(g, hakimiDrawX, hakimiDrawY, hakimiDrawSize, wKind, animSec);
            });
        }

        private void TickHakimiWeather()
        {
            if (!cfg.showDeskInfo || !cfg.showWeatherHakimi || !clockHost.Visible || clockStaticBmp == null)
                return;

            // 若频谱被用户关闭，仍每 450ms 复检一次主屏是否存在最大化窗口，被盖住时自动 0% CPU 休眠！
            long nowMs = Environment.TickCount64;
            if (!cfg.showSpectrum && nowMs - lastCoverCheckMs >= 450)
            {
                lastCoverCheckMs = nowMs;
                specMaximized = HasMaximizedExternalWindow();
            }
            if (specMaximized) return;

            CompositeClockFrame();
        }

        private void RenderNowPlayingIfNeeded()
        {
            NowPlayingState st = npMon.Latest;
            bool show = cfg.showNowPlaying && npFadeOpacity > 0.008f && st != null && st.HasSession;
            if (!show)
            {
                npHost.SetVisible(false);
                return;
            }

            string coverToken = $"{st.CoverKey}#{st.CoverVersion}";
            if (coverToken != lastCoverKey)
            {
                lastCoverKey = coverToken;
                npCoverBmp?.Dispose();
                npCoverBmp = DecodeBitmap(st.CoverBytes);
            }

            double frac = st.Duration.TotalSeconds > 0.5
                ? Math.Clamp(st.PositionNow.TotalSeconds / st.Duration.TotalSeconds, 0.0, 1.0)
                : 0.0;
            int progStep = (int)Math.Round(frac * 200);
            int ctrlStep = (int)Math.Round(npCtrlReveal * 400);
            string sig = $"{st.Title}|{st.Artist}|{st.Playing}|{lastCoverKey}|{progStep}|{ctrlStep}|{hoverBtn}|{gamepadMediaFocus}|{accentColor.ToArgb():X8}|{cfg.npPanelOpacity:0.00}|{cfg.npWidth}|{cfg.npMargin}|{cfg.bottomLift}|{workArea.Left}x{workArea.Bottom}@{dpiScale:0.00}";
            if (sig == lastNpSig && npHost.Visible) return;
            lastNpSig = sig;

            float sc = (float)dpiScale;
            // 放宽安全上限至屏宽 42%，确保高 DPI 缩放下 320~460px 全程平滑可调
            int maxSafeW = (int)Math.Round(Math.Clamp(cfg.npWidth, 320, 460) * sc);
            int coreW = Math.Min(maxSafeW, Math.Max((int)(320 * sc), (int)(workArea.Width * 0.42)));
            int coreH = (int)Math.Round(Math.Clamp(cfg.npHeight, 72, 96) * sc);

            // 对齐天气时钟的宽羽化空气感留白：底板透明柔雾向四周平滑消融，且调节 npPanelOpacity 时控件位置 0 跳动！
            int fPadX = (int)Math.Round(34 * sc);
            int fPadY = (int)Math.Round(22 * sc);
            int w = coreW + fPadX * 2;
            int h = coreH + fPadY * 2;

            // 直接按视觉核心区定位（允许宽羽化区自然贴边裁切），彻底消除 npMargin 与 bottomLift 低值死区
            int leftMargin = (int)Math.Round(Math.Clamp(cfg.npMargin, 0, 160) * sc);
            int bottomLiftPx = (int)Math.Round(Math.Clamp(cfg.bottomLift, 4, 80) * sc);
            int x = workArea.Left + leftMargin - fPadX;
            int y = workArea.Bottom - bottomLiftPx - coreH - fPadY;
            npVisualBounds = new Rectangle(x + fPadX, y + fPadY, coreW, coreH);

            float ctrlEased = npCtrlReveal * npCtrlReveal * (3f - 2f * npCtrlReveal);

            npHost.Render(x, y, w, h, npFadeOpacity, (g, cw, ch) =>
            {
                // 对齐天气时间栏：缓存宽羽化主题色柔雾位图（动画期间 0 重算、120Hz+ 满帧顺滑！）
                if (cfg.npPanelOpacity > 0.01)
                {
                    float maxA = (float)Math.Clamp(cfg.npPanelOpacity * 180.0, 28.0, 165.0);
                    string cloudKey = $"{cw}x{ch}|{Math.Round(maxA)}|{accentColor.ToArgb():X8}";
                    if (npCloudBmp == null || npCloudSig != cloudKey)
                    {
                        npCloudBmp?.Dispose();
                        npCloudBmp = BuildFeatheredGlassCloud(cw, ch, maxA, accentColor);
                        npCloudSig = cloudKey;
                    }
                    if (npCloudBmp != null) g.DrawImageUnscaled(npCloudBmp, 0, 0);
                }

                float pad = 10f * sc;
                float ox = fPadX;
                float oy = fPadY;
                float coverSz = coreH - pad * 2;
                var coverRc = new RectangleF(ox + pad, oy + pad, coverSz, coverSz);

                // 封面柔和底影
                using (var shPath = RoundedRect(new RectangleF(coverRc.X, coverRc.Y + 2.5f * sc, coverRc.Width, coverRc.Height), 9f * sc))
                using (var shBr = new SolidBrush(Color.FromArgb(88, 0, 0, 0)))
                    g.FillPath(shBr, shPath);

                // 圆角专辑封面
                using (var cPath = RoundedRect(coverRc, 9f * sc))
                {
                    var stSave = g.Save();
                    g.SetClip(cPath);
                    if (npCoverBmp != null)
                    {
                        DrawCoverCrop(g, npCoverBmp, coverRc);
                    }
                    else
                    {
                        using var ph = new LinearGradientBrush(coverRc,
                            Color.FromArgb(190, accentColor.R, accentColor.G, accentColor.B),
                            Color.FromArgb(190, 26, 30, 42), 45f);
                        g.FillRectangle(ph, coverRc);
                        using var nf = new Font("Segoe UI Symbol", 22f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
                        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        using var wb = new SolidBrush(Color.FromArgb(230, 255, 255, 255));
                        g.DrawString("♫", nf, wb, coverRc, sf);
                    }
                    g.Restore(stSave);
                    using var cPen = new Pen(Color.FromArgb(62, 255, 255, 255), Math.Max(1f, sc));
                    g.DrawPath(cPen, cPath);
                }

                // 右侧三个媒体控制按钮几何热区（常态隐去，悬停时平滑淡入并伴随轻盈右滑入场！）
                float btnSz = 42f * sc;
                float playSz = 48f * sc;
                float btnGap = 2f * sc;
                float cy = oy + coreH * 0.5f;
                float btnSlideX = (1f - ctrlEased) * 12f * sc;
                float nextX = ox + coreW - pad * 0.6f - btnSz + btnSlideX;
                float playX = nextX - btnGap - playSz;
                float prevX = playX - btnGap - btnSz;

                prevRect = new RectangleF(prevX, cy - btnSz * 0.5f, btnSz, btnSz);
                playRect = new RectangleF(playX, cy - playSz * 0.5f, playSz, playSz);
                nextRect = new RectangleF(nextX, cy - btnSz * 0.5f, btnSz, btnSz);

                // 中间曲名 / 歌手 / 细长流光进度条：未悬停时自动向右拉满整条宽度，悬停时平滑收缩让位给三个按钮！
                float textX = coverRc.Right + 12f * sc;
                float ctrlReserve = (btnSz * 2 + playSz + btnGap * 2 + 8f * sc) * ctrlEased;
                float textW = Math.Max(40f * sc, (ox + coreW - pad) - textX - ctrlReserve);
                using var fTitle = new Font("Microsoft YaHei UI", 14f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
                using var fArtist = new Font("Microsoft YaHei UI", 12f * sc, FontStyle.Regular, GraphicsUnit.Pixel);

                string title = string.IsNullOrWhiteSpace(st.Title) ? "正在播放" : st.Title;
                string artist = st.Artist ?? "";

                float titleY = oy + pad + 4f * sc;
                float artistY = titleY + 20f * sc;
                DrawShadowTextClipped(g, title, fTitle, new RectangleF(textX, titleY, textW, 22f * sc), Color.FromArgb(250, 255, 255, 255), sc);
                if (!string.IsNullOrEmpty(artist))
                    DrawShadowTextClipped(g, artist, fArtist, new RectangleF(textX, artistY, textW, 19f * sc), Color.FromArgb(212, 228, 236, 248), sc);

                // 进度条
                float barH = Math.Max(2.6f, 3.0f * sc);
                float barY = oy + coreH - pad - 7f * sc;
                var trackRc = new RectangleF(textX, barY, textW, barH);
                using (var tp = RoundedRect(trackRc, barH * 0.5f))
                using (var tb = new SolidBrush(Color.FromArgb(72, 255, 255, 255)))
                    g.FillPath(tb, tp);

                float fillW = (float)(textW * frac);
                if (fillW > barH)
                {
                    var fillRc = new RectangleF(textX, barY, fillW, barH);
                    using var fp = RoundedRect(fillRc, barH * 0.5f);
                    using var fb = new LinearGradientBrush(fillRc,
                        Color.FromArgb(235, accentColor.R, accentColor.G, accentColor.B),
                        Color.FromArgb(245, 255, 255, 255), 0f);
                    g.FillPath(fb, fp);
                }

                // 仅在悬停显现进度 > 0.02 时绘制三个矢量控制按钮（随 ctrlEased 平滑渐入渐出）
                if (ctrlEased > 0.02f)
                {
                    DrawMediaButton(g, prevRect, 0, st.Playing, hoverBtn == 0 || gamepadMediaFocus == 0, gamepadMediaFocus == 0, sc, ctrlEased);
                    DrawMediaButton(g, playRect, 1, st.Playing, hoverBtn == 1 || gamepadMediaFocus == 1, gamepadMediaFocus == 1, sc, ctrlEased);
                    DrawMediaButton(g, nextRect, 2, st.Playing, hoverBtn == 2 || gamepadMediaFocus == 2, gamepadMediaFocus == 2, sc, ctrlEased);
                }
            });
            npHost.SetVisible(true);
        }

        private void DrawMediaButton(Graphics g, RectangleF rc, int kind, bool playing, bool hovered, bool gamepadFocused, float sc, float revealAlpha)
        {
            // 与右下角控制按钮同款三段 SmoothStep 径向羽化柔雾（同步主题色底晕，边缘平滑衰减到 Alpha = 0）
            if (kind == 1 || hovered)
            {
                using var gp = new GraphicsPath();
                gp.AddEllipse(rc);
                using var pg = new PathGradientBrush(gp);
                Color core = hovered
                    ? Color.FromArgb((int)Math.Round((kind == 1 ? 148 : 108) * revealAlpha), accentColor.R, accentColor.G, accentColor.B)
                    : Color.FromArgb((int)Math.Round(84 * revealAlpha),
                        (int)Math.Round(accentColor.R * 0.78f),
                        (int)Math.Round(accentColor.G * 0.78f),
                        (int)Math.Round(accentColor.B * 0.78f));
                Color mid = Color.FromArgb((int)(core.A * 0.42f), core.R, core.G, core.B);
                Color edge = Color.FromArgb(0, core.R, core.G, core.B);
                pg.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { edge, mid, core },
                    Positions = new[] { 0f, 0.45f, 1f }
                };
                g.FillPath(pg, gp);
            }

            if (gamepadFocused)
            {
                float inset = 2.5f * sc;
                var ring = new RectangleF(rc.X + inset, rc.Y + inset, rc.Width - inset * 2, rc.Height - inset * 2);
                using var outerShadow = new Pen(Color.FromArgb((int)Math.Round(150 * revealAlpha), 0, 0, 0), Math.Max(3.4f, 3.6f * sc));
                using var whitePen = new Pen(Color.FromArgb((int)Math.Round(250 * revealAlpha), 255, 255, 255), Math.Max(2f, 2.2f * sc));
                g.DrawEllipse(outerShadow, ring);
                g.DrawEllipse(whitePen, ring);
            }

            float cx = rc.X + rc.Width * 0.5f;
            float cy = rc.Y + rc.Height * 0.5f;
            float s = (kind == 1 ? 8.2f : 6.6f) * sc;

            // 饱满清晰的矢量媒体图标 + 克制单层微影（随 revealAlpha 平滑淡入淡出）
            for (int pass = 0; pass < 2; pass++)
            {
                float oy = pass == 0 ? Math.Max(1f, 1.2f * sc) : 0f;
                int a = pass == 0
                    ? (int)Math.Round(120 * revealAlpha)
                    : (int)Math.Round((hovered ? 255 : 242) * revealAlpha);
                if (a <= 1) continue;
                using var br = new SolidBrush(pass == 0
                    ? Color.FromArgb(a, 0, 0, 0)
                    : Color.FromArgb(a, 255, 255, 255));

                if (kind == 1)
                {
                    if (playing)
                    {
                        float bw = 3.4f * sc, bh = s * 1.95f, sp = 2.8f * sc;
                        g.FillRectangle(br, cx - sp - bw, cy - bh * 0.5f + oy, bw, bh);
                        g.FillRectangle(br, cx + sp, cy - bh * 0.5f + oy, bw, bh);
                    }
                    else
                    {
                        var pts = new[]
                        {
                            new PointF(cx - s * 0.52f, cy - s + oy),
                            new PointF(cx + s * 0.96f, cy + oy),
                            new PointF(cx - s * 0.52f, cy + s + oy)
                        };
                        g.FillPolygon(br, pts);
                    }
                }
                else if (kind == 0)
                {
                    float barW = 2.4f * sc;
                    g.FillRectangle(br, cx - s, cy - s * 0.85f + oy, barW, s * 1.7f);
                    var pts = new[]
                    {
                        new PointF(cx - s + barW + 1.2f * sc, cy + oy),
                        new PointF(cx + s, cy - s * 0.85f + oy),
                        new PointF(cx + s, cy + s * 0.85f + oy)
                    };
                    g.FillPolygon(br, pts);
                }
                else
                {
                    float barW = 2.4f * sc;
                    var pts = new[]
                    {
                        new PointF(cx - s, cy - s * 0.85f + oy),
                        new PointF(cx + s - barW - 1.2f * sc, cy + oy),
                        new PointF(cx - s, cy + s * 0.85f + oy)
                    };
                    g.FillPolygon(br, pts);
                    g.FillRectangle(br, cx + s - barW, cy - s * 0.85f + oy, barW, s * 1.7f);
                }
            }
        }

        private void OnNpMouseMove(int x, int y)
        {
            int nextHover = HitMediaButton(x, y);
            if (nextHover != hoverBtn)
            {
                hoverBtn = nextHover;
                RenderNowPlayingIfNeeded();
            }
        }

        private void OnNpMouseLeave()
        {
            if (hoverBtn != -1)
            {
                hoverBtn = -1;
                RenderNowPlayingIfNeeded();
            }
        }

        private void OnNpClick(int x, int y)
        {
            int btn = HitMediaButton(x, y);
            if (btn == 0) npMon.Previous();
            else if (btn == 1) npMon.TogglePlayPause();
            else if (btn == 2) npMon.Next();
        }

        private int HitMediaButton(int x, int y)
        {
            if (npCtrlReveal < 0.35f) return -1;
            var pt = new PointF(x, y);
            if (prevRect.Contains(pt)) return 0;
            if (playRect.Contains(pt)) return 1;
            if (nextRect.Contains(pt)) return 2;
            return -1;
        }

        // ================================================================
        //  2) 底部流光胶囊音频频谱（30fps，100% 透明底 + 峰值帽）
        // ================================================================

        private void TickSpectrum()
        {
            if (!cfg.showSpectrum)
            {
                AudioSpectrum.SetConsumerActive(false);
                specHost.SetVisible(false);
                return;
            }

            long nowMs = Environment.TickCount64;
            if (nowMs - lastCoverCheckMs >= 220)
            {
                lastCoverCheckMs = nowMs;
                specMaximized = HasMaximizedExternalWindow();
            }

            // 未最大化时保持音频监听就绪，一旦有声或窗口还原立即丝滑淡入；完全淡出后才休眠采集线程 0% CPU
            if (!specMaximized) AudioSpectrum.SetConsumerActive(true);

            bool wantShow = !specMaximized && AudioSpectrum.Active;
            float fadeTarget = wantShow ? 1f : 0f;
            float fadeStep = wantShow ? 0.13f : 0.14f; // ~240ms 平滑渐入渐出
            if (Math.Abs(fadeTarget - specFade) <= fadeStep) specFade = fadeTarget;
            else specFade += wantShow ? fadeStep : -fadeStep;

            if (specFade <= 0.004f)
            {
                specHost.SetVisible(false);
                if (specMaximized) AudioSpectrum.SetConsumerActive(false);
                return;
            }

            float easedFade = specFade * specFade * (3f - 2f * specFade);
            float masterOpacity = (float)Math.Clamp(cfg.spectrumOpacity, 0.15, 1.0) * easedFade;

            int barCount = Math.Clamp(cfg.spectrumBars, 16, 128);
            float[] bands = AudioSpectrum.Bands(barCount);
            if (bands == null || bands.Length == 0)
            {
                if (specHost.Visible) specHost.SetAlpha(masterOpacity);
                return;
            }
            float[] peaks = AudioSpectrum.Peaks;

            float sc = (float)dpiScale;
            double widthFrac = Math.Clamp(cfg.spectrumWidth, 0.25, 0.90);
            int w = Math.Max(160, (int)Math.Round(workArea.Width * widthFrac));
            int h = Math.Max(36, (int)Math.Round(Math.Clamp(cfg.spectrumHeight, 24, 160) * sc) + (int)Math.Round(10 * sc));
            int bottomLiftPx = (int)Math.Round(Math.Clamp(cfg.bottomLift, 4, 80) * sc);
            int baseX = workArea.Left + (workArea.Width - w) / 2;
            int baseY = workArea.Bottom - bottomLiftPx - h;
            int x = Math.Clamp(baseX + (int)Math.Round(cfg.spectrumOffsetX * sc), workArea.Left, Math.Max(workArea.Left, workArea.Right - w));
            int y = Math.Clamp(baseY - (int)Math.Round(cfg.spectrumOffsetY * sc), workArea.Top, Math.Max(workArea.Top, workArea.Bottom - h));
            float barFillRatio = (float)Math.Clamp(cfg.spectrumBarWidth, 0.35, 0.95);
            bool drawPeaks = cfg.spectrumPeakCaps && peaks != null && peaks.Length >= barCount;

            specHost.Render(x, y, w, h, masterOpacity, (g, cw, ch) =>
            {
                float padBottom = 3f * sc;
                float capH = Math.Max(2f, 2.4f * sc);
                float capGap = 2.6f * sc;
                float topReserve = drawPeaks ? (capH + capGap + 2f * sc) : (4f * sc);
                float usableH = Math.Max(10f, ch - padBottom - topReserve);
                float slotW = cw / (float)barCount;
                float bw = Math.Max(2f * sc, slotW * barFillRatio);
                string style = cfg.spectrumStyle ?? "Capsule";
                bool isSharp = string.Equals(style, "Sharp", StringComparison.OrdinalIgnoreCase);
                bool isWave = string.Equals(style, "Wave", StringComparison.OrdinalIgnoreCase);
                float rad = isSharp ? 0f : Math.Min(bw * 0.5f, 3.5f * sc);

                Color botCol = cfg.spectrumFollowAccent
                    ? Color.FromArgb(185, accentColor.R, accentColor.G, accentColor.B)
                    : Color.FromArgb(185, 226, 232, 245);
                using var barBrush = new LinearGradientBrush(
                    new RectangleF(0, 0, 1, ch),
                    Color.FromArgb(245, 255, 255, 255),
                    botCol,
                    90f);
                using var shadowBrush = new SolidBrush(Color.FromArgb(56, 0, 0, 0));
                using var capBrush = new SolidBrush(Color.FromArgb(232, 255, 255, 255));

                if (isWave)
                {
                    // 圆润线条模式：丝滑 Cardinal 样条柔光波形 + 底部空气感渐隐雾面
                    int n = Math.Min(barCount, bands.Length);
                    if (n < 2) return;
                    var pts = new PointF[n];
                    var peakPts = drawPeaks ? new PointF[n] : null;
                    float baseY = ch - padBottom;
                    for (int i = 0; i < n; i++)
                    {
                        float lv = Math.Clamp(bands[i], 0f, 1f);
                        float px = (i + 0.5f) * slotW;
                        float py = baseY - Math.Max(2f * sc, lv * usableH);
                        pts[i] = new PointF(px, py);
                        if (drawPeaks)
                        {
                            float pk = Math.Max(lv, Math.Clamp(peaks[i], 0f, 1f));
                            float ky = Math.Max(1.5f * sc, baseY - Math.Max(2f * sc, pk * usableH) - capGap - 1.5f * sc);
                            peakPts[i] = new PointF(px, ky);
                        }
                    }

                    // 波形下方轻盈渐隐面积雾
                    using (var fillPath = new GraphicsPath())
                    {
                        fillPath.AddLine(pts[0].X, baseY, pts[0].X, pts[0].Y);
                        fillPath.AddCurve(pts, 0.45f);
                        fillPath.AddLine(pts[n - 1].X, pts[n - 1].Y, pts[n - 1].X, baseY);
                        fillPath.CloseFigure();
                        Color mistTop = cfg.spectrumFollowAccent
                            ? Color.FromArgb(92, accentColor.R, accentColor.G, accentColor.B)
                            : Color.FromArgb(78, 240, 246, 255);
                        using var fillBr = new LinearGradientBrush(new RectangleF(0, 0, 1, ch), mistTop, Color.FromArgb(0, mistTop.R, mistTop.G, mistTop.B), 90f);
                        g.FillPath(fillBr, fillPath);
                    }

                    // 柔和暗影底线 + 主流光圆润线条
                    float lineW = Math.Max(2.2f, Math.Clamp(barFillRatio * 3.4f, 1.8f, 4.2f) * sc);
                    using (var shPen = new Pen(Color.FromArgb(62, 0, 0, 0), lineW + 1.2f * sc) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        var shPts = new PointF[n];
                        for (int i = 0; i < n; i++) shPts[i] = new PointF(pts[i].X, pts[i].Y + 1.4f * sc);
                        g.DrawCurve(shPen, shPts, 0.45f);
                    }
                    using (var linePen = new Pen(barBrush, lineW) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawCurve(linePen, pts, 0.45f);

                    // 常驻峰值悬浮流光线（与主线平滑并行、峰值处柔和浮起）
                    if (drawPeaks)
                    {
                        using var pkPen = new Pen(Color.FromArgb(195, 255, 255, 255), Math.Max(1.4f, 1.6f * sc))
                        {
                            LineJoin = LineJoin.Round,
                            StartCap = LineCap.Round,
                            EndCap = LineCap.Round
                        };
                        g.DrawCurve(pkPen, peakPts, 0.45f);
                    }
                    return;
                }

                for (int i = 0; i < barCount && i < bands.Length; i++)
                {
                    float lv = Math.Clamp(bands[i], 0f, 1f);
                    float bh = Math.Max(2.2f * sc, lv * usableH);
                    float bx = i * slotW + (slotW - bw) * 0.5f;
                    float by = ch - padBottom - bh;

                    if (isSharp)
                    {
                        g.FillRectangle(shadowBrush, bx, by + 1.2f * sc, bw, bh);
                        g.FillRectangle(barBrush, bx, by, bw, bh);
                    }
                    else
                    {
                        using (var sp = RoundedRect(new RectangleF(bx, by + 1.2f * sc, bw, bh), rad))
                            g.FillPath(shadowBrush, sp);
                        using (var bp = RoundedRect(new RectangleF(bx, by, bw, bh), rad))
                            g.FillPath(barBrush, bp);
                    }

                    // 悬浮帽：开启即全段常驻并随峰值重力顺滑悬浮/回落，彻底不再时有时无！
                    if (drawPeaks)
                    {
                        float pk = Math.Max(lv, Math.Clamp(peaks[i], 0f, 1f));
                        float pkTop = Math.Min(by, ch - padBottom - Math.Max(2.2f * sc, pk * usableH));
                        float py = Math.Max(1f, pkTop - capH - capGap);
                        if (isSharp)
                        {
                            g.FillRectangle(capBrush, bx, py, bw, capH);
                        }
                        else
                        {
                            using var cp = RoundedRect(new RectangleF(bx, py, bw, capH), capH * 0.5f);
                            g.FillPath(capBrush, cp);
                        }
                    }
                }
            });
            specHost.SetVisible(true);
        }

        /// <summary>检测主屏幕是否存在最大化或无边框全屏的外部应用窗口（游戏/视频全屏时自动淡出隐藏频谱并休眠）。</summary>
        private bool HasMaximizedExternalWindow()
        {
            bool found = false;
            Rectangle scr = Native.PrimaryScreenBounds();
            int waCx = workArea.Left + workArea.Width / 2;
            int waCy = workArea.Top + workArea.Height / 2;
            Native.EnumWindows((h, lp) =>
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == selfPid) return true;
                if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                bool zoomed = IsZoomed(h);
                if (!zoomed)
                {
                    // 非最大化窗口跳过点击穿透/工具浮层，避免桌面壁纸或透明覆盖层误触发
                    int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                    if ((ex & (Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW)) != 0)
                        return true;
                }

                var sb = new System.Text.StringBuilder(64);
                Native.GetClassName(h, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                    cls == "Shell_SecondaryTrayWnd" || cls == "Windows.UI.Core.CoreWindow")
                    return true;

                if (!Native.GetWindowRect(h, out RECT rc)) return true;

                bool coversScreen = rc.Left <= scr.Left + 2 && rc.Top <= scr.Top + 2 &&
                                    rc.Right >= scr.Right - 2 && rc.Bottom >= scr.Bottom - 2;
                bool coversWorkArea = rc.Left <= workArea.Left + 2 && rc.Top <= workArea.Top + 2 &&
                                      rc.Right >= workArea.Right - 2 && rc.Bottom >= workArea.Bottom - 2;
                bool zoomedOnPrimary = zoomed &&
                                       waCx >= rc.Left && waCx <= rc.Right &&
                                       waCy >= rc.Top && waCy <= rc.Bottom;

                if (zoomedOnPrimary || coversScreen || coversWorkArea)
                {
                    found = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        // ================================================================
        //  工具方法（天气、阴影字体、圆角路径、位图解码）
        // ================================================================

        private async Task FetchWeatherAsync(string city)
        {
            try
            {
                string manual = (city ?? "").Trim();

                // 未手动填城市时，优先调用 Windows 原生定位服务拿真实经纬度（彻底不受代理/梯子 IP 影响！）
                if (manual.Length == 0 && !geoResolved)
                    await TryResolveWindowsLocationAsync();

                string url;
                if (manual.Length > 0)
                    url = $"https://wttr.in/{Uri.EscapeDataString(manual)}?format=j1&lang=zh";
                else if (geoResolved)
                    url = $"https://wttr.in/~{geoLat.ToString("0.####", CultureInfo.InvariantCulture)},{geoLon.ToString("0.####", CultureInfo.InvariantCulture)}?format=j1&lang=zh";
                else
                    url = "https://wttr.in/?format=j1&lang=zh";

                string json = await WeatherHttp.GetStringAsync(url);
                using var doc = JsonDocument.Parse(json);
                var cc = doc.RootElement.GetProperty("current_condition")[0];
                string temp = cc.GetProperty("temp_C").GetString() ?? "";

                string descZh = "";
                if (cc.TryGetProperty("lang_zh", out var lz) && lz.GetArrayLength() > 0)
                    descZh = (lz[0].GetProperty("value").GetString() ?? "").Trim();
                if (string.IsNullOrEmpty(descZh) && cc.TryGetProperty("lang_zh-cn", out var lzcn) && lzcn.GetArrayLength() > 0)
                    descZh = (lzcn[0].GetProperty("value").GetString() ?? "").Trim();
                string descEn = "";
                if (cc.TryGetProperty("weatherDesc", out var wd) && wd.GetArrayLength() > 0)
                    descEn = (wd[0].GetProperty("value").GetString() ?? "").Trim();

                string finalDesc = !string.IsNullOrEmpty(descZh) && HasCjk(descZh)
                    ? descZh
                    : TranslateWeatherZh(descEn);

                string area = "";
                if (doc.RootElement.TryGetProperty("nearest_area", out var na) && na.GetArrayLength() > 0)
                    area = (na[0].GetProperty("areaName")[0].GetProperty("value").GetString() ?? "").Trim();

                string cityShow;
                if (manual.Length > 0)
                {
                    cityShow = manual;
                }
                else if (geoResolved)
                {
                    if (string.IsNullOrEmpty(geoCityZh))
                        geoCityZh = await ReverseCityZhAsync(geoLat, geoLon);
                    cityShow = !string.IsNullOrEmpty(geoCityZh) ? geoCityZh : area;
                }
                else
                {
                    cityShow = area;
                }

                string txt = $"{cityShow} · {temp}°C {finalDesc}".Trim(' ', '·');
                uiQueue?.TryEnqueue(() =>
                {
                    weatherText = txt;
                    weatherDescEn = descEn;
                    weatherDescZh = finalDesc;
                    lastClockSig = "";
                    RenderClockIfNeeded();
                });
            }
            catch { }
        }

        private async Task TryResolveWindowsLocationAsync()
        {
            try
            {
                var loc = new Geolocator { DesiredAccuracy = PositionAccuracy.Default };
                var posTask = loc.GetGeopositionAsync(TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(6)).AsTask();
                var completed = await Task.WhenAny(posTask, Task.Delay(6500));
                if (completed == posTask && posTask.Status == TaskStatus.RanToCompletion && posTask.Result?.Coordinate?.Point != null)
                {
                    var gp = posTask.Result.Coordinate.Point.Position;
                    if (!double.IsNaN(gp.Latitude) && !double.IsNaN(gp.Longitude))
                    {
                        geoLat = gp.Latitude;
                        geoLon = gp.Longitude;
                        geoResolved = true;
                    }
                }
            }
            catch { }
        }

        private static async Task<string> ReverseCityZhAsync(double lat, double lon)
        {
            try
            {
                string url = $"https://nominatim.openstreetmap.org/reverse?format=jsonv2&accept-language=zh-CN,zh&lat={lat.ToString("0.####", CultureInfo.InvariantCulture)}&lon={lon.ToString("0.####", CultureInfo.InvariantCulture)}";
                string j = await WeatherHttp.GetStringAsync(url);
                using var doc = JsonDocument.Parse(j);
                if (doc.RootElement.TryGetProperty("address", out var addr))
                {
                    string[] keys = { "city", "municipality", "state_district", "county", "town", "village" };
                    foreach (string k in keys)
                    {
                        if (addr.TryGetProperty(k, out var val))
                        {
                            string v = (val.GetString() ?? "").Trim();
                            if (!string.IsNullOrEmpty(v))
                                return v.Length > 2 && (v.EndsWith("市") || v.EndsWith("镇") || v.EndsWith("县"))
                                    ? v.Substring(0, v.Length - 1) : v;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool HasCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s) if (c >= 0x4E00 && c <= 0x9FFF) return true;
            return false;
        }

        private static string TranslateWeatherZh(string desc)
        {
            if (string.IsNullOrWhiteSpace(desc)) return "";
            if (HasCjk(desc)) return desc;
            string d = desc.ToLowerInvariant();
            if (d.Contains("thunder") || d.Contains("storm")) return "雷阵雨";
            if (d.Contains("blizzard") || d.Contains("heavy snow")) return "大雪";
            if (d.Contains("sleet")) return "雨夹雪";
            if (d.Contains("snow")) return "小雪";
            if (d.Contains("heavy rain") || d.Contains("torrential")) return "大雨";
            if (d.Contains("moderate rain")) return "中雨";
            if (d.Contains("shower")) return "阵雨";
            if (d.Contains("drizzle") || d.Contains("light rain") || d.Contains("patchy rain")) return "小雨";
            if (d.Contains("rain")) return "有雨";
            if (d.Contains("fog") || d.Contains("freezing fog")) return "大雾";
            if (d.Contains("mist")) return "薄雾";
            if (d.Contains("haze") || d.Contains("smoke")) return "霾";
            if (d.Contains("overcast")) return "阴";
            if (d.Contains("partly cloudy") || d.Contains("scattered")) return "局部多云";
            if (d.Contains("cloud")) return "多云";
            if (d.Contains("sunny")) return "晴";
            if (d.Contains("clear")) return "晴朗";
            return desc;
        }

        private static void DrawShadowText(Graphics g, string text, Font font, float x, float y, Color color, float sc)
        {
            if (string.IsNullOrEmpty(text)) return;
            // 复刻 v4 单层克制微影，消除双层硬影导致的发糊脏边，保留自然字距
            float off = Math.Max(1f, font.Size * 0.04f);
            using var sh = new SolidBrush(Color.FromArgb((int)(color.A * 0.50f), 0, 0, 0));
            using var fg = new SolidBrush(color);
            g.DrawString(text, font, sh, x, y + off);
            g.DrawString(text, font, fg, x, y);
        }

        private static void DrawShadowTextClipped(Graphics g, string text, Font font, RectangleF rc, Color color, float sc)
        {
            if (string.IsNullOrEmpty(text)) return;
            float off = Math.Max(1f, font.Size * 0.04f);
            using var sh = new SolidBrush(Color.FromArgb((int)(color.A * 0.50f), 0, 0, 0));
            using var fg = new SolidBrush(color);

            if (!ContainsEmojiOrSymbol(text))
            {
                using var sf = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
                var shRc = new RectangleF(rc.X, rc.Y + off, rc.Width, rc.Height);
                g.DrawString(text, font, sh, shRc, sf);
                g.DrawString(text, font, fg, rc, sf);
                return;
            }

            // 含 Emoji / 符号时按完整字素簇分段切换 Segoe UI Emoji，解决 GDI+ 无法回退导致方框字形的问题
            using var emojiFont = new Font("Segoe UI Emoji", Math.Max(8f, font.Size * 0.94f), FontStyle.Regular, GraphicsUnit.Pixel);
            using var sfTypo = new StringFormat(StringFormat.GenericTypographic)
            {
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
            };

            float ellipsisW = g.MeasureString("…", font, 200, sfTypo).Width;
            var elements = new System.Collections.Generic.List<(string Text, bool IsEmoji, float Width)>();
            var en = System.Globalization.StringInfo.GetTextElementEnumerator(text);
            float totalW = 0f;
            while (en.MoveNext())
            {
                string elem = en.GetTextElement();
                bool isEm = NeedsEmojiFont(elem);
                // 去除 GDI+ 偶发占位的变体选择符 FE0F/FE0E，避免 Emoji 旁多出空白或豆腐块
                string drawElem = isEm ? elem.Replace("\uFE0F", "").Replace("\uFE0E", "") : elem;
                if (string.IsNullOrEmpty(drawElem)) continue;
                float w = g.MeasureString(drawElem, isEm ? emojiFont : font, 400, sfTypo).Width;
                if (isEm && w > font.Size * 1.45f) w = font.Size * 1.25f;
                elements.Add((drawElem, isEm, w));
                totalW += w;
            }

            bool needEllipsis = totalW > rc.Width;
            float maxX = needEllipsis ? Math.Max(rc.X, rc.Right - ellipsisW) : rc.Right;

            var st = g.Save();
            g.SetClip(rc, CombineMode.Intersect);
            float curX = rc.X;
            bool truncated = false;
            int idx = 0;
            while (idx < elements.Count)
            {
                bool isEm = elements[idx].IsEmoji;
                if (isEm)
                {
                    var item = elements[idx];
                    if (needEllipsis && curX + item.Width > maxX && curX > rc.X) { truncated = true; break; }
                    float ey = rc.Y + (font.Size - emojiFont.Size) * 0.35f;
                    g.DrawString(item.Text, emojiFont, sh, curX, ey + off, sfTypo);
                    g.DrawString(item.Text, emojiFont, fg, curX, ey, sfTypo);
                    curX += item.Width;
                    idx++;
                }
                else
                {
                    // 合并连续普通文本片段一次绘制，保留自然字距与 Kerning
                    var sb = new System.Text.StringBuilder();
                    float runW = 0f;
                    while (idx < elements.Count && !elements[idx].IsEmoji)
                    {
                        if (needEllipsis && curX + runW + elements[idx].Width > maxX && (curX > rc.X || sb.Length > 0))
                        {
                            truncated = true;
                            break;
                        }
                        sb.Append(elements[idx].Text);
                        runW += elements[idx].Width;
                        idx++;
                    }
                    if (sb.Length > 0)
                    {
                        string run = sb.ToString();
                        g.DrawString(run, font, sh, curX, rc.Y + off, sfTypo);
                        g.DrawString(run, font, fg, curX, rc.Y, sfTypo);
                        curX += g.MeasureString(run, font, 4000, sfTypo).Width;
                    }
                    if (truncated) break;
                }
            }

            if (truncated)
            {
                g.DrawString("…", font, sh, curX, rc.Y + off, sfTypo);
                g.DrawString("…", font, fg, curX, rc.Y, sfTypo);
            }
            g.Restore(st);
        }

        private static bool ContainsEmojiOrSymbol(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (char.IsSurrogate(ch) || ch == '\uFE0F' || ch == '\u200D' ||
                    (ch >= '\u2300' && ch <= '\u23FF') ||
                    (ch >= '\u2600' && ch <= '\u27BF') ||
                    (ch >= '\u2B00' && ch <= '\u2BFF'))
                    return true;
            }
            return false;
        }

        private static bool NeedsEmojiFont(string elem)
        {
            if (string.IsNullOrEmpty(elem)) return false;
            for (int i = 0; i < elem.Length; i++)
            {
                char ch = elem[i];
                if (char.IsSurrogate(ch) || ch == '\uFE0F' || ch == '\u200D' ||
                    (ch >= '\u2300' && ch <= '\u23FF') ||
                    (ch >= '\u2600' && ch <= '\u27BF') ||
                    (ch >= '\u2B00' && ch <= '\u2BFF'))
                    return true;
            }
            return false;
        }

        private static void DrawCoverCrop(Graphics g, Bitmap bmp, RectangleF dest)
        {
            float scale = Math.Max(dest.Width / bmp.Width, dest.Height / bmp.Height);
            float sw = dest.Width / scale;
            float sh = dest.Height / scale;
            float sx = (bmp.Width - sw) * 0.5f;
            float sy = (bmp.Height - sh) * 0.5f;
            g.DrawImage(bmp, dest, new RectangleF(sx, sy, sw, sh), GraphicsUnit.Pixel);
        }

        private static Bitmap DecodeBitmap(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                using var ms = new MemoryStream(bytes);
                using var src = new Bitmap(ms);
                return new Bitmap(src);
            }
            catch { return null; }
        }

        /// <summary>
        /// 生成空气感纯椭圆径向柔雾底板（高显色度同步主题强调色，采用 (1-r²)^2.5 宽幅高斯式渐隐彻底融进壁纸）。
        /// </summary>
        private static Bitmap BuildFeatheredGlassCloud(int cw, int ch, float maxAlpha, Color tint)
        {
            if (cw <= 8 || ch <= 8) return null;
            var bmp = new Bitmap(cw, ch, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            var px = new byte[cw * ch * 4];

            float cx = (cw - 1) * 0.5f;
            float cy = (ch - 1) * 0.5f;
            float invRx = 1f / Math.Max(1f, cx);
            float invRy = 1f / Math.Max(1f, cy);

            // 直接保留 84% 主题强调色原色（拒绝压暗成死黑！），极亮纯白主题时轻微控透保白字清晰度
            float luma = (tint.R * 0.299f + tint.G * 0.587f + tint.B * 0.114f) / 255f;
            float effAlpha = luma > 0.85f ? Math.Min(maxAlpha, 84f) : maxAlpha;
            float baseR = Math.Clamp(tint.R * 0.84f, 0f, 255f);
            float baseG = Math.Clamp(tint.G * 0.84f, 0f, 255f);
            float baseB = Math.Clamp(tint.B * 0.84f, 0f, 255f);

            int stride = cw * 4;
            for (int y = 0; y < ch; y++)
            {
                float ny = (y - cy) * invRy;
                float ny2 = ny * ny;
                if (ny2 >= 1f) continue;
                int row = y * stride;

                for (int x = 0; x < cw; x++)
                {
                    float nx = (x - cx) * invRx;
                    float r2 = nx * nx + ny2;
                    if (r2 >= 1f) continue;

                    float u = 1f - r2;
                    float alpha = u * u * (float)Math.Sqrt(u);

                    byte ba = (byte)Math.Clamp((int)Math.Round(alpha * effAlpha), 0, 255);
                    if (ba == 0) continue;

                    int o = row + x * 4;
                    px[o] = (byte)((baseB * ba) / 255f);
                    px[o + 1] = (byte)((baseG * ba) / 255f);
                    px[o + 2] = (byte)((baseR * ba) / 255f);
                    px[o + 3] = ba;
                }
            }

            var bd = bmp.LockBits(new Rectangle(0, 0, cw, ch),
                System.Drawing.Imaging.ImageLockMode.WriteOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try { System.Runtime.InteropServices.Marshal.Copy(px, 0, bd.Scan0, px.Length); }
            finally { bmp.UnlockBits(bd); }
            return bmp;
        }

        private static void DrawFeatheredGlassCloud(Graphics g, int cw, int ch, float maxAlpha, Color tint)
        {
            using var bmp = BuildFeatheredGlassCloud(cw, ch, maxAlpha, tint);
            if (bmp != null) g.DrawImageUnscaled(bmp, 0, 0);
        }

        private static GraphicsPath RoundedRect(RectangleF rc, float r)
        {
            var gp = new GraphicsPath();
            float d = Math.Min(r * 2f, Math.Min(rc.Width, rc.Height));
            if (d <= 0.5f) { gp.AddRectangle(rc); return gp; }
            gp.AddArc(rc.X, rc.Y, d, d, 180, 90);
            gp.AddArc(rc.Right - d, rc.Y, d, d, 270, 90);
            gp.AddArc(rc.Right - d, rc.Bottom - d, d, d, 0, 90);
            gp.AddArc(rc.X, rc.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        private static string FormatDate(DateTime d)
        {
            string[] w = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
            return $"{d:M月d日} {w[(int)d.DayOfWeek]}";
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            uiTimer.Stop();
            specTimer.Stop();
            hoverPollTimer.Stop();
            hakimiTimer.Stop();
            StopHoverRenderLoop();
            clockStaticBmp?.Dispose();
            clockStaticBmp = null;
            npCloudBmp?.Dispose();
            npCloudBmp = null;
            npCoverBmp?.Dispose();
            npCoverBmp = null;
            npMon.Changed -= OnNowPlayingChanged;
            npMon.Dispose();
            AudioSpectrum.Stop();
            specHost.Dispose();
            clockHost.Dispose();
            npHost.Dispose();
        }
    }
}
