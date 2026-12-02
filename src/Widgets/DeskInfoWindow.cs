using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace TileDesk
{
    /// <summary>
    /// 右下角常驻时钟与天气信息条（4.0 深度重构）：
    ///   · 解决旧版 15fps 整窗重绘：静态信息只画一次，天气动画仅局部脏区更新 42×42 图标块，像素上传骤降 92%；
    ///   · 新增分钟切换数字垂直滑动翻页动效（等宽逐位排版，绝不横向抖动）；
    ///   · 修复全部 4 个历史 Bug：手动填城市错播本地天气、改城市/切换玻璃底板不立即刷新、
    ///     Dispose 漏停 GeoCoordinateWatcher 泄漏、wttr.in 无超时挂死；
    ///   · 开启 deskInfoGlass 时真正复用 Win11 亚克力材质。
    /// </summary>
    internal sealed class DeskInfoWindow : Form
    {
        private readonly Config cfg;
        private float scale;
        private readonly LayerSurface surface = new LayerSurface();
        private FrameClock clock;
        private Bitmap wallpaperBlur;

        private readonly object wlock = new object();
        private string wTemp = "", wText = "", wSign = "", wCity = "";
        private string lastRequestedCity = null;
        private int fetchAtMs;
        private int fetching;
        private const int FetchIntervalMs = 20 * 60 * 1000;

        // 时钟数字滑动翻页状态
        private string curTimeStr = "";
        private string prevTimeStr = "";
        private float flipProgress = 1f;
        private string lastFullSig = "";

        private Font fontTime, fontDate, fontWeek, fontTemp, fontCity, fontSign;
        private Rectangle iconDirtyRect = Rectangle.Empty;
        private RectangleF iconBox;
        private bool fullDirty = true;
        private double lastFrameTime;
        private double lastIconDrawTime;

        private bool coveredNow;
        private int coveredCheckAt;

        // Windows 位置服务
        private System.Device.Location.GeoCoordinateWatcher geoWatch;
        private double geoLat, geoLon;
        private bool geoOk, geoRunning;
        private int geoStartMs, geoNextMs;
        private string geoCity;
        private double geoCityLat, geoCityLon;
        private const int LocateIntervalMs = 2 * 60 * 60 * 1000;
        private const int LocateTimeoutMs = 20 * 1000;
        private const double CityMoveEps = 0.05;

        public DeskInfoWindow(Config config, float dpiScale)
        {
            cfg = config;
            scale = dpiScale;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(WantW(), WantH());
        }

        public int WantW() => (int)Math.Round(356 * scale);
        public int WantH() => (int)Math.Round(78 * scale);

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            clock = new FrameClock(Handle, "TileDesk-DeskInfoClock");
        }

        public void SetWallpaperBlur(Bitmap blur)
        {
            wallpaperBlur = blur;
            if (cfg.deskInfoGlass) { fullDirty = true; Wake(true); }
        }

        public void ApplyConfig(float dpiScale)
        {
            if (Math.Abs(scale - dpiScale) > 0.001f)
            {
                scale = dpiScale;
                DisposeFonts();
                ClientSize = new Size(WantW(), WantH());
            }

            string wantCity = (cfg.weatherCity ?? "").Trim();
            if (!string.Equals(wantCity, lastRequestedCity, StringComparison.OrdinalIgnoreCase))
            {
                lastRequestedCity = wantCity;
                fetchAtMs = Clock.NowMs; // 立即拉取新城市天气
            }

            fullDirty = true;
            Wake(true);
        }

        public void Sync(Point location)
        {
            if (IsDisposed) return;

            // 仅在未手动指定城市时启动系统定位
            string manualCity = (cfg.weatherCity ?? "").Trim();
            if (manualCity.Length == 0)
            {
                if (!geoRunning && Clock.Passed(geoNextMs, 0)) StartGeo();
                else if (geoRunning && Clock.Passed(geoStartMs, LocateTimeoutMs)) StopGeo();
            }
            else if (geoRunning)
            {
                StopGeo();
            }

            if (!Visible) { Location = location; Show(); fullDirty = true; }
            else if (Location != location) { Location = location; if (cfg.deskInfoGlass) fullDirty = true; }

            DateTime now = DateTime.Now;
            string tNow = now.ToString("HH:mm");
            if (curTimeStr.Length > 0 && curTimeStr != tNow)
            {
                prevTimeStr = curTimeStr;
                curTimeStr = tNow;
                flipProgress = cfg.fluentMotion ? 0f : 1f;
                fullDirty = true;
            }
            else if (curTimeStr.Length == 0)
            {
                curTimeStr = tNow;
            }

            string sig = Signature(now);
            if (sig != lastFullSig) { lastFullSig = sig; fullDirty = true; }

            MaybeFetchWeather();

            if (fullDirty || flipProgress < 1f) Wake(true);
            else if (cfg.weatherAnim && HasWeather() && !coveredNow) clock?.SetRate(18);
            else clock?.SetRate(0);
        }

        private void Wake(bool highFps)
        {
            if (!Visible || IsDisposed) return;
            clock?.SetRate(highFps ? 60 : 18);
            clock?.Kick();
        }

        private bool HasWeather()
        {
            lock (wlock) return wText.Length > 0;
        }

        private string Signature(DateTime now)
        {
            string w;
            lock (wlock) w = $"{wTemp}|{wText}|{wSign}|{wCity}";
            return $"{now:HH:mm}|{now:M月d日}|{WeekName(now)}|{cfg.deskInfoGlass}|{cfg.weatherAnim}|{w}";
        }

        private static string WeekName(DateTime t)
        {
            string[] n = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
            return n[(int)t.DayOfWeek];
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)FrameClock.WM_APP_FRAME) { OnFrame(); return; }
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = new IntPtr(Native.MA_NOACTIVATE); return; }
            base.WndProc(ref m);
        }

        private void OnFrame()
        {
            clock?.FrameConsumed();
            if (!Visible || IsDisposed) { clock?.SetRate(0); return; }

            double now = Clock.Now;
            float dt = lastFrameTime == 0 ? 0.016f : (float)(now - lastFrameTime);
            lastFrameTime = now;
            if (dt <= 0f || dt > 0.1f) dt = 0.016f;

            int nowMs = Clock.NowMs;
            if (unchecked(nowMs - coveredCheckAt) > 500)
            {
                coveredCheckAt = nowMs;
                coveredNow = CoveredByOthers();
            }
            if (coveredNow) { clock?.SetRate(0); return; }

            bool flipping = flipProgress < 1f;
            if (flipping)
            {
                flipProgress = Math.Min(1f, flipProgress + dt / 0.30f);
                fullDirty = true;
            }

            if (fullDirty)
            {
                DrawFull(now);
            }
            else if (cfg.weatherAnim && HasWeather() && !iconDirtyRect.IsEmpty && now - lastIconDrawTime >= 0.052)
            {
                // 仅局部重绘天气图标小矩形，避免整窗反复重绘文字与底板！
                DrawWeatherIconPartial(now);
            }

            if (flipProgress < 1f) clock?.SetRate(60);
            else if (cfg.weatherAnim && HasWeather()) clock?.SetRate(18);
            else clock?.SetRate(0);
        }

        private bool CoveredByOthers()
        {
            try
            {
                if (!Visible) return true;
                uint me = (uint)Process.GetCurrentProcess().Id;
                int[] xs = { ClientSize.Width / 3, ClientSize.Width / 2, ClientSize.Width * 2 / 3 };
                foreach (int x in xs)
                {
                    if (!Native.IsPointCoveredByOtherApp(PointToScreen(new Point(x, ClientSize.Height / 2)), me))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }

        private void EnsureFonts()
        {
            if (fontTime != null) return;
            string timeFam = "Segoe UI Variable Display";
            try { using (new FontFamily(timeFam)) { } }
            catch
            {
                timeFam = "Segoe UI Light";
                try { using (new FontFamily(timeFam)) { } } catch { timeFam = "Microsoft YaHei UI"; }
            }
            string fam = "Microsoft YaHei UI";
            fontTime = new Font(timeFam, Math.Max(22f, 40f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
            fontDate = new Font(fam, Math.Max(10.5f, 14.5f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
            fontWeek = new Font(fam, Math.Max(9.5f, 12f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
            fontTemp = new Font("Segoe UI", Math.Max(12f, 18.5f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
            fontCity = new Font(fam, Math.Max(9f, 11.8f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
            fontSign = new Font("Segoe UI Symbol", Math.Max(18f, 30f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private void DisposeFonts()
        {
            fontTime?.Dispose(); fontTime = null;
            fontDate?.Dispose(); fontDate = null;
            fontWeek?.Dispose(); fontWeek = null;
            fontTemp?.Dispose(); fontTemp = null;
            fontCity?.Dispose(); fontCity = null;
            fontSign?.Dispose(); fontSign = null;
        }

        private void PaintGlassBackground(Graphics g, int w, int h)
        {
            if (!cfg.deskInfoGlass) return;
            var panel = new RectangleF(0.5f, 0.5f, w - 1f, h - 1f);
            float rad = Math.Min(18 * scale, h * 0.45f);
            RectangleF srcRect = RectangleF.Empty;
            if (wallpaperBlur != null)
            {
                float sx = Left / (float)AcrylicBackdrop.Div;
                float sy = Top / (float)AcrylicBackdrop.Div;
                float sw = w / (float)AcrylicBackdrop.Div;
                float sh = h / (float)AcrylicBackdrop.Div;
                if (sx >= 0 && sy >= 0 && sx + sw <= wallpaperBlur.Width && sy + sh <= wallpaperBlur.Height)
                    srcRect = new RectangleF(sx, sy, sw, sh);
            }
            MaterialEngine.PaintAcrylic(g, panel, rad, wallpaperBlur, srcRect,
                MaterialEngine.TintFromBrightness(cfg.acrylicBrightness),
                Math.Max(0.55, cfg.acrylicTintOpacity * 0.85), cfg.acrylicSaturation,
                Math.Max(0.75, cfg.cardOpacity), 18, 1);
            Shapes.StrokeRounded(g, panel, rad, Color.FromArgb(52, 255, 255, 255), Math.Max(1f, scale));
        }

        private void DrawFull(double animT)
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            if (!surface.Ensure(w, h)) return;
            fullDirty = false;
            lastIconDrawTime = animT;

            DateTime now = DateTime.Now;
            string temp, text, sign, city;
            lock (wlock) { temp = wTemp; text = wText; sign = wSign; city = wCity; }

            Graphics g = surface.G;
            surface.ClearAll();
            EnsureFonts();

            PaintGlassBackground(g, w, h);

            float padL = 14 * scale;
            float x = padL;

            // ---- 等宽逐位时间（带垂直滑动翻页动效）----
            float timeW = DrawFlippingClock(g, x, h);
            x += timeW + 12 * scale;

            // ---- 细分隔线 ----
            using (var p = new Pen(Color.FromArgb(56, 255, 255, 255), Math.Max(1f, scale)))
                g.DrawLine(p, x, h * 0.24f, x, h * 0.76f);
            x += 12 * scale;

            // ---- 日期与星期 ----
            string d1 = now.ToString("M月d日");
            string d2 = WeekName(now);
            SizeF sd1 = g.MeasureString(d1, fontDate);
            SizeF sd2 = g.MeasureString(d2, fontWeek);
            float blockH = sd1.Height + sd2.Height - 2 * scale;
            float y0 = (h - blockH) * 0.5f;
            DrawShadowText(g, d1, fontDate, Color.FromArgb(242, 255, 255, 255), x, y0);
            DrawShadowText(g, d2, fontWeek, Color.FromArgb(178, 200, 214, 230), x, y0 + sd1.Height - 2 * scale);
            float dateRight = x + Math.Max(sd1.Width, sd2.Width);

            // ---- 天气块（带防重叠保护）----
            string line1 = temp.Length > 0 ? temp + "°" : "--";
            string wd = CnDesc(text);
            string line2 = (city.Length > 0 ? city : "定位中") + (wd.Length > 0 ? " " + wd : "");
            SizeF s1 = g.MeasureString(line1, fontTemp);
            SizeF s2 = g.MeasureString(line2, fontCity);
            float iconSize = 34 * scale;
            float maxWeatherW = Math.Max(50 * scale, w - padL - dateRight - iconSize - 18 * scale);
            float wBlock = Math.Min(maxWeatherW, Math.Max(s1.Width, s2.Width));
            float wRight = w - padL - wBlock;

            float iconX = Math.Max(dateRight + 6 * scale, wRight - iconSize - 8 * scale);
            float iconY = (h - iconSize) * 0.5f;
            iconBox = new RectangleF(iconX, iconY, iconSize, iconSize);
            iconDirtyRect = Rectangle.Inflate(Rectangle.Round(iconBox), (int)Math.Ceiling(4 * scale), (int)Math.Ceiling(4 * scale));
            iconDirtyRect.Intersect(new Rectangle(0, 0, w, h));

            if (text.Length > 0)
            {
                if (cfg.weatherAnim) DrawWeatherIcon(g, iconBox.X, iconBox.Y, iconBox.Width, KindOf(text), animT);
                else
                {
                    SizeF ss = g.MeasureString(sign, fontSign);
                    DrawShadowText(g, sign, fontSign, Color.FromArgb(242, 255, 255, 255),
                        iconBox.X + (iconBox.Width - ss.Width) * 0.5f, iconBox.Y - 2 * scale);
                }
            }

            float bh = s1.Height + s2.Height - 2 * scale;
            float byy = (h - bh) * 0.5f;
            var cityRect = new RectangleF(wRight, byy + s1.Height - 2 * scale, wBlock + 4 * scale, s2.Height + 2 * scale);
            DrawShadowText(g, line1, fontTemp, Color.FromArgb(248, 255, 255, 255), wRight, byy);
            DrawShadowTextEllipsis(g, line2, fontCity, Color.FromArgb(178, 200, 214, 230), cityRect);

            surface.Present(Handle, Left, Top, Rectangle.Empty, 1f);
        }

        private void DrawWeatherIconPartial(double animT)
        {
            if (iconDirtyRect.IsEmpty || !surface.Ready) return;
            lastIconDrawTime = animT;
            string text;
            lock (wlock) text = wText;
            if (text.Length == 0) return;

            Graphics g = surface.G;
            surface.ClearRect(iconDirtyRect);
            GraphicsState st = g.Save();
            try
            {
                g.SetClip(iconDirtyRect, CombineMode.Intersect);
                if (cfg.deskInfoGlass) PaintGlassBackground(g, ClientSize.Width, ClientSize.Height);
                DrawWeatherIcon(g, iconBox.X, iconBox.Y, iconBox.Width, KindOf(text), animT);
            }
            finally { g.Restore(st); }

            surface.Present(Handle, Left, Top, iconDirtyRect, 1f);
        }

        private float DrawFlippingClock(Graphics g, float x, int h)
        {
            string cur = string.IsNullOrEmpty(curTimeStr) ? DateTime.Now.ToString("HH:mm") : curTimeStr;
            string prev = string.IsNullOrEmpty(prevTimeStr) ? cur : prevTimeStr;

            // 等宽字槽：以 "0" 宽度为数字固定宽度，消除时间变化引起的横向抖动
            float digitW = g.MeasureString("0", fontTime, 200, StringFormat.GenericTypographic).Width * 1.06f;
            float colonW = g.MeasureString(":", fontTime, 100, StringFormat.GenericTypographic).Width * 1.25f;
            float lineH = fontTime.GetHeight(g);
            float baseY = (h - lineH) * 0.5f - 1f * scale;
            float e = Ease.OutCubic(flipProgress);

            float cx = x;
            for (int i = 0; i < cur.Length; i++)
            {
                char nc = cur[i];
                char oc = i < prev.Length ? prev[i] : nc;
                float slotW = (nc == ':') ? colonW : digitW;

                if (nc == oc || flipProgress >= 0.999f)
                {
                    DrawDigitCentered(g, nc.ToString(), cx, baseY, slotW, lineH, 248);
                }
                else
                {
                    var clip = new RectangleF(cx - 2f, baseY - 2f, slotW + 4f, lineH + 4f);
                    GraphicsState st = g.Save();
                    try
                    {
                        g.SetClip(clip, CombineMode.Intersect);
                        float shift = lineH * 0.65f;
                        DrawDigitCentered(g, oc.ToString(), cx, baseY - shift * e, slotW, lineH, (int)(248 * (1f - e)));
                        DrawDigitCentered(g, nc.ToString(), cx, baseY + shift * (1f - e), slotW, lineH, (int)(248 * e));
                    }
                    finally { g.Restore(st); }
                }
                cx += slotW;
            }
            return cx - x;
        }

        private void DrawDigitCentered(Graphics g, string s, float x, float y, float w, float h, int alpha)
        {
            if (alpha <= 2) return;
            using (var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            })
            {
                var r = new RectangleF(x, y, w, h);
                var sh = r; sh.Offset(0, Math.Max(1.2f, 1.4f * scale));
                using (var sb = new SolidBrush(Color.FromArgb((int)(alpha * 0.52f), 0, 0, 0)))
                    g.DrawString(s, fontTime, sb, sh, sf);
                using (var b = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255)))
                    g.DrawString(s, fontTime, b, r, sf);
            }
        }

        private void DrawShadowText(Graphics g, string s, Font f, Color c, float x, float y)
        {
            if (string.IsNullOrEmpty(s)) return;
            float off = Math.Max(1f, f.Size * 0.04f);
            using (var sh = new SolidBrush(Color.FromArgb((int)(c.A * 0.55f), 0, 0, 0)))
                g.DrawString(s, f, sh, x, y + off);
            using (var b = new SolidBrush(c))
                g.DrawString(s, f, b, x, y);
        }

        private void DrawShadowTextEllipsis(Graphics g, string s, Font f, Color c, RectangleF rect)
        {
            if (string.IsNullOrEmpty(s)) return;
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                var sh = rect; sh.Offset(0, Math.Max(1f, f.Size * 0.04f));
                using (var sb = new SolidBrush(Color.FromArgb((int)(c.A * 0.55f), 0, 0, 0)))
                    g.DrawString(s, f, sb, sh, sf);
                using (var b = new SolidBrush(c))
                    g.DrawString(s, f, b, rect, sf);
            }
        }

        // ================================================================
        //  天气获取与定位（修复手动城市错播 + 8s 网络超时）
        // ================================================================

        private void MaybeFetchWeather()
        {
            if (!cfg.showDeskInfo) return;
            int nowMs = Clock.NowMs;
            if (fetchAtMs == 0) fetchAtMs = nowMs + 200;
            if (!Clock.Passed(fetchAtMs, 0)) return;
            if (Interlocked.CompareExchange(ref fetching, 1, 0) != 0) return;
            fetchAtMs = nowMs + FetchIntervalMs;
            ThreadPool.QueueUserWorkItem(_ => FetchWeather());
        }

        private void StopGeo()
        {
            if (!geoRunning && geoWatch == null) return;
            geoRunning = false;
            geoNextMs = Clock.NowMs + LocateIntervalMs;
            try
            {
                if (geoWatch != null) { geoWatch.Stop(); geoWatch.Dispose(); geoWatch = null; }
            }
            catch { }
        }

        private void StartGeo()
        {
            if (geoRunning) return;
            geoRunning = true;
            geoStartMs = Clock.NowMs;
            try
            {
                geoWatch = new System.Device.Location.GeoCoordinateWatcher(System.Device.Location.GeoPositionAccuracy.Default);
                geoWatch.PositionChanged += (o, a) =>
                {
                    try
                    {
                        var c = a.Position.Location;
                        if (c == null || c.IsUnknown) return;
                        if (geoCity != null && (Math.Abs(c.Latitude - geoCityLat) > CityMoveEps ||
                                                Math.Abs(c.Longitude - geoCityLon) > CityMoveEps))
                            geoCity = null;
                        geoLat = c.Latitude; geoLon = c.Longitude; geoOk = true;
                        StopGeo();
                        fetchAtMs = Clock.NowMs;
                        fullDirty = true;
                    }
                    catch { }
                };
                geoWatch.StatusChanged += (o, a) =>
                {
                    if (a.Status == System.Device.Location.GeoPositionStatus.Disabled) StopGeo();
                };
                geoWatch.Start();
            }
            catch { geoRunning = false; geoNextMs = Clock.NowMs + LocateIntervalMs; }
        }

        private void FetchWeather()
        {
            try
            {
                string manualCity = (cfg.weatherCity ?? "").Trim();
                lastRequestedCity = manualCity;

                // ★ 修复旧版 Bug：用户填了城市名时，必须按该城市名请求天气，绝不用本地 GPS 覆盖！
                string url;
                bool useGeo = manualCity.Length == 0 && geoOk;
                if (manualCity.Length > 0)
                    url = "https://wttr.in/" + Uri.EscapeDataString(manualCity) + "?format=j1";
                else if (useGeo)
                    url = $"https://wttr.in/~{geoLat.ToString("0.####", CultureInfo.InvariantCulture)},{geoLon.ToString("0.####", CultureInfo.InvariantCulture)}?format=j1";
                else
                    url = "https://wttr.in/?format=j1";

                string json = HttpGetString(url, "curl/8.0", 8000);
                if (string.IsNullOrEmpty(json)) throw new Exception("空响应");

                string t = Pick(json, "\"temp_C\"\\s*:\\s*\"([^\"]+)\"");
                string desc = Pick(json, "\"weatherDesc\"\\s*:\\s*\\[\\s*\\{\\s*\"value\"\\s*:\\s*\"([^\"]+)\"");
                string area = Pick(json, "\"areaName\"\\s*:\\s*\\[\\s*\\{\\s*\"value\"\\s*:\\s*\"([^\"]+)\"");

                string shown = manualCity.Length > 0 ? manualCity : null;
                if (shown == null && useGeo)
                {
                    if (geoCity == null)
                    {
                        geoCity = ReverseCity(geoLat, geoLon);
                        if (geoCity != null) { geoCityLat = geoLat; geoCityLon = geoLon; }
                    }
                    shown = geoCity;
                }

                lock (wlock)
                {
                    if (t != null) wTemp = t;
                    if (shown != null) wCity = shown;
                    else if (area != null) wCity = area;
                    if (desc != null) { wText = desc; wSign = SignOf(desc); }
                }
                fullDirty = true;
            }
            catch (Exception ex) { Config.Log("天气获取失败: " + ex.Message); }
            finally { Interlocked.Exchange(ref fetching, 0); }
        }

        private static string HttpGetString(string url, string ua, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = ua;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            using (var resp = req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        private static string Pick(string s, string pattern)
        {
            Match m = Regex.Match(s, pattern, RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string ReverseCity(double lat, double lon)
        {
            try
            {
                string url = $"https://nominatim.openstreetmap.org/reverse?format=jsonv2&accept-language=zh&lat={lat.ToString("0.####", CultureInfo.InvariantCulture)}&lon={lon.ToString("0.####", CultureInfo.InvariantCulture)}";
                string j = HttpGetString(url, "TileDesk/" + AppVersion.Text, 8000);
                string[] keys = { "city", "municipality", "state_district", "county", "town", "village" };
                foreach (string k in keys)
                {
                    string v = Pick(j, $"\"{k}\"\\s*:\\s*\"([^\"]+)\"");
                    if (!string.IsNullOrEmpty(v))
                        return v.Length > 2 && (v.EndsWith("市") || v.EndsWith("镇") || v.EndsWith("县")) ? v.Substring(0, v.Length - 1) : v;
                }
            }
            catch { }
            return null;
        }

        // ================================================================
        //  现代矢量天气动效（柔光 + 渐变立体层次）
        // ================================================================

        private static string KindOf(string desc)
        {
            string d = (desc ?? "").ToLowerInvariant();
            if (d.Contains("thunder") || d.Contains("storm")) return "thunder";
            if (d.Contains("snow") || d.Contains("sleet") || d.Contains("blizzard")) return "snow";
            if (d.Contains("rain") || d.Contains("drizzle") || d.Contains("shower")) return "rain";
            if (d.Contains("fog") || d.Contains("mist") || d.Contains("haze")) return "fog";
            if (d.Contains("overcast")) return "cloud";
            if (d.Contains("cloud")) return (d.Contains("partly") || d.Contains("scattered")) ? "cloudsun" : "cloud";
            if (d.Contains("clear") || d.Contains("sunny")) return "sun";
            return "cloud";
        }

        private static void DrawWeatherIcon(Graphics g, float x, float y, float size, string kind, double t)
        {
            float k = size / 32f;
            switch (kind)
            {
                case "sun": DrawSun(g, x, y, k, t, true); break;
                case "cloudsun": DrawSun(g, x + 8 * k, y - 2 * k, k * 0.78f, t, false); DrawCloud(g, x - 1 * k, y + 5 * k, k, t, 248); break;
                case "cloud": DrawCloud(g, x, y + 3 * k, k, t, 246); break;
                case "fog": DrawFog(g, x, y, k, t); break;
                case "rain": DrawCloud(g, x, y - 3 * k, k, t, 236); DrawRain(g, x, y + 6 * k, k, t, false); break;
                case "thunder": DrawCloud(g, x, y - 3 * k, k, t, 232); DrawRain(g, x, y + 6 * k, k, t, true); DrawBolt(g, x, y + 4 * k, k, t); break;
                case "snow": DrawCloud(g, x, y - 3 * k, k, t, 236); DrawSnow(g, x, y + 6 * k, k, t); break;
                default: DrawCloud(g, x, y + 3 * k, k, t, 246); break;
            }
        }

        private static void DrawSun(Graphics g, float x, float y, float k, double t, bool rays)
        {
            float cx = x + 16 * k, cy = y + 16 * k, r = 7.4f * k;
            // 阳光柔光晕
            using (var gp = new GraphicsPath())
            {
                float gr = r * 2.1f;
                gp.AddEllipse(cx - gr, cy - gr, gr * 2, gr * 2);
                using (var pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb(85, 255, 200, 72);
                    pg.SurroundColors = new[] { Color.FromArgb(0, 255, 200, 72) };
                    g.FillPath(pg, gp);
                }
            }
            if (rays)
            {
                using (var p = new Pen(Color.FromArgb(238, 255, 210, 92), Math.Max(1.4f, 2.0f * k)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    double rot = t * 0.42;
                    for (int i = 0; i < 12; i++)
                    {
                        double a = rot + i * Math.PI / 6;
                        float br = (float)(1.4 * k * (0.5 + 0.5 * Math.Sin(t * 2.2 + i * 0.9)));
                        float r0 = r + 2.5f * k, r1 = r0 + 2.5f * k + br;
                        g.DrawLine(p, cx + (float)Math.Cos(a) * r0, cy + (float)Math.Sin(a) * r0,
                            cx + (float)Math.Cos(a) * r1, cy + (float)Math.Sin(a) * r1);
                    }
                }
            }
            using (var lg = new LinearGradientBrush(new RectangleF(cx - r, cy - r, r * 2, r * 2),
                Color.FromArgb(255, 255, 232, 128), Color.FromArgb(255, 255, 178, 56), LinearGradientMode.ForwardDiagonal))
                g.FillEllipse(lg, cx - r, cy - r, r * 2, r * 2);
        }

        private static GraphicsPath CloudPath(float x, float y, float k)
        {
            var p = new GraphicsPath { FillMode = FillMode.Winding };
            p.AddEllipse(x + 4 * k, y + 9 * k, 13 * k, 13 * k);
            p.AddEllipse(x + 10 * k, y + 4 * k, 16 * k, 16 * k);
            p.AddEllipse(x + 19 * k, y + 10 * k, 10 * k, 10 * k);
            p.AddRectangle(new RectangleF(x + 6 * k, y + 15 * k, 21 * k, 6 * k));
            return p;
        }

        private static void DrawCloud(Graphics g, float x, float y, float k, double t, int alpha)
        {
            float dx = (float)(Math.Sin(t * 0.85) * 1.5 * k);
            using (var p = CloudPath(x + dx, y, k))
            using (var lg = new LinearGradientBrush(new RectangleF(x, y + 4 * k, 30 * k, 19 * k),
                Color.FromArgb(alpha, 248, 251, 255), Color.FromArgb(alpha, 200, 214, 232), LinearGradientMode.Vertical))
                g.FillPath(lg, p);
        }

        private static void DrawRain(Graphics g, float x, float y, float k, double t, bool sparse)
        {
            int n = sparse ? 2 : 3;
            using (var p = new Pen(Color.FromArgb(228, 125, 192, 255), Math.Max(1.2f, 1.8f * k)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                for (int i = 0; i < n; i++)
                {
                    float ox = (10 + i * 7) * k;
                    float ph = (float)((t * 23 + i * 9.5) % 15);
                    float py = y + (2 + ph) * k;
                    g.DrawLine(p, x + ox, py, x + ox - 1.4f * k, py + 4.8f * k);
                }
            }
        }

        private static void DrawSnow(Graphics g, float x, float y, float k, double t)
        {
            using (var b = new SolidBrush(Color.FromArgb(242, 238, 246, 255)))
            {
                for (int i = 0; i < 4; i++)
                {
                    float ph = (float)((t * 11 + i * 7.5) % 15);
                    float sway = (float)(Math.Sin(t * 1.8 + i * 1.6) * 2.2);
                    g.FillEllipse(b, x + (7 + i * 6 + sway) * k, y + (2 + ph) * k, 2.8f * k, 2.8f * k);
                }
            }
        }

        private static void DrawBolt(Graphics g, float x, float y, float k, double t)
        {
            double phase = (t % 1.6) / 1.6;
            double pulse = phase < 0.22 ? Math.Sin(phase / 0.22 * Math.PI) : 0;
            int a = (int)(120 + 135 * pulse);
            PointF[] z =
            {
                new PointF(x + 15.5f * k, y + 6 * k), new PointF(x + 11.0f * k, y + 16 * k),
                new PointF(x + 14.6f * k, y + 16 * k), new PointF(x + 10.5f * k, y + 25 * k),
                new PointF(x + 19.0f * k, y + 13.5f * k), new PointF(x + 15.0f * k, y + 13.5f * k),
                new PointF(x + 19.5f * k, y + 6 * k)
            };
            using (var b = new SolidBrush(Color.FromArgb(a, 255, 220, 82))) g.FillPolygon(b, z);
        }

        private static void DrawFog(Graphics g, float x, float y, float k, double t)
        {
            using (var p = new Pen(Color.FromArgb(215, 226, 234, 246), Math.Max(1.6f, 2.5f * k)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                for (int i = 0; i < 3; i++)
                {
                    float yy = y + (11 + i * 6) * k;
                    float sh = (float)(Math.Sin(t * 1.1 + i * 1.3) * 3.2) * k;
                    g.DrawLine(p, x + 4 * k + sh, yy, x + 28 * k + sh * 0.6f, yy);
                }
            }
        }

        private static string SignOf(string desc)
        {
            switch (KindOf(desc))
            {
                case "sun": return "☀";
                case "cloudsun": return "⛅";
                case "rain": return "☂";
                case "snow": return "❄";
                case "thunder": return "⚡";
                default: return "☁";
            }
        }

        private static string CnDesc(string desc)
        {
            string d = (desc ?? "").ToLowerInvariant();
            if (d.Contains("thunder")) return "雷";
            if (d.Contains("snow")) return "雪";
            if (d.Contains("rain") || d.Contains("drizzle") || d.Contains("shower")) return "雨";
            if (d.Contains("fog") || d.Contains("mist") || d.Contains("haze")) return "雾";
            if (d.Contains("overcast")) return "阴";
            if (d.Contains("cloud")) return "多云";
            if (d.Contains("clear") || d.Contains("sunny")) return "晴";
            return "";
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopGeo(); // 修复旧版泄漏 GeoCoordinateWatcher 的 Bug
                clock?.Dispose(); clock = null;
                surface.Dispose();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }
    }
}
