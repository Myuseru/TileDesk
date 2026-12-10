using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace TileDesk
{
    /// <summary>
    /// 双通道壁纸纹理服务（100% 物理屏幕绝对坐标对齐，支持封面真半透明与可调磨砂强度）：
    ///   · RawPng：清晰 1:1 屏幕裁切原图（供封面卡 coverOpacity < 1 与无封面卡 cardOpacity < 1 真实透出背后壁纸！）；
    ///   · BlurPng：严格按 cfg.acrylicBlur / cfg.acrylicSaturation / cfg.acrylicBrightness 渲染的磨砂壁纸（支持 acrylicBlur=0~2 晶莹微雾）。
    /// </summary>
    internal sealed class WallpaperBlurService : IDisposable
    {
        private FileSystemWatcher watcher;
        private long lastTriggerMs;
        private volatile bool building;
        private volatile bool pendingAgain;

        // 参数：(rawPng, blurPng, screenW, screenH)
        public event Action<byte[], byte[], int, int> BlurReady;
        /// <summary>轻柔聚焦虚化通道（分组打开且鼠标在组内时使用，轻微亚克力虚化不发雾）。</summary>
        public byte[] FocusBlurPng { get; private set; }
        /// <summary>Win11 系统风格亚克力磨砂通道（专供分组面板底板，不受低卡片模糊设置影响）。</summary>
        public byte[] GroupAcrylicPng { get; private set; }

        private static Windows.UI.Color autoAccent = Windows.UI.Color.FromArgb(255, 76, 154, 255);
        private static bool autoAccentComputed;

        public static bool IsAutoAccent(string value) =>
            string.Equals((value ?? "").Trim(), "Auto", StringComparison.OrdinalIgnoreCase);

        public static Windows.UI.Color GetAutoAccent()
        {
            if (!autoAccentComputed)
            {
                autoAccentComputed = true;
                try
                {
                    string wp = Native.GetWallpaperPath();
                    if (!string.IsNullOrEmpty(wp) && File.Exists(wp))
                    {
                        using var fs = new FileStream(wp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var img = Image.FromStream(fs, false, false);
                        autoAccent = ExtractAccentFromImage(img);
                    }
                }
                catch { }
            }
            return autoAccent;
        }

        public static Windows.UI.Color ResolveAccent(string value)
        {
            if (IsAutoAccent(value)) return GetAutoAccent();
            try
            {
                string s = (value ?? "").Trim().TrimStart('#');
                if (s.Length == 6)
                    return Windows.UI.Color.FromArgb(255,
                        Convert.ToByte(s.Substring(0, 2), 16),
                        Convert.ToByte(s.Substring(2, 2), 16),
                        Convert.ToByte(s.Substring(4, 2), 16));
            }
            catch { }
            return Windows.UI.Color.FromArgb(255, 76, 154, 255);
        }

        public void StartWatching(Config cfg)
        {
            StopWatching();
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Windows", "Themes");
                if (!Directory.Exists(dir)) return;
                watcher = new FileSystemWatcher(dir, "TranscodedWallpaper*")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false
                };
                FileSystemEventHandler onChg = (s, e) =>
                {
                    long now = Environment.TickCount64;
                    if (now - lastTriggerMs < 60) return;
                    lastTriggerMs = now;
                    TriggerBuild(cfg);
                };
                watcher.Changed += onChg;
                watcher.Created += onChg;
                watcher.Renamed += (s, e) => onChg(s, e);
                watcher.EnableRaisingEvents = true;
            }
            catch { }
        }

        public void TriggerBuild(Config cfg)
        {
            if (building) { pendingAgain = true; return; }
            building = true;
            pendingAgain = false;

            int blurRadius = Math.Clamp(cfg.acrylicBlur, 0, 64);
            float sat = (float)Math.Clamp(cfg.acrylicSaturation, 0.5, 2.2);

            Task.Run(() =>
            {
                try
                {
                    Rectangle scr = Native.PrimaryScreenBounds();
                    int sw = Math.Max(320, scr.Width);
                    int sh = Math.Max(200, scr.Height);
                    BuildWallpaperTextures(sw, sh, blurRadius, sat, out byte[] rawPng, out byte[] blurPng, out byte[] focusPng, out byte[] groupPng);
                    if (rawPng != null && blurPng != null)
                    {
                        FocusBlurPng = focusPng;
                        GroupAcrylicPng = groupPng;
                        BlurReady?.Invoke(rawPng, blurPng, sw, sh);
                    }
                }
                catch { }
                finally
                {
                    building = false;
                    if (pendingAgain) TriggerBuild(cfg);
                }
            });
        }

        private static void BuildWallpaperTextures(int screenW, int screenH, int blurPx, float saturation,
            out byte[] rawPng, out byte[] blurPng, out byte[] focusBlurPng, out byte[] groupAcrylicPng)
        {
            rawPng = null;
            blurPng = null;
            focusBlurPng = null;
            groupAcrylicPng = null;
            string wp = Native.GetWallpaperPath();
            if (string.IsNullOrEmpty(wp) || !File.Exists(wp)) return;

            byte[] fileBytes = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using var fs = new FileStream(wp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    fileBytes = new byte[fs.Length];
                    int read = 0;
                    while (read < fileBytes.Length)
                    {
                        int n = fs.Read(fileBytes, read, fileBytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read > 100) break;
                }
                catch { Thread.Sleep(35); }
            }
            if (fileBytes == null || fileBytes.Length < 100) return;

            using var ms = new MemoryStream(fileBytes);
            using var raw = Image.FromStream(ms, false, false);

            // 复用已加载的壁纸提取 Windows 主题风主强调色（< 0.3ms，换壁纸即时更新）
            autoAccent = ExtractAccentFromImage(raw);
            autoAccentComputed = true;

            double sr = (double)raw.Width / raw.Height;
            double dr = (double)screenW / screenH;
            double cw, ch;
            if (sr > dr) { ch = raw.Height; cw = ch * dr; }
            else { cw = raw.Width; ch = cw / dr; }
            float sx = (float)((raw.Width - cw) * 0.5);
            float sy = (float)((raw.Height - ch) * 0.5);

            // 1) 清晰原图通道：1:1 原生屏幕物理分辨率 + 无损 PNG，拖拽全屏敞开时与原生桌面壁纸零模糊对齐
            int rw = screenW;
            int rh = screenH;
            using (var rawBmp = new Bitmap(rw, rh, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(rawBmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(raw, new Rectangle(0, 0, rw, rh), sx, sy, (float)cw, (float)ch, GraphicsUnit.Pixel);
                }
                using var outRaw = new MemoryStream();
                rawBmp.Save(outRaw, ImageFormat.Png);
                rawPng = outRaw.ToArray();
            }

            // 2) 磨砂通道：当用户设了很小的 acrylicBlur (0~4) 时保留高清晰采样，大半径时 1/4 下采样加速
            int div = blurPx <= 3 ? 2 : (blurPx <= 8 ? 3 : 4);
            int bw = Math.Max(160, Math.Min(screenW / div, 1280));
            int bh = Math.Max(100, (int)Math.Round(bw * (double)screenH / screenW));
            using (var blurBmp = new Bitmap(bw, bh, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(blurBmp))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                    using var ia = new ImageAttributes();
                    ia.SetWrapMode(WrapMode.TileFlipXY);
                    ia.SetColorMatrix(SaturationMatrix(saturation));
                    g.DrawImage(raw, new Rectangle(0, 0, bw, bh), sx, sy, (float)cw, (float)ch, GraphicsUnit.Pixel, ia);
                }

                if (blurPx >= 1)
                {
                    int r = Math.Max(1, (int)Math.Round(blurPx / (double)div));
                    int passes = blurPx <= 2 ? 1 : 3;
                    BoxBlur32(blurBmp, r, passes);
                }

                using var outBlur = new MemoryStream();
                blurBmp.Save(outBlur, ImageFormat.Jpeg);
                blurPng = outBlur.ToArray();
            }

            // 3) 轻微亚克力聚焦虚化通道（1/2 清晰采样 + 轻柔 r=2 模糊 + 微提饱和，通透不发灰）
            int fw = Math.Max(320, Math.Min(screenW / 2, 1440));
            int fh = Math.Max(180, (int)Math.Round(fw * (double)screenH / screenW));
            using (var focusBmp = new Bitmap(fw, fh, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(focusBmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    using var ia = new ImageAttributes();
                    ia.SetWrapMode(WrapMode.TileFlipXY);
                    ia.SetColorMatrix(SaturationMatrix(1.10f));
                    g.DrawImage(raw, new Rectangle(0, 0, fw, fh), sx, sy, (float)cw, (float)ch, GraphicsUnit.Pixel, ia);
                }
                BoxBlur32(focusBmp, 2, 2);
                using var outFocus = new MemoryStream();
                focusBmp.Save(outFocus, ImageFormat.Png);
                focusBlurPng = outFocus.ToArray();

                // 4) 分组面板专用系统级亚克力磨砂通道（在轻微模糊基础上叠加细腻磨砂，与 Win11 亚克力质感对齐）
                BoxBlur32(focusBmp, 6, 3);
                using var outGroup = new MemoryStream();
                focusBmp.Save(outGroup, ImageFormat.Png);
                groupAcrylicPng = outGroup.ToArray();
            }
        }

        /// <summary>
        /// 类似 Windows 自动主题色：将壁纸下采样至 48×27，按 24 色相桶以「饱和度 × 舒适明度」加权选出主导色，
        /// 并微调至深色玻璃界面最通透醒目的明度区间（L∈[0.56, 0.74]）。
        /// </summary>
        private static Windows.UI.Color ExtractAccentFromImage(Image src)
        {
            const int sw = 48, sh = 27, buckets = 24;
            using var tiny = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(tiny))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.DrawImage(src, 0, 0, sw, sh);
            }

            var wSum = new double[buckets];
            var rSum = new double[buckets];
            var gSum = new double[buckets];
            var bSum = new double[buckets];

            var bd = tiny.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(bd.Stride);
                byte[] px = new byte[stride * sh];
                Marshal.Copy(bd.Scan0, px, 0, px.Length);

                for (int y = 0; y < sh; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < sw; x++)
                    {
                        int o = row + x * 4;
                        float bf = px[o] / 255f, gf = px[o + 1] / 255f, rf = px[o + 2] / 255f;
                        RgbToHsl(rf, gf, bf, out float h, out float s, out float l);
                        if (l < 0.14f || l > 0.90f || s < 0.16f) continue;

                        double lWeight = Math.Max(0.15, 1.0 - Math.Abs(l - 0.52) * 1.4);
                        double w = Math.Pow(s, 1.6) * lWeight;
                        int b = ((int)(h / 15f)) % buckets;
                        if (b < 0) b += buckets;
                        wSum[b] += w;
                        rSum[b] += rf * w;
                        gSum[b] += gf * w;
                        bSum[b] += bf * w;
                    }
                }
            }
            finally { tiny.UnlockBits(bd); }

            // 邻桶平滑选出最稳健的主色簇（避免零星孤立高饱和噪点喧宾夺主）
            int best = -1;
            double bestScore = 0;
            for (int i = 0; i < buckets; i++)
            {
                int prev = (i + buckets - 1) % buckets;
                int next = (i + 1) % buckets;
                double score = wSum[i] + 0.35 * (wSum[prev] + wSum[next]);
                if (score > bestScore && wSum[i] > 0)
                {
                    bestScore = score;
                    best = i;
                }
            }
            if (best < 0 || wSum[best] <= 0)
                return Windows.UI.Color.FromArgb(255, 148, 194, 255); // 纯黑白灰壁纸回退清透冰蓝白

            float avgR = (float)(rSum[best] / wSum[best]);
            float avgG = (float)(gSum[best] / wSum[best]);
            float avgB = (float)(bSum[best] / wSum[best]);
            RgbToHsl(avgR, avgG, avgB, out float fh, out float fs, out float fl);
            fs = Math.Clamp(fs * 1.12f, 0.42f, 0.88f);
            fl = Math.Clamp(fl, 0.56f, 0.74f);
            HslToRgb(fh, fs, fl, out byte outR, out byte outG, out byte outB);
            return Windows.UI.Color.FromArgb(255, outR, outG, outB);
        }

        private static void RgbToHsl(float r, float g, float b, out float h, out float s, out float l)
        {
            float max = Math.Max(r, Math.Max(g, b));
            float min = Math.Min(r, Math.Min(g, b));
            float d = max - min;
            l = (max + min) * 0.5f;
            if (d < 1e-5f) { h = 0f; s = 0f; return; }
            s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
            if (max == r) h = 60f * (((g - b) / d) % 6f);
            else if (max == g) h = 60f * (((b - r) / d) + 2f);
            else h = 60f * (((r - g) / d) + 4f);
            if (h < 0f) h += 360f;
        }

        private static void HslToRgb(float h, float s, float l, out byte r, out byte g, out byte b)
        {
            float c = (1f - Math.Abs(2f * l - 1f)) * s;
            float x = c * (1f - Math.Abs((h / 60f) % 2f - 1f));
            float m = l - c * 0.5f;
            float rf, gf, bf;
            if (h < 60f) { rf = c; gf = x; bf = 0; }
            else if (h < 120f) { rf = x; gf = c; bf = 0; }
            else if (h < 180f) { rf = 0; gf = c; bf = x; }
            else if (h < 240f) { rf = 0; gf = x; bf = c; }
            else if (h < 300f) { rf = x; gf = 0; bf = c; }
            else { rf = c; gf = 0; bf = x; }
            r = (byte)Math.Clamp((int)Math.Round((rf + m) * 255f), 0, 255);
            g = (byte)Math.Clamp((int)Math.Round((gf + m) * 255f), 0, 255);
            b = (byte)Math.Clamp((int)Math.Round((bf + m) * 255f), 0, 255);
        }

        private static ColorMatrix SaturationMatrix(float s)
        {
            float sr = (1f - s) * 0.3086f;
            float sg = (1f - s) * 0.6094f;
            float sb = (1f - s) * 0.0820f;
            return new ColorMatrix(new[]
            {
                new[] { sr + s, sr,     sr,     0f, 0f },
                new[] { sg,     sg + s, sg,     0f, 0f },
                new[] { sb,     sb,     sb + s, 0f, 0f },
                new[] { 0f,     0f,     0f,     1f, 0f },
                new[] { 0f,     0f,     0f,     0f, 1f }
            });
        }

        private static void BoxBlur32(Bitmap bmp, int radius, int passes)
        {
            int w = bmp.Width, h = bmp.Height;
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(bd.Stride);
                int len = stride * h;
                byte[] src = new byte[len];
                byte[] tmp = new byte[len];
                Marshal.Copy(bd.Scan0, src, 0, len);

                for (int pass = 0; pass < passes; pass++)
                {
                    BlurH(src, tmp, w, h, stride, radius);
                    BlurV(tmp, src, w, h, stride, radius);
                }
                Marshal.Copy(src, 0, bd.Scan0, len);
            }
            finally { bmp.UnlockBits(bd); }
        }

        private static void BlurH(byte[] src, byte[] dst, int w, int h, int stride, int r)
        {
            float inv = 1f / (r * 2 + 1);
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                int b = 0, g = 0, rv = 0;
                for (int k = -r; k <= r; k++)
                {
                    int x = Math.Clamp(k, 0, w - 1) * 4 + row;
                    b += src[x]; g += src[x + 1]; rv += src[x + 2];
                }
                for (int x = 0; x < w; x++)
                {
                    int o = row + x * 4;
                    dst[o] = (byte)(b * inv);
                    dst[o + 1] = (byte)(g * inv);
                    dst[o + 2] = (byte)(rv * inv);
                    dst[o + 3] = 255;

                    int rem = row + Math.Clamp(x - r, 0, w - 1) * 4;
                    int add = row + Math.Clamp(x + r + 1, 0, w - 1) * 4;
                    b += src[add] - src[rem];
                    g += src[add + 1] - src[rem + 1];
                    rv += src[add + 2] - src[rem + 2];
                }
            }
        }

        private static void BlurV(byte[] src, byte[] dst, int w, int h, int stride, int r)
        {
            float inv = 1f / (r * 2 + 1);
            for (int x = 0; x < w; x++)
            {
                int col = x * 4;
                int b = 0, g = 0, rv = 0;
                for (int k = -r; k <= r; k++)
                {
                    int p = Math.Clamp(k, 0, h - 1) * stride + col;
                    b += src[p]; g += src[p + 1]; rv += src[p + 2];
                }
                for (int y = 0; y < h; y++)
                {
                    int o = y * stride + col;
                    dst[o] = (byte)(b * inv);
                    dst[o + 1] = (byte)(g * inv);
                    dst[o + 2] = (byte)(rv * inv);
                    dst[o + 3] = 255;

                    int rem = Math.Clamp(y - r, 0, h - 1) * stride + col;
                    int add = Math.Clamp(y + r + 1, 0, h - 1) * stride + col;
                    b += src[add] - src[rem];
                    g += src[add + 1] - src[rem + 1];
                    rv += src[add + 2] - src[rem + 2];
                }
            }
        }

        public void StopWatching()
        {
            if (watcher != null)
            {
                try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch { }
                watcher = null;
            }
        }

        public void Dispose() => StopWatching();
    }
}
