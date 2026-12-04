using System;
using System.IO;
using System.Threading;
using Microsoft.Win32;

namespace TileDesk
{
    /// <summary>原生桌面图标一键显隐与开机自启系统集成（零 WinForms 依赖）。</summary>
    internal static class SystemIntegration
    {
        private const string AdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "TileDesk";

        public static bool DesktopIconsHidden
        {
            get
            {
                bool? live = DesktopListViewVisible();
                if (live.HasValue) return !live.Value;
                try
                {
                    using var k = Registry.CurrentUser.OpenSubKey(AdvancedKey);
                    object v = k?.GetValue("HideIcons");
                    return v != null && Convert.ToInt32(v) != 0;
                }
                catch { return false; }
            }
        }

        private static IntPtr FindDefView()
        {
            IntPtr progman = Native.FindWindow("Progman", null);
            IntPtr defView = Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView == IntPtr.Zero)
            {
                Native.EnumWindows((top, lp) =>
                {
                    if (defView == IntPtr.Zero)
                        defView = Native.FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null);
                    return defView == IntPtr.Zero;
                }, IntPtr.Zero);
            }
            return defView;
        }

        private static bool? DesktopListViewVisible()
        {
            try
            {
                IntPtr defView = FindDefView();
                if (defView == IntPtr.Zero) return null;
                IntPtr lv = Native.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
                if (lv == IntPtr.Zero) return null;
                return Native.IsWindowVisible(lv);
            }
            catch { return null; }
        }

        public static bool SetDesktopIcons(bool hide)
        {
            if (DesktopIconsHidden == hide) return true;
            try
            {
                IntPtr defView = FindDefView();
                if (defView != IntPtr.Zero)
                    Native.SendMessageTimeout(defView, 0x0111, new IntPtr(0x7402), IntPtr.Zero, 0x0002, 500, out _);
            }
            catch { }

            for (int i = 0; i < 6 && DesktopIconsHidden != hide; i++) Thread.Sleep(45);

            if (DesktopIconsHidden != hide)
            {
                try
                {
                    using var k = Registry.CurrentUser.CreateSubKey(AdvancedKey);
                    k?.SetValue("HideIcons", hide ? 1 : 0, RegistryValueKind.DWord);
                }
                catch { return false; }
                Native.SendMessageTimeout(new IntPtr(0xFFFF), Native.WM_SETTINGCHANGE, IntPtr.Zero, IntPtr.Zero, 0x0002, 500, out _);
                for (int i = 0; i < 6 && DesktopIconsHidden != hide; i++) Thread.Sleep(45);
            }
            return DesktopIconsHidden == hide;
        }

        public static bool AutoStartEnabled
        {
            get
            {
                try
                {
                    using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                    object v = k?.GetValue(RunValue);
                    return v != null && v.ToString().IndexOf("TileDesk.exe", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                catch { return false; }
            }
        }

        public static void SetAutoStart(bool on)
        {
            try
            {
                string exe = Environment.ProcessPath ?? "";
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                if (k == null) return;
                if (on && !string.IsNullOrEmpty(exe)) k.SetValue(RunValue, "\"" + exe + "\"", RegistryValueKind.String);
                else k.DeleteValue(RunValue, false);
            }
            catch { }
        }
    }
}
