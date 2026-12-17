using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace TileDesk
{
    /// <summary>
    /// 右下角极简控制按钮（Per-Pixel Alpha 真透明分层浮层）：
    ///   · 彻底零硬边框、零硬圆切边：底雾像设置页哈基米羽化图一样，从中心径向平滑渐隐到四周 Alpha = 0，自然融进壁纸；
    ///   · 悬停柔光渐亮，拖拽卡片到回收站上方时泛起柔和红光羽化晕；
    ///   · 左键/右键均直接响应，与主墙淡入淡出和 Z 序完全同步。
    /// </summary>
    internal sealed class CornerButtonsOverlay : IDisposable
    {
        private readonly LayeredOverlayHost host;
        private Rectangle workArea;
        private double dpiScale = 1.0;
        private float opacity = 1.0f;
        private float reveal = 0.0f; // 悬停右下角或拖拽卡片时渐显 (0..1)
        private int bottomLift = 16;
        private int hoverIdx = -1; // 0 = trash, 1 = settings
        private int gamepadFocusIdx = -1;
        private bool trashDragHot;
        private Color accentColor = Color.FromArgb(255, 76, 154, 255);

        private float EffectiveOpacity => opacity * (gamepadFocusIdx >= 0 ? 1.0f : reveal);

        // 相对于 host 左上角的两个按钮中心区域（物理像素）
        private RectangleF trashRc, ctrlRc;
        private Rectangle trashScreenRc, ctrlScreenRc;

        public void SetGamepadFocus(int idx)
        {
            int next = (idx == 0 || idx == 1) ? idx : -1;
            if (gamepadFocusIdx == next) return;
            gamepadFocusIdx = next;
            Redraw();
        }

        public Rectangle GetButtonScreenRect(int idx) => idx == 0 ? trashScreenRc : (idx == 1 ? ctrlScreenRc : Rectangle.Empty);

        public IntPtr Handle => host.Handle;

        public Action OnTrashClick;
        public Action OnTrashRightClick;
        public Action OnCtrlClick;
        public Action OnCtrlRightClick;

        public CornerButtonsOverlay(Windows.UI.Color accent)
        {
            accentColor = Color.FromArgb(255, accent.R, accent.G, accent.B);
            workArea = Native.PrimaryWorkingArea();
            host = new LayeredOverlayHost(clickThrough: false);
            host.OnMouseMove = OnMouseMove;
            host.OnMouseLeave = OnMouseLeave;
            host.OnClick = (x, y) =>
            {
                int idx = Hit(x, y);
                if (idx == 0) OnTrashClick?.Invoke();
                else if (idx == 1) OnCtrlClick?.Invoke();
            };
            host.OnRightClick = (x, y) =>
            {
                int idx = Hit(x, y);
                if (idx == 0) OnTrashRightClick?.Invoke();
                else if (idx == 1) OnCtrlRightClick?.Invoke();
            };
        }

        public void SetAccent(Windows.UI.Color accent)
        {
            accentColor = Color.FromArgb(255, accent.R, accent.G, accent.B);
            Redraw();
        }

        public void SetBottomLift(int lift)
        {
            int clamped = Math.Clamp(lift, 4, 80);
            if (bottomLift == clamped) return;
            bottomLift = clamped;
            Redraw();
        }

        public void SyncBounds(Rectangle wa, double scale)
        {
            workArea = wa;
            dpiScale = Math.Max(1.0, scale);
            Redraw();
        }

        public void SetOpacity(float op)
        {
            float clamped = Math.Clamp(op, 0f, 1f);
            if (Math.Abs(clamped - opacity) < 0.005f) return;
            opacity = clamped;
            ApplyVisibilityOrAlpha();
        }

        /// <summary>设置右下角悬停/拖拽触发的独立显隐进度（与主墙空闲淡出相乘）。</summary>
        public void SetReveal(float r)
        {
            float clamped = Math.Clamp(r, 0f, 1f);
            if (Math.Abs(clamped - reveal) < 0.002f && clamped > 0f && clamped < 1f) return;
            reveal = clamped;
            if (reveal <= 0.008f) hoverIdx = -1;
            ApplyVisibilityOrAlpha();
        }

        private void ApplyVisibilityOrAlpha()
        {
            float eff = EffectiveOpacity;
            if (eff <= 0.008f)
            {
                host.SetVisible(false);
            }
            else if (!host.Visible)
            {
                Redraw();
            }
            else
            {
                host.SetAlpha(eff);
            }
        }

        public void SetTrashDragHot(bool hot)
        {
            if (trashDragHot == hot) return;
            trashDragHot = hot;
            Redraw();
        }

        public bool IsScreenPointOverTrash(POINT scrPt)
        {
            if (EffectiveOpacity <= 0.05f || trashScreenRc.Width <= 0) return false;
            float cx = trashScreenRc.X + trashScreenRc.Width * 0.5f;
            float cy = trashScreenRc.Y + trashScreenRc.Height * 0.5f;
            float dx = scrPt.X - cx;
            float dy = scrPt.Y - cy;
            float r = trashScreenRc.Width * 0.55f;
            return dx * dx + dy * dy <= r * r;
        }

        private void OnMouseMove(int x, int y)
        {
            int next = Hit(x, y);
            if (next != hoverIdx)
            {
                hoverIdx = next;
                Redraw();
            }
        }

        private void OnMouseLeave()
        {
            if (hoverIdx != -1)
            {
                hoverIdx = -1;
                Redraw();
            }
        }

        private int Hit(int x, int y)
        {
            if (InCircle(x, y, trashRc)) return 0;
            if (InCircle(x, y, ctrlRc)) return 1;
            return -1;
        }

        private static bool InCircle(int x, int y, RectangleF rc)
        {
            float cx = rc.X + rc.Width * 0.5f;
            float cy = rc.Y + rc.Height * 0.5f;
            float r = rc.Width * 0.44f;
            float dx = x - cx, dy = y - cy;
            return dx * dx + dy * dy <= r * r;
        }

        public void Redraw()
        {
            float eff = EffectiveOpacity;
            if (eff <= 0.008f)
            {
                host.SetVisible(false);
                return;
            }

            float sc = (float)dpiScale;
            // 给每个按钮外围留足径向羽化衰减空间（直径 58dip），让边缘彻底无缝消融到 Alpha = 0！
            float glowD = 58f * sc;
            float gap = 4f * sc;
            int w = (int)Math.Ceiling(glowD * 2 + gap);
            int h = (int)Math.Ceiling(glowD);
            int rightMargin = (int)Math.Round(18 * sc);
            int bottomLiftPx = (int)Math.Round(bottomLift * sc);
            int winX = workArea.Right - rightMargin - w;
            // 与右下角时钟天气核心区中线精准对齐，随 bottomLift 同步升降
            int winY = workArea.Bottom - bottomLiftPx - (int)Math.Round(26 * sc) - h / 2;

            trashRc = new RectangleF(0, 0, glowD, glowD);
            ctrlRc = new RectangleF(glowD + gap, 0, glowD, glowD);
            trashScreenRc = new Rectangle(
                winX + (int)Math.Round(trashRc.X),
                winY + (int)Math.Round(trashRc.Y),
                (int)Math.Round(trashRc.Width),
                (int)Math.Round(trashRc.Height));
            ctrlScreenRc = new Rectangle(
                winX + (int)Math.Round(ctrlRc.X),
                winY + (int)Math.Round(ctrlRc.Y),
                (int)Math.Round(ctrlRc.Width),
                (int)Math.Round(ctrlRc.Height));

            host.Render(winX, winY, w, h, eff, (g, cw, ch) =>
            {
                DrawFeatheredButton(g, trashRc, "\uE74D", hoverIdx == 0 || gamepadFocusIdx == 0, trashDragHot, gamepadFocusIdx == 0, sc);
                DrawFeatheredButton(g, ctrlRc, "\uE713", hoverIdx == 1 || gamepadFocusIdx == 1, false, gamepadFocusIdx == 1, sc);
            });
            host.SetVisible(true);
        }

        private void DrawFeatheredButton(Graphics g, RectangleF rc, string glyph, bool hovered, bool dangerHot, bool gamepadFocused, float sc)
        {
            // 1) 无硬边界的径向羽化柔雾底（像哈基米底图羽化一样，平滑衰减至边缘 0 透明，零边框线！）
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(rc);
                using var pg = new PathGradientBrush(gp);
                Color core;
                if (dangerHot)
                    core = Color.FromArgb(195, 224, 58, 62);
                else if (hovered)
                    core = Color.FromArgb(118, accentColor.R, accentColor.G, accentColor.B);
                else
                    core = Color.FromArgb(86,
                        (int)Math.Round(accentColor.R * 0.78f),
                        (int)Math.Round(accentColor.G * 0.78f),
                        (int)Math.Round(accentColor.B * 0.78f));

                Color mid = Color.FromArgb((int)(core.A * 0.42f), core.R, core.G, core.B);
                Color edge = Color.FromArgb(0, core.R, core.G, core.B);

                // SmoothStep 三段径向羽化曲线：中心饱满 → 中段柔散 → 边缘 100% 透明
                pg.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { edge, mid, core },
                    Positions = new[] { 0f, 0.45f, 1f }
                };
                g.FillPath(pg, gp);
            }

            if (gamepadFocused)
            {
                float inset = 8.5f * sc;
                var ring = new RectangleF(rc.X + inset, rc.Y + inset, rc.Width - inset * 2, rc.Height - inset * 2);
                using var outerShadow = new Pen(Color.FromArgb(150, 0, 0, 0), Math.Max(3.4f, 3.6f * sc));
                using var whitePen = new Pen(Color.FromArgb(250, 255, 255, 255), Math.Max(2f, 2.2f * sc));
                g.DrawEllipse(outerShadow, ring);
                g.DrawEllipse(whitePen, ring);
            }

            // 2) 锐利 Segoe Fluent Icons 居中矢量图标（带克制单层微影，在任何亮暗壁纸上都晶莹清晰）
            string fam = "Segoe Fluent Icons";
            try { using (new FontFamily(fam)) { } } catch { fam = "Segoe MDL2 Assets"; }
            using var iconFont = new Font(fam, (hovered || dangerHot ? 18.5f : 17.0f) * sc, FontStyle.Regular, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            var shRc = new RectangleF(rc.X, rc.Y + Math.Max(1f, 1.2f * sc), rc.Width, rc.Height);
            using var shBr = new SolidBrush(Color.FromArgb(125, 0, 0, 0));
            using var fgBr = new SolidBrush(Color.FromArgb(hovered || dangerHot ? 255 : 238, 255, 255, 255));
            g.DrawString(glyph, iconFont, shBr, shRc, sf);
            g.DrawString(glyph, iconFont, fgBr, rc, sf);
        }

        public void Dispose() => host.Dispose();
    }
}
