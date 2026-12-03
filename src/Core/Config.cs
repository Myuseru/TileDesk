using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows.Forms;

namespace TileDesk
{
    /// <summary>
    /// 增量设置变更标记：避免修改任一设置都触发全屏壁纸重模糊与全量重烤卡片。
    /// </summary>
    [Flags]
    public enum SettingChangeFlags
    {
        None = 0,
        Layout = 1 << 0,       // 卡片尺寸、间距、边距、自动排列、排序
        Material = 1 << 1,     // 圆角、玻璃透明度/明度/饱和度/噪点、封面透明度、标签显隐
        Blur = 1 << 2,         // 模糊半径（唯一需要重建模糊壁纸的项）
        Shadow = 1 << 3,       // 阴影浓度、大小、颜色
        Accent = 1 << 4,       // 强调色
        Motion = 1 << 5,       // 动效参数（物理弹性、3D光泽、入场动画）
        Widgets = 1 << 6,      // 时钟、天气城市、天气动画、玻璃底板、播放器、右下按钮
        Spectrum = 1 << 7,     // 频谱参数与开关
        System = 1 << 8,       // 桌面监听、自启、详细日志、Steam 封面
        All = ~0
    }

    /// <summary>虚拟磁贴分组持久化定义（纯配置驱动，绝不移动用户真实桌面文件）。</summary>
    [DataContract]
    public sealed class TileGroupConfig
    {
        [DataMember] public string id = "";
        [DataMember] public string name = "新建分组";
        [DataMember] public List<string> items = new List<string>();
    }

    /// <summary>
    /// 用户配置。完全兼容 v3/v4 JSON 键名，并通过 [OnDeserializing] 修复缺失字段被归零的隐患。
    /// </summary>
    [DataContract]
    public class Config
    {
        public const int CurrentVersion = 5;

        [DataMember] public int configVersion = CurrentVersion;

        // ---------- 卡片布局 ----------
        [DataMember] public int cardWidth = 115;
        [DataMember] public int cardHeight = 172;
        [DataMember] public int gap = 14;
        [DataMember] public int padding = 28;
        [DataMember] public int cornerRadius = 12;

        // ---------- 交互与空闲 ----------
        [DataMember] public bool edgeSwipeNotify = true;
        [DataMember] public double idleHideSeconds = 60;

        // ---------- 正在播放控件 ----------
        [DataMember] public bool showNowPlaying = true;
        [DataMember] public int npWidth = 690;
        [DataMember] public int npHeight = 84;
        [DataMember] public int npMargin = 14;
        [DataMember] public double npPanelOpacity = 0;
        [DataMember] public bool showLevelMeter = false;

        // ---------- 音频频谱 ----------
        [DataMember] public bool showSpectrum = true;
        [DataMember] public int spectrumBars = 72;
        [DataMember] public int spectrumHeight = 65;
        [DataMember] public double spectrumWidth = 0.54;
        [DataMember] public double spectrumOpacity = 0.85;
        [DataMember] public double spectrumBarWidth = 0.85;
        [DataMember] public double spectrumFall = 0.12;
        [DataMember] public bool spectrumFollowAccent = true;   // v4 新增：频谱融合专辑主色/强调色
        [DataMember] public bool spectrumPeakCaps = true;       // v4 新增：峰值悬浮微光帽

        // ---------- 时钟与天气 ----------
        [DataMember] public bool showDeskInfo = true;
        [DataMember] public string weatherCity = "";
        [DataMember] public bool weatherAnim = true;
        [DataMember] public bool deskInfoGlass = false;

        // ---------- 内容 / 排序 ----------
        [DataMember] public string sortMode = "Name";
        [DataMember] public bool sortDescending = false;
        [DataMember] public bool watchDesktop = true;
        [DataMember] public bool autoArrange = false;
        [DataMember] public bool showLabels = false;
        [DataMember] public bool labelsOnHover = true;
        [DataMember] public string fontFamily = "Microsoft YaHei UI";
        [DataMember] public double uiScale = 0;

        // ---------- 亚克力材质 ----------
        [DataMember] public double cardOpacity = 1.0;
        [DataMember] public double coverOpacity = 1.0;
        [DataMember] public double acrylicTintOpacity = 0.80;
        [DataMember] public double acrylicBrightness = 0.125;
        [DataMember] public double acrylicSaturation = 1.50;
        [DataMember] public int acrylicBlur = 30;
        [DataMember] public double acrylicNoise = 40;
        [DataMember] public double acrylicNoiseScale = 1.0;
        [DataMember] public double acrylicTint = 0.04;
        [DataMember] public bool darkCards = true;

        // ---------- 投影 / 按钮 / 主题 ----------
        [DataMember] public double shadowOpacity = 0.6;
        [DataMember] public string shadowColor = "#000000";
        [DataMember] public int shadowSize = 24;
        [DataMember] public bool showControlButton = true;
        [DataMember] public int bottomLift = 16;
        [DataMember] public string accentColor = "#4C9AFF";

        // ---------- 现代动效（v4 新增）----------
        [DataMember] public bool fluentMotion = true;           // 全局物理弹簧动效开关
        [DataMember] public bool hoverSpecular = true;          // 鼠标追踪镜面光泽 + Reveal 边框
        [DataMember] public bool entranceStagger = true;        // 启动/刷新错峰弹簧入场
        [DataMember] public bool highRefreshRate = true;        // 高刷屏支持（最高 120fps）

        // ---------- 顺序与位置 ----------
        [DataMember] public List<string> order = new List<string>();
        [DataMember] public List<string> positions = new List<string>();

        // ---------- 系统集成 ----------
        [DataMember] public bool downloadSteamArt = true;
        [DataMember] public string windowMode = "Bottom";
        [DataMember] public bool autoStartWithWindows = true;
        [DataMember] public bool verboseLog = false;

        [DataMember] public List<string> hidden = new List<string>();
        [DataMember] public List<string> extraFolders = new List<string>();
        [DataMember] public List<string> exclude = new List<string>();
        [DataMember] public List<TileGroupConfig> groups = new List<TileGroupConfig>();

        /// <summary>
        /// 反序列化前先填入全部默认值：解决 DataContractJsonSerializer 跳过字段初始化器、
        /// 导致旧配置文件中缺失的新字段变成 0/false 的严重 Bug。
        /// </summary>
        [OnDeserializing]
        private void OnDeserializing(StreamingContext ctx)
        {
            ApplyDefaults();
        }

        public void ApplyDefaults()
        {
            configVersion = 0;
            cardWidth = 115;
            cardHeight = 172;
            gap = 14;
            padding = 28;
            cornerRadius = 12;
            edgeSwipeNotify = true;
            idleHideSeconds = 60;
            showNowPlaying = true;
            npWidth = 690;
            npHeight = 84;
            npMargin = 14;
            npPanelOpacity = 0;
            showLevelMeter = false;
            showSpectrum = true;
            spectrumBars = 72;
            spectrumHeight = 65;
            spectrumWidth = 0.54;
            spectrumOpacity = 0.85;
            spectrumBarWidth = 0.85;
            spectrumFall = 0.12;
            spectrumFollowAccent = true;
            spectrumPeakCaps = true;
            showDeskInfo = true;
            weatherCity = "";
            weatherAnim = true;
            deskInfoGlass = false;
            sortMode = "Name";
            sortDescending = false;
            watchDesktop = true;
            autoArrange = false;
            showLabels = false;
            labelsOnHover = true;
            fontFamily = "Microsoft YaHei UI";
            uiScale = 0;
            cardOpacity = 1.0;
            coverOpacity = 1.0;
            acrylicTintOpacity = 0.80;
            acrylicBrightness = 0.125;
            acrylicSaturation = 1.50;
            acrylicBlur = 30;
            acrylicNoise = 40;
            acrylicNoiseScale = 1.0;
            acrylicTint = 0.04;
            darkCards = true;
            shadowOpacity = 0.6;
            shadowColor = "#000000";
            shadowSize = 24;
            showControlButton = true;
            bottomLift = 16;
            accentColor = "#4C9AFF";
            fluentMotion = true;
            hoverSpecular = true;
            entranceStagger = true;
            highRefreshRate = true;
            order = new List<string>();
            positions = new List<string>();
            downloadSteamArt = true;
            windowMode = "Bottom";
            autoStartWithWindows = true;
            verboseLog = false;
            hidden = new List<string>();
            extraFolders = new List<string>();
            exclude = new List<string>();
            groups = new List<TileGroupConfig>();
        }

        public void ResetVisualDefaultsKeepLayout()
        {
            var keepOrder = order ?? new List<string>();
            var keepPos = positions ?? new List<string>();
            var keepHidden = hidden ?? new List<string>();
            var keepExtra = extraFolders ?? new List<string>();
            var keepExclude = exclude ?? new List<string>();
            var keepGroups = groups ?? new List<TileGroupConfig>();
            ApplyDefaults();
            configVersion = CurrentVersion;
            order = keepOrder;
            positions = keepPos;
            hidden = keepHidden;
            extraFolders = keepExtra;
            exclude = keepExclude;
            groups = keepGroups;
        }

        // ---------- 数据目录 ----------
        private static string dataDir;
        private static string dataOverride;
        public static string DataProbeNote = "";

        public static void SetDataOverride(string dir)
        {
            if (!string.IsNullOrEmpty(dir)) { dataOverride = dir; dataDir = null; }
        }

        public static string DataDir
        {
            get
            {
                if (dataDir != null) return dataDir;
                foreach (string cand in DataCandidates())
                {
                    if (string.IsNullOrEmpty(cand)) continue;
                    try
                    {
                        Directory.CreateDirectory(cand);
                        string probe = Path.Combine(cand, ".write-probe");
                        File.WriteAllText(probe, "ok");
                        File.Delete(probe);
                        dataDir = cand;
                        return dataDir;
                    }
                    catch (Exception ex)
                    {
                        if (DataProbeNote.Length < 400)
                            DataProbeNote += $"[{cand} 不可写: {ex.GetType().Name}] ";
                    }
                }
                dataDir = Path.GetTempPath();
                return dataDir;
            }
        }

        private static List<string> DataCandidates()
        {
            var list = new List<string>();
            if (!string.IsNullOrEmpty(dataOverride)) list.Add(dataOverride);
            string env = Environment.GetEnvironmentVariable("TILEDESK_HOME");
            if (!string.IsNullOrEmpty(env)) list.Add(env);

            string local = null, exeData = null;
            try
            {
                string p = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(p)) local = Path.Combine(p, "TileDesk");
            }
            catch { }
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!string.IsNullOrEmpty(exeDir)) exeData = Path.Combine(exeDir, "TileDesk-data");
            }
            catch { }

            bool localInit = local != null && File.Exists(Path.Combine(local, "config.json"));
            bool exeInit = exeData != null && File.Exists(Path.Combine(exeData, "config.json"));

            if (localInit && !exeInit) { list.Add(local); if (exeData != null) list.Add(exeData); }
            else if (exeInit && !localInit) { list.Add(exeData); if (local != null) list.Add(local); }
            else { if (local != null) list.Add(local); if (exeData != null) list.Add(exeData); }

            list.Add(Path.Combine(Path.GetTempPath(), "TileDesk"));
            return list;
        }

        public static string ConfigPath => Path.Combine(DataDir, "config.json");
        public static string LogPath => Path.Combine(DataDir, "tiledesk.log");

        public static string ArtCacheDir
        {
            get { string d = Path.Combine(DataDir, "art"); Directory.CreateDirectory(d); return d; }
        }

        public static string CustomCoverDir
        {
            get { string d = Path.Combine(DataDir, "covers"); Directory.CreateDirectory(d); return d; }
        }

        // ---------- 读写与迁移 ----------
        public static Config Load()
        {
            var cfg = new Config();
            bool needSave = false;
            try
            {
                if (File.Exists(ConfigPath))
                {
                    byte[] raw = File.ReadAllBytes(ConfigPath);
                    byte[] utf8Bytes;
                    if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                    {
                        // 正确转码 UTF-16 LE，修复旧版跳过 BOM 直接当 UTF-8 解析失败的 Bug
                        string text = Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
                        utf8Bytes = Utf8NoBom.GetBytes(text);
                    }
                    else if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
                    {
                        string text = Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
                        utf8Bytes = Utf8NoBom.GetBytes(text);
                    }
                    else if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                    {
                        utf8Bytes = new byte[raw.Length - 3];
                        Buffer.BlockCopy(raw, 3, utf8Bytes, 0, utf8Bytes.Length);
                    }
                    else
                    {
                        utf8Bytes = raw;
                    }

                    using (var ms = new MemoryStream(utf8Bytes))
                    {
                        var ser = new DataContractJsonSerializer(typeof(Config));
                        if (ser.ReadObject(ms) is Config loaded) cfg = loaded;
                    }
                }
                else
                {
                    cfg.configVersion = CurrentVersion;
                    needSave = true;
                }
            }
            catch (Exception ex)
            {
                Log("读取配置失败，使用默认值: " + ex.Message);
                try { File.Copy(ConfigPath, ConfigPath + ".bad", true); } catch { }
                cfg = new Config { configVersion = CurrentVersion };
                needSave = true;
            }

            cfg.Normalize();

            // 兼容 v3(v4) 配置升级到 v5：保留用户已调参数，仅补齐新动效项并升级版本号
            if (cfg.configVersion < 4)
            {
                cfg.acrylicTintOpacity = MaterialEngine.DefaultTintOpacity;
                cfg.acrylicSaturation = MaterialEngine.DefaultSaturation;
                cfg.acrylicBrightness = cfg.darkCards ? MaterialEngine.BrightnessDark : MaterialEngine.BrightnessLight;
                cfg.acrylicBlur = MaterialEngine.DefaultBlur;
                cfg.cardOpacity = 1.0;
                if (cfg.coverOpacity <= 0.0 || cfg.coverOpacity > 1.0) cfg.coverOpacity = 1.0;
                cfg.configVersion = CurrentVersion;
                needSave = true;
            }
            else if (cfg.configVersion < CurrentVersion)
            {
                cfg.configVersion = CurrentVersion;
                needSave = true;
            }

            Verbose = cfg.verboseLog;
            string envV = Environment.GetEnvironmentVariable("TILEDESK_VERBOSE");
            if (envV == "1" || string.Equals(envV, "true", StringComparison.OrdinalIgnoreCase))
            {
                cfg.verboseLog = true;
                Verbose = true;
            }

            if (needSave) cfg.Save();
            return cfg;
        }

        public void Normalize()
        {
            if (hidden == null) hidden = new List<string>();
            if (extraFolders == null) extraFolders = new List<string>();
            if (exclude == null) exclude = new List<string>();
            if (order == null) order = new List<string>();
            if (positions == null) positions = new List<string>();
            if (groups == null) groups = new List<TileGroupConfig>();
            groups.RemoveAll(g => g == null || string.IsNullOrWhiteSpace(g.id) || g.items == null);
            foreach (var g in groups)
            {
                if (string.IsNullOrWhiteSpace(g.name)) g.name = "新建分组";
                g.items.RemoveAll(s => string.IsNullOrWhiteSpace(s));
            }
            if (weatherCity == null) weatherCity = "";
            if (string.IsNullOrEmpty(fontFamily)) fontFamily = "Microsoft YaHei UI";
            if (string.IsNullOrEmpty(accentColor)) accentColor = "#4C9AFF";
            if (string.IsNullOrEmpty(shadowColor)) shadowColor = "#000000";
            if (!string.Equals(windowMode, "Desktop", StringComparison.OrdinalIgnoreCase)) windowMode = "Bottom";
            cardWidth = ClampInt(cardWidth, 64, 360);
            cardHeight = ClampInt(cardHeight, 64, 540);
            gap = ClampInt(gap, 0, 80);
            padding = ClampInt(padding, 0, 160);
            cornerRadius = ClampInt(cornerRadius, 0, 48);
            spectrumBars = ClampInt(spectrumBars, 8, 128);
            spectrumHeight = ClampInt(spectrumHeight, 24, 420);
            spectrumFall = ClampDouble(spectrumFall, 0.03, 0.50);
            cardOpacity = ClampDouble(cardOpacity, 0.05, 1.0);
            coverOpacity = ClampDouble(coverOpacity, 0.05, 1.0);
            acrylicTintOpacity = ClampDouble(acrylicTintOpacity, 0.0, 0.98);
            acrylicBrightness = ClampDouble(acrylicBrightness, 0.0, 1.0);
            acrylicSaturation = ClampDouble(acrylicSaturation, 0.2, 3.0);
            acrylicBlur = ClampInt(acrylicBlur, 0, 120);
            acrylicNoise = ClampDouble(acrylicNoise, 0, 120);
            acrylicNoiseScale = ClampDouble(acrylicNoiseScale, 0.5, 6.0);
            shadowOpacity = ClampDouble(shadowOpacity, 0.0, 1.0);
            shadowSize = ClampInt(shadowSize, 0, 64);
        }

        private static int ClampInt(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
        private static double ClampDouble(double v, double lo, double hi) => double.IsNaN(v) ? lo : (v < lo ? lo : (v > hi ? hi : v));

        public void Save()
        {
            try
            {
                string json = PrettyJson(this);
                string tmp = ConfigPath + ".tmp";
                File.WriteAllText(tmp, json, Utf8NoBom);
                if (File.Exists(ConfigPath))
                {
                    try { File.Replace(tmp, ConfigPath, null); }
                    catch { File.Copy(tmp, ConfigPath, true); File.Delete(tmp); }
                }
                else File.Move(tmp, ConfigPath);
            }
            catch (Exception ex) { Log("保存配置失败: " + ex.Message); }
        }

        private static string PrettyJson(Config c)
        {
            var sb = new StringBuilder(2048);
            sb.Append("{\n");
            void Prop(string k, string v, bool comma = true)
            {
                sb.Append("  \"").Append(k).Append("\": ").Append(v).Append(comma ? ",\n" : "\n");
            }
            Prop("configVersion", c.configVersion.ToString(CultureInfo.InvariantCulture));
            Prop("cardWidth", c.cardWidth.ToString(CultureInfo.InvariantCulture));
            Prop("cardHeight", c.cardHeight.ToString(CultureInfo.InvariantCulture));
            Prop("gap", c.gap.ToString(CultureInfo.InvariantCulture));
            Prop("padding", c.padding.ToString(CultureInfo.InvariantCulture));
            Prop("cornerRadius", c.cornerRadius.ToString(CultureInfo.InvariantCulture));
            Prop("cardOpacity", Num(c.cardOpacity));
            Prop("coverOpacity", Num(c.coverOpacity));
            Prop("deskInfoGlass", Bool(c.deskInfoGlass));
            Prop("idleHideSeconds", Num(c.idleHideSeconds));
            Prop("edgeSwipeNotify", Bool(c.edgeSwipeNotify));
            Prop("showNowPlaying", Bool(c.showNowPlaying));
            Prop("npWidth", c.npWidth.ToString(CultureInfo.InvariantCulture));
            Prop("npHeight", c.npHeight.ToString(CultureInfo.InvariantCulture));
            Prop("npMargin", c.npMargin.ToString(CultureInfo.InvariantCulture));
            Prop("npPanelOpacity", Num(c.npPanelOpacity));
            Prop("showLevelMeter", Bool(c.showLevelMeter));
            Prop("bottomLift", c.bottomLift.ToString(CultureInfo.InvariantCulture));
            Prop("showSpectrum", Bool(c.showSpectrum));
            Prop("spectrumBars", c.spectrumBars.ToString(CultureInfo.InvariantCulture));
            Prop("spectrumHeight", c.spectrumHeight.ToString(CultureInfo.InvariantCulture));
            Prop("spectrumWidth", Num(c.spectrumWidth));
            Prop("spectrumOpacity", Num(c.spectrumOpacity));
            Prop("spectrumBarWidth", Num(c.spectrumBarWidth));
            Prop("spectrumFall", Num(c.spectrumFall));
            Prop("spectrumFollowAccent", Bool(c.spectrumFollowAccent));
            Prop("spectrumPeakCaps", Bool(c.spectrumPeakCaps));
            Prop("showDeskInfo", Bool(c.showDeskInfo));
            Prop("weatherCity", Str(c.weatherCity));
            Prop("weatherAnim", Bool(c.weatherAnim));
            Prop("verboseLog", Bool(c.verboseLog));
            Prop("uiScale", Num(c.uiScale));
            Prop("sortMode", Str(c.sortMode));
            Prop("sortDescending", Bool(c.sortDescending));
            Prop("order", Arr(c.order));
            Prop("watchDesktop", Bool(c.watchDesktop));
            Prop("autoArrange", Bool(c.autoArrange));
            Prop("positions", Arr(c.positions));
            Prop("showLabels", Bool(c.showLabels));
            Prop("labelsOnHover", Bool(c.labelsOnHover));
            Prop("fontFamily", Str(c.fontFamily));
            Prop("acrylicTint", Num(c.acrylicTint));
            Prop("acrylicTintOpacity", Num(c.acrylicTintOpacity));
            Prop("acrylicSaturation", Num(c.acrylicSaturation));
            Prop("acrylicBrightness", Num(c.acrylicBrightness));
            Prop("acrylicBlur", c.acrylicBlur.ToString(CultureInfo.InvariantCulture));
            Prop("acrylicNoise", Num(c.acrylicNoise));
            Prop("acrylicNoiseScale", Num(c.acrylicNoiseScale));
            Prop("darkCards", Bool(c.darkCards));
            Prop("shadowOpacity", Num(c.shadowOpacity));
            Prop("shadowColor", Str(c.shadowColor));
            Prop("shadowSize", c.shadowSize.ToString(CultureInfo.InvariantCulture));
            Prop("showControlButton", Bool(c.showControlButton));
            Prop("accentColor", Str(c.accentColor));
            Prop("fluentMotion", Bool(c.fluentMotion));
            Prop("hoverSpecular", Bool(c.hoverSpecular));
            Prop("entranceStagger", Bool(c.entranceStagger));
            Prop("highRefreshRate", Bool(c.highRefreshRate));
            Prop("downloadSteamArt", Bool(c.downloadSteamArt));
            Prop("windowMode", Str(c.windowMode));
            Prop("autoStartWithWindows", Bool(c.autoStartWithWindows));
            Prop("hidden", Arr(c.hidden));
            Prop("extraFolders", Arr(c.extraFolders));
            Prop("exclude", Arr(c.exclude));
            Prop("groups", ArrGroups(c.groups), false);
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string ArrGroups(List<TileGroupConfig> list)
        {
            if (list == null || list.Count == 0) return "[]";
            var sb = new StringBuilder();
            sb.Append("[\n");
            for (int i = 0; i < list.Count; i++)
            {
                var g = list[i];
                if (g == null) continue;
                sb.Append("    { \"id\": ").Append(Str(g.id ?? ""))
                  .Append(", \"name\": ").Append(Str(g.name ?? "新建分组"))
                  .Append(", \"items\": ").Append(Arr(g.items))
                  .Append(i + 1 < list.Count ? " },\n" : " }\n");
            }
            sb.Append("  ]");
            return sb.ToString();
        }

        private static string Bool(bool b) => b ? "true" : "false";
        private static string Num(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

        private static string Str(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 4);
            sb.Append('"');
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                        else sb.Append(ch);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        private static string Arr(List<string> items)
        {
            if (items == null || items.Count == 0) return "[]";
            var sb = new StringBuilder("[");
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(Str(items[i]));
            }
            return sb.Append(']').ToString();
        }

        // ---------- 日志 ----------
        private static readonly object logLock = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private const long LogMaxBytes = 1024 * 1024;
        public static volatile bool Verbose = false;

        public static void Log(string message)
        {
            if (!Verbose) return;
            WriteLogLine(message);
        }

        /// <summary>始终记录关键生命周期、异常与自愈事件（不受 verboseLog 关闭影响，受 1MB 自动轮转保护）。</summary>
        public static void LogEvent(string message) => WriteLogLine(message);

        private static void WriteLogLine(string message)
        {
            try
            {
                lock (logLock)
                {
                    try
                    {
                        var fi = new FileInfo(LogPath);
                        if (fi.Exists && fi.Length > LogMaxBytes)
                        {
                            string bak = LogPath + ".1";
                            if (File.Exists(bak)) File.Delete(bak);
                            File.Move(LogPath, bak);
                        }
                    }
                    catch { }
                    File.AppendAllText(LogPath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                        Utf8NoBom);
                }
            }
            catch { }
        }
    }
}
