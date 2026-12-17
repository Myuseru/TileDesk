using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TileDesk
{
    public sealed class TileGroupConfig
    {
        public string id { get; set; } = "";
        public string name { get; set; } = "新建文件夹";
        public List<string> items { get; set; } = new List<string>();
    }

    /// <summary>
    /// 100% 兼容 v4 config.json 键名的配置模型，读取现有用户布局、样式与分组排序零损失。
    /// </summary>
    public sealed class Config
    {
        public int configVersion { get; set; } = 5;
        public int cardWidth { get; set; } = 115;
        public int cardHeight { get; set; } = 172;
        public int gap { get; set; } = 14;
        public int padding { get; set; } = 28;
        public int cornerRadius { get; set; } = 12;

        public double idleHideSeconds { get; set; } = 60;
        public bool showNowPlaying { get; set; } = true;
        public int npWidth { get; set; } = 380;
        public int npHeight { get; set; } = 84;
        public int npMargin { get; set; } = 14;
        public double npPanelOpacity { get; set; } = 0;

        public bool showSpectrum { get; set; } = true;
        public int spectrumBars { get; set; } = 72;
        public int spectrumHeight { get; set; } = 65;
        public double spectrumWidth { get; set; } = 0.54;
        public double spectrumOpacity { get; set; } = 0.85;
        public double spectrumBarWidth { get; set; } = 0.85;
        public double spectrumFall { get; set; } = 0.12;
        public bool spectrumPeakCaps { get; set; } = true;
        public bool spectrumFollowAccent { get; set; } = true;
        public string spectrumStyle { get; set; } = "Capsule"; // Capsule | Sharp | Wave
        public int spectrumOffsetX { get; set; } = 0; // 水平偏移（负向左，正向右，自动钳位不超屏）
        public int spectrumOffsetY { get; set; } = 0; // 垂直偏移（正值上移，自动钳位不超屏）

        public bool showDeskInfo { get; set; } = true;
        public string weatherCity { get; set; } = "";
        public bool deskInfoGlass { get; set; } = false;
        public bool showWeatherHakimi { get; set; } = true;
        public int bottomLift { get; set; } = 16;

        // 沉浸式动态任务栏（参考 TranslucentTB + iOS 沉浸式状态栏动效）
        public bool immersiveTaskbar { get; set; } = true;
        public bool topTaskbarGuard { get; set; } = true; // 任务栏在顶部时自动把钻到任务栏底下的窗口推回可见区
        public string taskbarMaxStyle { get; set; } = "AdaptiveAcrylic"; // AdaptiveAcrylic | AdaptiveSolid | DarkAcrylic
        public double taskbarMaxOpacity { get; set; } = 0.84;

        public string sortMode { get; set; } = "Name";
        public bool sortDescending { get; set; } = false;
        public bool watchDesktop { get; set; } = true;
        public bool autoArrange { get; set; } = false;
        public bool showLabels { get; set; } = false;
        public bool labelsOnHover { get; set; } = true;
        public bool useModernSvgSystemIcons { get; set; } = false;
        public Dictionary<string, string> customSvgIcons { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public double uiScale { get; set; } = 0;

        public double cardOpacity { get; set; } = 1.0;
        public double coverOpacity { get; set; } = 1.0;
        public string wallBackdropMode { get; set; } = "Acrylic"; // Acrylic（默认：经典绘制壁纸亚克力） | AcrylicPerformance（亚克力性能模式：GPU 实时直透）
        // 经典亚克力（绘制壁纸）专属视觉参数
        public double acrylicTintOpacity { get; set; } = 0.14;
        public double acrylicLuminosity { get; set; } = 0.12; // 兼容旧配置字段
        public double acrylicBrightness { get; set; } = 0.14;
        public double acrylicSaturation { get; set; } = 1.45;
        public int acrylicBlur { get; set; } = 30;
        // 亚克力性能模式（Win11 原生 DesktopAcrylicController，与设置页同源，独立保存）
        public string perfAcrylicKind { get; set; } = "Thin"; // Thin（通透轻薄，默认） | Base（经典厚重）
        public double perfAcrylicTintOpacity { get; set; } = 0.28;
        public double perfAcrylicLuminosity { get; set; } = 0.62;
        public double perfAcrylicBrightness { get; set; } = 0.12;
        public int perfCornerRadius { get; set; } = 8; // Win11 DWM 硬件三档圆角：0 | 4 | 8
        public double shadowOpacity { get; set; } = 0.6;
        public string accentColor { get; set; } = "#4C9AFF";

        public bool fluentMotion { get; set; } = true;
        public bool enableGamepadNav { get; set; } = true;
        public bool hoverSpecular { get; set; } = true;
        public bool entranceStagger { get; set; } = true;
        public bool downloadSteamArt { get; set; } = true;
        public bool checkUpdatesOnStart { get; set; } = true;
        public bool autoUpdate { get; set; } = false;
        public bool enableAiAssistant { get; set; } = false; // 默认关闭，进阶用户可在「设置 → AI 助手」按需启用
        public string aiTriggerEdge { get; set; } = "Auto"; // Auto (任务栏对向) | Bottom | Top | Left | Right
        public string aiChibiEdge { get; set; } = "FollowTrigger"; // FollowTrigger | Auto | Bottom | Top | Left | Right
        public bool aiWindowPinned { get; set; } = false;
        public string windowMode { get; set; } = "Bottom";
        public bool verboseLog { get; set; } = false;

        public List<string> extraFolders { get; set; } = new List<string>();
        public List<string> exclude { get; set; } = new List<string> { "desktop.ini", "*.tmp" };
        public List<string> hidden { get; set; } = new List<string>();
        public List<string> order { get; set; } = new List<string>();
        public List<string> positions { get; set; } = new List<string>();
        public List<TileGroupConfig> groups { get; set; } = new List<TileGroupConfig>();

        public void ResetVisualDefaultsKeepLayout()
        {
            var d = new Config();
            cardWidth = d.cardWidth; cardHeight = d.cardHeight; gap = d.gap; padding = d.padding; cornerRadius = d.cornerRadius;
            idleHideSeconds = d.idleHideSeconds;
            showNowPlaying = d.showNowPlaying; npWidth = d.npWidth; npHeight = d.npHeight; npMargin = d.npMargin; npPanelOpacity = d.npPanelOpacity;
            showSpectrum = d.showSpectrum; spectrumBars = d.spectrumBars; spectrumHeight = d.spectrumHeight; spectrumWidth = d.spectrumWidth;
            spectrumOpacity = d.spectrumOpacity; spectrumBarWidth = d.spectrumBarWidth; spectrumFall = d.spectrumFall;
            spectrumPeakCaps = d.spectrumPeakCaps; spectrumFollowAccent = d.spectrumFollowAccent; spectrumStyle = d.spectrumStyle;
            spectrumOffsetX = d.spectrumOffsetX; spectrumOffsetY = d.spectrumOffsetY;
            showDeskInfo = d.showDeskInfo; deskInfoGlass = d.deskInfoGlass; showWeatherHakimi = d.showWeatherHakimi; bottomLift = d.bottomLift;
            immersiveTaskbar = d.immersiveTaskbar; topTaskbarGuard = d.topTaskbarGuard; taskbarMaxStyle = d.taskbarMaxStyle; taskbarMaxOpacity = d.taskbarMaxOpacity;
            showLabels = d.showLabels; labelsOnHover = d.labelsOnHover; useModernSvgSystemIcons = d.useModernSvgSystemIcons;
            cardOpacity = d.cardOpacity; coverOpacity = d.coverOpacity;
            wallBackdropMode = d.wallBackdropMode;
            acrylicTintOpacity = d.acrylicTintOpacity; acrylicLuminosity = d.acrylicLuminosity; acrylicBrightness = d.acrylicBrightness;
            acrylicSaturation = d.acrylicSaturation; acrylicBlur = d.acrylicBlur;
            perfAcrylicKind = d.perfAcrylicKind; perfAcrylicTintOpacity = d.perfAcrylicTintOpacity;
            perfAcrylicLuminosity = d.perfAcrylicLuminosity; perfAcrylicBrightness = d.perfAcrylicBrightness; perfCornerRadius = d.perfCornerRadius;
            shadowOpacity = d.shadowOpacity; accentColor = d.accentColor;
            fluentMotion = d.fluentMotion;
        }

        private static string customDataDir;
        public static void SetDataOverride(string dir) { if (!string.IsNullOrWhiteSpace(dir)) customDataDir = dir; }

        public static string DataDir
        {
            get
            {
                string d = !string.IsNullOrEmpty(customDataDir)
                    ? customDataDir
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TileDesk");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        public static string ConfigPath => Path.Combine(DataDir, "config.json");
        public static string LogPath => Path.Combine(DataDir, "tiledesk-v5.log");
        public static string CacheDir => EnsureSub("art");
        public static string CustomCoverDir => EnsureSub("covers");

        private static string EnsureSub(string name)
        {
            string d = Path.Combine(DataDir, name);
            try { Directory.CreateDirectory(d); } catch { }
            return d;
        }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static Config Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string json = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    var cfg = JsonSerializer.Deserialize<Config>(json, JsonOpts);
                    if (cfg != null)
                    {
                        cfg.Normalize();
                        Verbose = cfg.verboseLog;
                        return cfg;
                    }
                }
            }
            catch (Exception ex) { LogEvent("加载配置失败，使用默认配置: " + ex.Message); }
            var def = new Config();
            def.Normalize();
            return def;
        }

        public void Normalize()
        {
            cardWidth = Math.Clamp(cardWidth, 70, 260);
            cardHeight = Math.Clamp(cardHeight, 96, 390);
            gap = Math.Clamp(gap, 0, 48);
            padding = Math.Clamp(padding, 0, 96);
            cornerRadius = Math.Clamp(cornerRadius, 0, 32);
            extraFolders ??= new List<string>();
            exclude ??= new List<string> { "desktop.ini", "*.tmp" };
            hidden ??= new List<string>();
            order ??= new List<string>();
            positions ??= new List<string>();
            groups ??= new List<TileGroupConfig>();
            if (customSvgIcons == null)
                customSvgIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            else if (!ReferenceEquals(customSvgIcons.Comparer, StringComparer.OrdinalIgnoreCase))
                customSvgIcons = new Dictionary<string, string>(customSvgIcons, StringComparer.OrdinalIgnoreCase);
        }

        public void Save()
        {
            try
            {
                string json = JsonSerializer.Serialize(this, JsonOpts);
                File.WriteAllText(ConfigPath, json, new UTF8Encoding(false));
            }
            catch (Exception ex) { LogEvent("保存配置失败: " + ex.Message); }
        }

        private static readonly object logLock = new object();
        public static volatile bool Verbose = false;

        public static void Log(string msg) { if (Verbose) LogEvent(msg); }

        public static void LogEvent(string msg)
        {
            try
            {
                lock (logLock)
                {
                    File.AppendAllText(LogPath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + msg + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }
}
