using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT;
using WinRT.Interop;

namespace TileDesk
{
    internal readonly struct BackdropTileRect
    {
        public readonly int X, Y, Width, Height, CornerRadiusDip;
        public BackdropTileRect(int x, int y, int width, int height, int cornerRadiusDip)
        {
            X = x; Y = y; Width = width; Height = height; CornerRadiusDip = cornerRadiusDip;
        }
    }

    internal static class WucCompositorProvider
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DispatcherQueueOptions
        {
            public int dwSize;
            public int threadType;
            public int apartmentType;
        }

        [DllImport("CoreMessaging.dll")]
        private static extern int CreateDispatcherQueueController(
            DispatcherQueueOptions options,
            out IntPtr dispatcherQueueController);

        private static IntPtr wucDispatcherController;
        private static Windows.UI.Composition.Compositor sharedCompositor;

        public static Windows.UI.Composition.Compositor Get()
        {
            if (sharedCompositor != null) return sharedCompositor;
            if (Windows.System.DispatcherQueue.GetForCurrentThread() == null && wucDispatcherController == IntPtr.Zero)
            {
                var opt = new DispatcherQueueOptions
                {
                    dwSize = Marshal.SizeOf(typeof(DispatcherQueueOptions)),
                    threadType = 2,    // DQTYPE_THREAD_CURRENT
                    apartmentType = 2  // DQTAT_COM_STA
                };
                CreateDispatcherQueueController(opt, out wucDispatcherController);
            }
            sharedCompositor = new Windows.UI.Composition.Compositor();
            return sharedCompositor;
        }
    }

    /// <summary>
    /// 全透明硬件 GPU SystemBackdrop（空白像素 Alpha=0 直接透出底层真实静态/动态壁纸或原生材质宿主池）。
    /// </summary>
    internal sealed class TransparentBackdrop : SystemBackdrop
    {
        private Windows.UI.Composition.CompositionColorBrush brush;

        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
        {
            base.OnTargetConnected(connectedTarget, xamlRoot);
            try
            {
                var comp = WucCompositorProvider.Get();
                brush = comp.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
                connectedTarget.SystemBackdrop = brush;
            }
            catch (Exception ex)
            {
                Config.LogEvent("挂载 TransparentBackdrop 失败: " + ex.Message);
            }
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop connectedTarget)
        {
            try { connectedTarget.SystemBackdrop = null; } catch { }
            try { brush?.Dispose(); } catch { }
            brush = null;
            base.OnTargetDisconnected(connectedTarget);
        }
    }

    /// <summary>
    /// 亚克力性能模式（AcrylicPerformance）专用的零 WS_EX_LAYERED 原生 DWM 材质宿主池：
    ///   · 与设置窗口 100% 同源，直挂 Win11 官方 DesktopAcrylicController（Thin / Base + TintOpacity + LuminosityOpacity + TintColor）；
    ///   · 0 壁纸绘制、0 显存壁纸副本、原生支持动态/视频壁纸；
    ///   · 在默认的「经典亚克力（绘制壁纸）」模式下隐藏全部宿主窗，零额外窗口开销。
    /// </summary>
    internal sealed class DwmBackdropTilePool : IDisposable
    {
        private const uint SWP_HIDEWINDOW = 0x0080;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_DONOTROUND = 1;
        private const int DWMWCP_ROUND = 2;
        private const int DWMWCP_ROUNDSMALL = 3;

        [DllImport("user32.dll")]
        private static extern IntPtr BeginDeferWindowPos(int nNumWindows);

        [DllImport("user32.dll")]
        private static extern IntPtr DeferWindowPos(
            IntPtr hWinPosInfo, IntPtr hWnd, IntPtr hWndInsertAfter,
            int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool EndDeferWindowPos(IntPtr hWinPosInfo);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        private sealed class BackdropHostWindow : Window
        {
            public readonly IntPtr Hwnd;
            private AcrylicBackdropHandle nativeBackdrop;
            public int LastCornerPref = -1;
            public bool LastDarkMode = true;
            public bool IsShown;
            public int X, Y, W, H;

            public BackdropHostWindow()
            {
                Title = "TileDeskBackdropHost";
                Content = new Grid
                {
                    RequestedTheme = ElementTheme.Dark,
                    Background = new SolidColorBrush(Colors.Transparent),
                    IsHitTestVisible = false
                };

                Hwnd = WindowNative.GetWindowHandle(this);
                var appWin = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(Hwnd));
                if (appWin.Presenter is OverlappedPresenter p)
                {
                    p.SetBorderAndTitleBar(false, false);
                    p.IsResizable = false;
                    p.IsMinimizable = false;
                    p.IsMaximizable = false;
                }
                try { appWin.IsShownInSwitchers = false; } catch { }

                int style = Native.GetWindowLong(Hwnd, Native.GWL_STYLE);
                Native.SetWindowLong(Hwnd, Native.GWL_STYLE,
                    (style & ~(Native.WS_CAPTION | Native.WS_THICKFRAME | Native.WS_BORDER)) | Native.WS_POPUP);
                int ex = Native.GetWindowLong(Hwnd, Native.GWL_EXSTYLE);
                Native.SetWindowLong(Hwnd, Native.GWL_EXSTYLE,
                    (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT) & ~(Native.WS_EX_APPWINDOW | Native.WS_EX_LAYERED));

                Native.SetImmersiveDarkMode(Hwnd, true);
                Native.SetCornerPreference(Hwnd, DWMWCP_ROUND);
                Native.SetBorderColorNone(Hwnd);
                LastCornerPref = DWMWCP_ROUND;
            }

            public void ApplyMaterial(float lumOp, byte tintV, bool darkMode)
            {
                if (LastDarkMode != darkMode)
                {
                    LastDarkMode = darkMode;
                    Native.SetImmersiveDarkMode(Hwnd, darkMode);
                }

                // 在纯灰 TintColor 下，TintOpacity 随 Luminosity 柔和联动，拉「压光与通透度」时全程平滑从极清透到深邃厚重
                float tintOp = Math.Clamp(lumOp * 0.45f, 0f, 0.55f);
                if (nativeBackdrop != null)
                {
                    nativeBackdrop.UpdateParams(DesktopAcrylicKind.Thin, tintOp, lumOp, tintV, tintV, tintV);
                    return;
                }

                nativeBackdrop = AcrylicBackdropHandle.Attach(this, DesktopAcrylicKind.Thin, tintOp, lumOp, tintV, tintV, tintV);
            }

            public void SafeClose()
            {
                try { nativeBackdrop?.Dispose(); } catch { }
                nativeBackdrop = null;
                IsShown = false;
                try { Close(); } catch { }
            }
        }

        private readonly List<BackdropHostWindow> pool = new List<BackdropHostWindow>(16);
        private string mode = "Acrylic";
        private float luminosity = 0.62f;
        private byte tintV = 31;
        private bool loggedFirstActivation;
        private bool disposed;

        public string Mode => mode;
        public bool IsNativeBlurEnabled => string.Equals(mode, "AcrylicPerformance", StringComparison.Ordinal);

        public DwmBackdropTilePool(Config cfg)
        {
            mode = NormalizeMode(cfg.wallBackdropMode);
            ApplyParamValues(cfg);
        }

        public static string NormalizeMode(string value)
        {
            if (string.Equals(value, "AcrylicPerformance", StringComparison.OrdinalIgnoreCase)) return "AcrylicPerformance";
            return "Acrylic";
        }

        public static bool IsPerformanceMode(string value) =>
            string.Equals(NormalizeMode(value), "AcrylicPerformance", StringComparison.Ordinal);

        public static DesktopAcrylicKind ParseAcrylicKind(string value) =>
            string.Equals(value, "Base", StringComparison.OrdinalIgnoreCase)
                ? DesktopAcrylicKind.Base
                : DesktopAcrylicKind.Thin;

        public static double NormalizePerfCornerDip(double requestedDip)
        {
            if (requestedDip <= 1.0) return 0.0;
            if (requestedDip <= 6.0) return 4.0;
            return 8.0;
        }

        public static double EffectiveCornerDip(Config cfg)
        {
            if (!IsPerformanceMode(cfg.wallBackdropMode))
                return Math.Clamp(cfg.cornerRadius, 0, 32);
            return NormalizePerfCornerDip(cfg.perfCornerRadius);
        }

        public static int CornerPreferenceForDip(double requestedDip) =>
            requestedDip <= 1.0 ? DWMWCP_DONOTROUND : (requestedDip <= 6.0 ? DWMWCP_ROUNDSMALL : DWMWCP_ROUND);

        private void ApplyParamValues(Config cfg)
        {
            luminosity = (float)Math.Clamp(cfg.perfAcrylicLuminosity, 0.0, 0.95);
            tintV = (byte)Math.Clamp((int)Math.Round(cfg.perfAcrylicBrightness * 255.0), 8, 245);
        }

        public void ApplyConfig(Config cfg)
        {
            if (disposed) return;
            mode = NormalizeMode(cfg.wallBackdropMode);
            ApplyParamValues(cfg);

            if (!IsNativeBlurEnabled)
            {
                ReleasePool();
                return;
            }

            bool darkMode = tintV <= 155;
            for (int i = 0; i < pool.Count; i++)
                pool[i].ApplyMaterial(luminosity, tintV, darkMode);
        }

        private void ReleasePool()
        {
            if (pool.Count == 0) return;
            for (int i = 0; i < pool.Count; i++)
                try { pool[i].SafeClose(); } catch { }
            pool.Clear();
        }

        public void HideAll()
        {
            if (pool.Count == 0) return;
            for (int i = 0; i < pool.Count; i++)
            {
                if (pool[i].IsShown && pool[i].Hwnd != IntPtr.Zero)
                {
                    Native.SetWindowPos(pool[i].Hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | SWP_HIDEWINDOW);
                    pool[i].IsShown = false;
                }
            }
        }

        public void CollectVisibleHandles(List<IntPtr> output)
        {
            if (output == null) return;
            for (int i = 0; i < pool.Count; i++)
                if (pool[i].IsShown && pool[i].Hwnd != IntPtr.Zero)
                    output.Add(pool[i].Hwnd);
        }

        public void SyncRects(IntPtr wallHwnd, IReadOnlyList<BackdropTileRect> rects)
        {
            if (disposed) return;
            if (!IsNativeBlurEnabled || rects == null || rects.Count == 0)
            {
                HideAll();
                return;
            }

            int needed = rects.Count;
            bool darkMode = tintV <= 155;
            while (pool.Count < needed)
            {
                try
                {
                    var host = new BackdropHostWindow();
                    host.ApplyMaterial(luminosity, tintV, darkMode);
                    pool.Add(host);
                    if (!loggedFirstActivation)
                    {
                        loggedFirstActivation = true;
                        Config.LogEvent($"DwmBackdropTilePool(AcrylicPerformance) Win11 原生 DesktopAcrylic(lum={luminosity:0.##}, tintV={tintV}) 已激活");
                    }
                }
                catch (Exception ex)
                {
                    Config.LogEvent($"创建 WinUI3 材质宿主失败: {ex.Message}");
                    break;
                }
            }

            int count = Math.Min(needed, pool.Count);
            bool anyNewlyShown = false;

            IntPtr hdwp = BeginDeferWindowPos(pool.Count);
            IntPtr prevAfter = wallHwnd;

            for (int i = 0; i < count; i++)
            {
                BackdropHostWindow slot = pool[i];
                BackdropTileRect r = rects[i];

                int cornerPref = CornerPreferenceForDip(r.CornerRadiusDip);
                if (slot.LastCornerPref != cornerPref)
                {
                    slot.LastCornerPref = cornerPref;
                    int cp = cornerPref;
                    DwmSetWindowAttribute(slot.Hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cp, sizeof(int));
                }

                uint flags = Native.SWP_NOACTIVATE;
                if (!slot.IsShown)
                {
                    flags |= Native.SWP_SHOWWINDOW;
                    anyNewlyShown = true;
                }
                else
                {
                    flags |= Native.SWP_NOZORDER;
                }

                bool posChanged = !slot.IsShown || slot.X != r.X || slot.Y != r.Y || slot.W != r.Width || slot.H != r.Height;
                if (posChanged)
                {
                    slot.X = r.X; slot.Y = r.Y; slot.W = r.Width; slot.H = r.Height;
                    slot.IsShown = true;
                    if (hdwp != IntPtr.Zero)
                        hdwp = DeferWindowPos(hdwp, slot.Hwnd, prevAfter, r.X, r.Y, r.Width, r.Height, flags);
                    else
                        Native.SetWindowPos(slot.Hwnd, prevAfter, r.X, r.Y, r.Width, r.Height, flags);
                }
                prevAfter = slot.Hwnd;
            }

            for (int i = count; i < pool.Count; i++)
            {
                BackdropHostWindow slot = pool[i];
                if (!slot.IsShown) continue;
                slot.IsShown = false;
                uint hideFlags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | SWP_HIDEWINDOW;
                if (hdwp != IntPtr.Zero)
                    hdwp = DeferWindowPos(hdwp, slot.Hwnd, IntPtr.Zero, 0, 0, 0, 0, hideFlags);
                else
                    Native.SetWindowPos(slot.Hwnd, IntPtr.Zero, 0, 0, 0, 0, hideFlags);
            }

            if (hdwp != IntPtr.Zero) EndDeferWindowPos(hdwp);

            if (anyNewlyShown && wallHwnd != IntPtr.Zero)
            {
                IntPtr anchor = wallHwnd;
                uint zFlags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOREDRAW;
                for (int i = 0; i < count; i++)
                {
                    Native.SetWindowPos(pool[i].Hwnd, anchor, 0, 0, 0, 0, zFlags);
                    anchor = pool[i].Hwnd;
                }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            for (int i = 0; i < pool.Count; i++) pool[i].SafeClose();
            pool.Clear();
        }
    }

    /// <summary>
    /// 微软官方 DesktopAcrylicController 托管器（供设置窗口、右键菜单、AI 助手及亚克力性能模式宿主共享）。
    /// </summary>
    internal sealed class AcrylicBackdropHandle : IDisposable
    {
        public static void EnableTransparentWindow(Window window, IntPtr hwnd)
        {
            try { window.SystemBackdrop = new TransparentBackdrop(); } catch { }
            try
            {
                var margins = new Native.MARGINS(-1);
                Native.DwmExtendFrameIntoClientArea(hwnd, ref margins);
            }
            catch { }
        }

        private DesktopAcrylicController controller;
        private SystemBackdropConfiguration config;
        private Window hostWindow;

        public static AcrylicBackdropHandle Attach(
            Window window,
            DesktopAcrylicKind kind = DesktopAcrylicKind.Thin,
            float tintOpacity = 0.28f,
            float luminosityOpacity = 0.72f,
            byte tintR = 28, byte tintG = 28, byte tintB = 32)
        {
            var handle = new AcrylicBackdropHandle { hostWindow = window };
            if (!DesktopAcrylicController.IsSupported()) return handle;

            DesktopAcrylicController ctrl = null;
            try
            {
                var cfg = new SystemBackdropConfiguration
                {
                    IsInputActive = true,
                    Theme = tintR > 155 ? SystemBackdropTheme.Light : SystemBackdropTheme.Dark
                };

                ctrl = new DesktopAcrylicController
                {
                    Kind = kind,
                    TintColor = Windows.UI.Color.FromArgb(255, tintR, tintG, tintB),
                    TintOpacity = Math.Clamp(tintOpacity, 0f, 1f),
                    LuminosityOpacity = Math.Clamp(luminosityOpacity, 0f, 1f),
                    FallbackColor = Windows.UI.Color.FromArgb(255, tintR, tintG, tintB)
                };

                ctrl.AddSystemBackdropTarget(window.As<Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop>());
                ctrl.SetSystemBackdropConfiguration(cfg);

                handle.controller = ctrl;
                handle.config = cfg;
                window.Closed += handle.OnWindowClosed;
            }
            catch (Exception ex)
            {
                try { ctrl?.Dispose(); } catch { }
                Config.LogEvent("挂载 DesktopAcrylicController 失败: " + ex.Message);
            }
            return handle;
        }

        public void UpdateParams(DesktopAcrylicKind kind, float tintOpacity, float luminosityOpacity, byte r, byte g, byte b)
        {
            if (controller == null) return;
            try
            {
                if (controller.Kind != kind) controller.Kind = kind;
                controller.TintColor = Windows.UI.Color.FromArgb(255, r, g, b);
                controller.TintOpacity = Math.Clamp(tintOpacity, 0f, 1f);
                controller.LuminosityOpacity = Math.Clamp(luminosityOpacity, 0f, 1f);
                controller.FallbackColor = Windows.UI.Color.FromArgb(255, r, g, b);
                if (config != null)
                {
                    config.Theme = r > 155 ? SystemBackdropTheme.Light : SystemBackdropTheme.Dark;
                    controller.SetSystemBackdropConfiguration(config);
                }
            }
            catch { }
        }

        private void OnWindowClosed(object sender, WindowEventArgs args) => Dispose();

        public void Dispose()
        {
            if (hostWindow != null)
            {
                try { hostWindow.Closed -= OnWindowClosed; } catch { }
                hostWindow = null;
            }
            if (controller != null)
            {
                try { controller.Dispose(); } catch { }
                controller = null;
            }
            config = null;
        }
    }
}
