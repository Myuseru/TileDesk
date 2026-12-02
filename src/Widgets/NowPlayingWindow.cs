using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Windows.Forms;

namespace TileDesk
{
    internal static class SvgPath
    {
        public static GraphicsPath Parse(string d)
        {
            var path = new GraphicsPath();
            if (string.IsNullOrEmpty(d)) return path;
            float cx = 0, cy = 0, startX = 0, startY = 0;
            int i = 0;
            char cmd = '\0';
            while (i < d.Length)
            {
                char ch = d[i];
                if (char.IsWhiteSpace(ch) || ch == ',') { i++; continue; }
                if (char.IsLetter(ch)) { cmd = ch; i++; }
                char up = char.ToUpperInvariant(cmd);
                bool rel = char.IsLower(cmd);
                if (up == 'Z') { path.CloseFigure(); cx = startX; cy = startY; cmd = '\0'; continue; }
                if (up == 'M' || up == 'L')
                {
                    if (!Num(d, ref i, out float a) || !Num(d, ref i, out float b)) break;
                    float nx = rel ? cx + a : a, ny = rel ? cy + b : b;
                    if (up == 'M') { path.StartFigure(); startX = nx; startY = ny; cmd = rel ? 'l' : 'L'; }
                    else path.AddLine(cx, cy, nx, ny);
                    cx = nx; cy = ny;
                }
                else if (up == 'H')
                {
                    if (!Num(d, ref i, out float a)) break;
                    float nx = rel ? cx + a : a;
                    path.AddLine(cx, cy, nx, cy); cx = nx;
                }
                else if (up == 'V')
                {
                    if (!Num(d, ref i, out float a)) break;
                    float ny = rel ? cy + a : a;
                    path.AddLine(cx, cy, cx, ny); cy = ny;
                }
                else if (up == 'C')
                {
                    if (!Num(d, ref i, out float a) || !Num(d, ref i, out float b) ||
                        !Num(d, ref i, out float c) || !Num(d, ref i, out float e) ||
                        !Num(d, ref i, out float f) || !Num(d, ref i, out float g)) break;
                    float x1 = rel ? cx + a : a, y1 = rel ? cy + b : b;
                    float x2 = rel ? cx + c : c, y2 = rel ? cy + e : e;
                    float x3 = rel ? cx + f : f, y3 = rel ? cy + g : g;
                    path.AddBezier(cx, cy, x1, y1, x2, y2, x3, y3);
                    cx = x3; cy = y3;
                }
                else { while (i < d.Length && !char.IsLetter(d[i])) i++; }
            }
            return path;
        }

        private static bool Num(string s, ref int i, out float v)
        {
            v = 0;
            while (i < s.Length && (s[i] == ' ' || s[i] == ',' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) i++;
            int start = i;
            if (i < s.Length && (s[i] == '-' || s[i] == '+')) i++;
            bool dot = false;
            while (i < s.Length)
            {
                char c = s[i];
                if (c >= '0' && c <= '9') { i++; continue; }
                if (c == '.' && !dot) { dot = true; i++; continue; }
                break;
            }
            if (i == start) return false;
            return float.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        }
    }

    /// <summary>
    /// 紧凑型 Win11 悬浮「正在播放」控件：
    ///   · 窗口不再全屏宽，只占面板本体 + 光晕边距，像素填充量骤降 80%+；
    ///   · 预解析并缓存全部按钮 SVG 矢量路径，消除每帧重复解析；
    ///   · 专辑封面氛围光晕、切歌交叉淡入 + 标题上滑入场、弹簧微交互按钮；
    ///   · 仅在动画或进度推进 ≥1px 时重绘，平时空闲零重绘零 CPU。
    /// </summary>
    internal sealed class NowPlayingWindow : Form
    {
        private const string IconPrevSvg = "M6 6h2v12H6zm3.5 6l8.5 6V6z";
        private const string IconNextSvg = "M6 18l8.5-6L6 6v12zM16 6v12h2V6h-2z";
        private const string IconPlaySvg = "M8 5v14l11-7z";
        private const string IconPauseSvg = "M6 19h4V5H6v14zm8-14v14h4V5h-4z";

        private readonly NowPlayingMonitor mon;
        private readonly Config cfg;
        private float scale;
        private readonly LayerSurface surface = new LayerSurface();
        private FrameClock clock;

        private int padOuter;
        private int panelW, panelH;
        private Rectangle rPanel, rCover, rTitle, rArtist, rBar, rTime, rPrev, rPlay, rNext;

        private Font fontTitle, fontArtist, fontTime;
        private GraphicsPath pathPrev, pathNext, pathPlay, pathPause;

        private Bitmap coverCurrent, coverPrev;
        private object coverKey;
        private string lastTrackKey = "";
        private float trackTrans = 1f;     // 0..1 切歌交叉淡入与滑动进度
        private Color ambientColor = Color.FromArgb(96, 165, 250);
        private Color ambientTarget = Color.FromArgb(96, 165, 250);
        private float ambR = 96f, ambG = 165f, ambB = 250f;

        private int hoverBtn;              // 0 无, 1 Prev, 2 Play, 3 Next, 4 Bar
        private int pressedBtn;
        private readonly Spring1D[] btnHover = { new Spring1D(0, 400, 0.78f), new Spring1D(0, 400, 0.78f), new Spring1D(0, 400, 0.78f) };
        private readonly Spring1D[] btnPress = { new Spring1D(0, 520, 0.80f), new Spring1D(0, 520, 0.80f), new Spring1D(0, 520, 0.80f) };
        private Spring1D chromeSpring = new Spring1D(1f, 220f, 0.90f);

        private bool seeking;
        private double seekRatio = -1;
        private int lastBarPx = -1;
        private int lastSec = -1;
        private int lastVisQ = -1;
        private int lastStateVersion = -1;
        private bool shown;
        private bool dirty = true;
        private double lastFrameTime;

        private bool coveredNow;
        private int coveredCheckAt;
        private Bitmap wallpaperBlur;

        public int BarCenterY => rBar.IsEmpty ? -1 : rBar.Y + rBar.Height / 2 - padOuter;
        public Point PanelScreenLocation => new Point(Location.X + padOuter, Location.Y + padOuter);
        public Color CurrentAccent => ambientColor;

        public NowPlayingWindow(NowPlayingMonitor monitor, Config config, float dpiScale)
        {
            mon = monitor;
            cfg = config;
            scale = dpiScale;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            AutoScaleMode = AutoScaleMode.None;

            pathPrev = SvgPath.Parse(IconPrevSvg);
            pathNext = SvgPath.Parse(IconNextSvg);
            pathPlay = SvgPath.Parse(IconPlaySvg);
            pathPause = SvgPath.Parse(IconPauseSvg);

            UpdateMetrics(dpiScale);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            clock = new FrameClock(Handle, "TileDesk-NPClock");
        }

        public void SetWallpaperBlur(Bitmap blur)
        {
            wallpaperBlur = blur;
            dirty = true;
            Wake();
        }

        public void UpdateMetrics(float dpiScale)
        {
            scale = dpiScale;
            panelW = Math.Max(320, (int)Math.Round(cfg.npWidth * scale));
            panelH = Math.Max(48, (int)Math.Round(cfg.npHeight * scale));
            padOuter = (int)Math.Round(18 * scale); // 给专辑光晕与阴影留足空间

            Size want = new Size(panelW + padOuter * 2, panelH + padOuter * 2);
            if (ClientSize != want) ClientSize = want;
            Relayout();
            DisposeFonts();
            dirty = true;
            Wake();
        }

        private void Relayout()
        {
            rPanel = new Rectangle(padOuter, padOuter, panelW, panelH);
            int pad = (int)Math.Round(6 * scale);
            int cover = panelH - pad * 2;
            rCover = new Rectangle(rPanel.X + pad, rPanel.Y + pad, cover, cover);

            int bw = (int)Math.Round(40 * scale);
            int bh = (int)Math.Round(40 * scale);
            int bgap = (int)Math.Round(10 * scale);
            int totalBtn = bw * 3 + bgap * 2;
            int bx = rPanel.Right - (int)Math.Round(14 * scale) - totalBtn;
            int by = rPanel.Y + (panelH - bh) / 2;
            rPrev = new Rectangle(bx, by, bw, bh);
            rPlay = new Rectangle(rPrev.Right + bgap, by, bw, bh);
            rNext = new Rectangle(rPlay.Right + bgap, by, bw, bh);

            int left = rCover.Right + (int)Math.Round(16 * scale);
            int right = bx - (int)Math.Round(22 * scale);
            int cw = Math.Max(80, right - left);

            int titleH = (int)Math.Round(25 * scale);
            int artistH = (int)Math.Round(18 * scale);
            rTitle = new Rectangle(left, rPanel.Y + (int)Math.Round(8 * scale), cw, titleH);
            rArtist = new Rectangle(left, rTitle.Bottom + (int)Math.Round(1 * scale), cw - (int)Math.Round(82 * scale), artistH);
            rTime = new Rectangle(rArtist.Right, rArtist.Y, (int)Math.Round(82 * scale), artistH);
            rBar = new Rectangle(left, rPanel.Bottom - (int)Math.Round(14 * scale), cw, (int)Math.Round(4.5f * scale));
        }

        private void EnsureFonts()
        {
            if (fontTitle != null) return;
            string fam = "Microsoft YaHei UI";
            fontTitle = new Font(fam, Math.Max(13f, 17.5f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
            fontArtist = new Font(fam, Math.Max(10f, 12.8f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
            fontTime = new Font("Segoe UI", Math.Max(9.5f, 11.8f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private void DisposeFonts()
        {
            fontTitle?.Dispose(); fontTitle = null;
            fontArtist?.Dispose(); fontArtist = null;
            fontTime?.Dispose(); fontTime = null;
        }

        public void Sync(Rectangle targetPanelScreenRect, float wallFade, bool enabled)
        {
            if (IsDisposed || mon == null) return;
            if (!enabled)
            {
                if (shown) { shown = false; clock?.SetRate(0); Hide(); }
                return;
            }

            float v = mon.Visibility;
            if (v <= 0.01f)
            {
                if (shown) { shown = false; clock?.SetRate(0); Hide(); }
                return;
            }

            Point wantLoc = new Point(targetPanelScreenRect.X - padOuter, targetPanelScreenRect.Y - padOuter);
            if (!shown)
            {
                shown = true;
                Location = wantLoc;
                Show();
                lastVisQ = -1;
                lastSec = -1;
                dirty = true;
            }
            else if (Location != wantLoc)
            {
                Location = wantLoc;
            }

            // 鼠标进入紧凑面板时立即唤亮按钮
            float wantChrome = wallFade;
            try
            {
                Point cp = PointToClient(Cursor.Position);
                if (rPanel.Contains(cp)) wantChrome = 1f;
            }
            catch { }

            if (Math.Abs(chromeSpring.Target - wantChrome) > 0.005f)
            {
                chromeSpring.Target = wantChrome;
                Wake();
            }

            var st = mon.Latest;
            if (st.Version != lastStateVersion || (int)(v * 128) != lastVisQ ||
                (st.Playing && (int)st.PositionNow.TotalSeconds != lastSec))
            {
                dirty = true;
                Wake();
            }
        }

        private void Wake()
        {
            if (!shown || IsDisposed) return;
            clock?.SetRate(cfg.highRefreshRate ? Math.Min(90, Native.GetDisplayRefreshRate()) : 60);
            clock?.Kick();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)FrameClock.WM_APP_FRAME)
            {
                OnFrame();
                return;
            }
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = new IntPtr(Native.MA_NOACTIVATE); return; }
            base.WndProc(ref m);
        }

        private void OnFrame()
        {
            clock?.FrameConsumed();
            if (!shown || IsDisposed || mon == null) { clock?.SetRate(0); return; }

            double now = Clock.Now;
            float dt = lastFrameTime == 0 ? 0.016f : (float)(now - lastFrameTime);
            lastFrameTime = now;
            if (dt <= 0f || dt > 0.08f) dt = 0.016f;

            var st = mon.Latest;
            bool anim = false;

            // 切歌检测与交叉淡入动画触发
            if (st.Version != lastStateVersion)
            {
                lastStateVersion = st.Version;
                string key = st.TrackKey;
                if (!string.IsNullOrEmpty(key) && key != lastTrackKey)
                {
                    if (!string.IsNullOrEmpty(lastTrackKey) && cfg.fluentMotion)
                    {
                        coverPrev?.Dispose();
                        coverPrev = coverCurrent != null ? new Bitmap(coverCurrent) : null;
                        trackTrans = 0f;
                    }
                    lastTrackKey = key;
                }
                ambientTarget = st.CoverAccent;
                dirty = true;
            }

            if (trackTrans < 1f)
            {
                trackTrans = Math.Min(1f, trackTrans + dt / 0.36f);
                if (trackTrans >= 1f) { coverPrev?.Dispose(); coverPrev = null; }
                anim = true; dirty = true;
            }

            if (ambientColor != ambientTarget)
            {
                float k = 1f - (float)Math.Exp(-6.5f * dt);
                ambR += (ambientTarget.R - ambR) * k;
                ambG += (ambientTarget.G - ambG) * k;
                ambB += (ambientTarget.B - ambB) * k;
                if (Math.Abs(ambR - ambientTarget.R) < 0.8f &&
                    Math.Abs(ambG - ambientTarget.G) < 0.8f &&
                    Math.Abs(ambB - ambientTarget.B) < 0.8f)
                {
                    ambR = ambientTarget.R; ambG = ambientTarget.G; ambB = ambientTarget.B;
                    ambientColor = ambientTarget;
                }
                else
                {
                    ambientColor = Color.FromArgb(255, (int)Math.Round(ambR), (int)Math.Round(ambG), (int)Math.Round(ambB));
                    anim = true;
                }
                dirty = true;
            }

            float vis = mon.Visibility;
            int visQ = (int)(vis * 128f + 0.5f);
            if (visQ != lastVisQ) { lastVisQ = visQ; dirty = true; if (vis > 0.01f && vis < 0.99f) anim = true; }

            if (chromeSpring.Step(dt, cfg.fluentMotion)) { anim = true; dirty = true; }
            for (int i = 0; i < 3; i++)
            {
                btnHover[i].Target = (hoverBtn == i + 1) ? 1f : 0f;
                btnPress[i].Target = (pressedBtn == i + 1) ? 1f : 0f;
                if (btnHover[i].Step(dt, cfg.fluentMotion)) { anim = true; dirty = true; }
                if (btnPress[i].Step(dt, cfg.fluentMotion)) { anim = true; dirty = true; }
            }

            // 仅在进度条像素变化或秒数变化时触发重绘，播放中不再无脑 60fps 全量重绘！
            int barPx = (int)Math.Round(rBar.Width * (seeking && seekRatio >= 0 ? seekRatio : st.Progress));
            int sec = (int)st.PositionNow.TotalSeconds;
            if (barPx != lastBarPx || sec != lastSec)
            {
                lastBarPx = barPx;
                lastSec = sec;
                dirty = true;
            }

            if (dirty)
            {
                dirty = false;
                Render(st, vis);
            }

            // 如果正在播放但没有过渡动画，降频至 4Hz 即可（每 250ms 检查一次进度推进），空闲直接停摆 0Hz！
            if (anim) clock?.SetRate(cfg.highRefreshRate ? Math.Min(90, Native.GetDisplayRefreshRate()) : 60);
            else if (st.Playing && !coveredNow) clock?.SetRate(4);
            else clock?.SetRate(0);
        }

        private bool CoveredByOthers()
        {
            try
            {
                if (!Visible) return true;
                uint me = (uint)Process.GetCurrentProcess().Id;
                int y = rPanel.Y + rPanel.Height / 2;
                int[] xs = { rPanel.X + rPanel.Width / 4, rPanel.X + rPanel.Width / 2, rPanel.X + rPanel.Width * 3 / 4 };
                foreach (int x in xs)
                {
                    if (!Native.IsPointCoveredByOtherApp(PointToScreen(new Point(x, y)), me))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }

        private void Render(NowPlayingState st, float vis)
        {
            int nowMs = Clock.NowMs;
            if (unchecked(nowMs - coveredCheckAt) > 500)
            {
                coveredCheckAt = nowMs;
                coveredNow = CoveredByOthers();
            }
            if (coveredNow) return;
            if (!surface.Ensure(ClientSize.Width, ClientSize.Height)) return;

            vis = Ease.Clamp01(vis);
            if (vis <= 0.01f) return;

            EnsureFonts();
            Graphics g = surface.G;
            surface.ClearAll();
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            // 1) 可选亚克力胶囊底板（npPanelOpacity > 0 时渲染）
            if (cfg.npPanelOpacity > 0.01)
            {
                float rad = Math.Min(18 * scale, rPanel.Height * 0.45f);
                var pf = new RectangleF(rPanel.X, rPanel.Y, rPanel.Width, rPanel.Height);
                Bitmap src = wallpaperBlur;
                RectangleF srcRect = RectangleF.Empty;
                if (src != null)
                {
                    float sx = (Left + pf.X) / (float)AcrylicBackdrop.Div;
                    float sy = (Top + pf.Y) / (float)AcrylicBackdrop.Div;
                    float sw = pf.Width / (float)AcrylicBackdrop.Div;
                    float sh = pf.Height / (float)AcrylicBackdrop.Div;
                    if (sx >= 0 && sy >= 0 && sx + sw <= src.Width && sy + sh <= src.Height)
                        srcRect = new RectangleF(sx, sy, sw, sh);
                }
                MaterialEngine.PaintAcrylic(g, pf, rad, src, srcRect,
                    MaterialEngine.TintFromBrightness(cfg.acrylicBrightness),
                    cfg.acrylicTintOpacity, cfg.acrylicSaturation, cfg.npPanelOpacity * vis, 16, 1);
                Shapes.StrokeRounded(g, pf, rad, Color.FromArgb((int)(54 * vis), 255, 255, 255), Math.Max(1f, scale));
            }
            else
            {
                // 纯透明极简模式：垫一层 alpha=1 透明点击接收区，保证按钮与进度条稳定命中不穿透
                using (var hit = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                    g.FillRectangle(hit, rPanel);
            }

            // 2) 专辑封面 + 柔和主色氛围光晕 + 切歌交叉淡入
            DrawCover(g, st, vis);

            // 3) 标题与歌手（带双层柔和投影，确保浅色壁纸同样清晰锐利，切歌时微上滑淡入）
            float slide = (1f - Ease.OutCubic(trackTrans)) * 8f * scale;
            float textVis = vis * Ease.OutCubic(trackTrans);
            if (!string.IsNullOrEmpty(st.Title))
            {
                var tr = new RectangleF(rTitle.X, rTitle.Y + slide, rTitle.Width, rTitle.Height);
                DrawShadowText(g, st.Title, fontTitle, Color.FromArgb((int)(250 * textVis), 255, 255, 255), tr, StringAlignment.Near);
            }
            if (!string.IsNullOrEmpty(st.Artist))
            {
                var ar = new RectangleF(rArtist.X, rArtist.Y + slide * 0.7f, rArtist.Width, rArtist.Height);
                DrawShadowText(g, st.Artist, fontArtist, Color.FromArgb((int)(185 * textVis), 226, 232, 240), ar, StringAlignment.Near);
            }

            string t1 = seeking && seekRatio >= 0 && st.Duration > TimeSpan.Zero
                ? Fmt(TimeSpan.FromSeconds(st.Duration.TotalSeconds * seekRatio))
                : Fmt(st.PositionNow);
            string t2 = Fmt(st.Duration);
            DrawShadowText(g, $"{t1} / {t2}", fontTime, Color.FromArgb((int)(168 * vis), 220, 226, 236),
                new RectangleF(rTime.X, rTime.Y, rTime.Width, rTime.Height), StringAlignment.Far);

            // 4) 现代发光进度条
            DrawProgressBar(g, st, vis);

            // 5) 三个弹簧微交互按钮
            float chrome = Ease.Clamp01(chromeSpring.Value) * vis;
            DrawControlBtn(g, rPrev, pathPrev, 0, st.HasSession && st.CanPrev, chrome, false);
            DrawControlBtn(g, rPlay, st.Playing ? pathPause : pathPlay, 1, st.HasSession && (st.Playing ? st.CanPause : st.CanPlay), chrome, true);
            DrawControlBtn(g, rNext, pathNext, 2, st.HasSession && st.CanNext, chrome, false);

            surface.Present(Handle, Left, Top, Rectangle.Empty, 1f);
        }

        private void DrawCover(Graphics g, NowPlayingState st, float vis)
        {
            if (st.Cover != null && (!ReferenceEquals(coverKey, st.Cover) || coverCurrent == null ||
                coverCurrent.Width != rCover.Width || coverCurrent.Height != rCover.Height))
            {
                coverCurrent?.Dispose();
                coverCurrent = new Bitmap(Math.Max(1, rCover.Width), Math.Max(1, rCover.Height), PixelFormat.Format32bppPArgb);
                lock (Gdi.Lock)
                {
                    using (var gg = Graphics.FromImage(coverCurrent))
                    {
                        gg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        gg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        gg.DrawImage(st.Cover, 0, 0, coverCurrent.Width, coverCurrent.Height);
                    }
                }
                coverKey = st.Cover;
            }
            if (coverCurrent == null) return;

            float rad = Math.Max(4f, 12f * scale);

            // 封面背后主色氛围光晕
            using (var gp = new GraphicsPath())
            {
                float glowPad = 14f * scale;
                gp.AddEllipse(rCover.X - glowPad, rCover.Y - glowPad * 0.7f,
                    rCover.Width + glowPad * 2f, rCover.Height + glowPad * 1.9f);
                using (var pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb((int)((st.Playing ? 92 : 48) * vis), ambientColor);
                    pg.SurroundColors = new[] { Color.FromArgb(0, ambientColor) };
                    g.FillPath(pg, gp);
                }
            }

            using (GraphicsPath cp = Shapes.Round(rCover, rad))
            {
                GraphicsState gs = g.Save();
                try
                {
                    g.SetClip(cp, CombineMode.Intersect);
                    float e = Ease.OutCubic(trackTrans);
                    if (coverPrev != null && e < 0.99f)
                        DrawImageAlpha(g, coverPrev, rCover, vis * (1f - e));
                    DrawImageAlpha(g, coverCurrent, rCover, vis * (coverPrev != null ? e : 1f));
                }
                finally { g.Restore(gs); }
            }

            Shapes.StrokeRounded(g, rCover, rad, Color.FromArgb((int)(64 * vis), 255, 255, 255), Math.Max(1f, scale));
        }

        private void DrawProgressBar(Graphics g, NowPlayingState st, float vis)
        {
            double ratio = seeking && seekRatio >= 0 ? seekRatio : st.Progress;
            ratio = Math.Max(0, Math.Min(1, ratio));
            float th = Math.Max(2.5f, rBar.Height * (hoverBtn == 4 ? 1.15f : 0.85f));
            var track = new RectangleF(rBar.X, rBar.Y + (rBar.Height - th) * 0.5f, rBar.Width, th);

            Shapes.FillRounded(g, track, th * 0.5f, Color.FromArgb((int)(54 * vis), 255, 255, 255));

            float fillW = track.Width * (float)ratio;
            if (fillW > 1f)
            {
                var fr = new RectangleF(track.X, track.Y, fillW, th);
                Color c0 = ColorUtils.Lerp(ambientColor, Color.White, 0.35f);
                using (GraphicsPath p = Shapes.Round(fr, th * 0.5f))
                using (var lg = new LinearGradientBrush(fr, Color.FromArgb((int)(230 * vis), c0),
                    Color.FromArgb((int)(250 * vis), Color.White), LinearGradientMode.Horizontal))
                    g.FillPath(lg, p);
            }

            // 仅在播放器支持 Seek 或悬停进度条时浮现精致圆点
            if (st.CanSeek && (hoverBtn == 4 || seeking))
            {
                float kr = 5.2f * scale;
                float kx = track.X + fillW, ky = track.Y + th * 0.5f;
                using (var b = new SolidBrush(Color.FromArgb((int)(250 * vis), Color.White)))
                    g.FillEllipse(b, kx - kr, ky - kr, kr * 2, kr * 2);
            }
        }

        private void DrawControlBtn(Graphics g, Rectangle box, GraphicsPath rawSvg, int idx, bool enabled, float chrome, bool isPrimary)
        {
            if (chrome <= 0.01f) return;
            float hov = Ease.Clamp01(btnHover[idx].Value);
            float prs = Ease.Clamp01(btnPress[idx].Value);
            float a = enabled ? chrome * (0.85f + 0.15f * hov) : chrome * 0.30f;

            float cx = box.X + box.Width * 0.5f;
            float cy = box.Y + box.Height * 0.5f;
            float k = (1f + 0.08f * hov) * (1f - 0.08f * prs);
            float rad = Math.Min(box.Width, box.Height) * 0.46f * k;

            if (isPrimary || hov > 0.02f)
            {
                int bgA = isPrimary ? (int)((36 + 44 * hov) * chrome) : (int)(44 * hov * chrome);
                using (var b = new SolidBrush(Color.FromArgb(bgA, 255, 255, 255)))
                    g.FillEllipse(b, cx - rad, cy - rad, rad * 2f, rad * 2f);
                if (isPrimary)
                {
                    using (var pen = new Pen(Color.FromArgb((int)((48 + 52 * hov) * chrome), 255, 255, 255), Math.Max(1f, scale)))
                        g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2f, rad * 2f);
                }
            }

            float iconSize = Math.Min(box.Width, box.Height) * (isPrimary ? 0.58f : 0.54f) * k;
            float sc = iconSize / 24f;
            GraphicsState gs = g.Save();
            try
            {
                g.TranslateTransform(cx - iconSize * 0.5f, cy - iconSize * 0.5f);
                g.ScaleTransform(sc, sc);
                using (var b = new SolidBrush(Color.FromArgb((int)(255 * a), 255, 255, 255)))
                    g.FillPath(b, rawSvg);
            }
            finally { g.Restore(gs); }
        }

        private void DrawShadowText(Graphics g, string s, Font f, Color c, RectangleF rect, StringAlignment align)
        {
            if (string.IsNullOrEmpty(s)) return;
            using (var sf = new StringFormat
            {
                Alignment = align,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                var sh = rect; sh.Offset(0, Math.Max(1f, 1.1f * scale));
                using (var sb = new SolidBrush(Color.FromArgb((int)(c.A * 0.52f), 0, 0, 0)))
                    g.DrawString(s, f, sb, sh, sf);
                using (var b = new SolidBrush(c))
                    g.DrawString(s, f, b, rect, sf);
            }
        }

        private static void DrawImageAlpha(Graphics g, Bitmap bmp, Rectangle dst, float alpha)
        {
            using (var ia = new ImageAttributes())
            {
                var cm = new ColorMatrix { Matrix33 = Ease.Clamp01(alpha) };
                ia.SetColorMatrix(cm);
                g.DrawImage(bmp, dst, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
            }
        }

        private static string Fmt(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            int total = (int)t.TotalSeconds;
            return $"{total / 60}:{total % 60:00}";
        }

        private int HitControl(Point pt)
        {
            if (rPrev.Contains(pt)) return 1;
            if (rPlay.Contains(pt)) return 2;
            if (rNext.Contains(pt)) return 3;
            var barHit = Rectangle.Inflate(rBar, (int)(6 * scale), (int)(10 * scale));
            if (barHit.Contains(pt)) return 4;
            return 0;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (seeking && e.Button == MouseButtons.Left)
            {
                seekRatio = RatioAt(e.X);
                dirty = true;
                Wake();
                return;
            }
            int h = HitControl(e.Location);
            if (h != hoverBtn)
            {
                hoverBtn = h;
                Cursor = h > 0 ? Cursors.Hand : Cursors.Default;
                dirty = true;
                Wake();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverBtn != 0 || pressedBtn != 0)
            {
                hoverBtn = 0; pressedBtn = 0;
                Cursor = Cursors.Default;
                dirty = true;
                Wake();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int h = HitControl(e.Location);
            var st = mon.Latest;
            if (h == 4 && st.CanSeek && st.Duration > TimeSpan.Zero)
            {
                seeking = true;
                seekRatio = RatioAt(e.X);
                dirty = true;
                Wake();
                return;
            }
            if (h >= 1 && h <= 3) { pressedBtn = h; dirty = true; Wake(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (seeking)
            {
                double r = RatioAt(e.X);
                seeking = false; seekRatio = -1;
                var st = mon.Latest;
                if (st.Duration > TimeSpan.Zero) mon.Seek(TimeSpan.FromSeconds(st.Duration.TotalSeconds * r));
                dirty = true; Wake();
                return;
            }
            int h = HitControl(e.Location);
            int was = pressedBtn;
            pressedBtn = 0;
            if (h == was)
            {
                if (h == 1) mon.Previous();
                else if (h == 2) mon.TogglePlayPause();
                else if (h == 3) mon.Next();
            }
            dirty = true; Wake();
        }

        private double RatioAt(int x) => rBar.Width <= 0 ? 0 : Math.Max(0, Math.Min(1, (x - rBar.X) / (double)rBar.Width));

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                clock?.Dispose(); clock = null;
                DisposeFonts();
                coverCurrent?.Dispose(); coverCurrent = null;
                coverPrev?.Dispose(); coverPrev = null;
                pathPrev?.Dispose(); pathNext?.Dispose(); pathPlay?.Dispose(); pathPause?.Dispose();
                surface.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
