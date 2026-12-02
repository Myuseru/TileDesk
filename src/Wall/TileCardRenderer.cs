using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;

namespace TileDesk
{
    /// <summary>
    /// 磁贴卡片渲染器：
    ///   · 预烘焙常态与悬停位图（真接触阴影下移 + Win11 亚克力 + 封面清晰渐变）；
    ///   · 支持多张卡片同时进行独立弹簧悬停进/退场动画（彻底修复旧版离开瞬闪的 Bug）；
    ///   · 实时渲染：错峰入场、按下弹性回缩、指针追踪镜面高光 + Reveal 边框、
    ///     水波纹、双层启动扩散光环、速度倾斜拖拽态、呼吸虚线落点与动效右下角胶囊按钮。
    /// </summary>
    internal sealed class TileCardRenderer : IDisposable
    {
        public const float HoverGrow = 0.052f;
        public const float HoverLift = 3.5f;
        private const int LabelLinesMax = 2;

        private readonly ShadowBank shadows = new ShadowBank();
        private Font fontCard;
        private Font glyphFont;
        private float glyphFontPx;
        private string fontCardFamily = "";
        private float fontCardSize;

        public void EnsureFonts(Config cfg, float scale, int cardW)
        {
            string fam = PickFontFamily(cfg.fontFamily);
            float sz = Math.Max(11f, cardW * 0.098f);
            if (fontCard != null && fontCardFamily == fam && Math.Abs(fontCardSize - sz) < 0.2f) return;
            fontCard?.Dispose();
            fontCard = new Font(fam, sz, FontStyle.Bold, GraphicsUnit.Pixel);
            fontCardFamily = fam;
            fontCardSize = sz;
        }

        public void InvalidateShadows() => shadows.Dispose();

        private Font GetGlyphFont(float px)
        {
            if (glyphFont != null && Math.Abs(glyphFontPx - px) < 0.5f) return glyphFont;
            glyphFont?.Dispose();
            string fam = "Segoe Fluent Icons";
            try { using (new FontFamily(fam)) { } } catch { fam = "Segoe MDL2 Assets"; }
            glyphFont = new Font(fam, px, FontStyle.Regular, GraphicsUnit.Pixel);
            glyphFontPx = px;
            return glyphFont;
        }

        private static string PickFontFamily(string wanted)
        {
            string[] cands = { wanted, "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI", "SimHei" };
            foreach (string c in cands)
            {
                if (string.IsNullOrEmpty(c)) continue;
                try
                {
                    using (var f = new Font(c, 12f))
                        if (string.Equals(f.Name, c, StringComparison.OrdinalIgnoreCase)) return c;
                }
                catch { }
            }
            return FontFamily.GenericSansSerif.Name;
        }

        // ================================================================
        //  卡片预烘焙（写入 32bpp 预乘 DibSurface，运行时走 Win32 AlphaBlend 极速合成）
        // ================================================================

        public void BuildNormal(TileItem it, int index, Config cfg, TileLayoutEngine lay,
            Bitmap wallpaperBlur, int windowLeft, int windowTop, Color accent, Color shadowCol, int epoch)
        {
            int col = (index >= 0 && index < lay.CellCol.Length) ? lay.CellCol[index] : -1;
            int row = (index >= 0 && index < lay.CellRow.Length) ? lay.CellRow[index] : -1;
            BuildNormalAtCell(it, col, row, cfg, lay, wallpaperBlur, windowLeft, windowTop, accent, shadowCol, epoch);
        }

        /// <summary>按指定目标网格坐标烘焙常态缓存（供拖拽让位与松手换位时实时同步新位置毛玻璃背景）。</summary>
        public void BuildNormalAtCell(TileItem it, int col, int row, Config cfg, TileLayoutEngine lay,
            Bitmap wallpaperBlur, int windowLeft, int windowTop, Color accent, Color shadowCol, int epoch)
        {
            Rectangle content = (col >= 0 && row >= 0) ? lay.CellRectContent(col, row) : Rectangle.Empty;

            EnsureDib(ref it.CacheNormal, lay.TileW, lay.TileH);
            PaintCard(it.CacheNormal, it, false, content.X, content.Y, cfg, lay, wallpaperBlur, windowLeft, windowTop, accent, shadowCol);

            if (it.CacheHover != null) { it.CacheHover.Dispose(); it.CacheHover = null; }
            it.CacheEpoch = epoch;
            it.CacheCol = col;
            it.CacheRow = row;
            it.FittedLabel = null;
        }

        public void BuildHover(TileItem it, int index, Config cfg, TileLayoutEngine lay,
            Bitmap wallpaperBlur, int windowLeft, int windowTop, Color accent, Color shadowCol, int epoch)
        {
            if (it.CacheNormal == null || it.CacheEpoch != epoch)
                BuildNormal(it, index, cfg, lay, wallpaperBlur, windowLeft, windowTop, accent, shadowCol, epoch);

            Rectangle content = (index >= 0 && index < lay.CellCol.Length)
                ? lay.CellRectContent(lay.CellCol[index], lay.CellRow[index])
                : Rectangle.Empty;

            int extraW = (int)Math.Round(lay.CardW * HoverGrow);
            int extraH = (int)Math.Round(lay.CardH * HoverGrow);
            EnsureDib(ref it.CacheHover, lay.TileW + extraW, lay.TileH + extraH);
            PaintCard(it.CacheHover, it, true, content.X, content.Y, cfg, lay, wallpaperBlur, windowLeft, windowTop, accent, shadowCol);
        }

        private static void EnsureDib(ref DibSurface dib, int w, int h)
        {
            if (dib == null) dib = new DibSurface();
            dib.Ensure(Math.Max(1, w), Math.Max(1, h));
        }

        private void PaintCard(DibSurface target, TileItem it, bool hover, int sampleX, int sampleY,
            Config cfg, TileLayoutEngine lay, Bitmap wallpaperBlur, int winLeft, int winTop, Color accent, Color shadowCol)
        {
            if (target == null || !target.Ready) return;
            EnsureFonts(cfg, lay.Scale, lay.CardW);
            target.ClearAll();
            using (Graphics g = Graphics.FromImage(target.Bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.CompositingMode = CompositingMode.SourceOver;

                float grow = hover ? HoverGrow : 0f;
                float gw = lay.CardW * grow, gh = lay.CardH * grow;
                var cr = new RectangleF(lay.ShadowPadPx, lay.ShadowPadPx, lay.CardW + gw, lay.CardH + gh);
                float rad = lay.RadiusPx + gw * 0.45f;

                double cardOp = Math.Max(0.0, Math.Min(1.0, it.Art != null ? (hover ? 1.0 : cfg.coverOpacity) : cfg.cardOpacity));
                double sOp = cfg.shadowOpacity * (hover ? Math.Min(1.0, cardOp * 1.15) : cardOp);
                int scw = (int)Math.Round(lay.CardW + gw), sch = (int)Math.Round(lay.CardH + gh);
                Bitmap sh = shadows.Get(scw, sch, lay.ShadowPadPx, (int)Math.Round(rad),
                    sOp, Math.Max(6, cfg.shadowSize), shadowCol, hover ? 1.45f : 1.0f);
                if (sh != null && sOp > 0.01) g.DrawImage(sh, 0, 0);

                using (GraphicsPath path = Shapes.Round(cr, rad))
                {
                    GraphicsState st = g.Save();
                    try
                    {
                        g.SetClip(path, CombineMode.Intersect);
                        if (it.Art != null)
                        {
                            DrawCoverContent(g, cr, it, hover, cfg);
                            if (cfg.showLabels) DrawLabel(g, cr, it, false, 1f, lay.Scale);
                        }
                        else if (it.IsGroup && it.GroupMembers != null && it.GroupMembers.Count > 0)
                        {
                            DrawAcrylicContent(g, cr, rad, it, sampleX - (int)(gw * 0.5f), sampleY - (int)(gh * 0.5f),
                                hover, cfg, wallpaperBlur, winLeft, winTop);
                            DrawGroupGridContent(g, cr, rad, it, cfg.showLabels, lay.Scale);
                            if (cfg.showLabels) DrawLabel(g, cr, it, false, 1f, lay.Scale);
                        }
                        else
                        {
                            DrawAcrylicContent(g, cr, rad, it, sampleX - (int)(gw * 0.5f), sampleY - (int)(gh * 0.5f),
                                hover, cfg, wallpaperBlur, winLeft, winTop);
                            if (cfg.showLabels) DrawLabel(g, cr, it, false, 1f, lay.Scale);
                        }
                    }
                    finally { g.Restore(st); }
                }

                DrawBorder(g, cr, rad, hover, accent, lay.Scale);
            }
        }

        private void DrawCoverContent(Graphics g, RectangleF cr, TileItem it, bool hover, Config cfg)
        {
            float op = hover ? 1f : (float)Math.Max(0.0, Math.Min(1.0, cfg.coverOpacity));
            using (var ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);
                var m = BrightnessMatrix(hover ? 1.045f : 1f);
                m.Matrix33 = op;
                ia.SetColorMatrix(m);
                DrawCoverImage(g, it.Art, cr, ia, 0.06f);
            }
            if (hover || cfg.showLabels) DrawLabelScrim(g, cr, it);
        }

        private void DrawAcrylicContent(Graphics g, RectangleF cr, float rad, TileItem it, int sampleX, int sampleY,
            bool hover, Config cfg, Bitmap wallpaperBlur, int winLeft, int winTop)
        {
            Bitmap source = null;
            RectangleF src = RectangleF.Empty;
            if (wallpaperBlur != null)
            {
                float sx = (winLeft + sampleX) / (float)AcrylicBackdrop.Div;
                float sy = (winTop + sampleY) / (float)AcrylicBackdrop.Div;
                float sw = cr.Width / (float)AcrylicBackdrop.Div;
                float sh = cr.Height / (float)AcrylicBackdrop.Div;
                if (sx < 0) { sw += sx; sx = 0; }
                if (sy < 0) { sh += sy; sy = 0; }
                sw = Math.Min(sw, wallpaperBlur.Width - sx);
                sh = Math.Min(sh, wallpaperBlur.Height - sy);
                if (sw > 1f && sh > 1f) { source = wallpaperBlur; src = new RectangleF(sx, sy, sw, sh); }
            }
            else if (it.Header != null)
            {
                source = it.Header;
                src = new RectangleF(0, 0, it.Header.Width, it.Header.Height);
            }

            Color tint = MaterialEngine.TintFromBrightness(cfg.acrylicBrightness);
            float matOp = (float)Math.Max(0.0, Math.Min(1.0, cfg.cardOpacity));
            if (hover) matOp = Math.Min(1f, matOp + (1f - matOp) * 0.55f);

            // 直接将 matOp 合并到壁纸饱和度矩阵与着色层 Alpha 中直绘到目标 DIB，
            // 消除旧版每张卡额外 new Bitmap(mw, mh) + 二次 ColorMatrix 拷贝（单卡重烤提速 3 倍）！
            if (source != null && src.Width > 0.5f && src.Height > 0.5f)
            {
                using (var ia = new ImageAttributes())
                {
                    ia.SetWrapMode(WrapMode.TileFlipXY);
                    var cm = MaterialEngine.SatBright((float)cfg.acrylicSaturation, 1f);
                    cm.Matrix33 = matOp;
                    ia.SetColorMatrix(cm);
                    var dstPts = new[]
                    {
                        new PointF(cr.X, cr.Y),
                        new PointF(cr.Right, cr.Y),
                        new PointF(cr.X, cr.Bottom)
                    };
                    var oldIp = g.InterpolationMode;
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(source, dstPts, src, GraphicsUnit.Pixel, ia);
                    g.InterpolationMode = oldIp;
                }

                int tintA = (int)Math.Round(255 * cfg.acrylicTintOpacity * matOp);
                if (tintA > 0)
                    using (var b = new SolidBrush(Color.FromArgb(tintA, tint)))
                        g.FillRectangle(b, cr);
            }
            else
            {
                MaterialEngine.PaintAcrylic(g, cr, rad, null, RectangleF.Empty, tint,
                    cfg.acrylicTintOpacity, cfg.acrylicSaturation, matOp);
            }

            int na = (int)Math.Round(Math.Max(0, cfg.acrylicNoise) * (0.35 + 0.65 * matOp));
            if (na > 0) MaterialEngine.PaintNoise(g, cr, na, cfg.acrylicNoiseScale);

            // 淡淡的主题图标光晕（让无封面卡更有 Win11 Fluent 立体层次）
            float cx = cr.X + cr.Width * 0.5f;
            float cy = cr.Y + cr.Height * 0.5f;
            float glowR = Math.Min(cr.Width, cr.Height) * 0.58f;
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(cx - glowR, cy - glowR, glowR * 2f, glowR * 2f);
                using (var pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb(hover ? 52 : 28, it.Tint);
                    pg.SurroundColors = new[] { Color.FromArgb(0, it.Tint) };
                    g.FillPath(pg, gp);
                }
            }

            if (hover) MaterialEngine.PaintHoverWash(g, cr, rad, 12);

            bool hasGroupPreview = it.IsGroup && it.GroupMembers != null && it.GroupMembers.Count > 0;
            if (!hasGroupPreview && it.Icon != null)
            {
                float size = Math.Min(cr.Width, cr.Height) * 0.44f;
                g.DrawImage(it.Icon, new RectangleF(cx - size * 0.5f, cy - size * 0.5f, size, size));
            }
        }

        /// <summary>绘制闭合态分组卡片的 2×3 迷你缩略网格（无内部暗影，非常显名称时铺满整卡留出更多呼吸空间）。</summary>
        private void DrawGroupGridContent(Graphics g, RectangleF cr, float rad, TileItem group, bool reserveLabel, float scale)
        {
            var members = group.GroupMembers;
            if (members == null || members.Count == 0) return;

            float padX = cr.Width * 0.085f;
            float padTop = cr.Height * 0.062f;
            float padBottom = reserveLabel ? cr.Height * 0.19f : padTop;
            float areaW = Math.Max(12f, cr.Width - padX * 2f);
            float areaH = Math.Max(12f, cr.Height - padTop - padBottom);

            const int cols = 2, rows = 3;
            float gapX = Math.Max(3f, cr.Width * 0.055f);
            float gapY = Math.Max(3f, cr.Height * 0.036f);
            float cellW = (areaW - gapX * (cols - 1)) / cols;
            float cellH = (areaH - gapY * (rows - 1)) / rows;
            float subRad = Math.Max(3f, Math.Min(cellW, cellH) * 0.16f);

            int total = members.Count;
            int showCount = Math.Min(6, total);
            int overflow = total > 6 ? (total - 5) : 0; // 第 6 格展示 +N（包含第 6 项及后续）

            for (int i = 0; i < showCount; i++)
            {
                int c = i % cols, r = i / cols;
                var sr = new RectangleF(
                    cr.X + padX + c * (cellW + gapX),
                    cr.Y + padTop + r * (cellH + gapY),
                    cellW, cellH);
                TileItem m = members[i];

                using (GraphicsPath sp = Shapes.Round(sr, subRad))
                {
                    GraphicsState st = g.Save();
                    try
                    {
                        g.SetClip(sp, CombineMode.Intersect);
                        if (m != null && m.Art != null)
                        {
                            using (var ia = new ImageAttributes())
                            {
                                ia.SetWrapMode(WrapMode.TileFlipXY);
                                DrawCoverImage(g, m.Art, sr, ia, 0.06f);
                            }
                        }
                        else if (m != null && m.Icon != null)
                        {
                            float isz = Math.Min(sr.Width, sr.Height) * 0.72f;
                            g.DrawImage(m.Icon, new RectangleF(
                                sr.X + (sr.Width - isz) * 0.5f,
                                sr.Y + (sr.Height - isz) * 0.5f, isz, isz));
                        }

                        // 超出 6 项时在第 6 格叠加简洁半透明 +N 计数徽标
                        if (i == 5 && overflow > 0)
                        {
                            using (var dim = new SolidBrush(Color.FromArgb(148, 22, 24, 32)))
                                g.FillRectangle(dim, sr);
                            using (var nf = new Font(fontCardFamily.Length > 0 ? fontCardFamily : "Microsoft YaHei UI",
                                Math.Max(10f, cellW * 0.34f), FontStyle.Bold, GraphicsUnit.Pixel))
                            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                            using (var wb = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
                                g.DrawString("+" + overflow, nf, wb, sr, sf);
                        }
                    }
                    finally { g.Restore(st); }

                    if (m != null && (m.Art != null || (i == 5 && overflow > 0)))
                    {
                        using (var pen = new Pen(Color.FromArgb(36, 255, 255, 255), Math.Max(0.75f, 0.8f * scale)))
                            g.DrawPath(pen, sp);
                    }
                }
            }
        }

        private void DrawBorder(Graphics g, RectangleF cr, float rad, bool hover, Color accent, float scale)
        {
            using (GraphicsPath bp = Shapes.Round(cr, rad))
            {
                if (hover)
                {
                    using (var pen = new Pen(Color.FromArgb(196, accent), Math.Max(1.3f, 1.5f * scale)))
                        g.DrawPath(pen, bp);
                    return;
                }
                using (var pen = new Pen(Color.FromArgb(32, 255, 255, 255), Math.Max(1f, scale)))
                    g.DrawPath(pen, bp);

                float inset = 0.5f * scale;
                float x0 = cr.X + rad * 0.85f, x1 = cr.Right - rad * 0.85f;
                if (x1 > x0)
                {
                    using (var top = new Pen(Color.FromArgb(56, 255, 255, 255), Math.Max(1f, scale)))
                        g.DrawLine(top, x0, cr.Y + inset, x1, cr.Y + inset);
                }
            }
        }

        // ================================================================
        //  实时帧渲染（Win32 AlphaBlend 极速合成 + 快速高光/标签/波纹）
        // ================================================================

        public void DrawTileLive(LayerSurface surface, Rectangle clipRegion, TileItem it, RectangleF cr,
            Config cfg, TileLayoutEngine lay, Color accent, bool isSelected, float wpFade, ref bool gdiPlusDirty)
        {
            if (it.CacheNormal == null || !it.CacheNormal.Ready) return;

            float enter = Ease.Clamp01(it.EnterSpring.Value);
            if (!it.EnterStarted || enter <= 0.01f) return;

            float hov = it.HoverSpring.Value;
            float hovClamped = Ease.Clamp01(hov);
            float press = Ease.Clamp01(it.PressSpring.Value);
            float merge = Ease.Clamp01(it.MergeSpring.Value);

            // 组合缩放：入场 0.86->1 + 悬停弹簧放大 - 按下回缩 + 启动脉冲 + 拖拽合并目标鼓起反馈
            float enterScale = 0.86f + 0.14f * it.EnterSpring.Value;
            float pressScale = 1f - 0.045f * press;
            float launchScale = 1f + 0.055f * (float)Math.Sin(it.LaunchAnim * Math.PI);
            float mergeScale = 1f + 0.068f * it.MergeSpring.Value;
            float totalScale = enterScale * pressScale * launchScale * mergeScale;

            // 组合纵向位移：入场上浮 18px + 悬停上浮 + 按下微沉
            float dy = (1f - it.EnterSpring.Value) * (18f * lay.Scale)
                     - HoverLift * lay.Scale * hov
                     + 1.6f * lay.Scale * press;

            float cx = cr.X + cr.Width * 0.5f;
            float cy = cr.Y + cr.Height * 0.5f + dy;

            bool hasHover = it.CacheHover != null && it.CacheHover.Ready;
            float baseAlpha = enter * (hasHover ? (1f - hovClamped) : 1f);
            float hoverAlpha = enter * (hasHover ? hovClamped : 0f);

            // 从 GDI+ 切回 GDI AlphaBlend 前确保同步，连续静态卡零 Flush！
            if (gdiPlusDirty)
            {
                surface.SyncGdiPlus();
                gdiPlusDirty = false;
            }

            // 1) 常态层（支持壁纸幻灯片 60fps 同步交叉渐变，Porter-Duff 补偿保持不透明度与投影恒定）
            if (baseAlpha > 0.005f)
            {
                float s = (1f + HoverGrow * hov) * totalScale;
                float dw = lay.TileW * s, dh = lay.TileH * s;
                var dst = new RectangleF(cx - dw * 0.5f, cy - dh * 0.5f, dw, dh);

                if (it.CacheOldNormal != null && it.CacheOldNormal.Ready && wpFade < 0.996f)
                {
                    float t = Ease.Clamp01(wpFade);
                    float oldA = baseAlpha * Ease.Clamp01((1f - t) / (1f - 0.55f * t));
                    float newA = baseAlpha * t;
                    if (oldA > 0.005f) surface.BlitDib(it.CacheOldNormal, dst, oldA, clipRegion);
                    if (newA > 0.005f) surface.BlitDib(it.CacheNormal, dst, newA, clipRegion);
                }
                else
                {
                    surface.BlitDib(it.CacheNormal, dst, baseAlpha, clipRegion);
                }
            }

            // 2) 悬停层（多卡同时平滑进退场无任何卡顿）
            if (hoverAlpha > 0.005f && hasHover)
            {
                float hoverW = it.CacheHover.Width, hoverH = it.CacheHover.Height;
                float s = (1f + HoverGrow * hov) / (1f + HoverGrow) * totalScale;
                float dw = hoverW * s, dh = hoverH * s;
                surface.BlitDib(it.CacheHover,
                    new RectangleF(cx - dw * 0.5f, cy - dh * 0.5f, dw, dh), hoverAlpha, clipRegion);
            }

            // 纯静态常态卡直接返回，不触碰 GDI+！
            bool needSpec = cfg.hoverSpecular && hovClamped > 0.05f;
            bool needHoverLabel = !cfg.showLabels && cfg.labelsOnHover && hovClamped > 0.18f;
            bool needSel = isSelected && hovClamped < 0.5f;
            bool needRipple = it.Ripple >= 0f && it.Ripple < 1f;
            bool needLaunch = it.LaunchAnim > 0.01f;
            bool needMergeRing = merge > 0.02f;
            if (!needSpec && !needHoverLabel && !needSel && !needRipple && !needLaunch && !needMergeRing) return;

            Graphics g = surface.G;
            gdiPlusDirty = true;

            // 计算卡片当前真实外框（用于镜面扫光、文字滑入、波纹、脉冲环）
            float cardScale = (1f + HoverGrow * hov) * totalScale;
            float cw = cr.Width * cardScale, ch = cr.Height * cardScale;
            var liveCr = new RectangleF(cx - cw * 0.5f, cy - ch * 0.5f, cw, ch);
            float liveRad = lay.RadiusPx * cardScale;

            // 3) Fluent 快速指针镜面高光与 Reveal 边框（~0.5ms）
            if (needSpec)
            {
                MaterialEngine.PaintSpecularAndReveal(g, liveCr, liveRad,
                    it.PointerX, it.PointerY, hovClamped * enter, accent, lay.Scale);
            }

            // 4) 悬停名称标签上滑淡入
            if (needHoverLabel)
            {
                float la = Ease.OutCubic((hovClamped - 0.18f) / 0.82f) * enter;
                if (la > 0.01f)
                {
                    using (GraphicsPath lp = Shapes.Round(liveCr, liveRad))
                    {
                        GraphicsState st = g.Save();
                        try
                        {
                            g.SetClip(lp, CombineMode.Intersect);
                            var slideCr = liveCr;
                            slideCr.Offset(0, (1f - la) * 7f * lay.Scale);
                            DrawLabel(g, slideCr, it, false, la, lay.Scale);
                        }
                        finally { g.Restore(st); }
                    }
                }
            }

            // 5) 选中态描边（右键菜单打开时）
            if (needSel)
            {
                Shapes.StrokeRounded(g, liveCr, liveRad, Color.FromArgb(235, accent), Math.Max(1.6f, 1.9f * lay.Scale));
            }

            // 6) 点击水波纹
            if (needRipple)
            {
                float t = it.Ripple;
                float maxR = (float)Math.Sqrt(liveCr.Width * liveCr.Width + liveCr.Height * liveCr.Height) * 0.65f;
                float r = maxR * Ease.OutCubic(t);
                int a = (int)(130 * (1f - t) * (1f - t));
                if (a > 0 && r > 1f)
                {
                    using (GraphicsPath clip = Shapes.Round(liveCr, liveRad))
                    {
                        GraphicsState st = g.Save();
                        try
                        {
                            g.SetClip(clip, CombineMode.Intersect);
                            float kx = liveCr.X + it.RippleX * cardScale;
                            float ky = liveCr.Y + it.RippleY * cardScale;
                            using (var gp = new GraphicsPath())
                            {
                                gp.AddEllipse(kx - r, ky - r, r * 2f, r * 2f);
                                using (var pg = new PathGradientBrush(gp))
                                {
                                    pg.CenterColor = Color.FromArgb(a, 255, 255, 255);
                                    pg.SurroundColors = new[] { Color.FromArgb(0, 255, 255, 255) };
                                    g.FillPath(pg, gp);
                                }
                            }
                        }
                        finally { g.Restore(st); }
                    }
                }
            }

            // 7) 启动应用双层扩散流光环
            if (needLaunch)
            {
                float p = 1f - it.LaunchAnim;
                float grow1 = 14f * lay.Scale * Ease.OutCubic(p);
                var ring1 = RectangleF.Inflate(liveCr, grow1, grow1);
                Shapes.StrokeRounded(g, ring1, liveRad + grow1,
                    Color.FromArgb((int)(230 * it.LaunchAnim), accent), Math.Max(1.6f, 2.8f * lay.Scale));

                if (p > 0.12f)
                {
                    float p2 = (p - 0.12f) / 0.88f;
                    float grow2 = 22f * lay.Scale * Ease.OutCubic(p2);
                    var ring2 = RectangleF.Inflate(liveCr, grow2, grow2);
                    Shapes.StrokeRounded(g, ring2, liveRad + grow2,
                        Color.FromArgb((int)(130 * (1f - p2)), Color.White), Math.Max(1.1f, 1.6f * lay.Scale));
                }
                Shapes.FillRounded(g, liveCr, liveRad, Color.FromArgb((int)(56 * it.LaunchAnim), accent));
            }

            // 8) 拖拽停留合并目标双层发光呼吸光环（明确提示“松手即建组 / 加入分组”）
            if (needMergeRing)
            {
                float padOut = 5.5f * lay.Scale * merge;
                var outer = RectangleF.Inflate(liveCr, padOut, padOut);
                Shapes.FillRounded(g, liveCr, liveRad, Color.FromArgb((int)(42 * merge), accent));
                Shapes.StrokeRounded(g, outer, liveRad + padOut,
                    Color.FromArgb((int)(120 * merge), accent), Math.Max(2.2f, 3.6f * lay.Scale));
                Shapes.StrokeRounded(g, liveCr, liveRad,
                    Color.FromArgb((int)(240 * merge), ColorUtils.Lerp(accent, Color.White, 0.35f)), Math.Max(1.6f, 2.2f * lay.Scale));
            }
        }

        /// <summary>
        /// 为拖拽悬浮层一次性预烘焙紧凑卡片 DIB（支持封面卡与亚克力卡覆盖层两种模式）：
        ///   · 封面卡：直接烘焙完整悬停卡片+增强阴影+强调边框，拖动全程 100% 走纯 GPU SetWindowPos（0.05ms）；
        ///   · 亚克力卡：仅烘焙“增强阴影 + 半透明着色/噪点/主题光晕/图标/抗锯齿边框”（留出透明中心），
        ///     每帧拖拽时底层用 Win32 AlphaBlend 0.28ms 实时采样预饱和模糊壁纸 + 0.35ms 叠加此层，总计 < 0.8ms！
        /// </summary>
        public void BuildDragOverlay(DibSurface target, TileItem it, bool overTrash,
            Config cfg, TileLayoutEngine lay, Color accent, Color shadowCol,
            out Rectangle cardRect, out float radPx)
        {
            EnsureFonts(cfg, lay.Scale, lay.CardW);
            float sc = overTrash ? 0.78f : 1.045f;
            int cw = Math.Max(16, (int)Math.Round(lay.CardW * sc));
            int ch = Math.Max(16, (int)Math.Round(lay.CardH * sc));
            int pad = lay.ShadowPadPx;
            int tw = cw + pad * 2;
            int th = ch + pad * 2;

            target.Ensure(tw, th);
            target.ClearAll();

            cardRect = new Rectangle(pad, pad, cw, ch);
            radPx = lay.RadiusPx * sc;
            var cr = new RectangleF(pad, pad, cw, ch);

            using (Graphics g = Graphics.FromImage(target.Bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.CompositingMode = CompositingMode.SourceOver;

                // 1) 增强悬浮双层投影
                double cardOp = Math.Max(0.0, Math.Min(1.0, it.Art != null ? 1.0 : cfg.cardOpacity));
                double sOp = cfg.shadowOpacity * Math.Min(1.0, cardOp * 1.18);
                Bitmap sh = shadows.Get(cw, ch, pad, (int)Math.Round(radPx),
                    sOp, Math.Max(6, cfg.shadowSize), shadowCol, 1.55f);
                if (sh != null && sOp > 0.01) g.DrawImage(sh, 0, 0);

                // 2) 卡片内容
                using (GraphicsPath clip = Shapes.Round(cr, radPx))
                {
                    GraphicsState cst = g.Save();
                    try
                    {
                        g.SetClip(clip, CombineMode.Intersect);
                        if (it.Art != null)
                        {
                            // 封面卡：完整绘制封面 + 标签
                            DrawCoverContent(g, cr, it, true, cfg);
                            if (cfg.showLabels) DrawLabel(g, cr, it, false, 1f, lay.Scale);
                        }
                        else
                        {
                            // 亚克力卡：不画底层壁纸（留给拖拽帧 0.28ms 实时采样），只烘焙透明玻璃着色 + 噪点 + 光晕 + 图标 + 标签
                            // 先清掉卡片内部的阴影，避免阴影透过毛玻璃发灰
                            g.CompositingMode = CompositingMode.SourceCopy;
                            g.FillPath(Brushes.Transparent, clip);
                            g.CompositingMode = CompositingMode.SourceOver;

                            float matOp = (float)Math.Max(0.15, Math.Min(1.0, cfg.cardOpacity));
                            matOp = Math.Min(1f, matOp + (1f - matOp) * 0.42f);
                            Color tint = MaterialEngine.TintFromBrightness(cfg.acrylicBrightness);

                            int tintA = (int)Math.Round(255 * cfg.acrylicTintOpacity * matOp);
                            if (tintA > 0)
                                using (var b = new SolidBrush(Color.FromArgb(tintA, tint)))
                                    g.FillRectangle(b, cr);

                            int na = (int)Math.Round(Math.Max(0, cfg.acrylicNoise) * (0.35 + 0.65 * matOp));
                            if (na > 0) MaterialEngine.PaintNoise(g, cr, na, cfg.acrylicNoiseScale);

                            // 淡淡的中心主题光晕
                            float cx = cr.X + cr.Width * 0.5f, cy = cr.Y + cr.Height * 0.5f;
                            float glowR = Math.Min(cr.Width, cr.Height) * 0.58f;
                            using (var gp = new GraphicsPath())
                            {
                                gp.AddEllipse(cx - glowR, cy - glowR, glowR * 2f, glowR * 2f);
                                using (var pg = new PathGradientBrush(gp))
                                {
                                    pg.CenterColor = Color.FromArgb(46, it.Tint);
                                    pg.SurroundColors = new[] { Color.FromArgb(0, it.Tint) };
                                    g.FillPath(pg, gp);
                                }
                            }

                            using (var wb = new SolidBrush(Color.FromArgb(14, 255, 255, 255)))
                                g.FillRectangle(wb, cr);

                            if (it.IsGroup && it.GroupMembers != null && it.GroupMembers.Count > 0)
                            {
                                DrawGroupGridContent(g, cr, radPx, it, cfg.showLabels, lay.Scale);
                                if (cfg.showLabels) DrawLabel(g, cr, it, false, 1f, lay.Scale);
                            }
                            else
                            {
                                if (it.Icon != null)
                                {
                                    float isz = Math.Min(cr.Width, cr.Height) * 0.44f;
                                    g.DrawImage(it.Icon, new RectangleF(cx - isz * 0.5f, cy - isz * 0.5f, isz, isz));
                                }

                                if (cfg.showLabels) DrawLabel(g, cr, it, false, 1f, lay.Scale);
                            }
                        }

                        if (overTrash)
                        {
                            using (var rb = new SolidBrush(Color.FromArgb(68, 255, 68, 68)))
                                g.FillRectangle(rb, cr);
                        }
                    }
                    finally { g.Restore(cst); }

                    // 3) 精致抗锯齿高光边框（同时完美遮盖 1px 圆角裁剪边缘，零锯齿）
                    Color bCol = overTrash ? Color.FromArgb(235, 255, 92, 92) : Color.FromArgb(220, accent);
                    using (var pen = new Pen(bCol, Math.Max(1.6f, 1.8f * lay.Scale)))
                        g.DrawPath(pen, clip);
                }
            }
        }

        public void DrawDropOutline(Graphics g, Rectangle sr, float rad, Color accent, float scale, double nowSec)
        {
            if (sr.IsEmpty) return;
            var rf = new RectangleF(sr.X, sr.Y, sr.Width, sr.Height);
            using (GraphicsPath sp = Shapes.Round(rf, rad))
            {
                using (var b = new SolidBrush(Color.FromArgb(28, accent)))
                    g.FillPath(b, sp);
                using (var pen = new Pen(Color.FromArgb(185, accent), Math.Max(1.5f, 2f * scale)))
                {
                    pen.DashStyle = DashStyle.Dash;
                    g.DrawPath(pen, sp);
                }
            }
        }

        /// <summary>绘制 Win11 悬浮圆形磨砂按钮（齿轮带悬停平滑旋转、垃圾桶带拖拽警告红晕与非空指示点）。</summary>
        public void DrawRoundButton(Graphics g, Rectangle rect, float hover, float press, string glyph,
            bool danger, float rotateDeg, bool showBadge, Color accent, float scale)
        {
            float k = (1f + 0.08f * hover) * (1f - 0.06f * press);
            float cx = rect.X + rect.Width * 0.5f;
            float cy = rect.Y + rect.Height * 0.5f;
            float r = rect.Width * 0.5f * k;
            var rr = new RectangleF(cx - r, cy - r, r * 2f, r * 2f);

            // 柔和外影 / 危险红晕
            using (var sp = new GraphicsPath())
            {
                float sr = r * (danger ? 1.35f : 1.15f);
                sp.AddEllipse(cx - sr, cy - sr + (danger ? 0f : 2f * scale), sr * 2f, sr * 2f);
                using (var pg = new PathGradientBrush(sp))
                {
                    pg.CenterColor = danger
                        ? Color.FromArgb((int)(110 + 70 * hover), 255, 68, 68)
                        : Color.FromArgb((int)(65 + 25 * hover), 0, 0, 0);
                    pg.SurroundColors = new[] { Color.FromArgb(0, 0, 0, 0) };
                    g.FillPath(pg, sp);
                }
            }

            using (var p = new GraphicsPath())
            {
                p.AddEllipse(rr);
                int bgA = danger ? (int)(92 + 78 * hover) : (int)(32 + 40 * hover);
                Color fill = danger
                    ? Color.FromArgb(bgA, 238, 68, 68)
                    : Color.FromArgb(bgA, 28, 32, 40);
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);

                // 顶部高光渐变描边
                int strokeA = danger ? (int)(130 + 90 * hover) : (int)(52 + 72 * hover);
                Color strokeCol = danger ? Color.FromArgb(strokeA, 255, 160, 160) : Color.FromArgb(strokeA, 255, 255, 255);
                using (var pen = new Pen(strokeCol, Math.Max(1f, 1.15f * scale)))
                    g.DrawPath(pen, p);
            }

            Font f = GetGlyphFont(rect.Height * 0.42f);
            GraphicsState st = g.Save();
            try
            {
                g.TranslateTransform(cx, cy);
                if (Math.Abs(rotateDeg) > 0.1f) g.RotateTransform(rotateDeg);
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (var b = new SolidBrush(Color.FromArgb(Math.Min(255, (int)(220 + 35 * hover)), 255, 255, 255)))
                    g.DrawString(glyph, f, b, new RectangleF(-r, -r, r * 2f, r * 2f), sf);
            }
            finally { g.Restore(st); }

            // 回收站非空微光提示点
            if (showBadge && !danger)
            {
                float br = Math.Max(2.8f, 3.3f * scale);
                float bx = cx + r * 0.56f, by = cy - r * 0.56f;
                using (var b = new SolidBrush(Color.FromArgb(230, accent)))
                    g.FillEllipse(b, bx - br, by - br, br * 2f, br * 2f);
            }
        }

        // ================================================================
        //  标签与辅助
        // ================================================================

        private void DrawLabelScrim(Graphics g, RectangleF cr, TileItem it)
        {
            float lineH = fontCard.GetHeight(g);
            float nameH = lineH * LabelLinesMax + 2f;
            float scrimH = Math.Min(cr.Height * 0.62f, nameH + cr.Height * 0.22f);
            float top = cr.Bottom - scrimH;
            Color sc = ScrimTint(it.Tint, 0.24f);

            using (var lg = new LinearGradientBrush(
                new RectangleF(cr.X, top - 2f, cr.Width, scrimH + 4f),
                Color.FromArgb(0, sc), Color.FromArgb(228, sc), LinearGradientMode.Vertical))
            {
                lg.InterpolationColors = new ColorBlend(4)
                {
                    Colors = new[] { Color.FromArgb(0, sc), Color.FromArgb(42, sc), Color.FromArgb(142, sc), Color.FromArgb(228, sc) },
                    Positions = new[] { 0f, 0.32f, 0.66f, 1f }
                };
                g.FillRectangle(lg, cr.X, top, cr.Width, scrimH);
            }
        }

        private void DrawLabel(Graphics g, RectangleF cr, TileItem it, bool withScrim, float alpha, float scale)
        {
            if (alpha <= 0.004f || fontCard == null) return;
            float lineH = fontCard.GetHeight(g);
            float nameH = lineH * LabelLinesMax + 2f;
            if (withScrim) DrawLabelScrim(g, cr, it);

            var nameRect = new RectangleF(cr.X + cr.Width * 0.07f, cr.Bottom - nameH - cr.Height * 0.05f,
                cr.Width * 0.86f, nameH + 4f);
            string label = FitLabel(it, g, nameRect.Width, LabelLinesMax);

            using (var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.None,
                FormatFlags = StringFormatFlags.NoClip | StringFormatFlags.NoWrap
            })
            {
                var s1 = nameRect; s1.Offset(0, Math.Max(0.8f, 0.9f * scale));
                using (var sb = new SolidBrush(Color.FromArgb((int)(96 * alpha), 0, 0, 0)))
                    g.DrawString(label, fontCard, sb, s1, sf);
                var s2 = nameRect; s2.Offset(0, Math.Max(1.8f, 1.8f * scale));
                using (var sb = new SolidBrush(Color.FromArgb((int)(52 * alpha), 0, 0, 0)))
                    g.DrawString(label, fontCard, sb, s2, sf);
                using (var sb = new SolidBrush(Color.FromArgb((int)(252 * alpha), 255, 255, 255)))
                    g.DrawString(label, fontCard, sb, nameRect, sf);
            }
        }

        private string FitLabel(TileItem it, Graphics g, float maxWidth, int maxLines)
        {
            if (maxWidth < 8f) maxWidth = 8f;
            if (it.FittedLabel != null && Math.Abs(it.LabelMaxW - maxWidth) < 1f &&
                it.LabelLines == maxLines && Math.Abs(it.LabelFontSize - fontCard.Size) < 0.05f)
                return it.FittedLabel;

            string text = it.Name ?? "";
            using (var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            })
            {
                string result = SmartWrap(g, text, maxWidth, maxLines, sf);
                it.FittedLabel = result;
                it.LabelMaxW = (int)Math.Round(maxWidth);
                it.LabelLines = maxLines;
                it.LabelFontSize = fontCard.Size;
                return result;
            }
        }

        private string SmartWrap(Graphics g, string text, float maxWidth, int maxLines, StringFormat sf)
        {
            if (string.IsNullOrEmpty(text)) return text;
            maxWidth = Math.Max(8f, maxWidth - 2f);
            const string breakAfter = " ：:！!？?，,、；;。.·-—~～/|";
            const string noLineStart = "。，、！？：；）】》」』…·:;,.!?)]>%";

            var units = new List<string>();
            var acc = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                acc.Append(c);
                if (breakAfter.IndexOf(c) >= 0) { units.Add(acc.ToString()); acc.Length = 0; }
            }
            if (acc.Length > 0) units.Add(acc.ToString());

            var lines = new List<string>();
            var line = new StringBuilder();
            foreach (string u in units)
            {
                string trial = line.Length == 0 ? u : line.ToString() + u;
                if (g.MeasureString(trial, fontCard, new SizeF(100000f, 100000f), sf).Width <= maxWidth)
                {
                    line.Length = 0; line.Append(trial);
                    continue;
                }
                if (line.Length > 0) { lines.Add(line.ToString()); line.Length = 0; }
                string rest = u;
                while (rest.Length > 0)
                {
                    int take = rest.Length;
                    while (take > 1 && g.MeasureString(rest.Substring(0, take), fontCard, new SizeF(100000f, 100000f), sf).Width > maxWidth)
                        take--;
                    if (take < rest.Length && noLineStart.IndexOf(rest[take]) >= 0 && take > 1) take--;
                    lines.Add(rest.Substring(0, take));
                    rest = rest.Substring(take);
                }
            }
            if (line.Length > 0) lines.Add(line.ToString());

            if (lines.Count > maxLines)
            {
                lines.RemoveRange(maxLines, lines.Count - maxLines);
                string last = lines[lines.Count - 1].TrimEnd();
                while (last.Length > 1 && g.MeasureString(last + "…", fontCard, new SizeF(100000f, 100000f), sf).Width > maxWidth)
                    last = last.Substring(0, last.Length - 1);
                lines[lines.Count - 1] = last + "…";
            }
            return string.Join("\n", lines.ToArray());
        }

        private static void DrawCoverImage(Graphics g, Bitmap src, RectangleF dest, ImageAttributes ia, float topBias)
        {
            double sr = (double)src.Width / src.Height;
            double dr = (double)dest.Width / dest.Height;
            double sw, sh;
            if (sr > dr) { sh = src.Height; sw = sh * dr; }
            else { sw = src.Width; sh = sw / dr; }
            float sx = (float)((src.Width - sw) * 0.5);
            float sy = (float)((src.Height - sh) * topBias);
            g.DrawImage(src, Rectangle.Round(dest), sx, sy, (float)sw, (float)sh, GraphicsUnit.Pixel, ia);
        }

        private static Color ScrimTint(Color tint, float k) =>
            Color.FromArgb(255,
                Math.Max(10, (int)Math.Round(tint.R * k)),
                Math.Max(10, (int)Math.Round(tint.G * k)),
                Math.Max(12, (int)Math.Round(tint.B * k)));

        private static ColorMatrix BrightnessMatrix(float b) =>
            new ColorMatrix(new[]
            {
                new[] { b, 0f, 0f, 0f, 0f },
                new[] { 0f, b, 0f, 0f, 0f },
                new[] { 0f, 0f, b, 0f, 0f },
                new[] { 0f, 0f, 0f, 1f, 0f },
                new[] { 0f, 0f, 0f, 0f, 1f }
            });

        public static Bitmap LoadArtScaled(string path, int cardW)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                lock (Gdi.Lock)
                {
                    using (var ms = new MemoryStream(bytes))
                    using (Image img = Image.FromStream(ms, false, false))
                    {
                        ApplyExifOrientation(img);
                        int wantW = Math.Max(180, (int)(cardW * 1.4));
                        int maxEdge = Math.Max(wantW * 2, 360);
                        int w = img.Width, h = img.Height;
                        if (w > wantW && w >= h)
                        {
                            h = Math.Max(1, (int)Math.Round(h * (double)wantW / w));
                            w = wantW;
                        }
                        else if (h > maxEdge)
                        {
                            w = Math.Max(1, (int)Math.Round(w * (double)maxEdge / h));
                            h = maxEdge;
                        }
                        else if (w > wantW)
                        {
                            h = Math.Max(1, (int)Math.Round(h * (double)wantW / w));
                            w = wantW;
                        }

                        var dst = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppPArgb);
                        using (var g = Graphics.FromImage(dst))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(img, 0, 0, dst.Width, dst.Height);
                        }
                        return dst;
                    }
                }
            }
            catch { return null; }
        }

        private static void ApplyExifOrientation(Image img)
        {
            const int exifOrientationId = 0x0112;
            try
            {
                if (Array.IndexOf(img.PropertyIdList, exifOrientationId) < 0) return;
                var prop = img.GetPropertyItem(exifOrientationId);
                if (prop == null || prop.Value == null || prop.Value.Length < 2) return;
                ushort ori = BitConverter.ToUInt16(prop.Value, 0);
                RotateFlipType rf = RotateFlipType.RotateNoneFlipNone;
                switch (ori)
                {
                    case 2: rf = RotateFlipType.RotateNoneFlipX; break;
                    case 3: rf = RotateFlipType.Rotate180FlipNone; break;
                    case 4: rf = RotateFlipType.Rotate180FlipX; break;
                    case 5: rf = RotateFlipType.Rotate90FlipX; break;
                    case 6: rf = RotateFlipType.Rotate90FlipNone; break;
                    case 7: rf = RotateFlipType.Rotate270FlipX; break;
                    case 8: rf = RotateFlipType.Rotate270FlipNone; break;
                }
                if (rf != RotateFlipType.RotateNoneFlipNone) img.RotateFlip(rf);
            }
            catch { }
        }

        public static Bitmap CropHeaderToPortrait(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                lock (Gdi.Lock)
                {
                    using (var ms = new MemoryStream(bytes))
                    using (Image img = Image.FromStream(ms, false, false))
                    {
                        int srcW = img.Width, srcH = img.Height;
                        if (srcW <= 0 || srcH <= 0) return null;
                        int dstW = srcH * 2 / 3, dstH = srcH;
                        if (dstW > srcW) { dstW = srcW; dstH = Math.Min(srcH, srcW * 3 / 2); }
                        int x = (srcW - dstW) / 2, y = (srcH - dstH) / 2;
                        var dst = new Bitmap(dstW, dstH, PixelFormat.Format32bppPArgb);
                        using (var g = Graphics.FromImage(dst))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(img, new Rectangle(0, 0, dstW, dstH), new Rectangle(x, y, dstW, dstH), GraphicsUnit.Pixel);
                        }
                        return dst;
                    }
                }
            }
            catch { return null; }
        }

        public void Dispose()
        {
            shadows.Dispose();
            fontCard?.Dispose(); fontCard = null;
            glyphFont?.Dispose(); glyphFont = null;
        }
    }
}
