using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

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
    internal struct POINT
    {
        public int X, Y;
        public POINT(int x, int y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SIZE
    {
        public int cx, cy;
        public SIZE(int w, int h) { cx = w; cy = h; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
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
    /// TileDesk v5 精简 Win32 / DWM / Shell / 窗口子类化 P/Invoke 层（零 WinForms 依赖）。
    /// </summary>
    internal static class Native
    {
        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;
        public const int WS_CAPTION = 0x00C00000;
        public const int WS_THICKFRAME = 0x00040000;
        public const int WS_BORDER = 0x00800000;
        public const int WS_POPUP = unchecked((int)0x80000000);
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int WS_EX_TRANSPARENT = 0x00000020;
        public const int WS_EX_LAYERED = 0x00080000;
        public const int WS_EX_APPWINDOW = 0x00040000;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const uint LWA_ALPHA = 0x00000002;

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOREDRAW = 0x0008;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const uint SWP_SHOWWINDOW = 0x0040;

        public const int WM_SETTINGCHANGE = 0x001A;
        public const int WM_DISPLAYCHANGE = 0x007E;
        public const int WM_WINDOWPOSCHANGING = 0x0046;
        public const int WM_NCCALCSIZE = 0x0083;
        public const int WM_NCHITTEST = 0x0084;
        public const int WM_MOUSEACTIVATE = 0x0021;
        public const int WM_SYSCOMMAND = 0x0112;
        public const int SC_MINIMIZE = 0xF020;
        public const int HTTRANSPARENT = -1;
        public const int HTCLIENT = 1;
        public const int MA_NOACTIVATE = 3;

        public const uint GW_HWNDNEXT = 2;
        public const uint GW_HWNDPREV = 3;

        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_BOTTOM = new IntPtr(1);

        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
        public const int DWMWCP_DONOTROUND = 1;
        public const int DWMWCP_ROUND = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS
        {
            public IntPtr hwnd, hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MARGINS
        {
            public int Left, Right, Top, Bottom;
            public MARGINS(int all) { Left = Right = Top = Bottom = all; }
        }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        public delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        public static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

        [DllImport("comctl32.dll")]
        public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int idx);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int idx, IntPtr val);

        public static int GetWindowLong(IntPtr h, int idx) => unchecked((int)GetWindowLongPtr(h, idx).ToInt64());
        public static void SetWindowLong(IntPtr h, int idx, int val) => SetWindowLongPtr(h, idx, new IntPtr(val));

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT pt);

        [DllImport("user32.dll")]
        public static extern bool ScreenToClient(IntPtr hWnd, ref POINT pt);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);
        public static bool KeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        public const int VK_LBUTTON = 0x01;
        public const int VK_RBUTTON = 0x02;
        public const int VK_MBUTTON = 0x04;
        public const int VK_CONTROL = 0x11;

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hWnd);

        public static double GetWindowScale(IntPtr hwnd)
        {
            try
            {
                uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96;
                return dpi >= 48 ? dpi / 96.0 : 1.0;
            }
            catch { return 1.0; }
        }

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);
        public const int SM_CXSCREEN = 0;
        public const int SM_CYSCREEN = 1;

        public static Rectangle PrimaryScreenBounds()
        {
            int w = GetSystemMetrics(SM_CXSCREEN);
            int h = GetSystemMetrics(SM_CYSCREEN);
            return (w > 0 && h > 0) ? new Rectangle(0, 0, w, h) : new Rectangle(0, 0, 1920, 1080);
        }

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateEllipticRgn(int x1, int y1, int x2, int y2);

        [DllImport("gdi32.dll")]
        public static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);
        public const int RGN_OR = 2;

        [DllImport("user32.dll")]
        public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("user32.dll")]
        public static extern IntPtr SetCapture(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        public static bool IsPointCoveredByOtherApp(Point screenPt, uint selfPid)
        {
            try
            {
                IntPtr h = WindowFromPoint(new POINT(screenPt.X, screenPt.Y));
                if (h == IntPtr.Zero) return false;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == selfPid) return false;
                if (IsDesktopShellClass(h)) return false;
                IntPtr root = GetAncestor(h, 2);
                if (root != IntPtr.Zero && root != h && IsDesktopShellClass(root)) return false;
                return true;
            }
            catch { return false; }
        }

        private static bool IsDesktopShellClass(IntPtr h)
        {
            var sb = new StringBuilder(64);
            if (GetClassName(h, sb, sb.Capacity) <= 0) return false;
            string c = sb.ToString();
            return c == "Progman" || c == "WorkerW" || c == "SHELLDLL_DefView" || c == "SysListView32";
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out IntPtr result);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        public static bool QueryRecycleBin(out long count, out long bytes)
        {
            count = 0; bytes = 0;
            try
            {
                var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO)) };
                if (SHQueryRecycleBin(null, ref info) == 0) { count = info.i64NumItems; bytes = info.i64Size; return true; }
            }
            catch { }
            return false;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        public static int EmptyRecycleBin(IntPtr hwnd) => SHEmptyRecycleBin(hwnd, null, 0x0001 | 0x0002);

        [DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

        public static Rectangle PrimaryWorkingArea()
        {
            RECT r = new RECT();
            if (SystemParametersInfo(0x0030, 0, ref r, 0) && r.Width > 0 && r.Height > 0) // SPI_GETWORKAREA
                return new Rectangle(r.Left, r.Top, r.Width, r.Height);
            return new Rectangle(0, 0, 1920, 1040);
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern int GetObject(IntPtr hObj, int cbBuffer, out BITMAP bm);

        [DllImport("gdi32.dll")]
        public static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
            byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint uUsage);

        [DllImport("dwmapi.dll")]
        public static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int val, int cb);

        public static void SetCornerPreference(IntPtr hwnd, int pref)
        {
            try { DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, 4); } catch { }
        }

        public static void SetBorderColorNone(IntPtr hwnd)
        {
            try { int v = DWMWA_COLOR_NONE; DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref v, 4); } catch { }
        }

        public static void SetImmersiveDarkMode(IntPtr hwnd, bool dark)
        {
            try { int v = dark ? 1 : 0; DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref v, 4); } catch { }
        }

        // ---- 空闲检测 ----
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

        // ---- 桌面壳层枚举与壁纸路径 ----
        public static IntPtr[] FindDesktopShellWindows()
        {
            var list = new List<IntPtr>(4);
            IntPtr progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero) list.Add(progman);

            EnumWindows((top, lp) =>
            {
                if (top == progman) return true;
                if (FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                {
                    if (!list.Contains(top)) list.Add(top);
                    return true;
                }
                var sb = new StringBuilder(64);
                if (GetClassName(top, sb, sb.Capacity) > 0 && sb.ToString() == "WorkerW" && IsWindowVisible(top))
                {
                    if (GetWindowRect(top, out RECT r) && r.Width >= 400 && r.Height >= 300)
                        if (!list.Contains(top)) list.Add(top);
                }
                return true;
            }, IntPtr.Zero);
            return list.ToArray();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfoGetStr(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

        public static string GetWallpaperPath()
        {
            try
            {
                string transcoded = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
                if (System.IO.File.Exists(transcoded)) return transcoded;
            }
            catch { }
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
                {
                    string p = k?.GetValue("WallPaper") as string;
                    if (!string.IsNullOrEmpty(p) && System.IO.File.Exists(p)) return p;
                }
            }
            catch { }
            return null;
        }

        // ---- Shell 操作（图标/缩略图/打开/属性/回收站/移动）----
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        public static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc,
            ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHELLEXECUTEINFO
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            public string lpVerb, lpFile, lpParameters, lpDirectory;
            public int nShow;
            public IntPtr hInstApp, lpIDList;
            public string lpClass;
            public IntPtr hkeyClass;
            public uint dwHotKey;
            public IntPtr hIcon, hProcess;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO sei);

        public static void OpenFileOrFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            }
            catch { }
        }

        public static void ShowProperties(IntPtr hwnd, string path)
        {
            try
            {
                var sei = new SHELLEXECUTEINFO
                {
                    cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO)),
                    fMask = 0x0000000C, // SEE_MASK_INVOKEIDLIST
                    hwnd = hwnd,
                    lpVerb = "properties",
                    lpFile = path,
                    nShow = 1
                };
                ShellExecuteEx(ref sei);
            }
            catch { }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHParseDisplayName(string name, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint sfgaoOut);

        [DllImport("shell32.dll")]
        private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

        [DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr pv);

        public static void ShowInExplorer(string path)
        {
            IntPtr pidl = IntPtr.Zero;
            try
            {
                if (SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out _) == 0 && pidl != IntPtr.Zero)
                    SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
            }
            catch { }
            finally { if (pidl != IntPtr.Zero) CoTaskMemFree(pidl); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom, pTo;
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
                    fFlags = 0x0040 | 0x0010 | 0x0004 | 0x0400
                };
                return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
            }
            catch { return false; }
        }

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
                    fFlags = 0x0040 | 0x0010 | 0x0200
                };
                return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
            }
            catch { return false; }
        }
    }
}
