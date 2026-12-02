using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

namespace TileDesk
{
    /// <summary>
    /// 磁贴墙布局引擎：负责网格计算、自由/自动排列、障碍物精准避让与滚动边界。
    /// 已修复旧版 ObstacleRects() 中 Inflate(+tol) 写反（应为内缩容差）与 npMargin 未乘 scale 的单位 Bug。
    /// </summary>
    internal sealed class TileLayoutEngine
    {
        public float Scale = 1f;
        public int ClientW, ClientH;
        public int CardW, CardH, GapPx, PadPx;
        public float RadiusPx = 12f;
        public int ShadowPadPx = 28;
        public int TileW, TileH;

        public int Cols = 1;
        public int GridLeft, GridTop, ViewH;
        public float MaxScroll;

        public Rectangle CtrlRect = Rectangle.Empty;
        public Rectangle TrashRect = Rectangle.Empty;

        public int[] CellCol = new int[0];
        public int[] CellRow = new int[0];
        public readonly Dictionary<int, int> CellOwner = new Dictionary<int, int>();

        public static int CellKey(int col, int row) => col * 4096 + row;

        public static string PosKey(TileItem it)
        {
            if (it == null) return "";
            try { return Path.GetFileName(it.Path); } catch { return it.Name ?? ""; }
        }

        public void ComputeMetrics(Config cfg, float scale, int clientW, int clientH)
        {
            Scale = scale;
            ClientW = Math.Max(1, clientW);
            ClientH = Math.Max(1, clientH);

            CardW = Math.Max(48, (int)Math.Round(cfg.cardWidth * scale));
            CardH = Math.Max(48, (int)Math.Round(cfg.cardHeight * scale));
            GapPx = Math.Max(2, (int)Math.Round(cfg.gap * scale));
            PadPx = Math.Max(4, (int)Math.Round(cfg.padding * scale));
            RadiusPx = (float)Math.Max(0, cfg.cornerRadius * scale);
            ShadowPadPx = Math.Max(14, (int)Math.Round(Math.Max(cfg.shadowSize, 20) * scale));
            TileW = CardW + ShadowPadPx * 2;
            TileH = CardH + ShadowPadPx * 2;

            int availW = ClientW - PadPx * 2;
            Cols = availW < CardW ? 1 : Math.Max(1, (availW + GapPx) / (CardW + GapPx));
            int gridW = Cols * CardW + Math.Max(0, Cols - 1) * GapPx;
            GridLeft = PadPx + Math.Max(0, (availW - gridW) / 2);

            int cs = Math.Max(24, (int)Math.Round(40 * scale));
            int cm = Math.Max(8, (int)Math.Round(20 * scale));
            int bgap = Math.Max(6, (int)Math.Round(10 * scale));
            int lift = Math.Max(0, (int)Math.Round(cfg.bottomLift * scale));
            CtrlRect = new Rectangle(ClientW - cm - cs, ClientH - cm - cs - lift, cs, cs);
            TrashRect = new Rectangle(CtrlRect.X - bgap - cs, CtrlRect.Y, cs, cs);
        }

        public Rectangle NowPlayingRect(Config cfg)
        {
            if (!cfg.showNowPlaying) return Rectangle.Empty;
            int m = Math.Max(4, (int)Math.Round(cfg.npMargin * Scale));
            int pw = Math.Max(320, (int)Math.Round(cfg.npWidth * Scale));
            int ph = Math.Max(48, (int)Math.Round(cfg.npHeight * Scale));
            return new Rectangle(m, ClientH - m - ph, pw, ph);
        }

        public Rectangle DeskInfoRect(Config cfg, int infoW, int infoH, int npBarCenterY)
        {
            if (!cfg.showDeskInfo || infoW <= 0 || infoH <= 0) return Rectangle.Empty;
            int gap = (int)Math.Round(14 * Scale);
            int x = TrashRect.Left - gap - infoW;
            int y = CtrlRect.Bottom - infoH;
            if (cfg.showNowPlaying && npBarCenterY > 0)
            {
                Rectangle np = NowPlayingRect(cfg);
                if (!np.IsEmpty)
                    y = np.Top + npBarCenterY - infoH / 2 + (int)Math.Round(16 * Scale);
            }
            if (x < PadPx) x = PadPx;
            if (y < PadPx) y = PadPx;
            if (y + infoH > ClientH - 4) y = Math.Max(4, ClientH - 4 - infoH);
            return new Rectangle(x, y, infoW, infoH);
        }

        public Rectangle SpectrumRect(Config cfg)
        {
            if (!cfg.showSpectrum) return Rectangle.Empty;
            int w = Math.Max(120, (int)Math.Round(ClientW * Math.Max(0.15, Math.Min(1.0, cfg.spectrumWidth))));
            int h = Math.Max(36, (int)Math.Round((cfg.spectrumHeight + 18) * Scale));
            if (h > ClientH / 2) h = ClientH / 2;
            int x = (ClientW - w) / 2;
            int y = ClientH - h;
            return new Rectangle(x, y, w, h);
        }

        public Rectangle[] ObstacleRects(Config cfg, Rectangle deskInfoRect)
        {
            // 内缩容差：卡片投影或边缘轻微贴近浮层不算重叠，修复旧版写反成外扩的问题
            int tol = (int)Math.Round(8 * Scale);
            var list = new List<Rectangle>(3);
            if (cfg.showControlButton && !CtrlRect.IsEmpty)
            {
                Rectangle b = TrashRect.IsEmpty ? CtrlRect : Rectangle.Union(CtrlRect, TrashRect);
                b.Inflate(-Math.Min(tol, b.Width / 4), -Math.Min(tol, b.Height / 4));
                list.Add(b);
            }
            if (cfg.showNowPlaying)
            {
                Rectangle np = NowPlayingRect(cfg);
                if (!np.IsEmpty)
                {
                    np.Inflate(-tol, -Math.Min(tol, np.Height / 4));
                    list.Add(np);
                }
            }
            if (!deskInfoRect.IsEmpty)
            {
                Rectangle di = deskInfoRect;
                di.Inflate(-tol, -Math.Min(tol, di.Height / 4));
                list.Add(di);
            }
            return list.ToArray();
        }

        public void LayoutItems(Config cfg, IList<TileItem> items, Rectangle deskInfoRect, bool allowNudge, out bool positionsChanged)
        {
            positionsChanged = false;
            AssignCells(cfg, items);

            // 活的上界留空：底部放不下时自动适度压缩顶部留白（最低 10px），保住更多可用空间
            GridTop = PadPx;
            int contentH = ContentHeight();
            Rectangle[] obs = ObstacleRects(cfg, deskInfoRect);
            int obsBand = ObstacleBandPx(obs);
            if (obsBand > 0 && contentH > 0)
            {
                int obsTop = ClientH - obsBand;
                int wantTop = obsTop - (int)Math.Round(10 * Scale) - contentH;
                if (wantTop < GridTop)
                    GridTop = Math.Max((int)Math.Round(10 * Scale), wantTop);
            }

            ViewH = Math.Max(CardH, ClientH - GridTop - PadPx);
            int baseScroll = Math.Max(0, contentH - ViewH);
            MaxScroll = baseScroll > 0 ? baseScroll + obsBand : 0;

            if (allowNudge && baseScroll <= 0 && !cfg.autoArrange)
                positionsChanged = NudgeCardsOutOfObstacles(items, obs);
        }

        public void AssignCells(Config cfg, IList<TileItem> items)
        {
            int n = items.Count;
            if (CellCol.Length != n) { CellCol = new int[n]; CellRow = new int[n]; }
            CellOwner.Clear();
            int useCols = Math.Max(1, Cols);

            if (cfg.autoArrange)
            {
                for (int i = 0; i < n; i++)
                {
                    int c = i % useCols, r = i / useCols;
                    CellCol[i] = c; CellRow[i] = r;
                    items[i].CellCol = c; items[i].CellRow = r;
                    CellOwner[CellKey(c, r)] = i;
                }
                return;
            }

            var saved = ParseSavedPositions(cfg);
            for (int i = 0; i < n; i++)
            {
                TileItem it = items[i];
                int c = it.CellCol, r = it.CellRow;
                if ((c < 0 || r < 0) && saved.TryGetValue(PosKey(it), out int[] p)) { c = p[0]; r = p[1]; }
                if (c < 0 || c >= useCols || r < 0) { c = -1; r = -1; }
                it.CellCol = c; it.CellRow = r;
            }
            for (int i = 0; i < n; i++)
            {
                TileItem it = items[i];
                if (it.CellCol < 0) continue;
                int k = CellKey(it.CellCol, it.CellRow);
                if (CellOwner.ContainsKey(k)) { it.CellCol = -1; it.CellRow = -1; continue; }
                CellCol[i] = it.CellCol; CellRow[i] = it.CellRow;
                CellOwner[k] = i;
            }
            int scan = 0;
            for (int i = 0; i < n; i++)
            {
                TileItem it = items[i];
                if (it.CellCol >= 0) continue;
                for (int guard = 0; guard < 65536; guard++)
                {
                    int c = scan % useCols, r = scan / useCols;
                    scan++;
                    int k = CellKey(c, r);
                    if (CellOwner.ContainsKey(k)) continue;
                    CellCol[i] = c; CellRow[i] = r;
                    it.CellCol = c; it.CellRow = r;
                    CellOwner[k] = i;
                    break;
                }
            }
        }

        private bool NudgeCardsOutOfObstacles(IList<TileItem> items, Rectangle[] obs)
        {
            if (items.Count == 0 || obs.Length == 0) return false;
            int n = Math.Min(items.Count, CellRow.Length);
            int moved = 0;
            for (int i = 0; i < n; i++)
            {
                int row0 = CellRow[i];
                if (row0 <= 0) continue;
                int col = CellCol[i];
                Rectangle r0 = CellRect(col, row0, 0);
                if (!HitsAny(r0, obs)) continue;

                int oldKey = CellKey(col, row0);
                if (CellOwner.TryGetValue(oldKey, out int own) && own == i) CellOwner.Remove(oldKey);

                int row = row0 - 1;
                while (row >= 0)
                {
                    int key = CellKey(col, row);
                    if (!CellOwner.ContainsKey(key) && !HitsAny(CellRect(col, row, 0), obs)) break;
                    row--;
                }
                if (row < 0) row = row0; // 上方全满，留原位避免乱跳
                CellRow[i] = row;
                items[i].CellRow = row;
                CellOwner[CellKey(col, row)] = i;
                if (row != row0) moved++;
            }
            return moved > 0;
        }

        private static bool HitsAny(Rectangle r, Rectangle[] obs)
        {
            for (int i = 0; i < obs.Length; i++)
                if (r.IntersectsWith(obs[i])) return true;
            return false;
        }

        public int ObstacleBandPx(Rectangle[] obs)
        {
            int band = 0;
            for (int i = 0; i < obs.Length; i++)
                band = Math.Max(band, ClientH - obs[i].Top);
            return band;
        }

        public int ContentHeight()
        {
            int maxRow = 0;
            for (int i = 0; i < CellRow.Length; i++) if (CellRow[i] > maxRow) maxRow = CellRow[i];
            int rows = CellRow.Length > 0 ? maxRow + 1 : 0;
            return rows > 0 ? rows * CardH + (rows - 1) * GapPx : 0;
        }

        public Rectangle CellRect(int col, int row, float scroll)
        {
            int x = GridLeft + col * (CardW + GapPx);
            int y = GridTop + row * (CardH + GapPx) - (int)Math.Round(scroll);
            return new Rectangle(x, y, CardW, CardH);
        }

        public RectangleF CellRectF(float col, float row, float scroll)
        {
            float x = GridLeft + col * (CardW + GapPx);
            float y = GridTop + row * (CardH + GapPx) - scroll;
            return new RectangleF(x, y, CardW, CardH);
        }

        public Rectangle CellRectContent(int col, int row) =>
            new Rectangle(GridLeft + col * (CardW + GapPx), GridTop + row * (CardH + GapPx), CardW, CardH);

        public Rectangle CardRect(int i, float scroll) =>
            (i < 0 || i >= CellCol.Length) ? Rectangle.Empty : CellRect(CellCol[i], CellRow[i], scroll);

        public Rectangle GridBand()
        {
            int pad = ShadowPadPx + 14;
            int gridW = Cols * CardW + Math.Max(0, Cols - 1) * GapPx;
            int x = Math.Max(0, GridLeft - pad);
            int right = Math.Min(ClientW, GridLeft + gridW + pad);
            return new Rectangle(x, 0, Math.Max(1, right - x), ClientH);
        }

        public int IndexAt(Point pt, float scroll)
        {
            int relX = pt.X - GridLeft;
            int relY = pt.Y - GridTop + (int)Math.Round(scroll);
            if (relX < 0 || relY < 0) return -1;
            int cellX = CardW + GapPx, cellY = CardH + GapPx;
            int col = relX / cellX, row = relY / cellY;
            if (relX - col * cellX > CardW || relY - row * cellY > CardH) return -1;
            if (CellOwner.TryGetValue(CellKey(col, row), out int idx))
                return (idx >= 0 && idx < CellCol.Length) ? idx : -1;
            return -1;
        }

        /// <summary>
        /// 判定点是否落在某张卡片的“中心合并核心区”内（自动排列与自由排列均严格按当前视觉槽位命中，
        /// 绝不对已换位让出的原空框误触发回吸合并）：
        ///   · 目标为已有分组卡：中心 74%（四边各留 13%），从左右拖进文件夹更从容；
        ///   · 目标为普通单卡：中心 64%（四边各留 18%），兼顾建组与边缘换位。
        /// </summary>
        public int CoreMergeTargetAt(Point pt, float scroll, int excludeIndex, IList<TileItem> items,
            int[] previewOrder = null, int swappedIndex = -1, int swapToCol = -1, int swapToRow = -1)
        {
            if (items == null || items.Count == 0) return -1;

            int idx = -1;
            Rectangle r = Rectangle.Empty;

            if (previewOrder != null && previewOrder.Length > 0 && Cols > 0)
            {
                int relX = pt.X - GridLeft;
                int relY = pt.Y - GridTop + (int)Math.Round(scroll);
                if (relX < 0 || relY < 0) return -1;
                int cellX = CardW + GapPx, cellY = CardH + GapPx;
                int col = relX / cellX, row = relY / cellY;
                if (col < 0 || col >= Cols || relX - col * cellX > CardW || relY - row * cellY > CardH) return -1;
                int slot = row * Cols + col;
                if (slot < 0 || slot >= previewOrder.Length) return -1;
                idx = previewOrder[slot];
                if (idx < 0 || idx == excludeIndex || idx >= items.Count) return -1;
                r = CellRect(col, row, scroll);
            }
            else
            {
                // 自由排列：若已有卡片换位让出原格（swappedIndex >= 0），原格现为落位虚线框，
                // 绝不把原格当作 swappedIndex 来触发回吸合并；仅在 swappedIndex 当前让位后的新格命中它。
                if (swappedIndex >= 0 && swappedIndex != excludeIndex && swappedIndex < items.Count &&
                    swapToCol >= 0 && swapToRow >= 0)
                {
                    Rectangle movedR = CellRect(swapToCol, swapToRow, scroll);
                    if (movedR.Contains(pt))
                    {
                        idx = swappedIndex;
                        r = movedR;
                    }
                }

                if (idx < 0)
                {
                    int hit = IndexAt(pt, scroll);
                    if (hit < 0 || hit == excludeIndex || hit == swappedIndex || hit >= items.Count) return -1;
                    idx = hit;
                    r = CardRect(idx, scroll);
                }
            }

            if (r.IsEmpty) return -1;
            float edgeRatio = items[idx] != null && items[idx].IsGroup ? 0.13f : 0.18f;
            int mx = (int)Math.Round(r.Width * edgeRatio);
            int my = (int)Math.Round(r.Height * edgeRatio);
            Rectangle core = Rectangle.Inflate(r, -mx, -my);
            return core.Contains(pt) ? idx : -1;
        }

        public void CellAt(Point pt, float scroll, Rectangle[] obs, out int col, out int row)
        {
            int relX = pt.X - GridLeft;
            int relY = pt.Y - GridTop + (int)Math.Round(scroll);
            int cellX = CardW + GapPx, cellY = CardH + GapPx;
            col = Math.Max(0, Math.Min(Math.Max(0, Cols - 1), relX / cellX));
            row = Math.Max(0, relY / cellY);
            if (obs != null && obs.Length > 0)
            {
                int guard = 0;
                while (row > 0 && guard++ < 64 && HitsAny(CellRect(col, row, scroll), obs))
                    row--;
            }
        }

        public void CellAtF(Point pt, float scroll, out float col, out float row)
        {
            col = (pt.X - CardW * 0.5f - GridLeft) / (float)(CardW + GapPx);
            row = (pt.Y - CardH * 0.5f - GridTop + scroll) / (float)(CardH + GapPx);
        }

        public int InsertIndexAt(Point pt, float scroll, int count)
        {
            int relX = pt.X - GridLeft;
            int relY = pt.Y - GridTop + (int)Math.Round(scroll);
            int cellX = CardW + GapPx, cellY = CardH + GapPx;
            int col = Math.Max(0, Math.Min(Cols - 1, relX / cellX));
            int row = Math.Max(0, relY / cellY);
            int idx = row * Cols + col;
            if (relX - col * cellX > CardW / 2) idx++;
            return Math.Max(0, Math.Min(count, idx));
        }

        public static void SavePositions(Config cfg, IList<TileItem> items, int[] cellCol, int[] cellRow)
        {
            var list = new List<string>(items.Count);
            for (int i = 0; i < items.Count && i < cellCol.Length; i++)
                list.Add($"{PosKey(items[i])}|{cellCol[i]}|{cellRow[i]}");
            cfg.positions = list;
        }

        private static Dictionary<string, int[]> ParseSavedPositions(Config cfg)
        {
            var map = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            if (cfg.positions == null) return map;
            foreach (string s in cfg.positions)
            {
                if (string.IsNullOrEmpty(s)) continue;
                string[] parts = s.Split('|');
                if (parts.Length == 3 && int.TryParse(parts[1], out int c) && int.TryParse(parts[2], out int r))
                    map[parts[0]] = new[] { c, r };
            }
            return map;
        }
    }
}
