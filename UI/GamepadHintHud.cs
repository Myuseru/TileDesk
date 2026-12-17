using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Microsoft.UI.Xaml;

namespace TileDesk
{
    internal readonly struct GamepadHintItem
    {
        public readonly string Key;
        public readonly string Label;
        public readonly Color BadgeColor;
        public readonly bool IsCircle;

        public GamepadHintItem(string key, string label, Color badgeColor, bool isCircle = false)
        {
            Key = key;
            Label = label;
            BadgeColor = badgeColor;
            IsCircle = isCircle;
        }

        public static GamepadHintItem A(string label) => new GamepadHintItem("A", label, Color.FromArgb(255, 47, 214, 110), isCircle: true);
        public static GamepadHintItem B(string label) => new GamepadHintItem("B", label, Color.FromArgb(255, 242, 92, 102), isCircle: true);
        public static GamepadHintItem X(string label) => new GamepadHintItem("X", label, Color.FromArgb(255, 79, 166, 255), isCircle: true);
        public static GamepadHintItem Y(string label) => new GamepadHintItem("Y", label, Color.FromArgb(255, 245, 197, 66), isCircle: true);
        public static GamepadHintItem Pill(string key, string label) => new GamepadHintItem(key, label, Color.FromArgb(255, 112, 122, 140), isCircle: false);
    }

    /// <summary>
    /// 掌机 / Xbox 手柄屏幕操作提示条（Per-Pixel Alpha 点击穿透顶层胶囊 HUD）：
    ///   · 自动根据当前焦点元素的屏幕矩形智能在顶部/底部/安全角避让停靠，绝不遮挡当前选择项；
    ///   · 仅在手柄操作时渐显，3.8 秒无手柄输入后丝滑淡出隐藏；
    ///   · 全程点击穿透、不抢占焦点，GDI+ 对象全量 using 释放零句柄泄漏。
    /// </summary>
    internal sealed class GamepadHintHud : IDisposable
    {
        private readonly LayeredOverlayHost host;
        private readonly DispatcherTimer animTimer;
        private float curAlpha;
        private float targetAlpha;
        private long hideDueMs;
        private string lastRenderSig = "";
        private bool disposed;

        public GamepadHintHud()
        {
            host = new LayeredOverlayHost(clickThrough: true);
            animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            animTimer.Tick += OnAnimTick;
        }

        public void ShowHints(
            string modeTag,
            GamepadHintItem[] items,
            Rectangle focusScreenRect,
            bool preferTop = false)
        {
            if (disposed || items == null || items.Length == 0) return;

            Rectangle wa = Native.PrimaryWorkingArea();
            double sc = Native.GetWindowScale(host.Handle);
            float fsc = (float)Math.Max(1.0, sc);

            // 预计算胶囊精确宽高
            int padX = (int)Math.Round(16 * fsc);
            int padY = (int)Math.Round(9 * fsc);
            int itemGap = (int)Math.Round(14 * fsc);
            int keyLabelGap = (int)Math.Round(6 * fsc);
            int badgeH = (int)Math.Round(20 * fsc);

            int totalW = padX * 2;
            int[] keyWidths = new int[items.Length];
            int[] lblWidths = new int[items.Length];

            using (var tmpBmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(tmpBmp))
            using (var keyFont = new Font("Segoe UI", 11f * fsc, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var lblFont = new Font("Microsoft YaHei UI", 12.2f * fsc, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                for (int i = 0; i < items.Length; i++)
                {
                    if (items[i].IsCircle)
                    {
                        keyWidths[i] = badgeH;
                    }
                    else
                    {
                        SizeF ks = g.MeasureString(items[i].Key, keyFont);
                        keyWidths[i] = Math.Max(badgeH + (int)Math.Round(8 * fsc), (int)Math.Ceiling(ks.Width + 10 * fsc));
                    }
                    SizeF ls = g.MeasureString(items[i].Label, lblFont);
                    lblWidths[i] = (int)Math.Ceiling(ls.Width + 2 * fsc);
                    totalW += keyWidths[i] + keyLabelGap + lblWidths[i];
                    if (i + 1 < items.Length) totalW += itemGap;
                }
            }

            int h = badgeH + padY * 2;
            int w = Math.Min(Math.Max(180, totalW), Math.Max(200, wa.Width - 24));
            int margin = (int)Math.Round(16 * fsc);

            // 智能避让选位：优先底部居中 -> 遮挡则自动翻至顶部居中 -> 仍遮挡则退让至最远安全角
            Rectangle botRc = new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Bottom - margin - h, w, h);
            Rectangle topRc = new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Top + margin, w, h);
            Rectangle guard = focusScreenRect.Width > 0 && focusScreenRect.Height > 0
                ? Rectangle.Inflate(focusScreenRect, (int)Math.Round(24 * fsc), (int)Math.Round(24 * fsc))
                : Rectangle.Empty;

            Rectangle chosen;
            if (!preferTop && (guard.IsEmpty || !botRc.IntersectsWith(guard)))
            {
                chosen = botRc;
            }
            else if (guard.IsEmpty || !topRc.IntersectsWith(guard))
            {
                chosen = topRc;
            }
            else if (!botRc.IntersectsWith(guard))
            {
                chosen = botRc;
            }
            else
            {
                // 极端情况（大窗居中覆盖上下中轴）：退让到距焦点中心最远的左上/右上角
                Rectangle tl = new Rectangle(wa.Left + margin, wa.Top + margin, w, h);
                Rectangle tr = new Rectangle(Math.Max(wa.Left + margin, wa.Right - margin - w), wa.Top + margin, w, h);
                int fcx = guard.Left + guard.Width / 2;
                chosen = (fcx < wa.Left + wa.Width / 2) ? tr : tl;
            }

            hideDueMs = Environment.TickCount64 + 3800;
            targetAlpha = 1.0f;

            string sig = $"{modeTag}|{chosen.Left},{chosen.Top},{chosen.Width},{chosen.Height}|{fsc:0.00}";
            if (sig != lastRenderSig || !host.Visible)
            {
                lastRenderSig = sig;
                float drawAlpha = Math.Max(curAlpha, 0.06f);
                host.Render(chosen.Left, chosen.Top, chosen.Width, chosen.Height, drawAlpha, (g, cw, ch) =>
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                    var pillRect = new RectangleF(0.5f, 0.5f, cw - 1f, ch - 1f);
                    using (var path = MakeRoundRect(pillRect, ch * 0.5f))
                    using (var bg = new SolidBrush(Color.FromArgb(218, 16, 19, 26)))
                    using (var pen = new Pen(Color.FromArgb(56, 255, 255, 255), Math.Max(1f, 1.1f * fsc)))
                    {
                        g.FillPath(bg, path);
                        g.DrawPath(pen, path);
                    }

                    using var keyFont = new Font("Segoe UI", 10.5f * fsc, FontStyle.Bold, GraphicsUnit.Pixel);
                    using var lblFont = new Font("Microsoft YaHei UI", 12.2f * fsc, FontStyle.Regular, GraphicsUnit.Pixel);
                    using var lblBrush = new SolidBrush(Color.FromArgb(242, 240, 244, 252));
                    using var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    using var sfLeft = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };

                    float x = padX;
                    float cy = ch * 0.5f;
                    for (int i = 0; i < items.Length; i++)
                    {
                        var it = items[i];
                        int kw = keyWidths[i];
                        var bRc = new RectangleF(x, cy - badgeH * 0.5f, kw, badgeH);

                        if (it.IsCircle)
                        {
                            using var bBr = new SolidBrush(it.BadgeColor);
                            using var kBr = new SolidBrush(Color.FromArgb(255, 16, 20, 26));
                            g.FillEllipse(bBr, bRc);
                            g.DrawString(it.Key, keyFont, kBr, bRc, sfCenter);
                        }
                        else
                        {
                            using var bPath = MakeRoundRect(bRc, 6f * fsc);
                            using var bBr = new SolidBrush(Color.FromArgb(62, 255, 255, 255));
                            using var bPen = new Pen(Color.FromArgb(92, 255, 255, 255), 1f);
                            using var kBr = new SolidBrush(Color.FromArgb(248, 255, 255, 255));
                            g.FillPath(bBr, bPath);
                            g.DrawPath(bPen, bPath);
                            g.DrawString(it.Key, keyFont, kBr, bRc, sfCenter);
                        }

                        x += kw + keyLabelGap;
                        var lRc = new RectangleF(x, 0, lblWidths[i] + 4, ch);
                        g.DrawString(it.Label, lblFont, lblBrush, lRc, sfLeft);
                        x += lblWidths[i] + itemGap;
                    }
                });
                host.SetVisible(true);
                // 置顶但不激活，确保在菜单/设置/分组与任务栏之上清晰可见
                Native.SetWindowPos(host.Handle, new IntPtr(-1), 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }

            if (!animTimer.IsEnabled) animTimer.Start();
        }

        public void HideImmediately()
        {
            targetAlpha = 0f;
            curAlpha = 0f;
            animTimer.Stop();
            host.SetVisible(false);
        }

        private void OnAnimTick(object sender, object e)
        {
            if (disposed) { animTimer.Stop(); return; }
            if (targetAlpha > 0.5f && Environment.TickCount64 >= hideDueMs)
                targetAlpha = 0f;

            float step = targetAlpha > curAlpha ? 0.14f : 0.06f;
            float diff = targetAlpha - curAlpha;
            if (Math.Abs(diff) <= step)
            {
                float prev = curAlpha;
                curAlpha = targetAlpha;
                if (curAlpha <= 0.005f)
                {
                    host.SetVisible(false);
                    animTimer.Stop();
                }
                else if (Math.Abs(curAlpha - prev) > 0.0005f)
                {
                    host.SetAlpha(curAlpha);
                }
            }
            else
            {
                curAlpha += Math.Sign(diff) * step;
                host.SetAlpha(Math.Clamp(curAlpha, 0f, 1f));
            }
        }

        private static GraphicsPath MakeRoundRect(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { animTimer.Stop(); } catch { }
            animTimer.Tick -= OnAnimTick;
            host.Dispose();
        }
    }
}
