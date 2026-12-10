using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TileDesk
{
    /// <summary>
    /// 零 WinForms 依赖的纯 Win32 Per-Pixel Alpha 分层透明浮层窗口基类：
    ///   · 底层为 32bpp 预乘 DIBSection + UpdateLayeredWindow，100% 真透明无黑框；
    ///   · 支持点击穿透（WS_EX_TRANSPARENT，用于频谱/时钟天气）或局部可交互点击（用于迷你播放器按钮）。
    /// </summary>
    internal sealed class LayeredOverlayHost : IDisposable
    {
        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize, style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string lpszMenuName, lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(int exStyle, string cls, string title, int style,
            int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst,
            ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage,
            out IntPtr bits, IntPtr section, uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr hdcDst, int x, int y, int w, int h, IntPtr hdcSrc, int sx, int sy, uint rop);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string mod);

        [DllImport("user32.dll")]
        private static extern IntPtr LoadCursorW(IntPtr hInst, IntPtr name);

        [StructLayout(LayoutKind.Sequential)]
        private struct TRACKMOUSEEVENT
        {
            public uint cbSize, dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }

        [DllImport("user32.dll")]
        private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_MOUSELEAVE = 0x02A3;
        private const uint TME_LEAVE = 0x00000002;
        private const int SW_SHOWNA = 8;
        private const int SW_HIDE = 0;

        private static readonly string ClassName = "TileDeskV5LayeredOverlay";
        private static bool classRegistered;
        private static WndProcDelegate staticWndProc;
        private static readonly System.Collections.Generic.Dictionary<IntPtr, LayeredOverlayHost> Instances =
            new System.Collections.Generic.Dictionary<IntPtr, LayeredOverlayHost>();

        public IntPtr Handle { get; private set; }
        public int ScreenX { get; private set; }
        public int ScreenY { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public bool Visible { get; private set; }

        private readonly bool clickThrough;
        private bool trackingLeave;
        private IntPtr dib, memDc, oldObj, bits;
        private Bitmap bitmap;
        private Graphics graphics;

        public Action<int, int> OnClick;
        public Action<int, int> OnRightClick;
        public Action<int, int> OnMouseMove;
        public Action OnMouseLeave;

        public LayeredOverlayHost(bool clickThrough, bool topMost = false)
        {
            this.clickThrough = clickThrough;
            EnsureClass();
            int ex = Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            if (clickThrough) ex |= Native.WS_EX_TRANSPARENT;
            if (topMost) ex |= Native.WS_EX_TOPMOST;
            Handle = CreateWindowExW(ex, ClassName, "", Native.WS_POPUP, 0, 0, 1, 1,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
            if (Handle != IntPtr.Zero) Instances[Handle] = this;
        }

        private static void EnsureClass()
        {
            if (classRegistered) return;
            staticWndProc = StaticWndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX)),
                lpfnWndProc = staticWndProc,
                hInstance = GetModuleHandleW(null),
                hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(32512)),
                lpszClassName = ClassName
            };
            RegisterClassExW(ref wc);
            classRegistered = true;
        }

        private static IntPtr StaticWndProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == Native.WM_MOUSEACTIVATE) return new IntPtr(Native.MA_NOACTIVATE);
            if (Instances.TryGetValue(h, out var inst))
            {
                if (msg == WM_LBUTTONUP)
                {
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    inst.OnClick?.Invoke(x, y);
                    return IntPtr.Zero;
                }
                if (msg == WM_RBUTTONUP)
                {
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    inst.OnRightClick?.Invoke(x, y);
                    return IntPtr.Zero;
                }
                if (msg == WM_MOUSEMOVE)
                {
                    if (!inst.clickThrough && !inst.trackingLeave)
                    {
                        var tme = new TRACKMOUSEEVENT
                        {
                            cbSize = (uint)Marshal.SizeOf(typeof(TRACKMOUSEEVENT)),
                            dwFlags = TME_LEAVE,
                            hwndTrack = h
                        };
                        inst.trackingLeave = TrackMouseEvent(ref tme);
                    }
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    inst.OnMouseMove?.Invoke(x, y);
                    return IntPtr.Zero;
                }
                if (msg == WM_MOUSELEAVE)
                {
                    inst.trackingLeave = false;
                    inst.OnMouseLeave?.Invoke();
                    return IntPtr.Zero;
                }
            }
            return DefWindowProcW(h, msg, wParam, lParam);
        }

        public void SetVisible(bool show)
        {
            if (Handle == IntPtr.Zero || Visible == show) return;
            Visible = show;
            if (show)
            {
                // 关键修复：使用 SWP_NOZORDER | SWP_SHOWWINDOW | SWP_NOACTIVATE 显示，
                // 彻底避免 ShowWindow(SW_SHOWNA) 把频谱/时钟浮层强行拉到无边框全屏游戏或普通窗口上方！
                Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
                    Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }
            else
            {
                ShowWindow(Handle, SW_HIDE);
            }
        }

        /// <summary>零重绘极速更新浮层整体不透明度（用于 60fps 平滑淡入淡出）。</summary>
        public void SetAlpha(float opacity)
        {
            if (Handle == IntPtr.Zero || memDc == IntPtr.Zero || Width <= 0 || Height <= 0) return;
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
                var dst = new POINT(ScreenX, ScreenY);
                var sz = new SIZE(Width, Height);
                var src = new POINT(0, 0);
                var bf = new BLENDFUNCTION
                {
                    BlendOp = 0,
                    BlendFlags = 0,
                    SourceConstantAlpha = (byte)Math.Clamp((int)Math.Round(opacity * 255f), 0, 255),
                    AlphaFormat = 1
                };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz, memDc, ref src, 0, ref bf, 2);
            }
            finally { Native.ReleaseDC(IntPtr.Zero, screenDc); }
        }

        public void Render(int x, int y, int w, int h, float opacity, Action<Graphics, int, int> paint)
        {
            if (Handle == IntPtr.Zero || w <= 0 || h <= 0) return;
            ScreenX = x; ScreenY = y;
            if (!EnsureSurface(w, h)) return;

            graphics.Flush(FlushIntention.Sync);
            BitBlt(memDc, 0, 0, Width, Height, IntPtr.Zero, 0, 0, 0x00000042); // BLACKNESS (全透明清零)

            paint(graphics, Width, Height);
            graphics.Flush(FlushIntention.Sync);

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
                var dst = new POINT(x, y);
                var sz = new SIZE(Width, Height);
                var src = new POINT(0, 0);
                var bf = new BLENDFUNCTION
                {
                    BlendOp = 0,
                    BlendFlags = 0,
                    SourceConstantAlpha = (byte)Math.Clamp((int)Math.Round(opacity * 255f), 0, 255),
                    AlphaFormat = 1
                };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz, memDc, ref src, 0, ref bf, 2);
            }
            finally { Native.ReleaseDC(IntPtr.Zero, screenDc); }
        }

        private bool EnsureSurface(int w, int h)
        {
            if (bitmap != null && Width == w && Height == h) return true;
            ReleaseSurface();
            var bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32
            };
            IntPtr sdc = Native.GetDC(IntPtr.Zero);
            try { dib = CreateDIBSection(sdc, ref bi, 0, out bits, IntPtr.Zero, 0); }
            finally { Native.ReleaseDC(IntPtr.Zero, sdc); }
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return false;

            memDc = CreateCompatibleDC(IntPtr.Zero);
            oldObj = SelectObject(memDc, dib);
            bitmap = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
            graphics = Graphics.FromImage(bitmap);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            graphics.TextContrast = 0;
            Width = w; Height = h;
            return true;
        }

        private void ReleaseSurface()
        {
            if (graphics != null) { try { graphics.Dispose(); } catch { } graphics = null; }
            if (bitmap != null) { try { bitmap.Dispose(); } catch { } bitmap = null; }
            if (memDc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) SelectObject(memDc, oldObj);
                DeleteDC(memDc);
                memDc = IntPtr.Zero; oldObj = IntPtr.Zero;
            }
            if (dib != IntPtr.Zero) { Native.DeleteObject(dib); dib = IntPtr.Zero; }
            bits = IntPtr.Zero; Width = Height = 0;
        }

        public void Dispose()
        {
            ReleaseSurface();
            if (Handle != IntPtr.Zero)
            {
                Instances.Remove(Handle);
                DestroyWindow(Handle);
                Handle = IntPtr.Zero;
            }
        }
    }
}
