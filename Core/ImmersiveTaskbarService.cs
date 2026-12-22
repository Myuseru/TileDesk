using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace TileDesk
{
    /// <summary>
    /// 零卡顿沉浸式动态任务栏引擎（TranslucentTB XAML 全透明 + 水彩颜料浸润 iOS 沉浸状态栏）：
    ///   1. 一次性挂载轻量化 XAML TAP 到 explorer.exe（仅在 UI 线程隐藏 BackgroundFill/BackgroundStroke/ScreenEdgeStroke）；
    ///   2. 平时桌面无最大化窗口：任务栏 100% 全透明，0% CPU；
    ///   3. 窗口最大化时：紧贴窗口接缝 +2px 精准采样应用顶栏真实主色（接缝处 100% 原色实底零色差！），
    ///      并触发「水彩颜料浸润扩散」60fps 物理动效——颜料沿着有机多频渗透前沿 + 柔雾晕染带从窗口边缘向任务栏漫延铺满；
    ///   4. 最大化状态下切换不同颜色应用/网页时，新颜色再次以颜料浸润波浪从窗口边缘温柔漫延覆盖旧色！
    /// </summary>
    internal sealed class ImmersiveTaskbarService : IDisposable
    {
        private enum AccentState
        {
            ACCENT_DISABLED = 0,
            ACCENT_ENABLE_TRANSPARENTGRADIENT = 2
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public AccentState AccentState;
            public uint AccentFlags;
            public uint GradientColor;
            public uint AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("user32.dll")]
        private static extern int GetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("user32.dll")]
        private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

        private const uint LWA_ALPHA = 0x00000002;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, IntPtr title);

        [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowExStr(IntPtr parent, IntPtr after, string cls, string title);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        [DllImport("Windows.UI.Xaml.dll", CharSet = CharSet.Unicode)]
        private static extern int InitializeXamlDiagnosticsEx(
            string endPointName,
            uint pid,
            string wszDllXamlDiagnostics,
            string wszTAPDllName,
            ref Guid tapClsid,
            string wszInitializationData);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage,
            out IntPtr bits, IntPtr section, uint offset);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutW(
            IntPtr hwnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeoutMs, out IntPtr result);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint flags, System.Text.StringBuilder exeName, ref uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private static readonly Dictionary<uint, string> ProcNameCache = new Dictionary<uint, string>();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        private const uint WM_APP_SET_THEME = 0x8000 + 0x42;
        private static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);
        private const string TapMsgWindowTitle = "TileDeskV5TapMsgHost";

        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int DWMWA_CLOAKED = 14;
        private const uint SWP_ASYNCWINDOWPOS = 0x4000;

        private static readonly Guid TapClsid = new Guid("E7B4C9A1-5F2D-4C8B-9E3A-1D6F8A2B4C90");
        private static readonly ImageAttributes ClampWrapAttrs = CreateClampWrapAttrs();

        private static ImageAttributes CreateClampWrapAttrs()
        {
            var ia = new ImageAttributes();
            ia.SetWrapMode(WrapMode.TileFlipXY);
            return ia;
        }
        private const string TapReadyEventName = "Local\\TileDeskV5TaskbarTapReady";
        private const string TapHitEventName = "Local\\TileDeskV5TaskbarTapHit";
        private const string TapStopEventName = "Local\\TileDeskV5TaskbarTapStop";
        private const string TapRestoredEventName = "Local\\TileDeskV5TaskbarTapRestored";

        private const int WCA_ACCENT_POLICY = 19;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
        private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
        private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
        private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        private const uint SRCCOPY = 0x00CC0020;
        private const int StripZones = 96; // 横向 96 分区超细腻中位色带，精准贴合 Mica / 亚克力柔焦渐变与侧栏双色

        private sealed class BarState : IDisposable
        {
            public IntPtr TaskbarHwnd;
            public IntPtr Monitor;
            public bool IsPrimary;
            public LayeredOverlayHost Backdrop;
            public bool IsTopBar;
            public RECT BarRect;
            public bool TargetMaximized;
            public IntPtr MaxHwnd;

            // 浸润扩散主进度：0 = 全透明，1 = 颜料完全浸润铺满任务栏
            public float CurProgress;
            public float TargetProgress;

            // 跟随半透明最大化窗口（如 QQ 音乐）的真实不透明度，避免实底任务栏与半透明窗体产生断层
            public float CurWindowAlpha = 1.0f;
            public float TargetWindowAlpha = 1.0f;

            // 等待窗口完全最大化落位后再起笔浸润（杜绝提前渗黑与过渡帧误采壁纸成“伪毛玻璃”）
            public bool WaitingWindowLand;
            public long WaitStartMs;
            public int WaitStableFrames;
            public bool HasDesktopRef;
            public long DesktopRefSampleMs;
            public readonly byte[] DesktopRefStrip = new byte[StripZones * 3];
            public readonly byte[] WallpaperBarStrip = new byte[StripZones * 3];
            public string WallpaperCacheKey;
            public bool HasWallpaperBarStrip;
            public long LastLiveWpCheckMs;
            public bool CachedLiveWp;
            public readonly byte[] WaitBaseStrip = new byte[StripZones * 3];
            public readonly byte[] WaitLastStrip = new byte[StripZones * 3];
            public readonly byte[] TempStrip = new byte[StripZones * 3];

            // 全宽 48 分区色带（支持 Mica 左右渐变 / 侧栏与主区双色零接缝）：PrevStrip -> DstStrip
            public readonly byte[] PrevStrip = new byte[StripZones * 3];
            public readonly byte[] DstStrip = new byte[StripZones * 3];
            public float ColorWave = 1.0f;
            public float WavePhase; // 每次扩散微调波纹相位，让每次浸润都自然灵动不死板

            // 1/4 宽水彩浸润离屏缓冲（~480x48，复用零 GC，单帧 < 0.2ms）
            public Bitmap InkBmp;
            public byte[] InkPixels;
            public int InkW, InkH;
            public float[] WaveProfile; // 预计算当前相位的横向有机渗透轮廓
            public float[] ColPrevR, ColPrevG, ColPrevB;
            public float[] ColDstR, ColDstG, ColDstB;

            // 复用 1 行 DIBSection 采样器（0 分配、单次全宽采样 < 0.05ms）
            public IntPtr StripDc, StripDib, StripOld, StripBits;
            public int StripRawW;
            public byte[] StripRawBgra;
            public readonly byte[] SortR = new byte[5];
            public readonly byte[] SortG = new byte[5];
            public readonly byte[] SortB = new byte[5];
            public readonly List<(int L, int R)> OccludedSpans = new List<(int, int)>();

            public long LastSampleMs;
            public long PendingResampleMs;
            public bool AccentClearedOnce;

            public BarState()
            {
                FillSolidStrip(PrevStrip, 26, 28, 34);
                FillSolidStrip(DstStrip, 26, 28, 34);
            }

            public void ReleaseStripSampler()
            {
                if (StripDc != IntPtr.Zero)
                {
                    if (StripOld != IntPtr.Zero) SelectObject(StripDc, StripOld);
                    DeleteDC(StripDc);
                    StripDc = IntPtr.Zero; StripOld = IntPtr.Zero;
                }
                if (StripDib != IntPtr.Zero) { Native.DeleteObject(StripDib); StripDib = IntPtr.Zero; }
                StripBits = IntPtr.Zero; StripRawW = 0; StripRawBgra = null;
            }

            public void Dispose()
            {
                ReleaseStripSampler();
                InkBmp?.Dispose();
                InkBmp = null;
                Backdrop?.Dispose();
            }
        }

        private readonly Config cfg;
        private readonly DispatcherQueue uiQueue;
        private readonly uint selfPid = (uint)Environment.ProcessId;
        private readonly Dictionary<IntPtr, BarState> bars = new Dictionary<IntPtr, BarState>();
        private readonly Dictionary<IntPtr, (long LastPushMs, int Attempts)> topGuardState = new Dictionary<IntPtr, (long, int)>();
        private readonly List<IntPtr> hooks = new List<IntPtr>();
        private WinEventDelegate winEventProc;
        private readonly DispatcherTimer animTimer;
        private readonly DispatcherTimer scanTimer;

        private EventWaitHandle tapReadyEvent;
        private EventWaitHandle tapHitEvent;
        private EventWaitHandle tapStopEvent;
        private EventWaitHandle tapRestoredEvent;
        private uint injectedExplorerPid;
        private long nextTapRetryMs;
        private int tapRetryCount;
        private long nextHousekeepMs;
        private long secureDesktopCooldownUntilMs;
        private long lastSysThemeCheckMs;
        private bool hasSysThemeBaseline;
        private bool sysTaskbarUsesLightTheme;
        private int currentTapThemeMode = -1; // -1=未同步, 0=Default(跟随系统), 1=Light(黑字), 2=Dark(白字)
        private int pendingTapThemeMode = -1;
        private long pendingTapThemeSinceMs;
        private const long ThemeDebounceMs = 340;
        private bool tapThemeSupported;
        private bool tapInjecting;
        private bool active;
        private bool disposed;
        private long lastEventEvalMs;
        private IntPtr lastFgHwnd;
        private bool lastFgZoomed;
        private int waveSeed;

        public ImmersiveTaskbarService(Config config, DispatcherQueue queue)
        {
            cfg = config;
            uiQueue = queue;

            animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            animTimer.Tick += OnAnimTick;

            scanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            scanTimer.Tick += OnScanTick;

            ApplyConfig();
        }

        public static bool IsExternalTranslucentTBRunning()
        {
            try
            {
                var procs = System.Diagnostics.Process.GetProcessesByName("TranslucentTB");
                bool found = procs.Length > 0;
                for (int i = 0; i < procs.Length; i++)
                    try { procs[i].Dispose(); } catch { }
                return found;
            }
            catch { return false; }
        }

        /// <summary>
        /// 检测是否处于 Windows UAC / 锁屏安全桌面（Secure Desktop）：普通用户进程 OpenInputDesktop 返回 0，
        /// 立刻冻结任务栏采样、DWM 保活与 Z 序调整，彻底根除 UAC 弹出时的怪异变黑与闪屏！
        /// </summary>
        private static bool IsSecureDesktopActive()
        {
            try
            {
                IntPtr hDesk = OpenInputDesktop(0, false, 0);
                if (hDesk == IntPtr.Zero) return true;
                CloseDesktop(hDesk);
                return false;
            }
            catch { return false; }
        }

        private bool IsSystemTaskbarLightTheme(out bool changed)
        {
            changed = false;
            long now = Environment.TickCount64;
            if (hasSysThemeBaseline && now - lastSysThemeCheckMs < 400) return sysTaskbarUsesLightTheme;
            lastSysThemeCheckMs = now;
            bool latest = sysTaskbarUsesLightTheme;
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (k != null)
                {
                    object v = k.GetValue("SystemUsesLightTheme");
                    latest = v is int iv ? (iv != 0) : (v != null && v.ToString() == "1");
                }
            }
            catch { }
            if (hasSysThemeBaseline && latest != sysTaskbarUsesLightTheme)
                changed = true;
            hasSysThemeBaseline = true;
            sysTaskbarUsesLightTheme = latest;
            return sysTaskbarUsesLightTheme;
        }

        /// <summary>根据任务栏背后实际采样色带亮度与 Windows 系统主题自动切换任务栏黑/白字（滞回 + 持续稳定防抖）。</summary>
        private void SyncTaskbarForegroundContrast(BarState bar, byte[] stripRgb, bool isDesktopClear, bool immediate = false)
        {
            // shortcut: 多屏共享单套 TAP RequestedTheme，仅由主任务栏驱动以防跨屏互掐，需独立副屏主题时再按屏映射 XAML 根
            if (bar == null || !bar.IsPrimary || stripRgb == null || stripRgb.Length < 3) return;
            float luma = ComputeStripLuma(stripRgb);
            bool sysLight = IsSystemTaskbarLightTheme(out bool sysChanged);
            if (sysChanged)
            {
                currentTapThemeMode = -1;
                pendingTapThemeMode = -1;
                tapThemeSupported = true;
                immediate = true;
            }

            // 当前生效的文字主题极性：true=黑字(Light)，false=白字(Dark)
            bool curIsLightTheme = currentTapThemeMode == 1 || ((currentTapThemeMode == 0 || currentTapThemeMode < 0) && sysLight);
            // 滞回防抖（对齐 WCAG 对比度平衡点）：白字态 >= 0.55 切黑字，黑字态 <= 0.40 切白字
            bool wantLightTheme = curIsLightTheme ? (luma > 0.40f) : (luma >= 0.55f);

            // 铁律：期望极性与系统原生主题一致时发送 0 (ClearProperty 回归系统默认)，
            // 确保任务栏图标、托盘收纳按钮与弹出托盘 100% 跟随原生浅/深色主题；
            // 仅当背景亮度与系统主题反差冲突时（如浅色系统配深色壁纸、或深色系统配浅色壁纸），才覆写 RequestedTheme！
            int targetMode = (wantLightTheme == sysLight) ? 0 : (wantLightTheme ? 1 : 2);

            if (injectedExplorerPid == 0) return;

            if (targetMode == currentTapThemeMode && tapThemeSupported)
            {
                pendingTapThemeMode = -1;
                return;
            }

            // 运行期动态采样须连续稳定保持同一目标极性 >= 450ms，彻底过滤白屏加载/弹窗掠过等单帧瞬态闪烁
            if (!immediate && currentTapThemeMode >= 0 && tapThemeSupported)
            {
                long now = Environment.TickCount64;
                if (pendingTapThemeMode != targetMode)
                {
                    pendingTapThemeMode = targetMode;
                    pendingTapThemeSinceMs = now;
                    return;
                }
                if (now - pendingTapThemeSinceMs < ThemeDebounceMs)
                    return;
            }

            if (TrySendTapTheme(targetMode))
            {
                currentTapThemeMode = targetMode;
                pendingTapThemeMode = -1;
                tapThemeSupported = true;
            }
            else
            {
                tapThemeSupported = false;
            }
        }

        private static float ComputeStripLuma(byte[] stripRgb)
        {
            int zones = stripRgb.Length / 3;
            if (zones <= 0) return 0f;
            // 侧重采样任务栏中部图标区与右侧时钟托盘区（文字/单色图标密集区域）
            double sum = 0, wSum = 0;
            for (int z = 0; z < zones; z++)
            {
                int o = z * 3;
                float l = (stripRgb[o] * 0.299f + stripRgb[o + 1] * 0.587f + stripRgb[o + 2] * 0.114f) / 255f;
                float w = (z >= zones * 0.20 && z <= zones * 0.96) ? 1.5f : 0.7f;
                sum += l * w;
                wSum += w;
            }
            return (float)(sum / Math.Max(0.01, wSum));
        }

        private static bool TrySendTapTheme(int themeMode)
        {
            try
            {
                bool anyOk = false;
                IntPtr after = IntPtr.Zero;
                for (int i = 0; i < 8; i++)
                {
                    IntPtr msgHwnd = FindWindowExStr(HWND_MESSAGE, after, "STATIC", TapMsgWindowTitle);
                    if (msgHwnd == IntPtr.Zero) break;
                    after = msgHwnd;
                    if (SendMessageTimeoutW(msgHwnd, WM_APP_SET_THEME, new IntPtr(themeMode), null, 0x0002, 500, out IntPtr res) != IntPtr.Zero &&
                        res != IntPtr.Zero)
                    {
                        anyOk = true;
                    }
                }
                return anyOk;
            }
            catch { return false; }
        }

        public void ApplyConfig()
        {
            if (disposed) return;
            if (cfg.immersiveTaskbar)
            {
                if (!active) Start();
                else
                {
                    EvaluateStates(forceSample: true);
                    foreach (var b in bars.Values)
                        if (b.CurProgress > 0.01f) RenderInkBackdrop(b);
                    if (!animTimer.IsEnabled) animTimer.Start();
                }
            }
            else
            {
                if (active) StopAndRestore();
                if (cfg.topTaskbarGuard)
                {
                    DiscoverTaskbars(applyTransparent: false);
                    EnforceTopTaskbarClearance();
                    if (!scanTimer.IsEnabled) scanTimer.Start();
                }
                else if (scanTimer.IsEnabled)
                {
                    scanTimer.Stop();
                }
            }
        }

        private void Start()
        {
            active = true;
            try
            {
                tapReadyEvent ??= new EventWaitHandle(false, EventResetMode.ManualReset, TapReadyEventName);
                tapReadyEvent.Reset();
                tapHitEvent ??= new EventWaitHandle(false, EventResetMode.ManualReset, TapHitEventName);
                tapHitEvent.Reset();
                tapStopEvent ??= new EventWaitHandle(false, EventResetMode.ManualReset, TapStopEventName);
                tapStopEvent.Reset();
                tapRestoredEvent ??= new EventWaitHandle(false, EventResetMode.ManualReset, TapRestoredEventName);
                tapRestoredEvent.Reset();
            }
            catch { }

            tapRetryCount = 0;
            nextTapRetryMs = 0;
            currentTapThemeMode = -1;
            pendingTapThemeMode = -1;
            tapThemeSupported = false;
            InstallWinEventHooks();
            DiscoverTaskbars();
            EnsureXamlTapInjected();
            EvaluateStates(forceSample: true);
            scanTimer.Start();
            animTimer.Start();
            Config.LogEvent("沉浸式动态任务栏已启动（水彩颜料浸润动效 + 接缝零色差融接）");
        }

        private void StopAndRestore()
        {
            active = false;
            animTimer.Stop();
            scanTimer.Stop();
            UninstallWinEventHooks();
            bool hadInjectedTap = injectedExplorerPid != 0;
            try
            {
                tapRestoredEvent?.Reset();
                tapStopEvent?.Set();
                if (hadInjectedTap)
                    tapRestoredEvent?.WaitOne(1200);
            }
            catch { }
            injectedExplorerPid = 0;
            currentTapThemeMode = -1;
            pendingTapThemeMode = -1;
            tapThemeSupported = false;

            foreach (var b in bars.Values)
            {
                b.Backdrop?.SetVisible(false);
                if (IsWindow(b.TaskbarHwnd))
                {
                    ApplyAccent(b.TaskbarHwnd, AccentState.ACCENT_DISABLED, 0, 0);
                    Native.SetWindowPos(b.TaskbarHwnd, IntPtr.Zero, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | 0x0020);
                    SendMessageTimeoutW(b.TaskbarHwnd, 0x031E, IntPtr.Zero, null, 0x0002, 500, out _);
                    SendMessageTimeoutW(b.TaskbarHwnd, 0x031A, IntPtr.Zero, null, 0x0002, 500, out _);
                    SendMessageTimeoutW(b.TaskbarHwnd, 0x001A, IntPtr.Zero, "ImmersiveColorSet", 0x0002, 500, out _);
                }
                b.Dispose();
            }
            bars.Clear();
            Config.LogEvent("沉浸式动态任务栏已关闭并还原");
        }

        private static readonly string[] EmbeddedTapFiles =
        {
            "TileDeskTaskbarTap.comhost.dll",
            "TileDeskTaskbarTap.dll",
            "TileDeskTaskbarTap.runtimeconfig.json",
            "TileDeskTaskbarTap.deps.json"
        };

        private static string StageTapDllForExplorer()
        {
            try
            {
                var asm = typeof(ImmersiveTaskbarService).Assembly;
                byte[] coreBytes;
                using (var cs = asm.GetManifestResourceStream("TileDesk.Tap.TileDeskTaskbarTap.dll"))
                {
                    if (cs == null) return null;
                    using var ms = new MemoryStream();
                    cs.CopyTo(ms);
                    coreBytes = ms.ToArray();
                }

                // 按核心 DLL 内容指纹命名目录（~213KB 极简自释放至 ProgramData，彻底省掉散落 TapBin 目录）
                byte[] hash = System.Security.Cryptography.SHA256.HashData(coreBytes);
                string stamp = Convert.ToHexString(hash, 0, 6);
                string baseDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "TileDesk");
                string stageDir = Path.Combine(baseDir, "Tap_" + stamp);
                string stageHost = Path.Combine(stageDir, "TileDeskTaskbarTap.comhost.dll");

                if (!File.Exists(stageHost))
                {
                    Directory.CreateDirectory(stageDir);
                    foreach (string name in EmbeddedTapFiles)
                    {
                        using var s = asm.GetManifestResourceStream("TileDesk.Tap." + name);
                        if (s == null) continue;
                        using var fs = File.Create(Path.Combine(stageDir, name));
                        s.CopyTo(fs);
                    }
                }
                return stageHost;
            }
            catch { return null; }
        }

        private void EnsureXamlTapInjected()
        {
            if (!active || disposed || tapInjecting) return;
            if (tapRetryCount >= 3 || Environment.TickCount64 < nextTapRetryMs) return;

            IntPtr primary = FindWindowExW(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", IntPtr.Zero);
            if (primary == IntPtr.Zero) return;
            GetWindowThreadProcessId(primary, out uint pid);
            if (pid == 0 || pid == injectedExplorerPid) return;

            string tapDll = StageTapDllForExplorer();
            if (string.IsNullOrEmpty(tapDll) || !File.Exists(tapDll))
            {
                tapRetryCount++;
                nextTapRetryMs = Environment.TickCount64 + 15000 * tapRetryCount;
                return;
            }

            tapInjecting = true;
            Task.Run(() =>
            {
                try
                {
                    try { tapStopEvent?.Reset(); tapHitEvent?.Reset(); } catch { }
                    Guid clsid = TapClsid;
                    bool anyReady = false;

                    // 顺序探测（单后台线程池任务内串行执行，避免循环创建最多 16 个原生 OS 线程引发句柄泄漏！）
                    for (int i = 1; i <= 8; i++)
                    {
                        if (disposed || !active) return;
                        try { tapReadyEvent?.Reset(); } catch { }
                        string conn = $"VisualDiagConnection{i}";
                        int hr = InitializeXamlDiagnosticsEx(conn, pid, null, tapDll, ref clsid, null);

                        if (hr == 0)
                        {
                            if (disposed || !active)
                            {
                                try { tapStopEvent?.Set(); } catch { }
                                return;
                            }
                            bool ready = tapReadyEvent != null && tapReadyEvent.WaitOne(2500);
                            if (disposed || !active)
                            {
                                try { tapStopEvent?.Set(); } catch { }
                                return;
                            }
                            if (ready)
                            {
                                anyReady = true;
                                if (tapHitEvent != null && tapHitEvent.WaitOne(500))
                                {
                                    if (disposed || !active)
                                    {
                                        try { tapStopEvent?.Set(); } catch { }
                                        return;
                                    }
                                    injectedExplorerPid = pid;
                                    tapRetryCount = 0;
                                    currentTapThemeMode = -1;
                                    pendingTapThemeMode = -1;
                                    Config.LogEvent($"Win11 任务栏 XAML TAP 全透明生效 (PID={pid}, Conn={i})");
                                    uiQueue.TryEnqueue(() => { if (!disposed && active) EvaluateStates(forceSample: true); });
                                    return;
                                }
                            }
                        }
                    }

                    if (anyReady)
                    {
                        injectedExplorerPid = pid;
                        tapRetryCount = 0;
                    }
                    else
                    {
                        tapRetryCount++;
                        nextTapRetryMs = Environment.TickCount64 + 15000 * tapRetryCount;
                    }
                }
                catch
                {
                    tapRetryCount++;
                    nextTapRetryMs = Environment.TickCount64 + 15000 * tapRetryCount;
                }
                finally { tapInjecting = false; }
            });
        }

        private void InstallWinEventHooks()
        {
            UninstallWinEventHooks();
            winEventProc = OnWinEvent;
            uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
            void Add(uint min, uint max)
            {
                IntPtr h = SetWinEventHook(min, max, IntPtr.Zero, winEventProc, 0, 0, flags);
                if (h != IntPtr.Zero) hooks.Add(h);
            }
            // 移除全局 EVENT_OBJECT_LOCATIONCHANGE 避免全系统控件移动消息风暴轰炸 UI 队列；
            // 由以下 3 类低频系统事件 + 180ms scanTimer 共同驱动，响应及时且零卡顿！
            Add(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND);
            Add(EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND);
            Add(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND);
        }

        private void UninstallWinEventHooks()
        {
            foreach (var h in hooks) { try { UnhookWinEvent(h); } catch { } }
            hooks.Clear();
        }

        private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObj, int idChild, uint thr, uint time)
        {
            if (disposed || !active || idObj != 0 || idChild != 0) return;
            if (evt == EVENT_OBJECT_LOCATIONCHANGE)
            {
                IntPtr fg = GetForegroundWindow();
                bool zoomed = IsZoomed(hwnd);
                bool zoomStateChanged = (hwnd == fg && (hwnd != lastFgHwnd || zoomed != lastFgZoomed));
                if (hwnd == fg)
                {
                    lastFgHwnd = hwnd;
                    lastFgZoomed = zoomed;
                }

                // 最大化 / 还原状态切换零节流立即响应；普通拖拽移动则 60ms 节流避免无效评估
                if (!zoomStateChanged)
                {
                    long now = Environment.TickCount64;
                    if (now - lastEventEvalMs < 60) return;
                    if (hwnd != fg && !zoomed) return;
                }
            }
            lastEventEvalMs = Environment.TickCount64;
            uiQueue?.TryEnqueue(() =>
            {
                if (!active || disposed) return;
                EvaluateStates(forceSample: evt != EVENT_OBJECT_LOCATIONCHANGE);
            });
        }

        private void DiscoverTaskbars(bool applyTransparent = true)
        {
            var found = new HashSet<IntPtr>();
            IntPtr primary = FindWindowExW(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", IntPtr.Zero);
            if (primary != IntPtr.Zero) found.Add(primary);

            IntPtr sec = IntPtr.Zero;
            for (int i = 0; i < 16; i++)
            {
                sec = FindWindowExW(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", IntPtr.Zero);
                if (sec == IntPtr.Zero) break;
                found.Add(sec);
            }

            var stale = new List<IntPtr>();
            foreach (var k in bars.Keys) if (!found.Contains(k) || !IsWindow(k)) stale.Add(k);
            foreach (var k in stale)
            {
                bars[k].Dispose();
                bars.Remove(k);
            }

            foreach (var h in found)
            {
                if (!bars.TryGetValue(h, out var st))
                {
                    st = new BarState
                    {
                        TaskbarHwnd = h,
                        IsPrimary = (h == primary),
                        Backdrop = applyTransparent ? new LayeredOverlayHost(clickThrough: true, topMost: true) : null
                    };
                    bars[h] = st;
                }
                else
                {
                    st.IsPrimary = (h == primary);
                    if (applyTransparent && st.Backdrop == null)
                        st.Backdrop = new LayeredOverlayHost(clickThrough: true, topMost: true);
                }
                st.Monitor = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
                if (Native.GetWindowRect(h, out RECT tr))
                {
                    st.BarRect = tr;
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                    if (GetMonitorInfo(st.Monitor, ref mi))
                    {
                        int monH = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                        st.IsTopBar = (tr.Top - mi.rcMonitor.Top) < monH / 2 && (tr.Bottom - tr.Top) < monH / 3;
                    }
                }
                if (applyTransparent)
                {
                    EnsureTransparentAccent(h, st);
                }
            }
        }

        private void OnScanTick(object sender, object e)
        {
            if (disposed) { scanTimer.Stop(); animTimer.Stop(); return; }
            long now = Environment.TickCount64;

            // Windows UAC / 锁屏安全桌面激活期间及切回后 500ms 冷却期内完全静默，彻底根除闪屏与误染黑！
            if (IsSecureDesktopActive())
            {
                secureDesktopCooldownUntilMs = now + 500;
                return;
            }
            if (now < secureDesktopCooldownUntilMs) return;

            if (!active)
            {
                if (cfg.topTaskbarGuard)
                {
                    if (bars.Count == 0 || now >= nextHousekeepMs)
                    {
                        nextHousekeepMs = now + 1200;
                        DiscoverTaskbars(applyTransparent: false);
                        PruneDeadTopGuardEntries();
                    }
                    EnforceTopTaskbarClearance();
                }
                else scanTimer.Stop();
                return;
            }
            if (now >= nextHousekeepMs)
            {
                nextHousekeepMs = now + 1200;
                DiscoverTaskbars();
                EnsureXamlTapInjected();
                PruneDeadTopGuardEntries();
            }
            EvaluateStates(forceSample: false);
        }

        private void PruneDeadTopGuardEntries()
        {
            if (topGuardState.Count <= 32) return;
            var dead = new List<IntPtr>();
            foreach (var k in topGuardState.Keys) if (!IsWindow(k)) dead.Add(k);
            foreach (var k in dead) topGuardState.Remove(k);
        }

        private void EvaluateStates(bool forceSample)
        {
            if (bars.Count == 0) DiscoverTaskbars();
            if (bars.Count == 0) return;

            if (cfg.topTaskbarGuard)
                EnforceTopTaskbarClearance();

            // 实时感知 Windows 系统浅/深色主题切换：立刻重刷任务栏透明与前景色同步，防止卡死在旧主题
            IsSystemTaskbarLightTheme(out bool sysThemeChanged);
            if (sysThemeChanged)
            {
                currentTapThemeMode = -1;
                pendingTapThemeMode = -1;
                tapThemeSupported = true;
                forceSample = true;
                foreach (var bar in bars.Values)
                {
                    bar.LastSampleMs = 0;
                    bar.AccentClearedOnce = false;
                    if (IsWindow(bar.TaskbarHwnd))
                        ApplyAccent(bar.TaskbarHwnd, AccentState.ACCENT_ENABLE_TRANSPARENTGRADIENT, 2, 0x00000000);
                }
            }

            var maxWinByMonitor = new Dictionary<IntPtr, IntPtr>();
            var fullscreenMonitors = new HashSet<IntPtr>();
            int rectSz = Marshal.SizeOf(typeof(RECT));
            Native.EnumWindows((h, lp) =>
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                IntPtr mon = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
                if (mon == IntPtr.Zero) return true;
                bool zoomed = IsZoomed(h);
                if (zoomed)
                {
                    if (maxWinByMonitor.ContainsKey(mon) || fullscreenMonitors.Contains(mon)) return true;
                    if (IsIgnoredShellWindow(h)) return true;
                    GetWindowThreadProcessId(h, out uint zpid);
                    if (zpid == selfPid) return true;
                    if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int zc, sizeof(int)) == 0 && zc != 0) return true;
                    if (IsFullscreenCoveringMonitor(h, mon, rectSz, isZoomed: true))
                    {
                        fullscreenMonitors.Add(mon);
                        return true;
                    }
                    maxWinByMonitor[mon] = h;
                    return true;
                }

                // 同步检测无边框全屏游戏 / 全屏视频 / F11 浏览器（IsZoomed=false 但盖住整屏及任务栏），避免后台抓屏导致任务栏闪色
                if (!fullscreenMonitors.Contains(mon) && !maxWinByMonitor.ContainsKey(mon))
                {
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == selfPid) return true;
                    int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                    if ((ex & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT)) != 0) return true;
                    if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                    if (IsIgnoredShellWindow(h)) return true;
                    if (IsFullscreenCoveringMonitor(h, mon, rectSz, isZoomed: false))
                        fullscreenMonitors.Add(mon);
                }
                return true;
            }, IntPtr.Zero);

            long now = Environment.TickCount64;
            bool needAnim = false;

            foreach (var b in bars.Values)
            {
                if (fullscreenMonitors.Contains(b.Monitor))
                {
                    b.TargetMaximized = false;
                    b.MaxHwnd = IntPtr.Zero;
                    b.WaitingWindowLand = false;
                    b.PendingResampleMs = 0;
                    b.TargetProgress = 0f;
                    b.CurProgress = 0f;
                    b.Backdrop?.SetVisible(false);
                    continue;
                }

                bool hasMax = maxWinByMonitor.TryGetValue(b.Monitor, out IntPtr maxHwnd);
                bool stateChanged = hasMax != b.TargetMaximized;
                b.TargetMaximized = hasMax;
                b.MaxHwnd = hasMax ? maxHwnd : IntPtr.Zero;
                b.TargetProgress = hasMax ? 1.0f : 0.0f;
                b.TargetWindowAlpha = hasMax ? QueryWindowOpacity(maxHwnd) : 1.0f;

                if (stateChanged && hasMax)
                {
                    // 每次新进入最大化：无论是否见过该窗口，一律先等窗口完全最大化落位到接缝再起笔浸润！
                    b.WavePhase = (++waveSeed * 1.37f) % 6.283f;
                    b.WaveProfile = null;
                    b.PendingResampleMs = 0;
                    b.DesktopRefSampleMs = 0;

                    if (!b.HasDesktopRef)
                    {
                        TrySampleSeamStrip(b, b.WaitBaseStrip);
                    }
                    else
                    {
                        Buffer.BlockCopy(b.DesktopRefStrip, 0, b.WaitBaseStrip, 0, b.DesktopRefStrip.Length);
                    }
                    TrySampleSeamStrip(b, b.WaitLastStrip);
                    b.WaitStartMs = now;
                    b.WaitStableFrames = 0;
                    b.WaitingWindowLand = true;
                    needAnim = true;
                }
                else if (!hasMax)
                {
                    if (stateChanged)
                    {
                        b.WavePhase = (++waveSeed * 1.51f) % 6.283f;
                        b.WaveProfile = null;
                        // 窗口退出最大化动画结束后（+320ms）刷新一次桌面基线色带
                        b.DesktopRefSampleMs = now + 320;
                    }
                    else if (!b.HasDesktopRef && b.CurProgress <= 0.004f)
                    {
                        b.LastSampleMs = now;
                        SyncDesktopClearContrast(b, now, immediate: true);
                    }
                    else if (b.DesktopRefSampleMs > 0 && now >= b.DesktopRefSampleMs && b.CurProgress <= 0.004f)
                    {
                        b.DesktopRefSampleMs = 0;
                        b.LastSampleMs = now;
                        SyncDesktopClearContrast(b, now, immediate: true);
                    }
                    else if (b.HasDesktopRef && b.CurProgress <= 0.004f && (forceSample || now - b.LastSampleMs >= 1500))
                    {
                        b.LastSampleMs = now;
                        SyncDesktopClearContrast(b, now, immediate: false);
                    }
                    b.WaitingWindowLand = false;
                    b.PendingResampleMs = 0;
                }

                if (hasMax && !b.WaitingWindowLand && !stateChanged)
                {
                    string style = cfg.taskbarMaxStyle ?? "AdaptiveAcrylic";
                    bool adaptive = !string.Equals(style, "DarkAcrylic", StringComparison.OrdinalIgnoreCase);
                    bool gotStrip = false;

                    if (!adaptive)
                    {
                        FillSolidStrip(b.TempStrip, 24, 26, 32);
                        gotStrip = true;
                    }
                    else if (forceSample || now - b.LastSampleMs >= 180)
                    {
                        b.LastSampleMs = now;
                        gotStrip = TrySampleSeamStrip(b, b.TempStrip, b.DstStrip);
                        if (gotStrip && b.HasDesktopRef && b.TargetWindowAlpha < 0.99f)
                            UnblendStrip(b.TempStrip, b.DesktopRefStrip, b.TargetWindowAlpha);
                    }

                    if (gotStrip)
                    {
                        SyncTaskbarForegroundContrast(b, b.TempStrip, isDesktopClear: false, immediate: false);
                        CalcStripDiff(b.TempStrip, b.DstStrip, out int meanDiff, out int maxDiff);
                        if (b.CurProgress < 0.05f)
                        {
                            Buffer.BlockCopy(b.TempStrip, 0, b.PrevStrip, 0, b.TempStrip.Length);
                            Buffer.BlockCopy(b.TempStrip, 0, b.DstStrip, 0, b.TempStrip.Length);
                            b.ColorWave = 1.0f;
                        }
                        else if (meanDiff >= 18 || maxDiff >= 48)
                        {
                            // 切换到明显不同配色的应用/标签：触发标志性水彩颜料浸润覆盖波！
                            Buffer.BlockCopy(b.DstStrip, 0, b.PrevStrip, 0, b.DstStrip.Length);
                            Buffer.BlockCopy(b.TempStrip, 0, b.DstStrip, 0, b.TempStrip.Length);
                            b.ColorWave = 0.0f;
                            b.WavePhase = (++waveSeed * 1.73f) % 6.283f;
                            b.WaveProfile = null;
                            needAnim = true;
                        }
                        else if ((meanDiff >= 2 || maxDiff >= 6) && b.ColorWave >= 0.998f)
                        {
                            // 半透明/Mica/动态背景窗口细微色漂：无声平滑微距实时追色，零滞后、零突兀回跳！
                            for (int i = 0; i < b.DstStrip.Length; i++)
                            {
                                int cur = b.DstStrip[i];
                                int dst = b.TempStrip[i];
                                int step = (dst - cur) / 2;
                                if (step == 0 && dst != cur) step = dst > cur ? 1 : -1;
                                b.DstStrip[i] = (byte)(cur + step);
                                b.PrevStrip[i] = b.DstStrip[i];
                            }
                            if (b.CurProgress >= 0.995f) RenderInkBackdrop(b);
                        }
                    }
                }

                if (b.WaitingWindowLand || Math.Abs(b.CurProgress - b.TargetProgress) > 0.002f ||
                    Math.Abs(b.CurWindowAlpha - b.TargetWindowAlpha) > 0.004f || b.ColorWave < 0.998f)
                {
                    needAnim = true;
                }
                else if (hasMax && b.Backdrop != null && b.Backdrop.Visible)
                {
                    EnsureBackdropZOrder(b);
                }
            }

            if (needAnim && !animTimer.IsEnabled) animTimer.Start();
        }

        private void OnAnimTick(object sender, object e)
        {
            if (!active || disposed) { animTimer.Stop(); return; }
            long now = Environment.TickCount64;
            if (IsSecureDesktopActive())
            {
                secureDesktopCooldownUntilMs = now + 500;
                return;
            }
            if (now < secureDesktopCooldownUntilMs) return;

            bool anyMoving = false;
            foreach (var b in bars.Values)
            {
                // 等待窗口完全最大化落位到任务栏接缝再起笔浸润（杜绝窗口半路提前浸润 & 误采壁纸成伪毛玻璃！）
                if (b.WaitingWindowLand && b.TargetMaximized)
                {
                    long elapsed = now - b.WaitStartMs;
                    bool sampled = TrySampleSeamStrip(b, b.TempStrip);
                    bool landed = false;

                    if (sampled)
                    {
                        int changedZones = CountChangedZones(b.TempStrip, b.WaitBaseStrip, 10);
                        CalcStripDiff(b.TempStrip, b.WaitLastStrip, out int meanPrev, out int maxPrev);

                        // 连续两帧全宽像素静止（DWM 缩放/淡入动画彻底停止）
                        if (meanPrev <= 3 && maxPrev <= 10)
                            b.WaitStableFrames++;
                        else
                            b.WaitStableFrames = 0;

                        Buffer.BlockCopy(b.TempStrip, 0, b.WaitLastStrip, 0, b.TempStrip.Length);

                        // 条件 A：>=85% 屏幕宽度（>=82/96 分区）已覆盖为窗口顶栏且连续 2 帧静止 -> 窗口已严丝合缝落位！
                        // 条件 B：已过 Windows 标准放大动画时长（>=260ms）且连续 2 帧静止（兜底壁纸与窗口同色场景）
                        // 条件 C：硬超时 340ms 保底
                        if ((changedZones >= (StripZones * 85) / 100 && b.WaitStableFrames >= 2) ||
                            (elapsed >= 260 && b.WaitStableFrames >= 2) ||
                            elapsed >= 340)
                        {
                            landed = true;
                        }
                    }
                    else if (elapsed >= 280)
                    {
                        landed = true;
                    }

                    if (!landed)
                    {
                        anyMoving = true;
                        continue;
                    }

                    b.WaitingWindowLand = false;
                    b.CurWindowAlpha = b.TargetWindowAlpha;
                    string style0 = cfg.taskbarMaxStyle ?? "AdaptiveAcrylic";
                    bool adaptive0 = !string.Equals(style0, "DarkAcrylic", StringComparison.OrdinalIgnoreCase);
                    if (!adaptive0)
                    {
                        FillSolidStrip(b.PrevStrip, 24, 26, 32);
                        FillSolidStrip(b.DstStrip, 24, 26, 32);
                    }
                    else
                    {
                        Buffer.BlockCopy(b.WaitLastStrip, 0, b.PrevStrip, 0, b.WaitLastStrip.Length);
                        if (b.HasDesktopRef && b.TargetWindowAlpha < 0.99f)
                            UnblendStrip(b.PrevStrip, b.DesktopRefStrip, b.TargetWindowAlpha);
                        Buffer.BlockCopy(b.PrevStrip, 0, b.DstStrip, 0, b.PrevStrip.Length);
                    }
                    SyncTaskbarForegroundContrast(b, b.DstStrip, isDesktopClear: false, immediate: true);
                    b.ColorWave = 1.0f;
                    b.LastSampleMs = now;
                    b.PendingResampleMs = 0;
                }

                // 利落丝滑的浸润节奏：落位后 ~260ms 颜料顺势漫开，退场 ~210ms 向屏幕边缘褪去
                float pStep = b.TargetProgress > b.CurProgress ? 0.062f : 0.076f;
                float dp = b.TargetProgress - b.CurProgress;
                if (Math.Abs(dp) <= pStep) b.CurProgress = b.TargetProgress;
                else { b.CurProgress += Math.Sign(dp) * pStep; anyMoving = true; }

                // 平滑同步半透明最大化窗口的实时透明度（如 QQ 音乐调节窗口透明度或在半透明/实底窗口间切换）
                float da = b.TargetWindowAlpha - b.CurWindowAlpha;
                if (Math.Abs(da) <= 0.04f) b.CurWindowAlpha = b.TargetWindowAlpha;
                else { b.CurWindowAlpha += Math.Sign(da) * 0.04f; anyMoving = true; }

                // 切窗二次颜料浸润覆盖（~260ms）
                if (b.ColorWave < 1.0f)
                {
                    b.ColorWave = Math.Min(1.0f, b.ColorWave + 0.062f);
                    if (b.ColorWave < 1.0f) anyMoving = true;
                }

                RenderInkBackdrop(b);
            }

            if (!anyMoving) animTimer.Stop();
        }

        /// <summary>
        /// 核心视觉特效：水彩颜料浸润着色器（1/4 宽高速缓冲，单帧 < 0.2ms，100% 零色差接缝）：
        ///   · 紧贴窗口的接缝边 (v=0) 永远 100% 实色精确匹配窗口标题栏原色（彻底消灭色差接缝！）；
        ///   · 浸润前沿带有多频有机水彩渗透轮廓 + SmoothStep 柔和晕染边缘，从窗口接缝向任务栏外缘自然扩散；
        ///   · 切换不同配色应用时，新颜料以同样的水彩浸润波从窗口接缝向上漫延、温柔覆盖旧色！
        /// </summary>
        private void RenderInkBackdrop(BarState b)
        {
            if (b.Backdrop == null || !IsWindow(b.TaskbarHwnd)) return;

            float rawP = Math.Clamp(b.CurProgress, 0f, 1f);
            if (rawP <= 0.004f)
            {
                b.Backdrop.SetVisible(false);
                return;
            }

            int bw = b.BarRect.Right - b.BarRect.Left;
            int bh = b.BarRect.Bottom - b.BarRect.Top;
            if (bw < 100 || bh < 16) return;

            // 1/4 宽度渲染水彩浸润场，再高质量双线性柔化拉伸至任务栏，天然带有细腻水墨柔焦且耗时 < 0.2ms！
            int iw = Math.Clamp(bw / 4, 160, 640);
            int ih = Math.Clamp(bh, 16, 128);
            EnsureInkBuffer(b, iw, ih);

            // 利落 OutCubic 浸润曲线：起笔迅速自然、尾段温柔收拢
            float invP = 1f - rawP;
            float p = 1f - invP * invP * invP;
            float cwRaw = Math.Clamp(b.ColorWave, 0f, 1f);
            float invC = 1f - cwRaw;
            float cw = 1f - invC * invC * invC;

            // 退场方向：取消最大化时颜料从窗口接缝 (v=0) 脱离，顺势往屏幕外缘 (v=1) 褪去消散！
            bool recedingToEdge = !b.TargetMaximized;
            float exitE = SmoothStep01(1f - rawP); // 0 -> 1

            // 自适应模式跟随最大化窗口真实不透明度（普通窗 100% 实色零色差）；经典深邃模式由 taskbarMaxOpacity 控制透明度
            string barStyle = cfg.taskbarMaxStyle ?? "AdaptiveAcrylic";
            bool darkFixed = string.Equals(barStyle, "DarkAcrylic", StringComparison.OrdinalIgnoreCase);
            float seamGrad = darkFixed
                ? (float)Math.Clamp(cfg.taskbarMaxOpacity, 0.40, 1.0)
                : Math.Clamp(b.CurWindowAlpha, 0.25f, 1.0f);

            // 浸润前沿柔雾晕染带（宽而柔的水彩边缘，铺满时自然收束确保 100% 无残留）
            float mainFeather = 0.38f * (1f - 0.45f * p);
            float mainFrontBase = -0.26f + p * (1.36f + mainFeather);

            float exitFeather = 0.36f;
            float exitFrontBase = -0.26f + exitE * (1.36f + exitFeather);

            float waveFeather = 0.38f;
            float waveFrontBase = -0.26f + cw * (1.36f + waveFeather);
            bool blendingColor = cw < 0.999f;

            byte[] px = b.InkPixels;
            float[] prof = b.WaveProfile;
            int stride = iw * 4;

            // 将 48 分区水平色带线性插值到每列 x（支持左蓝右灰 Mica 渐变与侧栏双色，零接缝！）
            float[] cDstR = b.ColDstR, cDstG = b.ColDstG, cDstB = b.ColDstB;
            float[] cPrevR = b.ColPrevR, cPrevG = b.ColPrevG, cPrevB = b.ColPrevB;
            float maxZ = StripZones - 1;
            float invW = 1f / Math.Max(1, iw - 1);
            for (int x = 0; x < iw; x++)
            {
                float fz = x * invW * maxZ;
                int z0 = (int)fz;
                int z1 = z0 < StripZones - 1 ? z0 + 1 : z0;
                float t = fz - z0;
                int i0 = z0 * 3, i1 = z1 * 3;
                cDstR[x] = b.DstStrip[i0] + (b.DstStrip[i1] - b.DstStrip[i0]) * t;
                cDstG[x] = b.DstStrip[i0 + 1] + (b.DstStrip[i1 + 1] - b.DstStrip[i0 + 1]) * t;
                cDstB[x] = b.DstStrip[i0 + 2] + (b.DstStrip[i1 + 2] - b.DstStrip[i0 + 2]) * t;
                if (blendingColor)
                {
                    cPrevR[x] = b.PrevStrip[i0] + (b.PrevStrip[i1] - b.PrevStrip[i0]) * t;
                    cPrevG[x] = b.PrevStrip[i0 + 1] + (b.PrevStrip[i1 + 1] - b.PrevStrip[i0 + 1]) * t;
                    cPrevB[x] = b.PrevStrip[i0 + 2] + (b.PrevStrip[i1 + 2] - b.PrevStrip[i0 + 2]) * t;
                }
            }

            for (int y = 0; y < ih; y++)
            {
                // 关键方向：v = 0 永远是紧贴最大化窗口的接缝边，v = 1 是任务栏最外缘（屏幕边）！
                // 顶部任务栏：底部 (y=ih-1) 贴窗口 -> 进场从下往上浸润，退场也从下往上顺势褪出屏幕顶边！
                // 底部任务栏：顶部 (y=0)    贴窗口 -> 进场从上往下浸润，退场也从上往下顺势褪出屏幕底边！
                float v = b.IsTopBar
                    ? (ih - 1 - y) / (float)Math.Max(1, ih - 1)
                    : y / (float)Math.Max(1, ih - 1);

                int row = y * stride;

                for (int x = 0; x < iw; x++)
                {
                    float waveOffset = prof[x]; // [-0.25, +0.25] 有机毛细渗透前沿偏移

                    float inkAlpha;
                    if (recedingToEdge)
                    {
                        // 退场：透明波浪从窗口接缝 (v=0) 推向屏幕边缘 (v=1)，残余颜料顺势往屏幕边缘褪散
                        float eFront = exitFrontBase + waveOffset * (1f - exitE * 0.65f);
                        inkAlpha = 1.0f - SmoothStep01((eFront - v) / exitFeather);
                    }
                    else if (p >= 0.998f)
                    {
                        inkAlpha = 1.0f;
                    }
                    else
                    {
                        // 进场：颜料从窗口接缝 (v=0) 向屏幕边缘 (v=1) 浸润漫延
                        float front = mainFrontBase + waveOffset * (1f - p * 0.72f);
                        inkAlpha = SmoothStep01((front - v) / Math.Max(0.08f, mainFeather));
                    }

                    // 切窗新颜料浸润覆盖旧色（每一列独立沿用窗口对应位置真实色！）
                    float r = cDstR[x], g = cDstG[x], bl = cDstB[x];
                    if (blendingColor)
                    {
                        float cFront = waveFrontBase + waveOffset * (1f - cw * 0.72f);
                        float mix = SmoothStep01((cFront - v) / waveFeather);
                        r = cPrevR[x] + (r - cPrevR[x]) * mix;
                        g = cPrevG[x] + (g - cPrevG[x]) * mix;
                        bl = cPrevB[x] + (bl - cPrevB[x]) * mix;
                    }

                    // 严格保持任务栏底色与窗口真实采样色 100% 一致，不做任何阴影或亮度压暗兜底
                    float a = inkAlpha * seamGrad;
                    byte ba = (byte)Math.Clamp((int)Math.Round(a * 255f), 0, 255);
                    int o = row + x * 4;
                    // Format32bppPArgb 预乘 Alpha（BGRA）
                    px[o] = (byte)((bl * ba) / 255f);
                    px[o + 1] = (byte)((g * ba) / 255f);
                    px[o + 2] = (byte)((r * ba) / 255f);
                    px[o + 3] = ba;
                }
            }

            var bd = b.InkBmp.LockBits(new Rectangle(0, 0, iw, ih), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try { Marshal.Copy(px, 0, bd.Scan0, px.Length); }
            finally { b.InkBmp.UnlockBits(bd); }

            // 向窗口接缝侧延伸 1px，彻底遮盖 Win11 最大化窗口自身的 1px DWM 边框细线（采样点在 +3px 处不受影响）
            const int seamOverlap = 1;
            int outY = b.IsTopBar ? b.BarRect.Top : (b.BarRect.Top - seamOverlap);
            int outH = bh + seamOverlap;

            b.Backdrop.Render(b.BarRect.Left, outY, bw, outH, 1.0f, (gfx, cwOut, chOut) =>
            {
                gfx.InterpolationMode = InterpolationMode.HighQualityBilinear;
                gfx.PixelOffsetMode = PixelOffsetMode.Half;
                // 关键修复：必须传 WrapMode.TileFlipXY，否则 GDI+ 双线性插值会把底图四周 1px 与透明黑混合，在亮色应用上留出一条灰色细横线！
                gfx.DrawImage(b.InkBmp, new Rectangle(0, 0, cwOut, chOut), 0, 0, iw, ih, GraphicsUnit.Pixel, ClampWrapAttrs);
            });

            b.Backdrop.SetVisible(true);
            EnsureBackdropZOrder(b);
        }

        private static void EnsureInkBuffer(BarState b, int w, int h)
        {
            if (b.InkBmp == null || b.InkW != w || b.InkH != h)
            {
                b.InkBmp?.Dispose();
                b.InkBmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                b.InkPixels = new byte[w * h * 4];
                b.InkW = w;
                b.InkH = h;
                b.WaveProfile = null;
                b.ColPrevR = new float[w]; b.ColPrevG = new float[w]; b.ColPrevB = new float[w];
                b.ColDstR = new float[w]; b.ColDstG = new float[w]; b.ColDstB = new float[w];
            }

            if (b.WaveProfile == null || b.WaveProfile.Length != w)
            {
                b.WaveProfile = new float[w];
                float ph = b.WavePhase;
                for (int x = 0; x < w; x++)
                {
                    float u = x / (float)Math.Max(1, w - 1);
                    // 4 频有机毛细渗透波：模拟水彩颜料在纸纤维中参差不齐的自然漫延前沿（总幅约 ±0.25）
                    float dome = 0.09f * (float)Math.Sin(Math.PI * u) - 0.045f;
                    float w1 = 0.095f * (float)Math.Sin(Math.PI * 3.0 * u + ph);
                    float w2 = 0.062f * (float)Math.Sin(Math.PI * 7.0 * u - ph * 1.4f);
                    float w3 = 0.036f * (float)Math.Sin(Math.PI * 15.0 * u + ph * 0.7f);
                    float w4 = 0.018f * (float)Math.Sin(Math.PI * 29.0 * u - ph * 2.1f);
                    b.WaveProfile[x] = Math.Clamp(dome + w1 + w2 + w3 + w4, -0.25f, 0.25f);
                }
            }
        }

        private static float SmoothStep01(float x)
        {
            if (x <= 0f) return 0f;
            if (x >= 1f) return 1f;
            return x * x * (3f - 2f * x);
        }

        private static void EnsureBackdropZOrder(BarState b)
        {
            if (b.Backdrop == null || b.Backdrop.Handle == IntPtr.Zero || !IsWindow(b.TaskbarHwnd)) return;
            Native.SetWindowPos(
                b.Backdrop.Handle,
                b.TaskbarHwnd,
                0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOREDRAW);
        }

        private static void EnsureTransparentAccent(IntPtr hwnd, BarState st)
        {
            if (st.AccentClearedOnce)
            {
                try
                {
                    var policy = new AccentPolicy();
                    int size = Marshal.SizeOf(typeof(AccentPolicy));
                    IntPtr ptr = Marshal.AllocHGlobal(size);
                    try
                    {
                        Marshal.StructureToPtr(policy, ptr, false);
                        var data = new WindowCompositionAttributeData { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
                        if (GetWindowCompositionAttribute(hwnd, ref data) != 0)
                        {
                            policy = Marshal.PtrToStructure<AccentPolicy>(ptr);
                            if (policy.AccentState == AccentState.ACCENT_ENABLE_TRANSPARENTGRADIENT && policy.GradientColor == 0)
                                return;
                        }
                    }
                    finally { Marshal.FreeHGlobal(ptr); }
                }
                catch { }
            }
            ApplyAccent(hwnd, AccentState.ACCENT_ENABLE_TRANSPARENTGRADIENT, 2, 0x00000000);
            st.AccentClearedOnce = true;
        }

        private static bool IsFullscreenCoveringMonitor(IntPtr h, IntPtr mon, int rectSz, bool isZoomed)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(mon, ref mi)) return false;

            int style = Native.GetWindowLong(h, Native.GWL_STYLE);
            bool hasCaption = (style & Native.WS_CAPTION) == Native.WS_CAPTION;
            // 带标准标题栏的普通最大化窗口走沉浸式状态栏逻辑，不算全屏独占
            if (isZoomed && hasCaption) return false;

            if (!Native.GetWindowRect(h, out RECT wr)) return false;
            RECT vis = wr;
            DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out vis, rectSz);

            return vis.Left <= mi.rcMonitor.Left + 2 &&
                   vis.Right >= mi.rcMonitor.Right - 2 &&
                   vis.Top <= mi.rcMonitor.Top + 2 &&
                   vis.Bottom >= mi.rcMonitor.Bottom - 2;
        }

        /// <summary>
        /// 桌面透明态（无最大化窗口）的任务栏前景色同步：
        ///   · 静态/纯色壁纸直接采样壁纸文件在任务栏 BarRect 区域的真实像素（按文件指纹缓存，0 屏幕污染、0 抖动），
        ///     彻底隔绝普通非最大化窗口、任务栏悬停缩略图、开始菜单/通知气泡及 TileDesk 底部组件导致的 1.6s 误闪烁；
        ///   · 动态壁纸（Wallpaper Engine / Lively 等挂载在 Progman/WorkerW 下的非 Explorer 大窗）才回退接缝采样，且仅在接缝未被普通窗/浮窗遮挡时经防抖更新。
        /// </summary>
        private void SyncDesktopClearContrast(BarState b, long now, bool immediate)
        {
            if (now - b.LastLiveWpCheckMs >= 3000 || b.LastLiveWpCheckMs == 0)
            {
                b.LastLiveWpCheckMs = now;
                b.CachedLiveWp = IsLiveWallpaperActive(b.Monitor);
            }

            if (!b.CachedLiveWp && TrySampleDesktopWallpaperBarStrip(b))
            {
                bool firstRef = !b.HasDesktopRef;
                Buffer.BlockCopy(b.WallpaperBarStrip, 0, b.DesktopRefStrip, 0, b.DesktopRefStrip.Length);
                b.HasDesktopRef = true;
                SyncTaskbarForegroundContrast(b, b.WallpaperBarStrip, isDesktopClear: true, immediate: immediate || firstRef);
                return;
            }

            if (IsSeamCoveredByNonMaxWindows(b)) return;
            if (TrySampleSeamStrip(b, b.DesktopRefStrip))
            {
                b.HasDesktopRef = true;
                SyncTaskbarForegroundContrast(b, b.DesktopRefStrip, isDesktopClear: true, immediate: false);
            }
        }

        private bool IsLiveWallpaperActive(IntPtr monitor)
        {
            try
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfo(monitor, ref mi)) return false;
                int minW = (int)((mi.rcMonitor.Right - mi.rcMonitor.Left) * 0.70);
                int minH = (int)((mi.rcMonitor.Bottom - mi.rcMonitor.Top) * 0.70);

                IntPtr progman = FindWindowExW(IntPtr.Zero, IntPtr.Zero, "Progman", IntPtr.Zero);
                uint explorerPid = 0;
                if (progman != IntPtr.Zero) GetWindowThreadProcessId(progman, out explorerPid);

                bool HasForeignChild(IntPtr parent, int depth)
                {
                    if (parent == IntPtr.Zero || depth > 2) return false;
                    IntPtr child = IntPtr.Zero;
                    for (int i = 0; i < 32; i++)
                    {
                        child = FindWindowExW(parent, child, null, IntPtr.Zero);
                        if (child == IntPtr.Zero) break;
                        if (!IsWindowVisible(child)) continue;

                        GetWindowThreadProcessId(child, out uint cpid);
                        if (cpid != 0 && cpid != explorerPid && cpid != selfPid)
                        {
                            if (Native.GetWindowRect(child, out RECT r) &&
                                (r.Right - r.Left) >= minW && (r.Bottom - r.Top) >= minH &&
                                MonitorFromWindow(child, MONITOR_DEFAULTTONEAREST) == monitor)
                                return true;
                        }
                        if (HasForeignChild(child, depth + 1)) return true;
                    }
                    return false;
                }

                if (HasForeignChild(progman, 0)) return true;
                IntPtr ww = IntPtr.Zero;
                for (int i = 0; i < 32; i++)
                {
                    ww = FindWindowExW(IntPtr.Zero, ww, "WorkerW", IntPtr.Zero);
                    if (ww == IntPtr.Zero) break;
                    if (HasForeignChild(ww, 0)) return true;
                }
            }
            catch { }
            return false;
        }

        private bool IsSeamCoveredByNonMaxWindows(BarState b)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(b.Monitor, ref mi)) return true;
            int bw = b.BarRect.Right - b.BarRect.Left;
            if (bw < 100) return true;
            int sampleY = b.IsTopBar
                ? Math.Min(mi.rcMonitor.Bottom - 2, b.BarRect.Bottom + 2)
                : Math.Max(mi.rcMonitor.Top + 2, b.BarRect.Top - 2);

            int coveredPx = 0;
            Native.EnumWindows((h, lp) =>
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == selfPid) return true;
                if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                if ((ex & Native.WS_EX_TRANSPARENT) != 0) return true;
                if ((ex & Native.WS_EX_LAYERED) != 0 &&
                    GetLayeredWindowAttributes(h, out _, out byte la, out uint lf) &&
                    (lf & LWA_ALPHA) != 0 && la <= 8) return true;

                var sb = new System.Text.StringBuilder(64);
                Native.GetClassName(h, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" ||
                    cls == "TileDeskV5LayeredOverlay" || cls == "Progman" || cls == "WorkerW")
                    return true;

                if (!Native.GetWindowRect(h, out RECT rc)) return true;
                if (sampleY < rc.Top - 16 || sampleY > rc.Bottom + 16) return true;
                int l = Math.Max(b.BarRect.Left, rc.Left);
                int r = Math.Min(b.BarRect.Right, rc.Right);
                if (r > l) coveredPx += (r - l);
                return coveredPx < bw / 4;
            }, IntPtr.Zero);

            return coveredPx >= bw / 4;
        }

        private static bool TrySampleDesktopWallpaperBarStrip(BarState b)
        {
            try
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfo(b.Monitor, ref mi)) return false;
                int monW = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int monH = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                if (monW < 100 || monH < 100) return false;

                string regWp = null;
                try
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                    regWp = k?.GetValue("WallPaper") as string;
                }
                catch { }

                // 纯色桌面模式：直接读取 Control Panel\Colors\Background
                if (string.IsNullOrWhiteSpace(regWp))
                {
                    string bgStr = "0 0 0";
                    try
                    {
                        using var ck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
                        bgStr = ck?.GetValue("Background") as string ?? "0 0 0";
                    }
                    catch { }
                    string solidKey = "SOLID|" + bgStr;
                    if (b.HasWallpaperBarStrip && string.Equals(b.WallpaperCacheKey, solidKey, StringComparison.Ordinal))
                        return true;

                    byte r = 0, g = 0, bl = 0;
                    string[] parts = bgStr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3)
                    {
                        byte.TryParse(parts[0], out r);
                        byte.TryParse(parts[1], out g);
                        byte.TryParse(parts[2], out bl);
                    }
                    FillSolidStrip(b.WallpaperBarStrip, r, g, bl);
                    b.WallpaperCacheKey = solidKey;
                    b.HasWallpaperBarStrip = true;
                    return true;
                }

                string wpPath = Native.GetWallpaperPath();
                if (string.IsNullOrEmpty(wpPath) || !File.Exists(wpPath))
                    wpPath = File.Exists(regWp) ? regWp : null;
                if (string.IsNullOrEmpty(wpPath)) return false;

                var fi = new FileInfo(wpPath);
                string key = $"{wpPath}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{b.BarRect.Left},{b.BarRect.Top},{b.BarRect.Right},{b.BarRect.Bottom}|{mi.rcMonitor.Left},{mi.rcMonitor.Top},{monW}x{monH}";
                if (b.HasWallpaperBarStrip && string.Equals(b.WallpaperCacheKey, key, StringComparison.Ordinal))
                    return true;

                using var fs = new FileStream(wpPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var bmp = new Bitmap(fs);
                int imgW = bmp.Width, imgH = bmp.Height;
                if (imgW < 8 || imgH < 8) return false;

                // 按标准 Fill 居中裁剪将显示器坐标系映射回壁纸像素坐标（与屏幕同比例时退化为精确线性映射）
                double scale = Math.Max((double)monW / imgW, (double)monH / imgH);
                double drawW = imgW * scale;
                double drawH = imgH * scale;
                double offX = (monW - drawW) * 0.5;
                double offY = (monH - drawH) * 0.5;

                int barH = Math.Max(1, b.BarRect.Bottom - b.BarRect.Top);
                int[] ys = new int[3];
                for (int r = 0; r < 3; r++)
                {
                    double scrY = (b.BarRect.Top - mi.rcMonitor.Top) + barH * (0.25 + r * 0.25);
                    ys[r] = Math.Clamp((int)Math.Round((scrY - offY) / scale), 0, imgH - 1);
                }

                int minY = Math.Min(ys[0], Math.Min(ys[1], ys[2]));
                int maxY = Math.Max(ys[0], Math.Max(ys[1], ys[2]));
                int bandH = maxY - minY + 1;
                var lockRect = new Rectangle(0, minY, imgW, bandH);
                var bd = bmp.LockBits(lockRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int stride = bd.Stride;
                    byte[] band = new byte[stride * bandH];
                    Marshal.Copy(bd.Scan0, band, 0, band.Length);
                    int barW = Math.Max(1, b.BarRect.Right - b.BarRect.Left);
                    for (int z = 0; z < StripZones; z++)
                    {
                        double scrX = (b.BarRect.Left - mi.rcMonitor.Left) + (z + 0.5) * barW / StripZones;
                        int ix = Math.Clamp((int)Math.Round((scrX - offX) / scale), 0, imgW - 1);
                        int sumR = 0, sumG = 0, sumB = 0;
                        for (int r = 0; r < 3; r++)
                        {
                            int off = (ys[r] - minY) * stride + ix * 4;
                            sumB += band[off];
                            sumG += band[off + 1];
                            sumR += band[off + 2];
                        }
                        int o = z * 3;
                        b.WallpaperBarStrip[o] = (byte)(sumR / 3);
                        b.WallpaperBarStrip[o + 1] = (byte)(sumG / 3);
                        b.WallpaperBarStrip[o + 2] = (byte)(sumB / 3);
                    }
                }
                finally { bmp.UnlockBits(bd); }

                b.WallpaperCacheKey = key;
                b.HasWallpaperBarStrip = true;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void ApplyAccent(IntPtr hwnd, AccentState state, uint flags, uint abgr)
        {
            try
            {
                var policy = new AccentPolicy { AccentState = state, AccentFlags = flags, GradientColor = abgr };
                int size = Marshal.SizeOf(typeof(AccentPolicy));
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(policy, ptr, false);
                    var data = new WindowCompositionAttributeData { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
                    SetWindowCompositionAttribute(hwnd, ref data);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { }
        }

        /// <summary>
        /// 查询最大化窗口的真实透明度：优先读取 WS_EX_LAYERED 的 LWA_ALPHA（如 QQ 音乐/网易云/透明皮肤窗口），
        /// 其次检测 WCA_ACCENT_POLICY 透明渐变/亚克力透明度；普通不透明窗口返回 1.0f。
        /// </summary>
        private static float QueryWindowOpacity(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return 1.0f;
            try
            {
                int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                if ((ex & Native.WS_EX_LAYERED) != 0 &&
                    GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags) &&
                    (flags & LWA_ALPHA) != 0 && alpha >= 40 && alpha < 252)
                {
                    return alpha / 255f;
                }

                var policy = new AccentPolicy();
                int size = Marshal.SizeOf(typeof(AccentPolicy));
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(policy, ptr, false);
                    var data = new WindowCompositionAttributeData { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
                    if (GetWindowCompositionAttribute(hwnd, ref data) != 0)
                    {
                        policy = Marshal.PtrToStructure<AccentPolicy>(ptr);
                        int st = (int)policy.AccentState;
                        if (st == 2 || st == 4) // TRANSPARENTGRADIENT / ACRYLICBLURBEHIND
                        {
                            byte a = (byte)((policy.GradientColor >> 24) & 0xFF);
                            if (a >= 40 && a < 252) return a / 255f;
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { }
            return 1.0f;
        }

        /// <summary>
        /// 反解半透明窗口真实自身色 C = (S - (1 - α) * W) / α，使任务栏以相同 α 叠在壁纸上时接缝严格零色差！
        /// </summary>
        private static void UnblendStrip(byte[] sampled, byte[] desktopRef, float alpha)
        {
            float a = Math.Clamp(alpha, 0.35f, 1.0f);
            float invA = 1.0f / a;
            float bgW = 1.0f - a;
            int len = Math.Min(sampled.Length, desktopRef.Length);
            for (int i = 0; i < len; i++)
            {
                float c = (sampled[i] - bgW * desktopRef[i]) * invA;
                sampled[i] = (byte)Math.Clamp((int)Math.Round(c), 0, 255);
            }
        }

        private static void FillSolidStrip(byte[] strip, byte r, byte g, byte b)
        {
            for (int i = 0; i < strip.Length; i += 3)
            {
                strip[i] = r; strip[i + 1] = g; strip[i + 2] = b;
            }
        }

        private static int CountChangedZones(byte[] a, byte[] b, int zoneThresh)
        {
            int count = 0;
            int n = Math.Min(a.Length, b.Length) / 3;
            for (int i = 0; i < n; i++)
            {
                int o = i * 3;
                int d = Math.Abs(a[o] - b[o]) + Math.Abs(a[o + 1] - b[o + 1]) + Math.Abs(a[o + 2] - b[o + 2]);
                if (d >= zoneThresh) count++;
            }
            return count;
        }

        private static void CalcStripDiff(byte[] a, byte[] b, out int meanDiff, out int maxDiff)
        {
            int sum = 0, mx = 0;
            int n = Math.Min(a.Length, b.Length) / 3;
            for (int i = 0; i < n; i++)
            {
                int o = i * 3;
                int d = Math.Abs(a[o] - b[o]) + Math.Abs(a[o + 1] - b[o + 1]) + Math.Abs(a[o + 2] - b[o + 2]);
                sum += d;
                if (d > mx) mx = d;
            }
            meanDiff = n > 0 ? sum / n : 0;
            maxDiff = mx;
        }

        /// <summary>
        /// 收集 Z 序位于当前最大化窗口之上、且可能连同投影遮挡接缝采样行的顶层浮窗（如系统托盘溢出面板、开始菜单、右键菜单、悬停预览、
        /// Win+Shift+S 截图/录屏浮条与 Xbox Game Bar 叠层），遇到全屏系统覆层（如截图暗色遮罩 / Game Bar 全屏面板）直接返回 fullFreeze=true 冻结采样！
        /// </summary>
        private static void CollectOccludingSpans(BarState b, int sampleY, int barW, List<(int L, int R)> spans, out bool fullFreeze)
        {
            spans.Clear();
            fullFreeze = false;
            IntPtr maxHwnd = b.MaxHwnd;
            bool hasMax = maxHwnd != IntPtr.Zero && IsWindow(maxHwnd);

            uint maxPid = 0;
            if (hasMax) GetWindowThreadProcessId(maxHwnd, out maxPid);
            int maxPopupW = (int)(barW * 0.75); // 普通浮窗（托盘/菜单/预览）远小于 75% 屏宽
            int fullOverlayW = (int)(barW * 0.65); // 系统截图遮罩 / Game Bar 全屏叠层宽度阈值
            const int padX = 26;
            const int padY = 30;
            bool freezeHit = false;

            Native.EnumWindows((h, lp) =>
            {
                if (hasMax && h == maxHwnd) return false; // 已到达最大化窗口本身，下面不会遮挡它
                if (!IsWindowVisible(h) || IsIconic(h)) return true;

                // 跳过系统隐藏/隐形 UWP 窗口（Cloaked）与近全透明占位窗口
                if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;
                int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                if ((ex & Native.WS_EX_LAYERED) != 0 &&
                    GetLayeredWindowAttributes(h, out _, out byte la, out uint lf) &&
                    (lf & LWA_ALPHA) != 0 && la <= 8)
                    return true;

                bool sysOverlay = IsSystemCaptureOrOverlayWindow(h, ex);

                // 普通穿透浮层跳过，但系统截图/录屏框/Game Bar 置顶监控小组件即使带 WS_EX_TRANSPARENT 视觉上仍遮挡像素，必须拦截！
                if (!sysOverlay && (ex & Native.WS_EX_TRANSPARENT) != 0) return true;

                if (!sysOverlay)
                {
                    if (!hasMax) return true; // 无最大化窗口时仅需检测全屏系统截图/Game Bar 覆层以防污染桌面参考色

                    // 注意：不能跳过 Windows.UI.Core.CoreWindow，因为开始菜单/快捷设置/通知中心浮窗就属于它（隐藏态已被 DWMWA_CLOAKED 过滤）
                    var sb = new System.Text.StringBuilder(64);
                    Native.GetClassName(h, sb, sb.Capacity);
                    string cls = sb.ToString();
                    if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" ||
                        cls == "TileDeskV5LayeredOverlay" || cls == "Progman" || cls == "WorkerW")
                        return true;
                }

                if (!Native.GetWindowRect(h, out RECT rc)) return true;
                int rw = rc.Right - rc.Left;
                int rh = rc.Bottom - rc.Top;
                if (rw < 12 || rh < 12) return true;
                if (rc.Right <= b.BarRect.Left || rc.Left >= b.BarRect.Right) return true;

                if (sysOverlay)
                {
                    // 全屏截图暗色遮罩 / Game Bar 全屏叠层跨过采样行：整条任务栏冻结取色，原色纹丝不动！
                    if (rw >= fullOverlayW && sampleY >= rc.Top - padY && sampleY <= rc.Bottom + padY)
                    {
                        freezeHit = true;
                        return false;
                    }
                    // 局部截图工具栏 / 录屏控制条 / Game Bar 悬浮小组件：按遮挡区段精确豁免
                    if (sampleY >= rc.Top - padY && sampleY <= rc.Bottom + padY)
                    {
                        spans.Add((rc.Left - padX, rc.Right + padX));
                    }
                    return true;
                }

                if (rw >= maxPopupW) return true;

                // 若同进程弹出的大面积子覆盖层（如 QQ 音乐全屏歌词页）覆盖超过半屏宽，它本身就是主视觉内容，不视为遮挡
                if (maxPid != 0 && rw >= barW / 2)
                {
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == maxPid) return true;
                }

                if (sampleY >= rc.Top - padY && sampleY <= rc.Bottom + padY)
                {
                    spans.Add((rc.Left - padX, rc.Right + padX));
                }
                return true;
            }, IntPtr.Zero);

            fullFreeze = freezeHit;
        }

        private static bool IsSpanOccluded(int screenX, List<(int L, int R)> spans)
        {
            for (int i = 0; i < spans.Count; i++)
            {
                var sp = spans[i];
                if (screenX >= sp.L && screenX <= sp.R) return true;
            }
            return false;
        }

        /// <summary>
        /// 全宽 96 分区紧贴接缝 +2px 中位采样（带 Z 序弹窗/托盘遮挡豁免 + 边缘保持平滑）：
        ///   · 复用 1 行 DIBSection + 单次 BitBlt，耗时 < 0.05ms；
        ///   · 自动忽略系统托盘溢出面板/菜单/浮窗及其阴影覆盖的区段，永不被染黑；
        ///   · 每分区 5 点中位剔除细线文字，96 分区细腻贴合毛玻璃/Mica 柔焦渐变，同时保留分栏锐边！
        /// </summary>
        private static bool TrySampleSeamStrip(BarState b, byte[] outRgb, byte[] fallbackRgb = null)
        {
            try
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfo(b.Monitor, ref mi)) return false;

                int bw = b.BarRect.Right - b.BarRect.Left;
                int monH = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                if (bw < 100 || monH < 200) return false;

                // 紧贴接缝第 2 像素（避开 1px 重叠区，贴近半透明/毛玻璃窗体最顶缘，色差最小！）
                int sampleY = b.IsTopBar
                    ? Math.Min(mi.rcMonitor.Bottom - 2, b.BarRect.Bottom + 2)
                    : Math.Max(mi.rcMonitor.Top + 2, b.BarRect.Top - 2);

                CollectOccludingSpans(b, sampleY, bw, b.OccludedSpans, out bool fullFreeze);
                if (fullFreeze) return false;
                bool checkOcclude = fallbackRgb != null && b.MaxHwnd != IntPtr.Zero;
                if (!checkOcclude) b.OccludedSpans.Clear();

                IntPtr sdc = Native.GetDC(IntPtr.Zero);
                if (sdc == IntPtr.Zero) return false;
                try
                {
                    if (b.StripRawW != bw || b.StripDc == IntPtr.Zero || b.StripBits == IntPtr.Zero)
                    {
                        b.ReleaseStripSampler();
                        var bi = new BITMAPINFOHEADER
                        {
                            biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                            biWidth = bw,
                            biHeight = -1,
                            biPlanes = 1,
                            biBitCount = 32
                        };
                        b.StripDib = CreateDIBSection(sdc, ref bi, 0, out b.StripBits, IntPtr.Zero, 0);
                        if (b.StripDib == IntPtr.Zero || b.StripBits == IntPtr.Zero) return false;
                        b.StripDc = CreateCompatibleDC(sdc);
                        if (b.StripDc == IntPtr.Zero) { b.ReleaseStripSampler(); return false; }
                        b.StripOld = SelectObject(b.StripDc, b.StripDib);
                        b.StripRawW = bw;
                        b.StripRawBgra = new byte[bw * 4];
                    }

                    if (!BitBlt(b.StripDc, 0, 0, bw, 1, sdc, b.BarRect.Left, sampleY, SRCCOPY))
                        return false;

                    Marshal.Copy(b.StripBits, b.StripRawBgra, 0, bw * 4);
                }
                finally
                {
                    Native.ReleaseDC(IntPtr.Zero, sdc);
                }

                byte[] raw = b.StripRawBgra;
                byte[] sr = b.SortR, sg = b.SortG, sb = b.SortB;
                int maxPx = bw - 5;
                int minPx = Math.Min(4, maxPx);
                int cleanZones = 0;

                // 检测鼠标是否停留在窗口顶栏（如关闭 × / 最大化 / 最小化按钮或标签页）以屏蔽局部悬停高亮溢色
                double sc = Native.GetWindowScale(b.TaskbarHwnd);
                bool cursorOnCaption = Native.GetCursorPos(out POINT curPt) &&
                    Math.Abs(curPt.Y - sampleY) <= (int)Math.Round(56 * sc) &&
                    curPt.X >= b.BarRect.Left && curPt.X <= b.BarRect.Right;
                int hoverHalfW = (int)Math.Round(56 * sc);

                int otherDiffSum = 0, otherCount = 0;
                for (int z = 0; z < StripZones; z++)
                {
                    double zx0 = z * (double)bw / StripZones;
                    double zx1 = (z + 1) * (double)bw / StripZones;
                    int centerScrX = b.BarRect.Left + (int)((zx0 + zx1) * 0.5);
                    int o = z * 3;

                    if (checkOcclude && b.OccludedSpans.Count > 0 && IsSpanOccluded(centerScrX, b.OccludedSpans))
                    {
                        outRgb[o] = fallbackRgb[o];
                        outRgb[o + 1] = fallbackRgb[o + 1];
                        outRgb[o + 2] = fallbackRgb[o + 2];
                        continue;
                    }

                    for (int k = 0; k < 5; k++)
                    {
                        int px = Math.Clamp((int)(zx0 + (k + 0.5) * (zx1 - zx0) / 5.0), minPx, maxPx);
                        int off = px * 4;
                        sb[k] = raw[off];
                        sg[k] = raw[off + 1];
                        sr[k] = raw[off + 2];
                    }
                    Array.Sort(sr); Array.Sort(sg); Array.Sort(sb);
                    outRgb[o] = sr[2];
                    outRgb[o + 1] = sg[2];
                    outRgb[o + 2] = sb[2];
                    cleanZones++;

                    if (fallbackRgb != null && (!cursorOnCaption || Math.Abs(centerScrX - curPt.X) > hoverHalfW))
                    {
                        otherDiffSum += Math.Abs(outRgb[o] - fallbackRgb[o]) +
                                        Math.Abs(outRgb[o + 1] - fallbackRgb[o + 1]) +
                                        Math.Abs(outRgb[o + 2] - fallbackRgb[o + 2]);
                        otherCount++;
                    }
                }

                if (checkOcclude && cleanZones == 0) return false;

                // 1) 局部悬停高亮防护：仅当顶栏其余区域未整体换色（otherMean < 12）时，冻结鼠标下方局部悬停变色（如 × 变红、按钮变灰）
                if (fallbackRgb != null && cursorOnCaption && otherCount > 0 && (otherDiffSum / otherCount) < 12)
                {
                    for (int z = 0; z < StripZones; z++)
                    {
                        double zx0 = z * (double)bw / StripZones;
                        double zx1 = (z + 1) * (double)bw / StripZones;
                        int centerScrX = b.BarRect.Left + (int)((zx0 + zx1) * 0.5);
                        if (Math.Abs(centerScrX - curPt.X) <= hoverHalfW)
                        {
                            int o = z * 3;
                            outRgb[o] = fallbackRgb[o];
                            outRgb[o + 1] = fallbackRgb[o + 1];
                            outRgb[o + 2] = fallbackRgb[o + 2];
                        }
                    }
                }

                // 2) 右上角窗口控制按钮区（— □ ×，最右 ~148dip）异色高亮兜底过滤：
                //    若最右侧按钮区相对左侧紧邻标题栏底色突兀跳变（diff >= 22，例如红底关闭键或灰底最大化键），自动沿用左侧真实标题栏底色！
                int btnSpanPx = (int)Math.Round(152 * sc);
                int btnZones = Math.Clamp((int)Math.Ceiling(btnSpanPx * (double)StripZones / bw), 2, StripZones / 4);
                int refZone = Math.Max(0, StripZones - 1 - btnZones);
                int ro = refZone * 3;
                for (int z = refZone + 1; z < StripZones; z++)
                {
                    int o = z * 3;
                    int diffRef = Math.Abs(outRgb[o] - outRgb[ro]) +
                                  Math.Abs(outRgb[o + 1] - outRgb[ro + 1]) +
                                  Math.Abs(outRgb[o + 2] - outRgb[ro + 2]);
                    if (diffRef >= 22)
                    {
                        outRgb[o] = outRgb[ro];
                        outRgb[o + 1] = outRgb[ro + 1];
                        outRgb[o + 2] = outRgb[ro + 2];
                    }
                }

                // 轻度边缘保持横向柔化：仅对相邻色差 < 16 的连续渐变区做 [1,2,1]/4 平滑，让毛玻璃/Mica 过渡丝滑无块感，同时保持侧栏锐边
                for (int z = 1; z < StripZones - 1; z++)
                {
                    int o = z * 3, l = o - 3, r = o + 3;
                    int dL = Math.Abs(outRgb[o] - outRgb[l]) + Math.Abs(outRgb[o + 1] - outRgb[l + 1]) + Math.Abs(outRgb[o + 2] - outRgb[l + 2]);
                    int dR = Math.Abs(outRgb[o] - outRgb[r]) + Math.Abs(outRgb[o + 1] - outRgb[r + 1]) + Math.Abs(outRgb[o + 2] - outRgb[r + 2]);
                    if (dL < 16 && dR < 16)
                    {
                        outRgb[o] = (byte)((outRgb[l] + outRgb[o] * 2 + outRgb[r] + 2) >> 2);
                        outRgb[o + 1] = (byte)((outRgb[l + 1] + outRgb[o + 1] * 2 + outRgb[r + 1] + 2) >> 2);
                        outRgb[o + 2] = (byte)((outRgb[l + 2] + outRgb[o + 2] * 2 + outRgb[r + 2] + 2) >> 2);
                    }
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 顶部任务栏防遮挡保护：自动检测被 Windows 顶栏工作区 Bug 塞进顶部任务栏下方（vis.Top &lt; workTop）的普通/最大化窗口，
        /// 精确按 DWM 可见边框向下推回任务栏下沿，自动跳过拖拽中、真全屏游戏/视频、浮窗弹窗，并对提权/顽固窗口防抖退避。
        /// </summary>
        private void EnforceTopTaskbarClearance()
        {
            // 用户正在按住左键拖拽/缩放窗口时绝不抢窗
            if (Native.KeyDown(Native.VK_LBUTTON)) return;

            Dictionary<IntPtr, BarState> topBars = null;
            foreach (var b in bars.Values)
            {
                if (b.IsTopBar && b.BarRect.Bottom > b.BarRect.Top && b.Monitor != IntPtr.Zero)
                {
                    topBars ??= new Dictionary<IntPtr, BarState>();
                    topBars[b.Monitor] = b;
                }
            }
            if (topBars == null) return;

            long now = Environment.TickCount64;
            int rectSz = Marshal.SizeOf(typeof(RECT));

            Native.EnumWindows((h, lp) =>
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == selfPid) return true;

                if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                if ((ex & (Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT)) != 0)
                    return true;

                if (IsIgnoredShellWindow(h)) return true;

                IntPtr mon = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
                if (!topBars.TryGetValue(mon, out var bar)) return true;

                if (!Native.GetWindowRect(h, out RECT winRect)) return true;
                int winW = winRect.Right - winRect.Left;
                int winH = winRect.Bottom - winRect.Top;
                if (winW < 160 || winH < 80) return true;

                RECT vis = winRect;
                DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out vis, rectSz);

                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfo(mon, ref mi)) return true;

                int workTop = Math.Max(mi.rcWork.Top, bar.BarRect.Bottom);
                int workBottom = mi.rcWork.Bottom;

                // 仅处理可见顶边真正钻进顶部任务栏底下的窗口（排除故意拖到上方副屏的窗口）
                if (vis.Top >= workTop - 2 || vis.Top < mi.rcMonitor.Top - 24)
                {
                    topGuardState.Remove(h);
                    return true;
                }

                // 跳过真全屏游戏 / F11 浏览器 / 全屏视频（铺满整块物理屏且非普通带标题栏最大化窗）
                int style = Native.GetWindowLong(h, Native.GWL_STYLE);
                bool hasCaption = (style & Native.WS_CAPTION) == Native.WS_CAPTION;
                bool zoomed = IsZoomed(h);
                bool coversFullMonitor =
                    vis.Left <= mi.rcMonitor.Left + 2 &&
                    vis.Right >= mi.rcMonitor.Right - 2 &&
                    vis.Top <= mi.rcMonitor.Top + 2 &&
                    vis.Bottom >= mi.rcMonitor.Bottom - 2;
                if (coversFullMonitor && (!zoomed || !hasCaption)) return true;

                // 顽固窗口 / 管理员提权窗口（UIPI 拒绝跨权 Move）退避保护：连续推 3 次仍不挪位则静默 15 秒
                int attempts = 0;
                if (topGuardState.TryGetValue(h, out var st))
                {
                    long cooldown = st.Attempts >= 3 ? 15000 : 350;
                    if (now - st.LastPushMs < cooldown) return true;
                    attempts = st.Attempts >= 3 ? 0 : st.Attempts;
                }

                int delta = workTop - vis.Top;
                int newY = winRect.Top + delta;
                int visBottomAfter = vis.Bottom + delta;
                int newH = visBottomAfter > workBottom
                    ? Math.Max(140, winH - (visBottomAfter - workBottom))
                    : winH;

                uint flags = Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS |
                             (newH == winH ? Native.SWP_NOSIZE : 0u);
                Native.SetWindowPos(h, IntPtr.Zero, winRect.Left, newY, winW, newH, flags);
                topGuardState[h] = (now, attempts + 1);
                return true;
            }, IntPtr.Zero);
        }

        private static string GetProcessBaseName(IntPtr hwnd)
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            if (ProcNameCache.TryGetValue(pid, out string cached)) return cached;

            string name = "";
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc != IntPtr.Zero)
            {
                try
                {
                    var sb = new System.Text.StringBuilder(260);
                    uint sz = (uint)sb.Capacity;
                    if (QueryFullProcessImageNameW(hProc, 0, sb, ref sz) && sz > 0)
                        name = Path.GetFileNameWithoutExtension(sb.ToString());
                }
                catch { }
                finally { CloseHandle(hProc); }
            }

            if (ProcNameCache.Count > 128) ProcNameCache.Clear();
            ProcNameCache[pid] = name;
            return name;
        }

        /// <summary>
        /// 识别 Win+Shift+S 截图/录屏覆层（ScreenClippingHost / SnippingTool 置顶无边框覆层）与
        /// Xbox Game Bar（GameBar / GameBarElevatedFT / GameBarFTServer）及常见置顶截图浮层，
        /// 既防止误判为最大化窗口，也在取色采样时自动冻结或跳过。
        /// </summary>
        private static bool IsSystemCaptureOrOverlayWindow(IntPtr h, int exStyle)
        {
            bool isTopMost = (exStyle & Native.WS_EX_TOPMOST) != 0;
            int style = Native.GetWindowLong(h, Native.GWL_STYLE);
            bool hasCaption = (style & Native.WS_CAPTION) == Native.WS_CAPTION;
            // 普通带标题栏且非置顶的应用窗口（包括正常最大化查看的“截图工具”编辑窗）直接快速放行，零进程查询开销
            if (!isTopMost && hasCaption) return false;

            string proc = GetProcessBaseName(h);
            if (string.IsNullOrEmpty(proc)) return false;

            if (string.Equals(proc, "ScreenClippingHost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(proc, "SnippingTool", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(proc, "GameBar", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(proc, "GameBarElevatedFT", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(proc, "GameBarFTServer", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(proc, "Snipaste", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(proc, "PixPin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(proc, "ShareX", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private static bool IsIgnoredShellWindow(IntPtr h)
        {
            var sb = new System.Text.StringBuilder(128);
            Native.GetClassName(h, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                cls == "Shell_SecondaryTrayWnd" || cls == "Windows.UI.Core.CoreWindow" ||
                cls == "TileDeskV5LayeredOverlay")
                return true;

            int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
            return IsSystemCaptureOrOverlayWindow(h, ex);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            animTimer.Stop();
            scanTimer.Stop();
            animTimer.Tick -= OnAnimTick;
            scanTimer.Tick -= OnScanTick;
            if (active) StopAndRestore();
            else
            {
                UninstallWinEventHooks();
                foreach (var b in bars.Values)
                    try { b.Dispose(); } catch { }
                bars.Clear();
            }
            topGuardState.Clear();
            ProcNameCache.Clear();
            try { tapHitEvent?.Dispose(); tapHitEvent = null; } catch { }
            try { tapReadyEvent?.Dispose(); tapReadyEvent = null; } catch { }
            try { tapStopEvent?.Dispose(); tapStopEvent = null; } catch { }
            try { tapRestoredEvent?.Dispose(); tapRestoredEvent = null; } catch { }
        }
    }
}
