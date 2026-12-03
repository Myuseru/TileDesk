using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TileDesk
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SIZE
    {
        public int cx, cy;
        public SIZE(int w, int h) { cx = w; cy = h; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string lpVerb;
        public string lpFile;
        public string lpParameters;
        public string lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [Flags]
    internal enum SIIGBF : uint
    {
        RESIZETOFIT = 0x00,
        BIGGERSIZEOK = 0x01,
        MEMORYONLY = 0x02,
        ICONONLY = 0x04,
        THUMBNAILONLY = 0x08,
        INCACHEONLY = 0x10
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }

    /// <summary>
    /// 精简后的 Win32 / DWM / Shell P/Invoke 层。
    /// 已修复原版 OpenProcessToken 误用 Marshal.Release 导致句柄泄漏与完整性检测失败的致命 Bug。
    /// </summary>
    internal static class Native
    {
        public const int WH_MOUSE_LL = 14;
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        // ---- 窗口样式与消息 ----
        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;
        public const int WS_CHILD = 0x40000000;
        public const int WS_POPUP = unchecked((int)0x80000000);
        public const int WS_THICKFRAME = 0x00040000;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int WS_EX_TRANSPARENT = 0x00000020;
        public const int WS_EX_LAYERED = 0x00080000;
        public const int WS_EX_APPWINDOW = 0x00040000;
        public const int WS_EX_NOACTIVATE = 0x08000000;

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOREDRAW = 0x0008;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const uint SWP_SHOWWINDOW = 0x0040;
        public const uint SWP_NOOWNERZORDER = 0x0200;

        public const int WM_COMMAND = 0x0111;
        public const int WM_SYSCOMMAND = 0x0112;
        public const int SC_MINIMIZE = 0xF020;
        public const int WM_SETTINGCHANGE = 0x001A;
        public const int WM_MOUSEACTIVATE = 0x0021;
        public const int MA_NOACTIVATE = 3;
        public const int WM_WINDOWPOSCHANGING = 0x0046;
        public const uint WM_SPAWN_WORKER = 0x052C;
        public const uint SMTO_ABORTIFHUNG = 0x0002;
        public const uint GW_HWNDNEXT = 2;
        public const uint GW_HWNDPREV = 3;

        public static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int idx);

        [DllImport("user32.dll")]
        public static extern int SetWindowLong(IntPtr hWnd, int idx, int val);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
        private const uint GA_ROOT = 2;

        /// <summary>
        /// 判断屏幕某点是否真正被「第三方应用窗口」遮挡。
        /// 关键：WS_EX_TRANSPARENT 与 alpha=0 的分层窗口会被 WindowFromPoint 穿透到桌面底层
        /// （Progman / WorkerW / SHELLDLL_DefView / SysListView32），桌面本身位于本程序之下，绝不算遮挡！
        /// </summary>
        public static bool IsPointCoveredByOtherApp(Point screenPt, uint selfPid)
        {
            try
            {
                IntPtr h = WindowFromPoint(new POINT(screenPt.X, screenPt.Y));
                if (h == IntPtr.Zero) return false;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == selfPid) return false;

                if (IsDesktopShellWindow(h)) return false;
                IntPtr root = GetAncestor(h, GA_ROOT);
                if (root != IntPtr.Zero && root != h && IsDesktopShellWindow(root)) return false;
                return true;
            }
            catch { return false; }
        }

        private static bool IsDesktopShellWindow(IntPtr h)
        {
            var sb = new StringBuilder(64);
            if (GetClassName(h, sb, sb.Capacity) <= 0) return false;
            string cls = sb.ToString();
            return cls == "Progman" || cls == "WorkerW" || cls == "SHELLDLL_DefView" || cls == "SysListView32";
        }

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
        public const uint RDW_INVALIDATE = 0x0001;
        public const uint RDW_ALLCHILDREN = 0x0080;
        public const uint RDW_UPDATENOW = 0x0100;
        public const uint RDW_FRAME = 0x0400;

        /// <summary>绕过 Windows 前台锁，强制把指定窗口（如 WPF 菜单/设置页）提到前台激活，使 Win11 系统材质首帧生效。</summary>
        public static bool ForceForeground(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            try
            {
                if (GetForegroundWindow() == hWnd) return true;
                IntPtr fg = GetForegroundWindow();
                uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
                uint meTid = GetCurrentThreadId();
                bool attached = false;
                if (fgTid != 0 && fgTid != meTid)
                    attached = AttachThreadInput(meTid, fgTid, true);
                try
                {
                    BringWindowToTop(hWnd);
                    SetForegroundWindow(hWnd);
                }
                finally
                {
                    if (attached) AttachThreadInput(meTid, fgTid, false);
                }
                return GetForegroundWindow() == hWnd;
            }
            catch { return false; }
        }

        // ---- 鼠标 / 键盘 / 空闲 ----
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X, Y;
            public POINT(int x, int y) { X = x; Y = y; }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TRACKMOUSEEVENT
        {
            public int cbSize;
            public uint dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }
        public const uint TME_LEAVE = 0x00000002;

        [DllImport("user32.dll")]
        public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT pt);

        [DllImport("user32.dll")]
        public static extern bool ScreenToClient(IntPtr hWnd, ref POINT pt);

        [DllImport("user32.dll")]
        public static extern IntPtr SetCapture(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        public const int VK_LBUTTON = 0x01;
        public const int VK_RBUTTON = 0x02;
        public const int VK_CONTROL = 0x11;
        public const int VK_SHIFT = 0x10;

        /// <summary>物理按键实时状态（不依赖窗口焦点，永不改用 GetKeyState）。</summary>
        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        public static bool KeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        public static bool CtrlPressed => KeyDown(VK_CONTROL);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

        public static int SystemIdleMs()
        {
            try
            {
                var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
                if (!GetLastInputInfo(ref li)) return 0;
                uint diff = unchecked((uint)Environment.TickCount - li.dwTime);
                return diff > int.MaxValue ? int.MaxValue : (int)diff;
            }
            catch { return 0; }
        }

        // ---- 通知中心手势（异步不阻塞 UI 线程）----
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const ushort VK_LWIN = 0x5B;
        private const ushort VK_N = 0x4E;
        private const ushort VK_A = 0x41;

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] private long pad0;
            [FieldOffset(8)] private long pad1;
            [FieldOffset(16)] private long pad2;
            [FieldOffset(24)] private long pad3;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, INPUT[] inputs, int size);

        private static INPUT KeyInput(ushort vk, uint flags)
        {
            var inp = new INPUT { type = INPUT_KEYBOARD };
            inp.u.ki.wVk = vk;
            inp.u.ki.dwFlags = flags;
            return inp;
        }

        public static void OpenNotificationCenter()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    bool win11 = Environment.OSVersion.Version.Build >= 22000;
                    ushort key = win11 ? VK_N : VK_A;
                    int cb = Marshal.SizeOf(typeof(INPUT));
                    var down = new[] { KeyInput(VK_LWIN, 0), KeyInput(key, 0) };
                    var up = new[] { KeyInput(key, KEYEVENTF_KEYUP), KeyInput(VK_LWIN, KEYEVENTF_KEYUP) };
                    SendInput(2, down, cb);
                    Thread.Sleep(35);
                    SendInput(2, up, cb);
                }
                catch (Exception ex) { Config.Log("唤起通知中心失败: " + ex.Message); }
            });
        }

        // ---- 分层窗口 / GDI / 显示器刷新率 ----
        public const int ULW_ALPHA = 0x02;

        [StructLayout(LayoutKind.Sequential)]
        public struct UPDATELAYEREDWINDOWINFO
        {
            public int cbSize;
            public IntPtr hdcDst;
            public IntPtr pptDst;
            public IntPtr psize;
            public IntPtr hdcSrc;
            public IntPtr pptSrc;
            public int crKey;
            public IntPtr pblend;
            public int dwFlags;
            public IntPtr prcDirty;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindowIndirect(IntPtr hwnd, ref UPDATELAYEREDWINDOWINFO info);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage,
            out IntPtr bits, IntPtr section, uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr obj);

        [StructLayout(LayoutKind.Sequential)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        public const uint SRCCOPY = 0x00CC0020;
        public const uint BLACKNESS = 0x00000042;

        [DllImport("msimg32.dll", SetLastError = true)]
        public static extern bool AlphaBlend(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
            IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, BLENDFUNCTION blendFunction);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height,
            IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

        [DllImport("gdi32.dll")]
        public static extern int SaveDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern bool RestoreDC(IntPtr hdc, int nSavedDC);

        [DllImport("gdi32.dll")]
        public static extern int IntersectClipRect(IntPtr hdc, int left, int top, int right, int bottom);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);

        [DllImport("gdi32.dll")]
        public static extern int SelectClipRgn(IntPtr hdc, IntPtr hrgn);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern int GetDeviceCaps(IntPtr hdc, int nIndex);
        private const int LOGPIXELSX = 88;
        private const int VREFRESH = 116;

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        public static int GetWindowDpi(IntPtr hwnd)
        {
            if (hwnd != IntPtr.Zero)
            {
                try
                {
                    uint d = GetDpiForWindow(hwnd);
                    if (d >= 72 && d <= 768) return (int)d;
                }
                catch { }
            }
            IntPtr dc = GetDC(IntPtr.Zero);
            try
            {
                int d = GetDeviceCaps(dc, LOGPIXELSX);
                return (d >= 72 && d <= 768) ? d : 96;
            }
            finally { ReleaseDC(IntPtr.Zero, dc); }
        }

        /// <summary>获取主显示器刷新率（钳制在 60..120Hz，用于高刷屏顺滑物理动效且不浪费功耗）。</summary>
        public static int GetDisplayRefreshRate()
        {
            IntPtr dc = GetDC(IntPtr.Zero);
            try
            {
                int hz = GetDeviceCaps(dc, VREFRESH);
                if (hz < 50) return 60;
                if (hz > 120) return 120;
                return hz;
            }
            catch { return 60; }
            finally { ReleaseDC(IntPtr.Zero, dc); }
        }

        // ---- DWM / Win11 系统材质 ----
        [StructLayout(LayoutKind.Sequential)]
        public struct MARGINS
        {
            public int Left, Right, Top, Bottom;
            public MARGINS(int all) { Left = Right = Top = Bottom = all; }
        }

        [DllImport("dwmapi.dll")]
        public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

        [DllImport("dwmapi.dll")]
        public static extern int DwmFlush();

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        public const int DWMWCP_ROUND = 2;
        public const int DWMSBT_MAINWINDOW = 2;      // Mica
        public const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic
        public const int DWMSBT_TABBEDWINDOW = 4;    // Mica Alt

        public static bool SetImmersiveDarkMode(IntPtr hwnd, bool dark)
        {
            if (hwnd == IntPtr.Zero) return false;
            int v = dark ? 1 : 0;
            try
            {
                if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref v, 4) == 0) return true;
                return DwmSetWindowAttribute(hwnd, 19, ref v, 4) == 0;
            }
            catch { return false; }
        }

        public static bool SetCornerPreference(IntPtr hwnd, int pref)
        {
            if (hwnd == IntPtr.Zero) return false;
            try { return DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, 4) == 0; }
            catch { return false; }
        }

        public static bool SetBackdrop(IntPtr hwnd, int backdrop)
        {
            if (hwnd == IntPtr.Zero) return false;
            try { return DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, 4) == 0; }
            catch { return false; }
        }

        [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
        private static extern int SetPreferredAppMode(int mode);

        public static void EnableDarkMenus()
        {
            try { SetPreferredAppMode(1); } catch { }
        }

        // ---- Shell / 回收站 / 壁纸 / 完整性检测 ----
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        public static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc,
            ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO sei);

        private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
        private const uint SEE_MASK_FLAG_NO_UI = 0x00000400;

        public static int ShellExecuteOpen(IntPtr hwnd, string path)
        {
            var sei = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO)),
                fMask = SEE_MASK_FLAG_NO_UI,
                hwnd = hwnd,
                lpVerb = "open",
                lpFile = path,
                lpDirectory = null,
                nShow = 1
            };
            if (ShellExecuteEx(ref sei)) return 0;
            int err = Marshal.GetLastWin32Error();
            return err == 0 ? -1 : err;
        }

        public static bool ShowProperties(IntPtr hwnd, string path)
        {
            var sei = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO)),
                fMask = SEE_MASK_INVOKEIDLIST,
                hwnd = hwnd,
                lpVerb = "properties",
                lpFile = path,
                nShow = 1
            };
            return ShellExecuteEx(ref sei);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHParseDisplayName(string name, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint sfgaoOut);

        [DllImport("shell32.dll")]
        private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

        [DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr pv);

        public static int ShowInExplorer(string path)
        {
            IntPtr pidl = IntPtr.Zero;
            try
            {
                int hr = SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out _);
                if (hr != 0 || pidl == IntPtr.Zero) return hr != 0 ? hr : -1;
                return SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
            }
            catch (Exception ex) { Config.Log("打开资源管理器异常: " + ex.Message); return -1; }
            finally { if (pidl != IntPtr.Zero) CoTaskMemFree(pidl); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        public static bool SendToRecycleBin(IntPtr hwnd, string path)
        {
            try
            {
                var op = new SHFILEOPSTRUCT
                {
                    hwnd = hwnd,
                    wFunc = 0x0003, // FO_DELETE
                    pFrom = path + "\0\0",
                    fFlags = 0x0040 | 0x0010 | 0x0004 | 0x0400 // ALLOWUNDO | NOCONFIRMATION | SILENT | NOERRORUI
                };
                int r = SHFileOperation(ref op);
                return r == 0 && !op.fAnyOperationsAborted;
            }
            catch { return false; }
        }

        /// <summary>
        /// 通过 Windows Shell FO_MOVE 移动文件/文件夹（支持跨卷移动、公共桌面 UAC 提权与撤销栈）。
        /// </summary>
        public static bool ShellMove(IntPtr hwnd, string srcPath, string destPath)
        {
            try
            {
                var op = new SHFILEOPSTRUCT
                {
                    hwnd = hwnd,
                    wFunc = 0x0001, // FO_MOVE
                    pFrom = srcPath + "\0\0",
                    pTo = destPath + "\0\0",
                    fFlags = 0x0040 | 0x0010 | 0x0200 // ALLOWUNDO | NOCONFIRMATION | NOCONFIRMMKDIR
                };
                int r = SHFileOperation(ref op);
                return r == 0 && !op.fAnyOperationsAborted;
            }
            catch { return false; }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct SHQUERYRBINFO
        {
            public uint cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO info);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        public static bool QueryRecycleBin(out long items, out long bytes)
        {
            items = 0; bytes = 0;
            try
            {
                var info = new SHQUERYRBINFO { cbSize = (uint)Marshal.SizeOf(typeof(SHQUERYRBINFO)) };
                if (SHQueryRecycleBin(null, ref info) == 0)
                {
                    items = info.i64NumItems;
                    bytes = info.i64Size;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static int EmptyRecycleBin(IntPtr hwnd)
        {
            try { return SHEmptyRecycleBin(hwnd, null, 0x0001 | 0x0002); } // NOCONFIRMATION | NOPROGRESSUI
            catch { return -1; }
        }

        public static int OpenRecycleBin(IntPtr hwnd)
        {
            try
            {
                int rid = IntegrityRid();
                if (rid < 0 || rid >= 0x2000)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true });
                    return 0;
                }
            }
            catch { }
            try
            {
                Type t = Type.GetTypeFromProgID("Shell.Application");
                if (t != null)
                {
                    object sh = Activator.CreateInstance(t);
                    t.InvokeMember("Open", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { 10 });
                    return 0;
                }
            }
            catch { }
            return ShellExecuteOpen(hwnd, "shell:RecycleBinFolder");
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr buf, int len, out int retLen);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

        /// <summary>返回当前进程完整性级别 RID（0x1000=Low, 0x2000=Medium, 0x3000=High）。已修复 CloseHandle。</summary>
        public static int IntegrityRid()
        {
            IntPtr tok = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0008, out tok)) return -1;
                GetTokenInformation(tok, 25, IntPtr.Zero, 0, out int need);
                if (need <= 0) need = 128;
                buf = Marshal.AllocHGlobal(need);
                if (!GetTokenInformation(tok, 25, buf, need, out _)) return -1;
                IntPtr sid = Marshal.ReadIntPtr(buf);
                byte count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                if (count == 0) return -1;
                IntPtr sub = GetSidSubAuthority(sid, (uint)(count - 1));
                return Marshal.ReadInt32(sub);
            }
            catch { return -1; }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (tok != IntPtr.Zero) CloseHandle(tok);
            }
        }

        public static string DescribeEnvironment()
        {
            int rid = IntegrityRid();
            string il = rid < 0 ? "未知" : (rid < 0x2000 ? "Low(受限)" : (rid < 0x3000 ? "Medium" : "High(管理员)"));
            return $"OS={Environment.OSVersion.Version} x64={Environment.Is64BitProcess} IL={il} Refresh={GetDisplayRefreshRate()}Hz";
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

        public static string GetWallpaperPath()
        {
            try
            {
                var sb = new StringBuilder(512);
                if (SystemParametersInfo(0x0073, (uint)sb.Capacity, sb, 0))
                    return sb.ToString();
            }
            catch { }
            return null;
        }
    }
}
