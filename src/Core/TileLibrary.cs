using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TileDesk
{
    /// <summary>
    /// 桌面图标提取（LRU 上限缓存 + 无全局锁 I/O 阻塞 + Alpha 反预乘）与 Steam 封面三级匹配管线。
    /// </summary>
    internal static class ShellIcons
    {
        [DllImport("gdi32.dll")]
        private static extern int GetObject(IntPtr hObj, int cbBuffer, out BITMAP bm);

        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
            byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint uUsage);

        private static readonly Guid IID_IShellItemImageFactory = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");

        private const int MaxCacheEntries = 160;
        private static readonly object cacheLock = new object();
        private static readonly Dictionary<string, LinkedListNode<CacheEntry>> cacheMap =
            new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.OrdinalIgnoreCase);
        private static readonly LinkedList<CacheEntry> cacheLru = new LinkedList<CacheEntry>();

        private sealed class CacheEntry
        {
            public string Key;
            public Bitmap Value;
        }

        /// <summary>
        /// 获取图标并返回一个独立克隆位图（避免多线程并发读取同一 GDI+ Bitmap 引发 ObjectBusy 崩溃）。
        /// 磁盘 / Shell COM 提取在 Gdi.Lock 外执行，绝不阻塞 UI 线程渲染。
        /// </summary>
        public static Bitmap GetCloned(string path, int size) => GetCached(path, size, thumbnailOnly: false);

        /// <summary>
        /// 调用 Windows Shell 缩略图引擎（SIIGBF.THUMBNAILONLY）提取图片缩略图，
        /// 原生支持 WebP / HEIC / AVIF / RAW / 大图等系统已装解码器的所有格式。
        /// </summary>
        public static Bitmap GetThumbnailCloned(string path, int size) => GetCached(path, size, thumbnailOnly: true);

        private static Bitmap GetCached(string path, int size, bool thumbnailOnly)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string key = (thumbnailOnly ? "thumb|" : "ico|") + path + "|" + size;

            lock (cacheLock)
            {
                if (cacheMap.TryGetValue(key, out var node))
                {
                    cacheLru.Remove(node);
                    cacheLru.AddFirst(node);
                    if (node.Value.Value == null) return null;
                    lock (Gdi.Lock) { return new Bitmap(node.Value.Value); }
                }
            }

            // 在锁外执行耗时的 Shell COM / 文件提取
            Bitmap extracted = thumbnailOnly ? ExtractThumbnail(path, size) : Extract(path, size);

            lock (cacheLock)
            {
                if (!cacheMap.ContainsKey(key))
                {
                    var node = new LinkedListNode<CacheEntry>(new CacheEntry { Key = key, Value = extracted });
                    cacheLru.AddFirst(node);
                    cacheMap[key] = node;
                    while (cacheLru.Count > MaxCacheEntries)
                    {
                        var tail = cacheLru.Last;
                        cacheLru.RemoveLast();
                        cacheMap.Remove(tail.Value.Key);
                        if (tail.Value.Value != null)
                        {
                            lock (Gdi.Lock) { try { tail.Value.Value.Dispose(); } catch { } }
                        }
                    }
                }
                else if (extracted != null)
                {
                    lock (Gdi.Lock) { try { extracted.Dispose(); } catch { } }
                }

                var hit = cacheMap[key].Value.Value;
                if (hit == null) return null;
                lock (Gdi.Lock) { return new Bitmap(hit); }
            }
        }

        private static Bitmap ExtractThumbnail(string path, int size)
        {
            IShellItemImageFactory factory = null;
            IntPtr hbm = IntPtr.Zero;
            try
            {
                Guid iid = IID_IShellItemImageFactory;
                int hr = Native.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
                if (hr == 0 && factory != null)
                {
                    hr = factory.GetImage(new SIZE(size, size), SIIGBF.THUMBNAILONLY | SIIGBF.BIGGERSIZEOK, out hbm);
                    if (hr == 0 && hbm != IntPtr.Zero)
                        return FromHBitmap32(hbm);
                }
            }
            catch { }
            finally
            {
                if (hbm != IntPtr.Zero) Native.DeleteObject(hbm);
                if (factory != null) { try { Marshal.ReleaseComObject(factory); } catch { } }
            }
            return null;
        }

        private static Bitmap Extract(string path, int size)
        {
            IShellItemImageFactory factory = null;
            IntPtr hbm = IntPtr.Zero;
            try
            {
                Guid iid = IID_IShellItemImageFactory;
                int hr = Native.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
                if (hr == 0 && factory != null)
                {
                    hr = factory.GetImage(new SIZE(size, size), SIIGBF.ICONONLY | SIIGBF.BIGGERSIZEOK, out hbm);
                    if (hr == 0 && hbm != IntPtr.Zero)
                    {
                        Bitmap bmp = FromHBitmap32(hbm);
                        if (bmp != null) return bmp;
                    }
                }
            }
            catch { }
            finally
            {
                if (hbm != IntPtr.Zero) Native.DeleteObject(hbm);
                if (factory != null) { try { Marshal.ReleaseComObject(factory); } catch { } }
            }

            try
            {
                using (Icon ic = Icon.ExtractAssociatedIcon(path))
                {
                    if (ic != null)
                    {
                        lock (Gdi.Lock) { return ic.ToBitmap(); }
                    }
                }
            }
            catch { }
            return null;
        }

        private static Bitmap FromHBitmap32(IntPtr hbm)
        {
            if (GetObject(hbm, Marshal.SizeOf(typeof(BITMAP)), out BITMAP bm) == 0) return null;
            int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
            if (w <= 0 || h <= 0) return null;

            byte[] bits = new byte[w * h * 4];
            var bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            IntPtr dc = Native.GetDC(IntPtr.Zero);
            int lines;
            try { lines = GetDIBits(dc, hbm, 0, (uint)h, bits, ref bi, 0); }
            finally { Native.ReleaseDC(IntPtr.Zero, dc); }
            if (lines == 0) return null;

            bool hasAlpha = false;
            bool premulSuspect = true;
            for (int i = 0; i < bits.Length; i += 4)
            {
                byte b = bits[i], g = bits[i + 1], r = bits[i + 2], a = bits[i + 3];
                if (a != 0) hasAlpha = true;
                if (r > a || g > a || b > a) premulSuspect = false;
            }
            if (!hasAlpha)
            {
                for (int i = 3; i < bits.Length; i += 4) bits[i] = 255;
            }
            else if (premulSuspect)
            {
                for (int i = 0; i < bits.Length; i += 4)
                {
                    byte a = bits[i + 3];
                    if (a > 0 && a < 255)
                    {
                        bits[i] = (byte)Math.Min(255, bits[i] * 255 / a);
                        bits[i + 1] = (byte)Math.Min(255, bits[i + 1] * 255 / a);
                        bits[i + 2] = (byte)Math.Min(255, bits[i + 2] * 255 / a);
                    }
                }
            }

            lock (Gdi.Lock)
            {
                var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    if (bd.Stride == w * 4) Marshal.Copy(bits, 0, bd.Scan0, bits.Length);
                    else
                    {
                        for (int y = 0; y < h; y++)
                            Marshal.Copy(bits, y * w * 4, IntPtr.Add(bd.Scan0, y * bd.Stride), w * 4);
                    }
                }
                finally { bmp.UnlockBits(bd); }
                return bmp;
            }
        }
    }

    internal static class SteamArt
    {
        private static string cachedSteamRoot;
        private static bool steamRootProbed;

        private static readonly string[] CoverExts = { ".jpg", ".jpeg", ".png", ".bmp", ".gif" };
        private static readonly string[] CdnPortraitUrls =
        {
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/library_600x900_2x.jpg",
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/library_600x900.jpg",
            "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/library_600x900_2x.jpg",
            "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/library_600x900.jpg",
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/library_capsule_2x.jpg",
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/library_capsule.jpg"
        };
        private static readonly string[] CdnHeaderUrls =
        {
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/header.jpg",
            "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/header.jpg"
        };

        /// <summary>单次读取 .url 文件同时解析 Steam AppId 与 IconFile，避免重复读盘。</summary>
        public static void ParseShortcutInfo(string path, string kind, out string appId, out string iconFile)
        {
            appId = null;
            iconFile = null;
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (kind == "url")
                {
                    string text = ReadTextSmart(path);
                    if (string.IsNullOrEmpty(text)) return;
                    appId = ExtractAppId(text);
                    foreach (string rawLine in text.Split('\n'))
                    {
                        string line = rawLine.Trim();
                        if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                        {
                            string v = line.Substring(9).Trim().Trim('"');
                            if (!string.IsNullOrEmpty(v) && File.Exists(v)) iconFile = v;
                            break;
                        }
                    }
                }
                else if (kind == "lnk")
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.Length > 4 * 1024 * 1024) return;
                    byte[] bytes = File.ReadAllBytes(path);
                    appId = ExtractAppId(Encoding.Unicode.GetString(bytes))
                         ?? ExtractAppId(Encoding.UTF8.GetString(bytes));
                }
            }
            catch { }
        }

        private static string ReadTextSmart(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE) return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            try { return new UTF8Encoding(false, true).GetString(raw); }
            catch { return Encoding.Default.GetString(raw); }
        }

        private static readonly Regex RxSteamUrl = new Regex(@"steam://(?:rungameid|run|launch|openurl)/(\d{2,9})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxAppLaunch = new Regex(@"-applaunch\s+(\d{2,9})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string ExtractAppId(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            Match m = RxSteamUrl.Match(text);
            if (m.Success) return m.Groups[1].Value;
            m = RxAppLaunch.Match(text);
            return m.Success ? m.Groups[1].Value : null;
        }

        public static string SteamRoot
        {
            get
            {
                if (steamRootProbed) return cachedSteamRoot;
                steamRootProbed = true;
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                    {
                        string v = k?.GetValue("SteamPath") as string;
                        if (!string.IsNullOrEmpty(v))
                        {
                            v = v.Replace('/', '\\');
                            if (Directory.Exists(v)) { cachedSteamRoot = v; return v; }
                        }
                    }
                }
                catch { }
                string[] guesses = { @"C:\Program Files (x86)\Steam", @"C:\Steam", @"D:\Steam", @"E:\Steam", @"D:\Program Files (x86)\Steam" };
                foreach (string g in guesses)
                    if (Directory.Exists(g)) { cachedSteamRoot = g; return g; }
                return null;
            }
        }

        public static string LocalPortrait(string appId)
        {
            if (string.IsNullOrEmpty(appId) || SteamRoot == null) return null;
            string dir = Path.Combine(SteamRoot, "appcache", "librarycache", appId);
            if (!Directory.Exists(dir)) return null;

            string[] direct = { "library_600x900_2x.jpg", "library_600x900.jpg", "library_capsule_2x.jpg", "library_capsule.jpg" };
            foreach (string f in direct)
            {
                string p = Path.Combine(dir, f);
                if (File.Exists(p) && IsPortraitFile(p)) return p;
            }

            try
            {
                string best = null;
                int bestScore = -1;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    foreach (string f in Directory.GetFiles(sub))
                    {
                        string fn = Path.GetFileName(f).ToLowerInvariant();
                        if (!fn.EndsWith(".jpg") && !fn.EndsWith(".png")) continue;
                        int score = -1;
                        if (fn.Contains("library_600x900_2x")) score = 100;
                        else if (fn.Contains("library_600x900")) score = 90;
                        else if (fn.Contains("library_capsule_2x")) score = 80;
                        else if (fn.Contains("library_capsule")) score = 70;
                        if (score > bestScore && IsPortraitFile(f)) { bestScore = score; best = f; }
                    }
                }
                if (best != null) return best;
            }
            catch { }

            string flat = Path.Combine(SteamRoot, "appcache", "librarycache", appId + "_library_600x900.jpg");
            return File.Exists(flat) ? flat : null;
        }

        public static string CachedPortrait(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return null;
            string p = Path.Combine(Config.ArtCacheDir, appId + "_portrait.jpg");
            return File.Exists(p) && new FileInfo(p).Length > 2048 ? p : null;
        }

        public static string DownloadPortrait(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return null;
            string cached = CachedPortrait(appId);
            if (cached != null) return cached;

            string missMark = Path.Combine(Config.ArtCacheDir, appId + ".noportrait");
            try
            {
                if (File.Exists(missMark) && (DateTime.Now - File.GetLastWriteTime(missMark)).TotalHours < 24)
                    return null;
            }
            catch { }

            string dest = Path.Combine(Config.ArtCacheDir, appId + "_portrait.jpg");
            foreach (string tpl in CdnPortraitUrls)
            {
                byte[] data = HttpGetBytes(string.Format(tpl, appId), 7000);
                if (data != null && data.Length > 2048 && IsPortraitBytes(data))
                {
                    WriteBytesAtomic(dest, data);
                    try { if (File.Exists(missMark)) File.Delete(missMark); } catch { }
                    return dest;
                }
            }

            try { File.WriteAllText(missMark, DateTime.Now.ToString("s")); } catch { }
            return null;
        }

        public static string DownloadHeader(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return null;
            string dest = Path.Combine(Config.ArtCacheDir, appId + "_header.jpg");
            if (File.Exists(dest) && new FileInfo(dest).Length > 1024) return dest;
            foreach (string tpl in CdnHeaderUrls)
            {
                byte[] data = HttpGetBytes(string.Format(tpl, appId), 7000);
                if (data != null && data.Length > 1024)
                {
                    WriteBytesAtomic(dest, data);
                    return dest;
                }
            }
            return null;
        }

        public static string FindCustomCoverInDir(string itemPath, string itemName)
        {
            try
            {
                string dir = Path.GetDirectoryName(itemPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
                foreach (string ext in CoverExts)
                {
                    string p = Path.Combine(dir, itemName + ".cover" + ext);
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            return null;
        }

        private static bool IsPortraitFile(string path)
        {
            try
            {
                byte[] data = File.ReadAllBytes(path);
                return IsPortraitBytes(data);
            }
            catch { return false; }
        }

        private static bool IsPortraitBytes(byte[] data)
        {
            try
            {
                lock (Gdi.Lock)
                {
                    using (var ms = new MemoryStream(data))
                    using (Image img = Image.FromStream(ms, false, false))
                    {
                        return img.Width > 0 && img.Height >= img.Width * 1.12;
                    }
                }
            }
            catch { return false; }
        }

        private static byte[] HttpGetBytes(string url, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "TileDesk/" + AppVersion.Text;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    if (resp.StatusCode != HttpStatusCode.OK) return null;
                    using (var s = resp.GetResponseStream())
                    using (var ms = new MemoryStream())
                    {
                        s?.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
            }
            catch { return null; }
        }

        private static void WriteBytesAtomic(string dest, byte[] data)
        {
            string tmp = dest + ".tmp";
            File.WriteAllBytes(tmp, data);
            if (File.Exists(dest))
            {
                try { File.Replace(tmp, dest, null); }
                catch { File.Copy(tmp, dest, true); File.Delete(tmp); }
            }
            else File.Move(tmp, dest);
        }
    }
}
