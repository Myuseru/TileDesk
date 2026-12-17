using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Storage.Streams;
using Windows.System;
using WinRT.Interop;

namespace TileDesk
{
    internal sealed class SvgIconDef
    {
        public readonly string Id;
        public readonly string Label;
        public readonly string HexColor;
        public readonly Windows.UI.Color Tint;
        public readonly string BodyMarkup;

        public SvgIconDef(string id, string label, string hexColor, Windows.UI.Color tint, string bodyMarkup)
        {
            Id = id;
            Label = label;
            HexColor = hexColor;
            Tint = tint;
            BodyMarkup = bodyMarkup;
        }

        public string BuildSvg() =>
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"{HexColor}\" stroke-width=\"1.85\" stroke-linecap=\"round\" stroke-linejoin=\"round\">{BodyMarkup}</svg>";
    }

    /// <summary>
    /// 现代简洁双色 SVG 系统与分类图标集（24 个高频图标，零外部依赖，WinUI 3 原生 SvgImageSource 矢量渲染与内存缓存）：
    ///   · 支持右键任意卡片或分组单独挑选（可替代分组杂乱小图）；
    ///   · 支持在设置中一键将文件夹/文档/代码/影音/压缩包/链接等系统通用图标切换为现代 SVG 风格。
    /// </summary>
    internal static class SvgIconPack
    {
        private static readonly Dictionary<string, SvgIconDef> ById = new Dictionary<string, SvgIconDef>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, SvgImageSource> SourceCache = new Dictionary<string, SvgImageSource>(StringComparer.OrdinalIgnoreCase);

        public static readonly SvgIconDef[] All =
        {
            // ── 分组与高频分类（12 个）──
            new SvgIconDef("folder", "文件夹", "#6CB4FF", Windows.UI.Color.FromArgb(255, 108, 180, 255),
                "<path d=\"M3 7a2 2 0 0 1 2-2h4.2l2 2.2H19a2 2 0 0 1 2 2v8.8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7z\" fill=\"#6CB4FF\" fill-opacity=\"0.20\"/>"),

            new SvgIconDef("grid", "应用合集", "#8EA2FF", Windows.UI.Color.FromArgb(255, 142, 162, 255),
                "<rect x=\"3.5\" y=\"3.5\" width=\"7\" height=\"7\" rx=\"1.8\" fill=\"#8EA2FF\" fill-opacity=\"0.22\"/><rect x=\"13.5\" y=\"3.5\" width=\"7\" height=\"7\" rx=\"1.8\" fill=\"#8EA2FF\" fill-opacity=\"0.12\"/><rect x=\"3.5\" y=\"13.5\" width=\"7\" height=\"7\" rx=\"1.8\" fill=\"#8EA2FF\" fill-opacity=\"0.12\"/><rect x=\"13.5\" y=\"13.5\" width=\"7\" height=\"7\" rx=\"1.8\" fill=\"#8EA2FF\" fill-opacity=\"0.22\"/>"),

            new SvgIconDef("gamepad", "游戏", "#B48CFF", Windows.UI.Color.FromArgb(255, 180, 140, 255),
                "<path d=\"M6.2 7.5h11.6a3.5 3.5 0 0 1 3.4 2.7l.7 3.6a2.8 2.8 0 0 1-4.8 2.4l-1.7-1.7H8.6l-1.7 1.7a2.8 2.8 0 0 1-4.8-2.4l.7-3.6a3.5 3.5 0 0 1 3.4-2.7z\" fill=\"#B48CFF\" fill-opacity=\"0.20\"/><path d=\"M7.5 11.2v2.6M6.2 12.5h2.6\"/><circle cx=\"16.2\" cy=\"11.4\" r=\"0.8\" fill=\"#B48CFF\"/><circle cx=\"18.0\" cy=\"13.0\" r=\"0.8\" fill=\"#B48CFF\"/>"),

            new SvgIconDef("code", "开发代码", "#4CE0A8", Windows.UI.Color.FromArgb(255, 76, 224, 168),
                "<rect x=\"3\" y=\"4\" width=\"18\" height=\"16\" rx=\"3\" fill=\"#4CE0A8\" fill-opacity=\"0.16\"/><path d=\"M9.2 9.2 6.4 12l2.8 2.8M14.8 9.2 17.6 12l-2.8 2.8M13.1 8.5l-2.2 7\"/>"),

            new SvgIconDef("sparkles", "AI 智能", "#6FE8FF", Windows.UI.Color.FromArgb(255, 111, 232, 255),
                "<path d=\"M12 3l1.9 5.1L19 10l-5.1 1.9L12 17l-1.9-5.1L5 10l5.1-1.9L12 3z\" fill=\"#6FE8FF\" fill-opacity=\"0.22\"/><path d=\"M18.5 15.5l.8 2.2 2.2.8-2.2.8-.8 2.2-.8-2.2-2.2-.8 2.2-.8.8-2.2z\" fill=\"#6FE8FF\" fill-opacity=\"0.25\"/>"),

            new SvgIconDef("briefcase", "生产力", "#5CC8FF", Windows.UI.Color.FromArgb(255, 92, 200, 255),
                "<rect x=\"3\" y=\"7\" width=\"18\" height=\"13\" rx=\"2.5\" fill=\"#5CC8FF\" fill-opacity=\"0.18\"/><path d=\"M8.5 7V5.4A1.4 1.4 0 0 1 9.9 4h4.2a1.4 1.4 0 0 1 1.4 1.4V7M3 12.2h18\"/>"),

            new SvgIconDef("palette", "创意设计", "#FF85B3", Windows.UI.Color.FromArgb(255, 255, 133, 179),
                "<path d=\"M12 3.5a8.5 8.5 0 1 0 0 17h1.4a2.1 2.1 0 0 0 1.5-3.6 2 2 0 0 1 1.4-3.4h2.1A2.1 2.1 0 0 0 20.5 11.4 8.5 8.5 0 0 0 12 3.5z\" fill=\"#FF85B3\" fill-opacity=\"0.20\"/><circle cx=\"8.5\" cy=\"10\" r=\"1\" fill=\"#FF85B3\"/><circle cx=\"12\" cy=\"7.8\" r=\"1\" fill=\"#FF85B3\"/><circle cx=\"15.8\" cy=\"9.8\" r=\"1\" fill=\"#FF85B3\"/>"),

            new SvgIconDef("wrench", "实用工具", "#FFB65C", Windows.UI.Color.FromArgb(255, 255, 182, 92),
                "<path d=\"M14.7 6.3a4.5 4.5 0 0 0-5.8 5.8l-5.1 5.1a1.8 1.8 0 0 0 2.6 2.6l5.1-5.1a4.5 4.5 0 0 0 5.8-5.8l-2.4 2.4-2.6-.6-.6-2.6 2.4-2.4z\" fill=\"#FFB65C\" fill-opacity=\"0.22\"/>"),

            new SvgIconDef("terminal", "终端命令", "#7AD8C4", Windows.UI.Color.FromArgb(255, 122, 216, 196),
                "<rect x=\"3\" y=\"4.5\" width=\"18\" height=\"15\" rx=\"2.6\" fill=\"#7AD8C4\" fill-opacity=\"0.16\"/><path d=\"M7.2 9.5 10.2 12l-3 2.5M12.5 14.5h4.3\"/>"),

            new SvgIconDef("globe", "网络浏览", "#5FA8FF", Windows.UI.Color.FromArgb(255, 95, 168, 255),
                "<circle cx=\"12\" cy=\"12\" r=\"8.5\" fill=\"#5FA8FF\" fill-opacity=\"0.18\"/><ellipse cx=\"12\" cy=\"12\" rx=\"3.8\" ry=\"8.5\"/><path d=\"M3.8 12h16.4M5.4 8h13.2M5.4 16h13.2\"/>"),

            new SvgIconDef("cloud", "云端同步", "#7FD4FF", Windows.UI.Color.FromArgb(255, 127, 212, 255),
                "<path d=\"M7.2 18.5h10.1a4 4 0 0 0 .8-7.9A5.5 5.5 0 0 0 7.4 9a4.4 4.4 0 0 0-.2 9.5z\" fill=\"#7FD4FF\" fill-opacity=\"0.22\"/>"),

            new SvgIconDef("star", "星标常用", "#FFD25E", Windows.UI.Color.FromArgb(255, 255, 210, 94),
                "<path d=\"M12 3.6l2.6 5.3 5.8.8-4.2 4.1 1 5.8L12 16.8l-5.2 2.8 1-5.8-4.2-4.1 5.8-.8L12 3.6z\" fill=\"#FFD25E\" fill-opacity=\"0.24\"/>"),

            // ── 系统与通用文件类型（12 个）──
            new SvgIconDef("document", "文档资料", "#78B8FF", Windows.UI.Color.FromArgb(255, 120, 184, 255),
                "<path d=\"M6.5 3.5h7.3L18.5 8.2v12.3a1.5 1.5 0 0 1-1.5 1.5h-10.5A1.5 1.5 0 0 1 5 20.5V5a1.5 1.5 0 0 1 1.5-1.5z\" fill=\"#78B8FF\" fill-opacity=\"0.18\"/><path d=\"M13.5 3.8v4.5h4.5M8.5 12.5h7M8.5 16h5\"/>"),

            new SvgIconDef("file-text", "文本笔记", "#A6C2E8", Windows.UI.Color.FromArgb(255, 166, 194, 232),
                "<rect x=\"4.5\" y=\"3.5\" width=\"15\" height=\"17\" rx=\"2.2\" fill=\"#A6C2E8\" fill-opacity=\"0.16\"/><path d=\"M8.2 8.5h7.6M8.2 12h7.6M8.2 15.5h4.8\"/>"),

            new SvgIconDef("file-code", "代码脚本", "#5BE3A8", Windows.UI.Color.FromArgb(255, 91, 227, 168),
                "<path d=\"M6.5 3.5h7.3L18.5 8.2v12.3a1.5 1.5 0 0 1-1.5 1.5h-10.5A1.5 1.5 0 0 1 5 20.5V5a1.5 1.5 0 0 1 1.5-1.5z\" fill=\"#5BE3A8\" fill-opacity=\"0.18\"/><path d=\"M10 12.2 8 14.2l2 2M14 12.2l2 2-2 2\"/>"),

            new SvgIconDef("music", "音乐音频", "#FF78A5", Windows.UI.Color.FromArgb(255, 255, 120, 165),
                "<path d=\"M9.5 17.5V6.5l9-2v11\"/><circle cx=\"7\" cy=\"17.5\" r=\"2.5\" fill=\"#FF78A5\" fill-opacity=\"0.28\"/><circle cx=\"16\" cy=\"15.5\" r=\"2.5\" fill=\"#FF78A5\" fill-opacity=\"0.28\"/>"),

            new SvgIconDef("video", "视频影音", "#FF926B", Windows.UI.Color.FromArgb(255, 255, 146, 107),
                "<rect x=\"3\" y=\"5\" width=\"18\" height=\"14\" rx=\"2.8\" fill=\"#FF926B\" fill-opacity=\"0.18\"/><path d=\"M10 9.2l5.2 2.8-5.2 2.8V9.2z\" fill=\"#FF926B\" fill-opacity=\"0.42\"/>"),

            new SvgIconDef("image", "图片相册", "#C08CFF", Windows.UI.Color.FromArgb(255, 192, 140, 255),
                "<rect x=\"3.5\" y=\"4.5\" width=\"17\" height=\"15\" rx=\"2.6\" fill=\"#C08CFF\" fill-opacity=\"0.18\"/><circle cx=\"9\" cy=\"9.5\" r=\"1.5\" fill=\"#C08CFF\"/><path d=\"M4.5 17.2l4.8-4.5 3.3 3.1 2.8-2.6 4.1 4\"/>"),

            new SvgIconDef("archive", "压缩归档", "#F5BC67", Windows.UI.Color.FromArgb(255, 245, 188, 103),
                "<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" rx=\"2.6\" fill=\"#F5BC67\" fill-opacity=\"0.18\"/><path d=\"M12 4.5v2M12 8.5v2M12 12.5v2M9.5 16.5h5\"/>"),

            new SvgIconDef("link", "网页链接", "#5CDCE8", Windows.UI.Color.FromArgb(255, 92, 220, 232),
                "<path d=\"M10 14a4.2 4.2 0 0 0 6 0l2.6-2.6a4.2 4.2 0 0 0-6-6L11 7M14 10a4.2 4.2 0 0 0-6 0l-2.6 2.6a4.2 4.2 0 0 0 6 6L13 17\"/>"),

            new SvgIconDef("download", "下载目录", "#5AE0B4", Windows.UI.Color.FromArgb(255, 90, 224, 180),
                "<rect x=\"3.5\" y=\"15.5\" width=\"17\" height=\"4.5\" rx=\"1.8\" fill=\"#5AE0B4\" fill-opacity=\"0.20\"/><path d=\"M12 4v9.2M8.2 9.8 12 13.6l3.8-3.8\"/>"),

            new SvgIconDef("book", "阅读书籍", "#94A8FF", Windows.UI.Color.FromArgb(255, 148, 168, 255),
                "<path d=\"M4 5.5A2.5 2.5 0 0 1 6.5 3H12v17.5H6.5A2.5 2.5 0 0 1 4 18V5.5z\" fill=\"#94A8FF\" fill-opacity=\"0.20\"/><path d=\"M20 5.5A2.5 2.5 0 0 0 17.5 3H12v17.5h5.5A2.5 2.5 0 0 0 20 18V5.5z\" fill=\"#94A8FF\" fill-opacity=\"0.12\"/>"),

            new SvgIconDef("settings", "系统设置", "#8EB8E5", Windows.UI.Color.FromArgb(255, 142, 184, 229),
                "<circle cx=\"12\" cy=\"12\" r=\"3.2\" fill=\"#8EB8E5\" fill-opacity=\"0.26\"/><path d=\"M12 3.5v2.2M12 18.3v2.2M3.5 12h2.2M18.3 12h2.2M6 6l1.6 1.6M16.4 16.4L18 18M18 6l-1.6 1.6M7.6 16.4L6 18\"/>"),

            new SvgIconDef("shield", "安全隐私", "#5EE0C8", Windows.UI.Color.FromArgb(255, 94, 224, 200),
                "<path d=\"M12 3.5l7 2.8v5.5c0 4.6-3 7.7-7 9-4-1.3-7-4.4-7-9V6.3l7-2.8z\" fill=\"#5EE0C8\" fill-opacity=\"0.20\"/><path d=\"M9 12.2l2.1 2.1 4-4.2\"/>")
        };

        private static readonly HashSet<string> DocExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".doc", ".docx", ".pdf", ".ppt", ".pptx", ".xls", ".xlsx", ".rtf", ".odt", ".ods", ".odp" };
        private static readonly HashSet<string> TextExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".txt", ".md", ".markdown", ".log", ".csv", ".ini", ".cfg", ".conf", ".env" };
        private static readonly HashSet<string> CodeExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".cs", ".py", ".js", ".ts", ".jsx", ".tsx", ".json", ".xml", ".yaml", ".yml", ".html", ".htm", ".css", ".scss", ".cpp", ".c", ".h", ".hpp", ".go", ".rs", ".java", ".kt", ".ps1", ".bat", ".cmd", ".sh", ".sql", ".vue", ".svelte" };
        private static readonly HashSet<string> AudioExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".mp3", ".flac", ".wav", ".aac", ".ogg", ".m4a", ".wma", ".opus" };
        private static readonly HashSet<string> VideoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".flv", ".m4v", ".ts" };
        private static readonly HashSet<string> ArchiveExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".iso", ".cab" };
        private static readonly HashSet<string> BookExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".epub", ".mobi", ".azw3", ".fb2", ".djvu" };
        private static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".svg", ".ico", ".heic", ".avif", ".psd" };

        static SvgIconPack()
        {
            foreach (var d in All) ById[d.Id] = d;
        }

        public static bool HasCustomSvg(TileEntry entry, Config cfg)
        {
            if (entry == null || cfg?.customSvgIcons == null) return false;
            return cfg.customSvgIcons.TryGetValue(entry.PosKey, out string id) && !string.IsNullOrEmpty(id) && ById.ContainsKey(id);
        }

        public static string GetCustomSvgId(TileEntry entry, Config cfg)
        {
            if (entry == null || cfg?.customSvgIcons == null) return null;
            return cfg.customSvgIcons.TryGetValue(entry.PosKey, out string id) && ById.ContainsKey(id) ? id : null;
        }

        /// <summary>
        /// 解析某张卡片/分组应显示的现代 SVG 图标：
        ///   1) 若用户右键手动为该卡片/分组挑选了 SVG，一律优先采用；
        ///   2) 否则仅当设置中开启「现代 SVG 系统图标集」时，自动替换文件夹、文档、代码、影音、压缩包、网页链接等系统通用图标。
        /// </summary>
        public static bool TryResolveForEntry(TileEntry entry, Config cfg, out SvgImageSource source, out Windows.UI.Color tint)
        {
            source = null;
            tint = default;
            if (entry == null || cfg == null) return false;

            string id = GetCustomSvgId(entry, cfg);
            if (string.IsNullOrEmpty(id) && cfg.useModernSvgSystemIcons)
                id = InferSystemIconId(entry);

            if (string.IsNullOrEmpty(id) || !ById.TryGetValue(id, out SvgIconDef def))
                return false;

            source = GetOrCreateSource(def);
            tint = def.Tint;
            return source != null;
        }

        private static string InferSystemIconId(TileEntry entry)
        {
            if (entry.IsGroup || string.Equals(entry.Kind, "folder", StringComparison.OrdinalIgnoreCase))
            {
                string name = entry.Name ?? "";
                if (ContainsAny(name, "游戏", "game", "steam", "娱乐", "play")) return "gamepad";
                if (ContainsAny(name, "开发", "代码", "编程", "code", "dev", "ide")) return "code";
                if (ContainsAny(name, "ai", "智能", "模型", "助手", "gpt", "llm")) return "sparkles";
                if (ContainsAny(name, "生产力", "办公", "工作", "office", "work")) return "briefcase";
                if (ContainsAny(name, "设计", "绘画", "创作", "design", "art", "ps")) return "palette";
                if (ContainsAny(name, "工具", "实用", "tool", "util")) return "wrench";
                if (ContainsAny(name, "终端", "命令", "shell", "term")) return "terminal";
                if (ContainsAny(name, "音乐", "音频", "music", "audio")) return "music";
                if (ContainsAny(name, "视频", "影视", "video", "movie")) return "video";
                if (ContainsAny(name, "图片", "照片", "相册", "壁纸", "photo", "image")) return "image";
                if (ContainsAny(name, "下载", "download")) return "download";
                if (ContainsAny(name, "文档", "资料", "学习", "笔记", "doc", "note")) return "document";
                if (ContainsAny(name, "网络", "浏览", "web", "net")) return "globe";
                if (ContainsAny(name, "云", "网盘", "cloud", "sync")) return "cloud";
                return "folder";
            }

            string ext = "";
            try { ext = Path.GetExtension(entry.Path) ?? ""; } catch { }
            if (string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase)) return "link";
            if (DocExts.Contains(ext)) return "document";
            if (TextExts.Contains(ext)) return "file-text";
            if (CodeExts.Contains(ext)) return "file-code";
            if (AudioExts.Contains(ext)) return "music";
            if (VideoExts.Contains(ext)) return "video";
            if (ArchiveExts.Contains(ext)) return "archive";
            if (BookExts.Contains(ext)) return "book";
            if (ImageExts.Contains(ext)) return "image";
            return null;
        }

        private static bool ContainsAny(string text, params string[] keys)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < keys.Length; i++)
                if (text.IndexOf(keys[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        public static SvgImageSource GetOrCreateSource(string id) =>
            !string.IsNullOrEmpty(id) && ById.TryGetValue(id, out var def) ? GetOrCreateSource(def) : null;

        public static SvgImageSource GetOrCreateSource(SvgIconDef def)
        {
            if (def == null) return null;
            if (SourceCache.TryGetValue(def.Id, out var cached)) return cached;

            var svg = new SvgImageSource
            {
                RasterizePixelWidth = 128,
                RasterizePixelHeight = 128
            };
            SourceCache[def.Id] = svg;
            _ = LoadSvgIntoSourceAsync(svg, def.BuildSvg());
            return svg;
        }

        private static async Task LoadSvgIntoSourceAsync(SvgImageSource target, string markup)
        {
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(markup);
                using var ras = new InMemoryRandomAccessStream();
                using (var outStream = ras.GetOutputStreamAt(0))
                using (var writer = new DataWriter(outStream))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                    writer.DetachStream();
                }
                ras.Seek(0);
                await target.SetSourceAsync(ras);
            }
            catch { }
        }
    }

    /// <summary>100% 原生 WinUI 3 DesktopAcrylic 现代 SVG 图标挑选弹窗（右键单卡或分组呼出）。</summary>
    internal sealed class SvgIconPickerWindow : Window
    {
        private static SvgIconPickerWindow activePicker;
        private readonly TaskCompletionSource<string> tcs = new TaskCompletionSource<string>();
        private readonly AcrylicBackdropHandle backdrop;
        private readonly List<(Button Btn, string Id)> iconBtns = new List<(Button, string)>();
        private readonly Windows.UI.Color accentColor;
        private readonly IntPtr hwnd;
        private int focusIdx = -1;
        private bool resolved;

        public static bool IsOpen => activePicker != null;
        public static IntPtr ActiveHwnd => activePicker?.hwnd ?? IntPtr.Zero;

        public static void MoveGamepadSelection(int dx, int dy)
        {
            var p = activePicker;
            if (p == null || p.resolved || p.iconBtns.Count == 0) return;
            const int cols = 6;
            int n = p.iconBtns.Count;
            int next;
            if (p.focusIdx < 0) next = 0;
            else
            {
                int c = p.focusIdx % cols;
                int r = p.focusIdx / cols;
                int rows = (int)Math.Ceiling(n / (double)cols);
                c = (c + dx + cols) % cols;
                r = (r + dy + rows) % rows;
                next = Math.Min(n - 1, r * cols + c);
            }
            p.SetFocusIdx(next);
        }

        public static void ConfirmGamepadSelection()
        {
            var p = activePicker;
            if (p == null || p.resolved || p.iconBtns.Count == 0) return;
            if (p.focusIdx < 0 || p.focusIdx >= p.iconBtns.Count) { p.SetFocusIdx(0); return; }
            p.Finish(p.iconBtns[p.focusIdx].Id);
        }

        public static void ClearGamepadSelection()
        {
            var p = activePicker;
            if (p != null && !p.resolved) p.Finish("");
        }

        private void SetFocusIdx(int next)
        {
            if (focusIdx >= 0 && focusIdx < iconBtns.Count)
            {
                var prev = iconBtns[focusIdx].Btn;
                prev.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(26, 255, 255, 255));
                prev.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(36, 255, 255, 255));
                prev.BorderThickness = new Thickness(1);
            }
            focusIdx = (next >= 0 && next < iconBtns.Count) ? next : -1;
            if (focusIdx >= 0)
            {
                var cur = iconBtns[focusIdx].Btn;
                cur.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(46, 255, 255, 255));
                cur.BorderBrush = new SolidColorBrush(Colors.White);
                cur.BorderThickness = new Thickness(2.2);
            }
        }

        public static void CloseActive()
        {
            var cur = activePicker;
            activePicker = null;
            if (cur != null) cur.Finish(null);
        }

        private SvgIconPickerWindow(string targetName, string currentId, Windows.UI.Color accent)
        {
            accentColor = accent;
            backdrop = AcrylicBackdropHandle.Attach(
                this,
                kind: DesktopAcrylicKind.Thin,
                tintOpacity: 0.34f,
                luminosityOpacity: 0.80f,
                tintR: 26, tintG: 28, tintB: 35);

            var root = new Grid
            {
                Padding = new Thickness(20, 16, 20, 16),
                RowSpacing = 12,
                RequestedTheme = ElementTheme.Dark
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new StackPanel { Spacing = 3 };
            header.Children.Add(new TextBlock
            {
                Text = "选择现代 SVG 图标",
                FontSize = 17,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            header.Children.Add(new TextBlock
            {
                Text = $"应用于「{targetName}」· 点击图标即刻生效",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(195, 214, 222, 236))
            });
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            // 6 列 × 4 行紧凑网格展示全部 24 个现代双色 SVG 图标
            var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            const int cols = 6;
            for (int c = 0; c < cols; c++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int rows = (int)Math.Ceiling(SvgIconPack.All.Length / (double)cols);
            for (int r = 0; r < rows; r++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (int i = 0; i < SvgIconPack.All.Length; i++)
            {
                SvgIconDef def = SvgIconPack.All[i];
                bool selected = string.Equals(def.Id, currentId, StringComparison.OrdinalIgnoreCase);

                var stack = new StackPanel
                {
                    Spacing = 5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                stack.Children.Add(new Image
                {
                    Source = SvgIconPack.GetOrCreateSource(def),
                    Width = 32,
                    Height = 32,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                stack.Children.Add(new TextBlock
                {
                    Text = def.Label,
                    FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(228, 236, 240, 248))
                });

                var btn = new Button
                {
                    Content = stack,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Height = 72,
                    Padding = new Thickness(4, 6, 4, 6),
                    CornerRadius = new CornerRadius(10),
                    Background = new SolidColorBrush(selected
                        ? Windows.UI.Color.FromArgb(62, accent.R, accent.G, accent.B)
                        : Windows.UI.Color.FromArgb(26, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(selected
                        ? Windows.UI.Color.FromArgb(235, accent.R, accent.G, accent.B)
                        : Windows.UI.Color.FromArgb(36, 255, 255, 255)),
                    BorderThickness = new Thickness(selected ? 1.6 : 1)
                };
                string pickedId = def.Id;
                btn.Click += (s, e) => Finish(pickedId);
                iconBtns.Add((btn, pickedId));
                if (selected) focusIdx = i;
                Grid.SetRow(btn, i / cols);
                Grid.SetColumn(btn, i % cols);
                grid.Children.Add(btn);
            }

            var scroller = new ScrollViewer
            {
                Content = grid,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Grid.SetRow(scroller, 1);
            root.Children.Add(scroller);

            var footer = new Grid();
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (!string.IsNullOrEmpty(currentId))
            {
                var clearBtn = new Button { Content = "恢复默认图标" };
                clearBtn.Click += (s, e) => Finish("");
                Grid.SetColumn(clearBtn, 0);
                footer.Children.Add(clearBtn);
            }

            var cancelBtn = new Button { Content = "取消", MinWidth = 84 };
            cancelBtn.Click += (s, e) => Finish(null);
            Grid.SetColumn(cancelBtn, 1);
            footer.Children.Add(cancelBtn);

            Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            root.KeyDown += (s, e) =>
            {
                if (e.Key == VirtualKey.Escape) { e.Handled = true; Finish(null); }
            };

            Content = root;

            hwnd = WindowNative.GetWindowHandle(this);
            double sc = Native.GetWindowScale(hwnd);
            int pxW = (int)Math.Round(550 * sc);
            int pxH = (int)Math.Round(438 * sc);
            var wa = Native.PrimaryWorkingArea();
            var appWin = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            if (appWin.Presenter is OverlappedPresenter p)
            {
                p.SetBorderAndTitleBar(false, false);
                p.IsResizable = false;
                p.IsMinimizable = false;
                p.IsMaximizable = false;
                p.IsAlwaysOnTop = true;
            }
            try { appWin.IsShownInSwitchers = false; } catch { }
            appWin.MoveAndResize(new RectInt32(wa.Left + (wa.Width - pxW) / 2, wa.Top + (wa.Height - pxH) / 2, pxW, pxH));
            Native.SetImmersiveDarkMode(hwnd, true);
            Native.SetCornerPreference(hwnd, Native.DWMWCP_ROUND);

            Closed += (s, e) =>
            {
                if (ReferenceEquals(activePicker, this)) activePicker = null;
                try { backdrop?.Dispose(); } catch { }
                if (!resolved) { resolved = true; tcs.TrySetResult(null); }
            };
        }

        private void Finish(string result)
        {
            if (resolved) return;
            resolved = true;
            if (ReferenceEquals(activePicker, this)) activePicker = null;
            tcs.TrySetResult(result);
            try { Close(); } catch { }
        }

        /// <summary>返回选中的图标 Id；返回空串 "" 表示恢复默认；返回 null 表示取消。</summary>
        public static Task<string> PickAsync(string targetName, string currentId, Windows.UI.Color accent)
        {
            CloseActive();
            var win = new SvgIconPickerWindow(targetName ?? "", currentId, accent);
            activePicker = win;
            win.Activate();
            Native.ActivatePopupWindow(win.hwnd);
            win.DispatcherQueue.TryEnqueue(() => { if (ReferenceEquals(activePicker, win)) Native.ActivatePopupWindow(win.hwnd); });
            return win.tcs.Task;
        }
    }
}
