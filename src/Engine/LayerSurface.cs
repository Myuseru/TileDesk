using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TileDesk
{
    /// <summary>
    /// 轻量级原生 32bpp 预乘 DIB 位图缓存：
    /// 包装 CreateDIBSection + memDC + Format32bppPArgb Bitmap，
    /// 烘焙阶段可正常用 GDI+ 高品质绘制，运行时则通过 Win32 msimg32 AlphaBlend 以 0.3~0.8ms 极速合成（比 GDI+ 缩放/变透明快 10~35 倍）。
    /// </summary>
    internal sealed class DibSurface : IDisposable
    {
        public Bitmap Bitmap { get; private set; }
        public IntPtr MemDC => memDc;
        public int Width { get; private set; }
        public int Height { get; private set; }
        public bool Ready => Bitmap != null && memDc != IntPtr.Zero;

        private IntPtr dib, memDc, oldObj, bits;

        public bool Ensure(int width, int height)
        {
            if (width <= 0 || height <= 0) return false;
            if (Bitmap != null && Width == width && Height == height) return true;
            Dispose();

            var bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try { dib = Native.CreateDIBSection(screenDc, ref bi, 0, out bits, IntPtr.Zero, 0); }
            finally { Native.ReleaseDC(IntPtr.Zero, screenDc); }

            if (dib == IntPtr.Zero || bits == IntPtr.Zero) { Dispose(); return false; }

            memDc = Native.CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero) { Dispose(); return false; }
            oldObj = Native.SelectObject(memDc, dib);

            try
            {
                Bitmap = new Bitmap(width, height, width * 4, PixelFormat.Format32bppPArgb, bits);
            }
            catch (Exception ex)
            {
                Config.Log("包装缓存 DIB 失败: " + ex.Message);
                Dispose();
                return false;
            }

            Width = width;
            Height = height;
            ClearAll();
            return true;
        }

        public void ClearAll()
        {
            if (memDc != IntPtr.Zero && Width > 0 && Height > 0)
                Native.BitBlt(memDc, 0, 0, Width, Height, IntPtr.Zero, 0, 0, Native.BLACKNESS);
        }

        /// <summary>将源 Bitmap 按指定饱和度一次性预烘焙进 DIB（供拖拽实时毛玻璃零 ColorMatrix 采样）。</summary>
        public bool LoadSaturated(Bitmap src, float saturation)
        {
            if (src == null) return false;
            if (!Ensure(src.Width, src.Height)) return false;
            ClearAll();
            using (var g = Graphics.FromImage(Bitmap))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                if (Math.Abs(saturation - 1f) < 0.01f)
                {
                    g.DrawImageUnscaled(src, 0, 0);
                }
                else
                {
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY);
                        ia.SetColorMatrix(MaterialEngine.SatBright(saturation, 1f));
                        g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height),
                            0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                    }
                }
            }
            return true;
        }

        public void Dispose()
        {
            if (Bitmap != null) { try { Bitmap.Dispose(); } catch { } Bitmap = null; }
            if (memDc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) Native.SelectObject(memDc, oldObj);
                Native.DeleteDC(memDc);
                memDc = IntPtr.Zero;
                oldObj = IntPtr.Zero;
            }
            if (dib != IntPtr.Zero) { Native.DeleteObject(dib); dib = IntPtr.Zero; }
            bits = IntPtr.Zero;
            Width = Height = 0;
        }
    }

    /// <summary>
    /// 零泄漏分层窗口画布（DIBSection + memDC + Bitmap 零拷贝包装 + 非托管暂存块）。
    /// 支持 GDI+ 精细矢量绘制与 Win32 msimg32 AlphaBlend 高速位图合成混用。
    /// </summary>
    internal sealed class LayerSurface : IDisposable
    {
        public Bitmap Bitmap { get; private set; }
        public Graphics G { get; private set; }
        public IntPtr MemDC => memDc;
        public int Width { get; private set; }
        public int Height { get; private set; }
        public bool Ready => Bitmap != null && G != null;

        private IntPtr dib, memDc, oldObj, bits;
        private IntPtr scratch;
        private static readonly SolidBrush TransparentBrush = new SolidBrush(Color.Transparent);

        private const int OffDst = 0, OffSrc = 8, OffSize = 16, OffBlend = 24, OffRect = 28;
        private const int ScratchSize = 48;

        public bool Ensure(int width, int height)
        {
            if (width <= 0 || height <= 0) return false;
            if (Bitmap != null && Width == width && Height == height) return true;
            Release();

            var bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try { dib = Native.CreateDIBSection(screenDc, ref bi, 0, out bits, IntPtr.Zero, 0); }
            finally { Native.ReleaseDC(IntPtr.Zero, screenDc); }

            if (dib == IntPtr.Zero || bits == IntPtr.Zero) { Release(); return false; }

            memDc = Native.CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero) { Release(); return false; }
            oldObj = Native.SelectObject(memDc, dib);

            try
            {
                Bitmap = new Bitmap(width, height, width * 4, PixelFormat.Format32bppPArgb, bits);
            }
            catch (Exception ex)
            {
                Config.Log("包装 DIB 失败: " + ex.Message);
                Release();
                return false;
            }

            G = Graphics.FromImage(Bitmap);
            G.CompositingMode = CompositingMode.SourceOver;
            G.SmoothingMode = SmoothingMode.AntiAlias;
            G.InterpolationMode = InterpolationMode.HighQualityBilinear;
            G.PixelOffsetMode = PixelOffsetMode.HighQuality;
            G.CompositingQuality = CompositingQuality.HighSpeed;
            G.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            Width = width;
            Height = height;

            if (scratch == IntPtr.Zero) scratch = Marshal.AllocHGlobal(ScratchSize);
            ClearAll();
            return true;
        }

        public void ClearAll()
        {
            if (memDc != IntPtr.Zero && Width > 0 && Height > 0)
            {
                G?.Flush(FlushIntention.Sync);
                Native.BitBlt(memDc, 0, 0, Width, Height, IntPtr.Zero, 0, 0, Native.BLACKNESS);
                return;
            }
            if (G == null) return;
            CompositingMode m = G.CompositingMode;
            G.CompositingMode = CompositingMode.SourceCopy;
            G.Clear(Color.Transparent);
            G.CompositingMode = m;
        }

        public void ClearRect(Rectangle r)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            if (memDc != IntPtr.Zero)
            {
                Rectangle cl = Rectangle.Intersect(r, new Rectangle(0, 0, Width, Height));
                if (cl.Width > 0 && cl.Height > 0)
                {
                    G?.Flush(FlushIntention.Sync);
                    Native.BitBlt(memDc, cl.X, cl.Y, cl.Width, cl.Height, IntPtr.Zero, 0, 0, Native.BLACKNESS);
                }
                return;
            }
            if (G == null) return;
            CompositingMode m = G.CompositingMode;
            G.CompositingMode = CompositingMode.SourceCopy;
            G.FillRectangle(TransparentBrush, r);
            G.CompositingMode = m;
        }

        /// <summary>同步 GDI+ 缓冲到共享 DIB 内存，确保接下来的原生 GDI AlphaBlend 读写顺序严格一致。</summary>
        public void SyncGdiPlus() => G?.Flush(FlushIntention.Sync);

        /// <summary>
        /// 使用 Win32 msimg32 AlphaBlend 将预烘焙 DibSurface 极速合成到当前画布。
        /// 调用方在混用 GDI+ 绘制后、首次调用本方法前应确保已 SyncGdiPlus()；clipRegion 非空时严格裁剪，严防阴影累加。
        /// </summary>
        public void BlitDib(DibSurface src, RectangleF dst, float alpha, Rectangle clipRegion)
        {
            if (memDc == IntPtr.Zero || src == null || !src.Ready || alpha <= 0.004f) return;
            int dx = (int)Math.Round(dst.X);
            int dy = (int)Math.Round(dst.Y);
            int dw = (int)Math.Round(dst.Width);
            int dh = (int)Math.Round(dst.Height);
            if (dw <= 0 || dh <= 0) return;

            byte a = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(alpha * 255f)));
            if (a == 0) return;

            var bf = new Native.BLENDFUNCTION
            {
                BlendOp = 0, // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = a,
                AlphaFormat = 1 // AC_SRC_ALPHA
            };

            if (!clipRegion.IsEmpty)
            {
                int saved = Native.SaveDC(memDc);
                Native.IntersectClipRect(memDc, clipRegion.Left, clipRegion.Top, clipRegion.Right, clipRegion.Bottom);
                Native.AlphaBlend(memDc, dx, dy, dw, dh, src.MemDC, 0, 0, src.Width, src.Height, bf);
                Native.RestoreDC(memDc, saved);
            }
            else
            {
                Native.AlphaBlend(memDc, dx, dy, dw, dh, src.MemDC, 0, 0, src.Width, src.Height, bf);
            }
        }

        /// <summary>从源 DibSurface 局部区域按源矩形实时拉伸透明合成到目标矩形（拖拽实时毛玻璃专用）。</summary>
        public void BlitDibRegion(DibSurface src, int sx, int sy, int sw, int sh,
            int dx, int dy, int dw, int dh, float alpha, IntPtr clipRgn)
        {
            if (memDc == IntPtr.Zero || src == null || !src.Ready || alpha <= 0.004f) return;
            if (sw <= 0 || sh <= 0 || dw <= 0 || dh <= 0) return;
            byte a = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(alpha * 255f)));
            if (a == 0) return;

            var bf = new Native.BLENDFUNCTION
            {
                BlendOp = 0,
                BlendFlags = 0,
                SourceConstantAlpha = a,
                AlphaFormat = 1
            };

            int saved = clipRgn != IntPtr.Zero ? Native.SaveDC(memDc) : 0;
            if (clipRgn != IntPtr.Zero) Native.SelectClipRgn(memDc, clipRgn);
            Native.AlphaBlend(memDc, dx, dy, dw, dh, src.MemDC, sx, sy, sw, sh, bf);
            if (saved != 0) Native.RestoreDC(memDc, saved);
        }

        public void Present(IntPtr hwnd, int screenX, int screenY, Rectangle dirty, float constAlpha)
        {
            if (memDc == IntPtr.Zero || Bitmap == null || hwnd == IntPtr.Zero) return;
            G?.Flush(FlushIntention.Sync);

            int alpha = (int)Math.Round(255f * Ease.Clamp01(constAlpha));
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
                if (scratch == IntPtr.Zero) scratch = Marshal.AllocHGlobal(ScratchSize);
                Marshal.WriteInt32(scratch, OffDst, screenX);
                Marshal.WriteInt32(scratch, OffDst + 4, screenY);
                Marshal.WriteInt32(scratch, OffSrc, 0);
                Marshal.WriteInt32(scratch, OffSrc + 4, 0);
                Marshal.WriteInt32(scratch, OffSize, Width);
                Marshal.WriteInt32(scratch, OffSize + 4, Height);
                Marshal.WriteByte(scratch, OffBlend, 0);
                Marshal.WriteByte(scratch, OffBlend + 1, 0);
                Marshal.WriteByte(scratch, OffBlend + 2, (byte)alpha);
                Marshal.WriteByte(scratch, OffBlend + 3, 1);

                var info = new Native.UPDATELAYEREDWINDOWINFO
                {
                    cbSize = Marshal.SizeOf(typeof(Native.UPDATELAYEREDWINDOWINFO)),
                    hdcDst = screenDc,
                    pptDst = IntPtr.Add(scratch, OffDst),
                    psize = IntPtr.Add(scratch, OffSize),
                    hdcSrc = memDc,
                    pptSrc = IntPtr.Add(scratch, OffSrc),
                    crKey = 0,
                    pblend = IntPtr.Add(scratch, OffBlend),
                    dwFlags = Native.ULW_ALPHA,
                    prcDirty = IntPtr.Zero
                };

                if (!dirty.IsEmpty && dirty.Width > 0 && dirty.Height > 0)
                {
                    Rectangle clamped = Rectangle.Intersect(dirty, new Rectangle(0, 0, Width, Height));
                    if (clamped.Width > 0 && clamped.Height > 0)
                    {
                        Marshal.WriteInt32(scratch, OffRect, clamped.Left);
                        Marshal.WriteInt32(scratch, OffRect + 4, clamped.Top);
                        Marshal.WriteInt32(scratch, OffRect + 8, clamped.Right);
                        Marshal.WriteInt32(scratch, OffRect + 12, clamped.Bottom);
                        info.prcDirty = IntPtr.Add(scratch, OffRect);
                    }
                }

                if (!Native.UpdateLayeredWindowIndirect(hwnd, ref info))
                {
                    int err = Marshal.GetLastWin32Error();
                    // 局部 prcDirty 失败时自动退回整窗提交，防止 DWM 切屏/解锁后分层画面变全透明
                    if (info.prcDirty != IntPtr.Zero)
                    {
                        info.prcDirty = IntPtr.Zero;
                        if (!Native.UpdateLayeredWindowIndirect(hwnd, ref info))
                            Config.LogEvent($"UpdateLayeredWindowIndirect 失败 err={err}/{Marshal.GetLastWin32Error()} size={Width}x{Height} alpha={alpha}");
                    }
                    else
                    {
                        Config.LogEvent($"UpdateLayeredWindowIndirect 失败 err={err} size={Width}x{Height} alpha={alpha}");
                    }
                }
            }
            catch (Exception ex) { Config.Log("上传分层画面失败: " + ex.Message); }
            finally { Native.ReleaseDC(IntPtr.Zero, screenDc); }
        }

        public void Release()
        {
            if (G != null) { try { G.Dispose(); } catch { } G = null; }
            if (Bitmap != null) { try { Bitmap.Dispose(); } catch { } Bitmap = null; }
            if (memDc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) Native.SelectObject(memDc, oldObj);
                Native.DeleteDC(memDc);
                memDc = IntPtr.Zero;
                oldObj = IntPtr.Zero;
            }
            if (dib != IntPtr.Zero) { Native.DeleteObject(dib); dib = IntPtr.Zero; }
            bits = IntPtr.Zero;
            Width = Height = 0;
        }

        public void Dispose()
        {
            Release();
            if (scratch != IntPtr.Zero) { Marshal.FreeHGlobal(scratch); scratch = IntPtr.Zero; }
        }
    }

    internal static class Shapes
    {
        public static GraphicsPath Round(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = radius * 2f;
            float max = Math.Min(r.Width, r.Height);
            if (d > max) d = max;
            if (d <= 0.5f) { p.AddRectangle(r); p.CloseFigure(); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static GraphicsPath Round(Rectangle r, float radius) =>
            Round(new RectangleF(r.X, r.Y, r.Width, r.Height), radius);

        public static void FillRounded(Graphics g, RectangleF r, float rad, Color c)
        {
            using (var p = Round(r, rad))
            using (var b = new SolidBrush(c))
                g.FillPath(b, p);
        }

        public static void StrokeRounded(Graphics g, RectangleF r, float rad, Color c, float width)
        {
            using (var p = Round(r, rad))
            using (var pen = new Pen(c, width))
                g.DrawPath(pen, p);
        }
    }
}
