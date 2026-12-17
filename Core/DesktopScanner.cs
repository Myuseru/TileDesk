using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace TileDesk
{
    internal sealed class TileEntry
    {
        public string Path;
        public string Name;
        public string Kind;        // folder | lnk | url | exe | file
        public string SteamId;
        public DateTime Stamp;
        public bool IsGroup => GroupMembers != null;
        public List<TileEntry> GroupMembers;

        public string ArtFilePath; // 封面或图片缩略图本地路径
        public string IconSourceFile; // 实际图标来源 PE/.ico 文件路径（用于绕过过期系统缓存并感知软件更新）
        public long IconSourceStampUtc;
        public byte[] IconPng;     // 后台预编码 PNG 字节，UI 线程极速转为 GPU BitmapImage
        public byte[] ArtPng;
        public Color Tint = Color.FromArgb(62, 74, 102);

        public ImageSource IconSource;
        public ImageSource ArtSource;

        public int CellCol = -1;
        public int CellRow = -1;

        public string PosKey
        {
            get
            {
                try { return System.IO.Path.GetFileName(Path) ?? Name ?? ""; }
                catch { return Name ?? ""; }
            }
        }
    }

    internal static class DesktopScanner
    {
        private static readonly Guid IID_IShellItemImageFactory = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
        private static readonly string[] CoverExts = { ".jpg", ".jpeg", ".png", ".bmp", ".gif" };
        private static readonly HashSet<string> DirectImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff"
        };
        private static readonly HashSet<string> ShellThumbImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".webp", ".heic", ".heif", ".avif", ".jxl", ".ico", ".svg", ".psd", ".raw", ".cr2", ".nef", ".arw", ".dng"
        };
        private static readonly Regex SteamUrlRe = new Regex(@"steam://(?:rungameid|run|launch|openurl)/(\d{2,9})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SteamAppLaunchRe = new Regex(@"-applaunch\s+(\d{2,9})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<TileEntry> ScanDesktop(Config cfg)
        {
            var dirs = new List<string>();
            string user = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string pub = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (!string.IsNullOrEmpty(user) && Directory.Exists(user)) dirs.Add(user);
            if (!string.IsNullOrEmpty(pub) && Directory.Exists(pub)) dirs.Add(pub);
            if (cfg.extraFolders != null)
                foreach (string ex in cfg.extraFolders)
                    if (!string.IsNullOrEmpty(ex) && Directory.Exists(ex)) dirs.Add(ex);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<TileEntry>();
            foreach (string d in dirs)
            {
                try
                {
                    foreach (string f in Directory.GetFileSystemEntries(d))
                    {
                        string fn = Path.GetFileName(f);
                        if (ShouldSkip(fn, f, cfg)) continue;
                        if (!seen.Add(fn)) continue;
                        TileEntry e = BuildEntry(f, cfg, isMember: false);
                        if (e != null) list.Add(e);
                    }
                }
                catch { }
            }

            // 应用分组内排序和外层排序
            foreach (var e in list)
            {
                if (e.IsGroup && e.GroupMembers.Count > 1) SortMembers(e, cfg);
            }
            SortTopLevel(list, cfg);
            return list;
        }

        private static bool ShouldSkip(string fn, string fullPath, Config cfg)
        {
            if (string.IsNullOrEmpty(fn) || string.Equals(fn, "desktop.ini", StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                if ((File.GetAttributes(fullPath) & FileAttributes.Hidden) != 0)
                {
                    string ext = Path.GetExtension(fn).ToLowerInvariant();
                    if (ext != ".lnk" && ext != ".url") return true;
                }
            }
            catch { }
            if (cfg.hidden != null && cfg.hidden.Contains(fn)) return true;
            if (cfg.exclude != null)
            {
                foreach (string pat in cfg.exclude)
                {
                    if (string.IsNullOrEmpty(pat)) continue;
                    if (string.Equals(pat, fn, StringComparison.OrdinalIgnoreCase)) return true;
                    if (pat.StartsWith("*") && fn.EndsWith(pat.Substring(1), StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        private static TileEntry BuildEntry(string p, Config cfg, bool isMember)
        {
            try
            {
                bool isDir = Directory.Exists(p);
                string ext = isDir ? "" : (Path.GetExtension(p) ?? "").ToLowerInvariant();
                var e = new TileEntry
                {
                    Path = p,
                    Name = isDir ? Path.GetFileName(p) : Path.GetFileNameWithoutExtension(p),
                    Kind = isDir ? "folder" : (ext == ".lnk" ? "lnk" : ext == ".url" ? "url" : ext == ".exe" ? "exe" : "file"),
                    Stamp = isDir ? Directory.GetLastWriteTime(p) : File.GetLastWriteTime(p)
                };

                if (e.Kind == "url" || e.Kind == "lnk") e.SteamId = ParseSteamAppId(p, e.Kind);

                if (isDir && !isMember)
                {
                    e.GroupMembers = new List<TileEntry>();
                    try
                    {
                        foreach (string cf in Directory.GetFileSystemEntries(p))
                        {
                            string cfn = Path.GetFileName(cf);
                            if (ShouldSkip(cfn, cf, cfg)) continue;
                            var sub = BuildEntry(cf, cfg, isMember: true);
                            if (sub != null) e.GroupMembers.Add(sub);
                        }
                    }
                    catch { }
                }

                LoadVisualBytes(e, isMember);
                return e;
            }
            catch { return null; }
        }

        private static string ParseSteamAppId(string path, string kind)
        {
            try
            {
                if (kind == "url")
                {
                    string txt = File.ReadAllText(path);
                    return ExtractSteamId(txt);
                }
                if (kind == "lnk")
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.Length > 4 * 1024 * 1024) return null;
                    byte[] bytes = File.ReadAllBytes(path);
                    return ExtractSteamId(Encoding.Unicode.GetString(bytes))
                        ?? ExtractSteamId(Encoding.UTF8.GetString(bytes));
                }
            }
            catch { }
            return null;
        }

        private static string ExtractSteamId(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var m = SteamUrlRe.Match(text);
            if (m.Success) return m.Groups[1].Value;
            m = SteamAppLaunchRe.Match(text);
            return m.Success ? m.Groups[1].Value : null;
        }

        public static string ArtKey(TileEntry e)
        {
            if (!string.IsNullOrEmpty(e.SteamId)) return "app_" + e.SteamId;
            string n = e.Name ?? "item";
            var sb = new StringBuilder();
            char[] bad = Path.GetInvalidFileNameChars();
            foreach (char c in n) sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            return "name_" + sb;
        }

        public static void DeleteCustomCovers(TileEntry e)
        {
            try
            {
                string key = ArtKey(e);
                foreach (string ext in CoverExts)
                {
                    string p = Path.Combine(Config.CustomCoverDir, key + ext);
                    if (File.Exists(p)) File.Delete(p);
                }
            }
            catch { }
        }

        public static bool SaveCustomCover(TileEntry e, string sourceImagePath)
        {
            if (e == null || string.IsNullOrEmpty(sourceImagePath) || !File.Exists(sourceImagePath)) return false;
            try
            {
                DeleteCustomCovers(e);
                string ext = (Path.GetExtension(sourceImagePath) ?? ".jpg").ToLowerInvariant();
                if (Array.IndexOf(CoverExts, ext) < 0) ext = ".jpg";
                string dest = Path.Combine(Config.CustomCoverDir, ArtKey(e) + ext);
                File.Copy(sourceImagePath, dest, true);
                return true;
            }
            catch { return false; }
        }

        private static readonly System.Net.Http.HttpClient SteamHttp = new System.Net.Http.HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };

        private static readonly string[] SteamPortraitCdn =
        {
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/library_600x900_2x.jpg",
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/library_600x900.jpg",
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/library_capsule_2x.jpg",
            "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{0}/library_capsule.jpg",
            "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/library_600x900_2x.jpg",
            "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/library_600x900.jpg"
        };

        public static async Task<string> DownloadSteamPortraitAsync(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId)) return null;
            appId = appId.Trim();
            string existing = FindCachedSteamPortrait(appId);
            if (existing != null) return existing;

            string dest = Path.Combine(Config.CacheDir, $"{appId}_portrait_v2.jpg");

            // 1) 优先查 Steam 官方 IStoreBrowseService API：完美支持 2024+ 带 SHA1 哈希子目录的新游戏（如 AppID > 3000000）
            var apiUrls = await QuerySteamBrowseAssetUrlsAsync(appId);
            foreach (string url in apiUrls)
            {
                if (await TryDownloadImageToAsync(url, dest)) return dest;
            }

            // 2) 兜底传统固定 CDN 路径（老游戏通用）
            foreach (string fmt in SteamPortraitCdn)
            {
                if (await TryDownloadImageToAsync(string.Format(fmt, appId), dest)) return dest;
            }

            // 3) 最终兜底横版 header.jpg（保证绝不留白卡）
            string headerUrl = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg";
            if (await TryDownloadImageToAsync(headerUrl, dest)) return dest;

            return null;
        }

        private static async Task<List<string>> QuerySteamBrowseAssetUrlsAsync(string appId)
        {
            var urls = new List<string>();
            if (!long.TryParse(appId, out long numId) || numId <= 0) return urls;
            try
            {
                string payload = $"{{\"ids\":[{{\"appid\":{numId}}}],\"context\":{{\"language\":\"schinese\",\"country_code\":\"CN\"}},\"data_request\":{{\"include_assets\":true}}}}";
                string apiUrl = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Uri.EscapeDataString(payload);
                string json = await SteamHttp.GetStringAsync(apiUrl);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var items = doc.RootElement.GetProperty("response").GetProperty("store_items");
                if (items.GetArrayLength() == 0) return urls;
                if (!items[0].TryGetProperty("assets", out var assets)) return urls;

                string fmt = assets.TryGetProperty("asset_url_format", out var fProp) ? (fProp.GetString() ?? "") : "";
                if (string.IsNullOrEmpty(fmt)) fmt = $"steam/apps/{numId}/${{FILENAME}}";

                string[] keys = { "library_capsule_2x", "library_capsule", "hero_capsule_2x", "hero_capsule", "header_2x", "header" };
                foreach (string k in keys)
                {
                    if (!assets.TryGetProperty(k, out var val)) continue;
                    string rel = (val.GetString() ?? "").Trim();
                    if (string.IsNullOrEmpty(rel)) continue;
                    string fullRel = fmt.Replace("${FILENAME}", rel);
                    urls.Add("https://shared.fastly.steamstatic.com/store_item_assets/" + fullRel.TrimStart('/'));
                }
            }
            catch { }
            return urls;
        }

        private static async Task<bool> TryDownloadImageToAsync(string url, string destPath)
        {
            try
            {
                byte[] data = await SteamHttp.GetByteArrayAsync(url);
                if (data != null && data.Length > 2048)
                {
                    await File.WriteAllBytesAsync(destPath, data);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static string FindCustomCover(TileEntry e)
        {
            try
            {
                string key = ArtKey(e);
                foreach (string ext in CoverExts)
                {
                    string p = Path.Combine(Config.CustomCoverDir, key + ext);
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            return null;
        }

        private static string FindCachedSteamPortrait(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return null;
            foreach (string name in new[]
            {
                $"{steamId}_portrait_v2.jpg",
                $"{steamId}_portrait.jpg",
                $"{steamId}_portrait_v2.png",
                $"{steamId}_portrait.png",
                $"{steamId}_header.jpg"
            })
            {
                string p = Path.Combine(Config.CacheDir, name);
                if (File.Exists(p)) return p;
            }
            return FindSteamLocalLibraryPortrait(steamId);
        }

        private static string FindSteamLocalLibraryPortrait(string appId)
        {
            try
            {
                string steamRoot = null;
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    string v = k?.GetValue("SteamPath") as string;
                    if (!string.IsNullOrEmpty(v)) { v = v.Replace('/', '\\'); if (Directory.Exists(v)) steamRoot = v; }
                }
                if (steamRoot == null) return null;
                string dir = Path.Combine(steamRoot, "appcache", "librarycache", appId);
                if (!Directory.Exists(dir))
                {
                    string flat = Path.Combine(steamRoot, "appcache", "librarycache", appId + "_library_600x900.jpg");
                    return File.Exists(flat) ? flat : null;
                }
                foreach (string fn in new[] { "library_600x900_2x.jpg", "library_600x900.jpg", "library_capsule_2x.jpg", "library_capsule.jpg" })
                {
                    string p = Path.Combine(dir, fn);
                    if (File.Exists(p)) return p;
                }
                // 2024+ 新版 Steam 客户端将海报放在 <appId>/<sha1hash>/library_capsule*.jpg 子目录中，按优先级打分选取最佳竖版海报！
                string best = null;
                int bestScore = -1;
                foreach (string f in Directory.GetFiles(dir, "*.jpg", SearchOption.AllDirectories))
                {
                    string fn = Path.GetFileName(f).ToLowerInvariant();
                    int score = 0;
                    if (fn.Contains("library_600x900_2x") || fn.Contains("library_capsule_2x")) score = 100;
                    else if (fn.Contains("library_600x900") || fn == "library_capsule.jpg") score = 90;
                    else if (fn.Contains("library_capsule")) score = 80;
                    if (score > bestScore) { bestScore = score; best = f; }
                }
                return bestScore > 0 ? best : null;
            }
            catch { }
            return null;
        }

        private static void LoadVisualBytes(TileEntry e, bool isMember)
        {
            // 1) 优先自定义封面 / 已缓存 Steam 封面
            string artPath = FindCustomCover(e) ?? FindCachedSteamPortrait(e.SteamId);
            if (artPath != null)
            {
                e.ArtFilePath = artPath;
                e.ArtPng = EncodeScaledImagePng(artPath, isMember ? 200 : 280, out Color t);
                if (e.ArtPng != null) e.Tint = t;
            }
            else if (e.Kind != "folder" && File.Exists(e.Path))
            {
                string ext = Path.GetExtension(e.Path);
                if (!string.IsNullOrEmpty(ext))
                {
                    if (DirectImageExts.Contains(ext))
                    {
                        long len = 0;
                        try { len = new FileInfo(e.Path).Length; } catch { }
                        if (len > 0 && len <= 25L * 1024 * 1024)
                            e.ArtPng = EncodeScaledImagePng(e.Path, isMember ? 200 : 280, out e.Tint);
                        if (e.ArtPng == null)
                            e.ArtPng = ExtractShellPng(e.Path, isMember ? 200 : 256, thumbnailOnly: true, out e.Tint);
                        if (e.ArtPng != null) e.ArtFilePath = e.Path;
                    }
                    else if (ShellThumbImageExts.Contains(ext))
                    {
                        e.ArtPng = ExtractShellPng(e.Path, isMember ? 200 : 256, thumbnailOnly: true, out e.Tint);
                        if (e.ArtPng != null) e.ArtFilePath = e.Path;
                    }
                }
            }

            // 2) 若无封面则优先直读目标 PE/.ico 最新图标资源（绕过 Windows 陈旧图标缓存），失败再回退 Shell 缓存
            if (e.ArtPng == null)
            {
                int iconSz = isMember ? 128 : 256;
                e.IconPng = TryExtractFreshIconPng(e.Path, iconSz, out Color tint, out e.IconSourceFile, out e.IconSourceStampUtc)
                    ?? ExtractShellPng(e.Path, iconSz, thumbnailOnly: false, out tint);
                if (e.IconPng != null) e.Tint = tint;
            }
        }

        private static byte[] EncodeScaledImagePng(string path, int maxW, out Color tint)
        {
            tint = Color.FromArgb(62, 74, 102);
            try
            {
                byte[] raw = File.ReadAllBytes(path);
                using var ms = new MemoryStream(raw);
                using var img = Image.FromStream(ms, false, false);
                ApplyExifOrientation(img);
                int maxH = Math.Max(maxW * 2, 360);
                int w = img.Width, h = img.Height;
                if (w > maxW && w >= h) { h = Math.Max(1, (int)Math.Round(h * (double)maxW / w)); w = maxW; }
                else if (h > maxH) { w = Math.Max(1, (int)Math.Round(w * (double)maxH / h)); h = maxH; }
                else if (w > maxW) { h = Math.Max(1, (int)Math.Round(h * (double)maxW / w)); w = maxW; }

                using var dst = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(dst))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(img, 0, 0, dst.Width, dst.Height);
                }
                tint = DominantColor(dst, tint);
                using var outMs = new MemoryStream();
                dst.Save(outMs, ImageFormat.Png);
                return outMs.ToArray();
            }
            catch { return null; }
        }

        private static void ApplyExifOrientation(Image img)
        {
            const int id = 0x0112;
            try
            {
                if (Array.IndexOf(img.PropertyIdList, id) < 0) return;
                var p = img.GetPropertyItem(id);
                if (p?.Value == null || p.Value.Length < 2) return;
                ushort o = BitConverter.ToUInt16(p.Value, 0);
                RotateFlipType rf = o switch
                {
                    2 => RotateFlipType.RotateNoneFlipX,
                    3 => RotateFlipType.Rotate180FlipNone,
                    4 => RotateFlipType.Rotate180FlipX,
                    5 => RotateFlipType.Rotate90FlipX,
                    6 => RotateFlipType.Rotate90FlipNone,
                    7 => RotateFlipType.Rotate270FlipX,
                    8 => RotateFlipType.Rotate270FlipNone,
                    _ => RotateFlipType.RotateNoneFlipNone
                };
                if (rf != RotateFlipType.RotateNoneFlipNone) img.RotateFlip(rf);
            }
            catch { }
        }

        private static readonly Guid CLSID_ShellLink = new Guid("00021401-0000-0000-C000-000000000046");

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint PrivateExtractIconsW(string szFileName, int nIconIndex, int cxIcon, int cyIcon,
            IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        /// <summary>
        /// 解析 .lnk / .url / .exe / .ico 的真实磁盘图标源并直接从 PE/ICO 资源提取高清 32bpp 图标，
        /// 彻底绕过 Windows 经常过期不刷新的 iconcache_*.db（如软件自动更新新图标但 .lnk 未变）。
        /// </summary>
        private static byte[] TryExtractFreshIconPng(string path, int size, out Color tint, out string srcFile, out long srcStampUtc)
        {
            tint = Color.FromArgb(62, 74, 102);
            srcFile = null;
            srcStampUtc = 0;

            if (!ResolveIconSource(path, out string iconFile, out int iconIndex))
                return null;

            IntPtr hIcon = IntPtr.Zero;
            try
            {
                var icons = new IntPtr[1];
                var ids = new uint[1];
                uint count = PrivateExtractIconsW(iconFile, iconIndex, size, size, icons, ids, 1, 0);
                if (count == 0 || count == 0xFFFFFFFF || icons[0] == IntPtr.Zero)
                    return null;
                hIcon = icons[0];

                using var ic = Icon.FromHandle(hIcon);
                using var bmp = ic.ToBitmap();
                if (bmp == null || bmp.Width < 16 || bmp.Height < 16) return null;

                tint = DominantColor(bmp, tint);
                srcFile = iconFile;
                try { srcStampUtc = File.GetLastWriteTimeUtc(iconFile).Ticks; } catch { }

                using var outMs = new MemoryStream();
                bmp.Save(outMs, ImageFormat.Png);
                return outMs.ToArray();
            }
            catch { return null; }
            finally
            {
                if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
            }
        }

        private static bool ResolveIconSource(string path, out string iconFile, out int iconIndex)
        {
            iconFile = null;
            iconIndex = 0;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

            string ext = Path.GetExtension(path);
            if (string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase))
            {
                iconFile = path;
                iconIndex = 0;
                return true;
            }

            if (string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase))
            {
                object comObj = null;
                try
                {
                    Type t = Type.GetTypeFromCLSID(CLSID_ShellLink);
                    if (t == null) return false;
                    comObj = Activator.CreateInstance(t);
                    var link = (IShellLinkW)comObj;
                    ((IPersistFile)comObj).Load(path, 0 /* STGM_READ */);

                    var sbIcon = new StringBuilder(1024);
                    link.GetIconLocation(sbIcon, sbIcon.Capacity, out int idx);
                    string candidate = ExpandAndValidateIconFile(sbIcon.ToString());
                    if (candidate != null)
                    {
                        iconFile = candidate;
                        iconIndex = idx;
                        return true;
                    }

                    var sbTarget = new StringBuilder(1024);
                    link.GetPath(sbTarget, sbTarget.Capacity, IntPtr.Zero, 0);
                    string target = ExpandAndValidateIconFile(sbTarget.ToString());
                    if (target != null)
                    {
                        iconFile = target;
                        iconIndex = 0;
                        return true;
                    }
                }
                catch { }
                finally
                {
                    if (comObj != null) { try { Marshal.ReleaseComObject(comObj); } catch { } }
                }
                return false;
            }

            if (string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string f = null;
                    int idx = 0;
                    foreach (string raw in File.ReadLines(path))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                            f = line.Substring(9).Trim().Trim('"');
                        else if (line.StartsWith("IconIndex=", StringComparison.OrdinalIgnoreCase))
                            int.TryParse(line.Substring(10).Trim(), out idx);
                    }
                    string valid = ExpandAndValidateIconFile(f);
                    if (valid != null)
                    {
                        iconFile = valid;
                        iconIndex = idx;
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        private static string ExpandAndValidateIconFile(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try
            {
                string p = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
                if (!File.Exists(p)) return null;
                string ext = Path.GetExtension(p);
                if (string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase))
                    return p;
            }
            catch { }
            return null;
        }

        private static byte[] ExtractShellPng(string path, int size, bool thumbnailOnly, out Color tint)
        {
            tint = Color.FromArgb(62, 74, 102);
            IShellItemImageFactory factory = null;
            IntPtr hbm = IntPtr.Zero;
            try
            {
                Guid iid = IID_IShellItemImageFactory;
                if (Native.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory) == 0 && factory != null)
                {
                    SIIGBF flags = (thumbnailOnly ? SIIGBF.THUMBNAILONLY : SIIGBF.ICONONLY) | SIIGBF.BIGGERSIZEOK;
                    if (factory.GetImage(new SIZE(size, size), flags, out hbm) == 0 && hbm != IntPtr.Zero)
                    {
                        using var bmp = HBitmapToBitmap32(hbm);
                        if (bmp != null)
                        {
                            tint = DominantColor(bmp, tint);
                            using var outMs = new MemoryStream();
                            bmp.Save(outMs, ImageFormat.Png);
                            return outMs.ToArray();
                        }
                    }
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

        private static Bitmap HBitmapToBitmap32(IntPtr hbm)
        {
            if (Native.GetObject(hbm, Marshal.SizeOf(typeof(BITMAP)), out BITMAP bm) == 0) return null;
            int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
            if (w <= 0 || h <= 0) return null;
            byte[] bits = new byte[w * h * 4];
            var bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32
            };
            IntPtr dc = Native.GetDC(IntPtr.Zero);
            int lines;
            try { lines = Native.GetDIBits(dc, hbm, 0, (uint)h, bits, ref bi, 0); }
            finally { Native.ReleaseDC(IntPtr.Zero, dc); }
            if (lines == 0) return null;

            bool hasAlpha = false;
            for (int i = 3; i < bits.Length; i += 4) if (bits[i] != 0) { hasAlpha = true; break; }
            if (!hasAlpha)
                for (int i = 3; i < bits.Length; i += 4) bits[i] = 255;

            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(bits, 0, bd.Scan0, bits.Length); }
            finally { bmp.UnlockBits(bd); }
            return bmp;
        }

        private static Color DominantColor(Bitmap bmp, Color fallback)
        {
            try
            {
                long r = 0, g = 0, b = 0, n = 0;
                int stepX = Math.Max(1, bmp.Width / 12);
                int stepY = Math.Max(1, bmp.Height / 12);
                for (int y = 0; y < bmp.Height; y += stepY)
                {
                    for (int x = 0; x < bmp.Width; x += stepX)
                    {
                        Color c = bmp.GetPixel(x, y);
                        if (c.A < 80) continue;
                        r += c.R; g += c.G; b += c.B; n++;
                    }
                }
                if (n > 0) return Color.FromArgb(255, (int)(r / n), (int)(g / n), (int)(b / n));
            }
            catch { }
            return fallback;
        }

        public static async Task<BitmapImage> PngToImageSourceAsync(byte[] pngBytes)
        {
            if (pngBytes == null || pngBytes.Length == 0) return null;
            try
            {
                using var ras = new InMemoryRandomAccessStream();
                using (var outStream = ras.GetOutputStreamAt(0))
                using (var writer = new DataWriter(outStream))
                {
                    writer.WriteBytes(pngBytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                    writer.DetachStream();
                }
                ras.Seek(0);
                var bi = new BitmapImage();
                await bi.SetSourceAsync(ras);
                return bi;
            }
            catch { return null; }
        }

        private static void SortMembers(TileEntry grp, Config cfg)
        {
            string key = grp.PosKey;
            TileGroupConfig orderCfg = cfg.groups?.Find(g => string.Equals(g.id, key, StringComparison.OrdinalIgnoreCase));
            if (orderCfg?.items != null && orderCfg.items.Count > 0)
            {
                var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < orderCfg.items.Count; i++)
                    if (!string.IsNullOrEmpty(orderCfg.items[i]) && !rank.ContainsKey(orderCfg.items[i]))
                        rank[orderCfg.items[i]] = i;
                grp.GroupMembers.Sort((a, b) =>
                {
                    bool ha = rank.TryGetValue(a.PosKey, out int ra);
                    bool hb = rank.TryGetValue(b.PosKey, out int rb);
                    if (ha && hb) return ra.CompareTo(rb);
                    if (ha) return -1;
                    if (hb) return 1;
                    return string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
                });
            }
            else
            {
                grp.GroupMembers.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));
            }
        }

        private static void SortTopLevel(List<TileEntry> list, Config cfg)
        {
            string mode = cfg.sortMode ?? "Name";
            if (string.Equals(mode, "Custom", StringComparison.OrdinalIgnoreCase) && cfg.order != null && cfg.order.Count > 0)
            {
                var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < cfg.order.Count; i++) rank[cfg.order[i]] = i;
                list.Sort((a, b) =>
                {
                    bool ha = rank.TryGetValue(a.PosKey, out int ra);
                    bool hb = rank.TryGetValue(b.PosKey, out int rb);
                    if (ha && hb) return ra.CompareTo(rb);
                    if (ha) return -1;
                    if (hb) return 1;
                    return string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
                });
            }
            else if (string.Equals(mode, "Date", StringComparison.OrdinalIgnoreCase))
                list.Sort((a, b) => b.Stamp.CompareTo(a.Stamp));
            else if (string.Equals(mode, "Kind", StringComparison.OrdinalIgnoreCase))
                list.Sort((a, b) => { int k = string.Compare(a.Kind, b.Kind, StringComparison.OrdinalIgnoreCase); return k != 0 ? k : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture); });
            else
                list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));

            if (cfg.sortDescending) list.Reverse();
        }
    }
}
