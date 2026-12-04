using System;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using WinRT;

namespace TileDesk
{
    /// <summary>
    /// 微软官方 DesktopAcrylicController 托管器：
    ///   · 显式锁定 IsInputActive = true，彻底根治 WS_EX_NOACTIVATE 或失焦窗口下 WinUI 3 默认 DesktopAcrylicBackdrop 退化成实心深灰 (#2C2C2C) 的问题！
    ///   · 直接使用与 Win11 26H2 原生菜单/开始菜单相同的 DWM GPU DesktopAcrylic 着色器（含 TintLuminosityOpacity）。
    /// </summary>
    internal sealed class AcrylicBackdropHandle : IDisposable
    {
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

            try
            {
                var cfg = new SystemBackdropConfiguration
                {
                    IsInputActive = true, // 关键：永不因失焦/NOACTIVATE 退化为纯色灰底！
                    Theme = SystemBackdropTheme.Dark
                };

                var ctrl = new DesktopAcrylicController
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
                Config.LogEvent("挂载 DesktopAcrylicController 失败: " + ex.Message);
            }
            return handle;
        }

        public void UpdateParams(DesktopAcrylicKind kind, float tintOpacity, float luminosityOpacity, byte r, byte g, byte b)
        {
            if (controller == null) return;
            try
            {
                controller.Kind = kind;
                controller.TintColor = Windows.UI.Color.FromArgb(255, r, g, b);
                controller.TintOpacity = Math.Clamp(tintOpacity, 0f, 1f);
                controller.LuminosityOpacity = Math.Clamp(luminosityOpacity, 0f, 1f);
                controller.FallbackColor = Windows.UI.Color.FromArgb(255, r, g, b);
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
