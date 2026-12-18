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

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);
        public static bool KeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        public const int VK_LBUTTON = 0x01;
        public const int VK_RBUTTON = 0x02;
        public const int VK_MBUTTON = 0x04;
        public const int VK_CONTROL = 0x11;

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public KEYBDINPUT ki;
            // 补齐联合体尺寸与 Win64 MOUSEINPUT (32 bytes) 对齐，防止 SendInput 因 cbSize 不符被拒绝
            [FieldOffset(24)] private long pad;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [ComImport, Guid("37C994E7-432B-4834-A2F7-DCE1F13B834B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITipInvocation
        {
            void Toggle(IntPtr hwnd);
        }

        [ComImport, Guid("5752238B-24F0-495A-82F1-2FD593056796"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFrameworkInputPane
        {
            int Advise(IntPtr pWindow, IntPtr pHandler, out uint pdwCookie);
            int AdviseWithHWND(IntPtr hwnd, IntPtr pHandler, out uint pdwCookie);
            int Unadvise(uint dwCookie);
            int Location(out RECT prcInputPaneScreenLocation);
        }

        private static long touchKeyboardGraceUntilTick;
        private static long lastTouchKbProbeTick;
        private static bool lastTouchKbVisible;
        private static IntPtr cachedTextInputHostHwnd;

        /// <summary>
        /// 温和激活独立弹窗（设置页/重命名框/图标选框/右键菜单）为前台窗口：
        /// 严格遵守 WinUI 3 官方建议，绝不使用 AttachThreadInput 或虚拟 Alt 键（会破坏 WinUI 3 InputSite 指针捕获导致全局鼠标点击失效）。
        /// </summary>
        public static void ActivatePopupWindow(IntPtr popupHwnd)
        {
            if (popupHwnd == IntPtr.Zero) return;
            try { SetForegroundWindow(popupHwnd); } catch { }
        }

        private static bool IsTextInputHostUncloaked()
        {
            const int DWMWA_CLOAKED = 14;
            try
            {
                if (cachedTextInputHostHwnd == IntPtr.Zero || !IsWindow(cachedTextInputHostHwnd))
                {
                    cachedTextInputHostHwnd = IntPtr.Zero;
                    var clsBuf = new StringBuilder(64);
                    var titleBuf = new StringBuilder(64);
                    EnumWindows((h, lp) =>
                    {
                        clsBuf.Clear();
                        if (GetClassName(h, clsBuf, clsBuf.Capacity) <= 0) return true;
                        if (!string.Equals(clsBuf.ToString(), "Windows.UI.Core.CoreWindow", StringComparison.Ordinal)) return true;
                        titleBuf.Clear();
                        if (GetWindowText(h, titleBuf, titleBuf.Capacity) <= 0) return true;
                        string title = titleBuf.ToString();
                        if (title.Contains("Windows 输入体验", StringComparison.Ordinal)
                            || title.Contains("Windows Input Experience", StringComparison.OrdinalIgnoreCase))
                        {
                            cachedTextInputHostHwnd = h;
                            return false;
                        }
                        return true;
                    }, IntPtr.Zero);
                }
                if (cachedTextInputHostHwnd != IntPtr.Zero && IsWindowVisible(cachedTextInputHostHwnd))
                {
                    if (DwmGetWindowAttribute(cachedTextInputHostHwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked == 0)
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>检测 Windows 11 原生触摸/手柄虚拟键盘当前是否显示（兼容停靠 IFrameworkInputPane 与浮动 TextInputHost DWM Cloak 状态，70ms 缓存，0 泄漏）。</summary>
        public static bool IsTouchKeyboardVisible(bool forceFresh = false)
        {
            long now = Environment.TickCount64;
            if (!forceFresh && now - lastTouchKbProbeTick < 70)
                return lastTouchKbVisible;

            lastTouchKbProbeTick = now;
            if (IsTextInputHostUncloaked())
            {
                lastTouchKbVisible = true;
                return true;
            }

            object paneObj = null;
            try
            {
                var clsid = new Guid("D5120AA3-46BA-44C5-822D-CA8092C1FC72"); // CLSID_FrameworkInputPane
                Type t = Type.GetTypeFromCLSID(clsid, throwOnError: false);
                if (t != null)
                {
                    paneObj = Activator.CreateInstance(t);
                    if (paneObj is IFrameworkInputPane pane && pane.Location(out RECT rc) == 0)
                    {
                        lastTouchKbVisible = (rc.Right - rc.Left) > 40 && (rc.Bottom - rc.Top) > 40;
                        return lastTouchKbVisible;
                    }
                }
            }
            catch { }
            finally
            {
                if (paneObj != null && Marshal.IsComObject(paneObj))
                    try { Marshal.FinalReleaseComObject(paneObj); } catch { }
            }
            lastTouchKbVisible = false;
            return false;
        }

        /// <summary>虚拟键盘正在显示，或刚在 300ms 内被主动唤起时返回 true，用于暂停 TileDesk 截获手柄。</summary>
        public static bool IsTouchKeyboardVisibleOrGrace()
        {
            if (Environment.TickCount64 < touchKeyboardGraceUntilTick) return true;
            return IsTouchKeyboardVisible(forceFresh: false);
        }

        /// <summary>
        /// 弹出 Windows 11 原生虚拟/手柄键盘（零句柄泄漏）：
        /// 先检测是否已真实显示避免二次 Toggle 误关闭；直接调用原生 ITipInvocation::Toggle(ownerHwnd)，失败则兜底 TabTip.exe。
        /// </summary>
        public static void ShowTouchKeyboard(IntPtr ownerHwnd)
        {
            touchKeyboardGraceUntilTick = Environment.TickCount64 + 300;
            if (IsTouchKeyboardVisible(forceFresh: true)) return;

            object tipObj = null;
            try
            {
                var clsid = new Guid("4CE576FA-83DC-4F88-951C-9D0782B4E376"); // CLSID_UIHostNoLaunch
                Type t = Type.GetTypeFromCLSID(clsid, throwOnError: false);
                if (t != null)
                {
                    tipObj = Activator.CreateInstance(t);
                    if (tipObj is ITipInvocation tip)
                    {
                        tip.Toggle(ownerHwnd != IntPtr.Zero ? ownerHwnd : GetDesktopWindow());
                        lastTouchKbProbeTick = 0;
                        return;
                    }
                }
            }
            catch { }
            finally
            {
                if (tipObj != null && Marshal.IsComObject(tipObj))
                    try { Marshal.FinalReleaseComObject(tipObj); } catch { }
            }

            try
            {
                string tabTip = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
                    @"microsoft shared\ink\TabTip.exe");
                if (System.IO.File.Exists(tabTip))
                {
                    using var _ = Process.Start(new ProcessStartInfo(tabTip) { UseShellExecute = true });
                    lastTouchKbProbeTick = 0;
                }
            }
            catch { }
        }

        /// <summary>向系统发送标准虚拟按键（纯栈/值类型，0 句柄分配），用于手柄辅助任务栏交接（Win+T / Tab / Shift+Tab / Esc）。</summary>
        public static void SendVirtualKey(ushort vk, bool withWin = false, bool withShift = false)
        {
            const uint INPUT_KEYBOARD = 1;
            const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
            const uint KEYEVENTF_KEYUP = 0x0002;
            const ushort VK_LWIN = 0x5B;
            const ushort VK_SHIFT = 0x10;
            uint vkExt = (vk == 0x25 || vk == 0x26 || vk == 0x27 || vk == 0x28 || vk == 0x5B || vk == 0x5D) ? KEYEVENTF_EXTENDEDKEY : 0u;
            try
            {
                int modCount = (withWin ? 1 : 0) + (withShift ? 1 : 0);
                var inputs = new INPUT[2 + modCount * 2];
                int n = 0;
                if (withWin) inputs[n++] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_LWIN, dwFlags = KEYEVENTF_EXTENDEDKEY } } };
                if (withShift) inputs[n++] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_SHIFT, dwFlags = 0 } } };
                inputs[n++] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, dwFlags = vkExt } } };
                inputs[n++] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, dwFlags = vkExt | KEYEVENTF_KEYUP } } };
                if (withShift) inputs[n++] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_SHIFT, dwFlags = KEYEVENTF_KEYUP } } };
                if (withWin) inputs[n++] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_LWIN, dwFlags = KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP } } };
                SendInput((uint)n, inputs, Marshal.SizeOf<INPUT>());
            }
            catch { }
        }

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
            var scr = PrimaryScreenBounds();
            Rectangle wa = new Rectangle(0, 0, Math.Max(1920, scr.Width), Math.Max(1040, scr.Height - 40));
            RECT r = new RECT();
            if (SystemParametersInfo(0x0030, 0, ref r, 0) && r.Width > 0 && r.Height > 0) // SPI_GETWORKAREA
                wa = new Rectangle(r.Left, r.Top, r.Width, r.Height);

            // 防御性交叉校验主屏顶部任务栏真实位置：防止开机竞态/全屏退出/第三方顶栏暂未写回 SPI_SETWORKAREA 时第一行磁贴嵌进顶栏！
            try
            {
                IntPtr tray = FindWindow("Shell_TrayWnd", null);
                if (tray != IntPtr.Zero && IsWindowVisible(tray) && GetWindowRect(tray, out RECT tr))
                {
                    int tw = tr.Right - tr.Left;
                    int th = tr.Bottom - tr.Top;
                    bool isDockedTop = tr.Top <= scr.Top + 2 && tr.Bottom > scr.Top + 16 &&
                                       th < scr.Height / 3 && tw >= scr.Width * 0.7;
                    if (isDockedTop && wa.Top < tr.Bottom)
                    {
                        int newTop = tr.Bottom;
                        int newH = Math.Max(200, wa.Bottom - newTop);
                        wa = new Rectangle(wa.Left, newTop, wa.Width, newH);
                    }
                }
            }
            catch { }

            return wa;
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
                using var _ = Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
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
