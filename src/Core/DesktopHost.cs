using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TileDesk
{
    /// <summary>
    /// 桌面壁纸层探测：补全 Win11 24H2/26H2 下 Progman 子级 WorkerW 的探测逻辑。
    /// </summary>
    internal static class DesktopHost
    {
        private static string ClassOf(IntPtr h)
        {
            var sb = new StringBuilder(128);
            Native.GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        public static bool IsUsableHost(IntPtr h)
        {
            if (h == IntPtr.Zero || !Native.IsWindowVisible(h)) return false;
            if (!Native.GetWindowRect(h, out RECT r)) return false;
            Rectangle s = Screen.PrimaryScreen.Bounds;
            return r.Width >= s.Width / 2 && r.Height >= s.Height / 2;
        }

        private class HostScan
        {
            public IntPtr defViewHost;
            public IntPtr workerSibling;
            public IntPtr topWorker;
        }

        /// <summary>检测当前系统是否为 Win11 24H2/26H2 的 Raised Desktop 架构（Progman 直挂 SHELLDLL_DefView + 子 WorkerW）。</summary>
        public static bool IsWin11RaisedDesktop()
        {
            try
            {
                if (Environment.OSVersion.Version.Build >= 26100) return true;
                IntPtr progman = Native.FindWindow("Progman", null);
                if (progman != IntPtr.Zero &&
                    Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero &&
                    Native.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null) != IntPtr.Zero)
                    return true;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 枚举所有顶层桌面壳窗口（Progman、承载 SHELLDLL_DefView 的顶层宿主，以及任何全屏可见的顶层桌面 WorkerW）。
        /// 供 PlaceAboveDesktop 将它们全部压到磁贴墙下方，彻底杜绝发过 0x052C 后被顶层 WorkerW 盖住消失的问题！
        /// </summary>
        public static IntPtr[] FindDesktopShellWindows()
        {
            var list = new System.Collections.Generic.List<IntPtr>(4);
            IntPtr progman = Native.FindWindow("Progman", null);
            if (progman != IntPtr.Zero) list.Add(progman);

            Native.EnumWindows((top, lp) =>
            {
                if (top == progman) return true;
                bool hasDefView = Native.FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero;
                if (hasDefView)
                {
                    if (!list.Contains(top)) list.Add(top);
                    return true;
                }
                if (ClassOf(top) == "WorkerW" && IsUsableHost(top))
                {
                    if (!list.Contains(top)) list.Add(top);
                }
                return true;
            }, IntPtr.Zero);
            return list.ToArray();
        }

        public static IntPtr FindDesktopHost()
        {
            // Win11 24H2/26H2 的 Raised Desktop 架构中，Progman 子级 WorkerW 位于壁纸合成面之下，
            // 跨进程 WS_EX_LAYERED 子窗挂入其中会直接不可见，且发送 0x052C 会扰动桌面 Z 序；
            // 因此在 24H2+ 上不强行 SetParent，由调用方安全使用增强版桌面底层锚定！
            if (IsWin11RaisedDesktop())
            {
                Config.Log("检测到 Win11 24H2+ Raised Desktop 架构：跳过 WorkerW 子窗口挂载以避免分层窗口不可见");
                return IntPtr.Zero;
            }

            IntPtr progman = Native.FindWindow("Progman", null);
            var hs = ScanHosts(progman);

            if (!IsUsableHost(hs.workerSibling) && !IsUsableHost(hs.topWorker) && progman != IntPtr.Zero)
            {
                Native.SendMessageTimeout(progman, Native.WM_SPAWN_WORKER, IntPtr.Zero, IntPtr.Zero,
                    Native.SMTO_ABORTIFHUNG, 250, out _);
                Native.SendMessageTimeout(progman, Native.WM_SPAWN_WORKER, new IntPtr(0x0D), new IntPtr(0x01),
                    Native.SMTO_ABORTIFHUNG, 250, out _);
                hs = ScanHosts(progman);
            }

            Config.Log($"桌面层候选: defView=0x{hs.defViewHost.ToInt64():X} sibling=0x{hs.workerSibling.ToInt64():X} " +
                       $"top=0x{hs.topWorker.ToInt64():X} progman=0x{progman.ToInt64():X}");

            if (IsUsableHost(hs.workerSibling)) return hs.workerSibling;
            if (IsUsableHost(hs.topWorker)) return hs.topWorker;
            return IntPtr.Zero;
        }

        private static HostScan ScanHosts(IntPtr progman)
        {
            var hs = new HostScan();
            Native.EnumWindows((top, lp) =>
            {
                if (hs.defViewHost == IntPtr.Zero &&
                    Native.FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                {
                    hs.defViewHost = top;
                    IntPtr w = Native.FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
                    if (w != IntPtr.Zero) hs.workerSibling = w;
                }
                if (hs.topWorker == IntPtr.Zero && ClassOf(top) == "WorkerW" && IsUsableHost(top) &&
                    Native.FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero)
                    hs.topWorker = top;
                return true;
            }, IntPtr.Zero);
            return hs;
        }
    }

    /// <summary>
    /// 系统集成：原生桌面图标开关、开机自启、本机安装与卸载。
    /// </summary>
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
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(AdvancedKey))
                    {
                        object v = k?.GetValue("HideIcons");
                        return v != null && Convert.ToInt32(v) != 0;
                    }
                }
                catch { return false; }
            }
        }

        public static IntPtr FindDefView()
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
                {
                    // 用 SendMessageTimeout 防止 Explorer 无响应时卡死本进程
                    Native.SendMessageTimeout(defView, Native.WM_COMMAND, new IntPtr(0x7402), IntPtr.Zero,
                        Native.SMTO_ABORTIFHUNG, 500, out _);
                }
            }
            catch (Exception ex) { Config.Log("发送桌面图标切换命令失败: " + ex.Message); }

            for (int i = 0; i < 6 && DesktopIconsHidden != hide; i++) Thread.Sleep(45);

            if (DesktopIconsHidden != hide)
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(AdvancedKey))
                        k?.SetValue("HideIcons", hide ? 1 : 0, RegistryValueKind.DWord);
                }
                catch (Exception ex) { Config.Log("写入 HideIcons 失败: " + ex.Message); return false; }
                Native.SendMessageTimeout(new IntPtr(0xFFFF), Native.WM_SETTINGCHANGE, IntPtr.Zero,
                    IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 500, out _);
                for (int i = 0; i < 6 && DesktopIconsHidden != hide; i++) Thread.Sleep(45);
            }

            Config.Log($"设置桌面图标 {(hide ? "隐藏" : "显示")} => 当前={DesktopIconsHidden}");
            return DesktopIconsHidden == hide;
        }

        public static bool AutoStartEnabled
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    {
                        object v = k?.GetValue(RunValue);
                        return v != null && v.ToString().IndexOf("TileDesk.exe", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }
                catch { return false; }
            }
        }

        public static void SetAutoStart(bool on) => SetAutoStart(on, ExePath);

        public static void SetAutoStart(bool on, string exePath)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k == null) return;
                    if (on) k.SetValue(RunValue, "\"" + exePath + "\"", RegistryValueKind.String);
                    else k.DeleteValue(RunValue, false);
                }
                Config.Log($"开机自启 => {on} ({exePath})");
            }
            catch (Exception ex) { Config.Log("设置开机自启失败: " + ex.Message); }
        }

        public static string InstallDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "TileDesk");

        public static string InstalledExe => Path.Combine(InstallDir, "TileDesk.exe");

        public static string InstallSelf()
        {
            string target = InstalledExe;
            Directory.CreateDirectory(InstallDir);
            File.Copy(ExePath, target, true);
            SetAutoStart(true, target);
            Config.Log("已安装到 " + target);
            return target;
        }

        public static void UninstallSelf(bool removeData)
        {
            SetAutoStart(false);
            try { SetDesktopIcons(false); } catch { }

            string dir = InstallDir;
            bool selfInInstall = false;
            try
            {
                selfInInstall = string.Equals(Path.GetFullPath(ExePath), Path.GetFullPath(InstalledExe),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { }

            try
            {
                if (selfInInstall)
                {
                    Process.Start(new ProcessStartInfo("cmd.exe",
                        $"/c ping -n 3 127.0.0.1 >nul & rd /s /q \"{dir}\"")
                    { UseShellExecute = false, CreateNoWindow = true });
                }
                else if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception ex) { Config.Log("删除安装目录失败: " + ex.Message); }

            if (removeData) { try { Directory.Delete(Config.DataDir, true); } catch { } }
            Config.Log("已卸载（安装目录 " + dir + "）");
        }

        public static string ExePath
        {
            get
            {
                try
                {
                    string p = Assembly.GetEntryAssembly()?.Location;
                    return string.IsNullOrEmpty(p) ? Application.ExecutablePath : p;
                }
                catch { return Application.ExecutablePath; }
            }
        }
    }
}
