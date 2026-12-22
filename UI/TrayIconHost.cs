using System;
using System.IO;
using System.Runtime.InteropServices;

namespace TileDesk
{
    /// <summary>
    /// 零 WinForms 依赖的纯 Win32 Shell_NotifyIconW 系统托盘宿主：
    ///   · 加载 Assets\app.ico 哈基米图标；
    ///   · 支持左键双击切换磁贴墙显示/隐藏、右键弹出原生 WinUI 3 菜单。
    /// </summary>
    internal sealed class TrayIconHost : IDisposable
    {
        public const uint WM_TRAY_CALLBACK = 0x8000 + 0x77;
        private const int NIM_ADD = 0x00000000;
        private const int NIM_DELETE = 0x00000002;
        private const int NIF_MESSAGE = 0x00000001;
        private const int NIF_ICON = 0x00000002;
        private const int NIF_TIP = 0x00000004;
        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x0010;
        private const uint LR_DEFAULTSIZE = 0x0040;

        public const int WM_LBUTTONDBLCLK = 0x0203;
        public const int WM_RBUTTONUP = 0x0205;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIconW(int dwMessage, ref NOTIFYICONDATA lpData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string lpString);

        public static readonly uint WM_TASKBAR_CREATED = RegisterWindowMessageW("TaskbarCreated");

        private readonly IntPtr hwnd;
        private readonly string tip;
        private IntPtr hIcon;
        private bool added;

        public static string EnsureAppIconFile()
        {
            string icoPath = Path.Combine(Config.DataDir, "app.ico");
            if (File.Exists(icoPath)) return icoPath;
            try
            {
                using var s = typeof(TrayIconHost).Assembly.GetManifestResourceStream("TileDesk.Assets.app.ico");
                if (s != null)
                {
                    using var fs = File.Create(icoPath);
                    s.CopyTo(fs);
                    return icoPath;
                }
            }
            catch { }
            string fallback = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            return File.Exists(fallback) ? fallback : null;
        }

        public TrayIconHost(IntPtr ownerHwnd, string tooltip)
        {
            hwnd = ownerHwnd;
            tip = tooltip ?? "TileDesk";
            string icoPath = EnsureAppIconFile();
            if (!string.IsNullOrEmpty(icoPath) && File.Exists(icoPath))
                hIcon = LoadImageW(IntPtr.Zero, icoPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE | LR_DEFAULTSIZE);

            ReAdd();
        }

        /// <summary>explorer.exe 重启重建任务栏时响应 TaskbarCreated 消息重新挂载托盘图标。</summary>
        public void ReAdd()
        {
            var nid = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA)),
                hWnd = hwnd,
                uID = 1001,
                uFlags = NIF_MESSAGE | NIF_TIP | (hIcon != IntPtr.Zero ? NIF_ICON : 0u),
                uCallbackMessage = WM_TRAY_CALLBACK,
                hIcon = hIcon,
                szTip = tip
            };
            added = Shell_NotifyIconW(NIM_ADD, ref nid);
        }

        public void Dispose()
        {
            if (added)
            {
                var nid = new NOTIFYICONDATA
                {
                    cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA)),
                    hWnd = hwnd,
                    uID = 1001
                };
                try { Shell_NotifyIconW(NIM_DELETE, ref nid); } catch { }
                added = false;
            }
            if (hIcon != IntPtr.Zero)
            {
                try { DestroyIcon(hIcon); } catch { }
                hIcon = IntPtr.Zero;
            }
        }
    }
}
