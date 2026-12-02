using System;
using System.Collections.Generic;
using System.Drawing;

namespace TileDesk
{
    /// <summary>
    /// 桌面磁贴项：整合元数据、位图素材、预烘焙缓存与独立的物理动效状态。
    /// 实现 IDisposable，确保在刷新/移除/退出时彻底释放非托管位图资源。
    /// </summary>
    public sealed class TileItem : IDisposable
    {
        // ---- 元数据 ----
        public string Name;
        public string Path;
        public string Kind;          // lnk | url | exe | folder | file | group
        public string SteamId;
        public string IconSource;
        public DateTime Stamp;
        public string ArtPath;

        // ---- 真实桌面文件夹分组（GroupMembers 非空即代表桌面文件夹卡片，拥有其子项位图所有权）----
        public string GroupId;
        public List<TileItem> GroupMembers;
        public bool IsGroup => GroupMembers != null;

        // ---- 源素材 ----
        public Bitmap Icon;
        public Bitmap Art;
        public Bitmap Header;
        public Color Tint = Color.FromArgb(60, 72, 98);

        // ---- 布局与缓存 ----
        public int CellCol = -1;
        public int CellRow = -1;
        internal DibSurface CacheNormal;
        internal DibSurface CacheOldNormal; // 壁纸轮换平滑交叉渐变期间的临时旧壁纸缓存（渐变结束即释放）
        internal DibSurface CacheHover;
        public int CacheEpoch = -1;
        public int CacheCol = -1;
        public int CacheRow = -1;

        // ---- 标签换行缓存 ----
        public string FittedLabel;
        public int LabelMaxW;
        public int LabelLines;
        public float LabelFontSize;

        // ---- 物理动效状态（每张卡片完全独立，支持多卡波浪悬停与错峰入场）----
        public Spring1D HoverSpring = new Spring1D(0f, 360f, 0.78f);   // 0..1 悬停放大/上浮
        public Spring1D PressSpring = new Spring1D(0f, 520f, 0.82f);   // 0..1 按下微压回弹
        public Spring1D EnterSpring = new Spring1D(1f, 260f, 0.72f);   // 0..1 错峰弹入
        public Spring1D MergeSpring = new Spring1D(0f, 380f, 0.72f);   // 0..1 拖拽停留合并目标弹性放大与光环
        public float EnterDelay;                                        // 错峰入场延迟（秒）
        public bool EnterStarted = true;

        public Spring2D PosSpring = new Spring2D(0f, 0f, 300f, 0.74f); // 网格坐标（列, 行）弹簧位置
        public bool PosSpringInit;

        // 鼠标在卡片上的局部归一化坐标 (-1..1)，用于镜面扫光与 Reveal 边框追踪
        public float PointerX;
        public float PointerY;
        public bool PointerInside;

        // 点击波纹与启动脉冲
        public float Ripple = -1f;
        public float RippleX;
        public float RippleY;
        public float LaunchAnim;

        public bool IsAnimating =>
            HoverSpring.IsActive || PressSpring.IsActive || MergeSpring.IsActive ||
            (!EnterStarted || EnterSpring.IsActive) ||
            (PosSpringInit && PosSpring.IsActive) ||
            Ripple >= 0f || LaunchAnim > 0.001f;

        /// <summary>仅释放预烘焙缓存（重绘尺寸/样式时调用）。</summary>
        public void DropCache()
        {
            lock (Gdi.Lock)
            {
                if (CacheNormal != null) { try { CacheNormal.Dispose(); } catch { } CacheNormal = null; }
                if (CacheOldNormal != null) { try { CacheOldNormal.Dispose(); } catch { } CacheOldNormal = null; }
                if (CacheHover != null) { try { CacheHover.Dispose(); } catch { } CacheHover = null; }
            }
            CacheEpoch = -1;
            CacheCol = -1;
            CacheRow = -1;
        }

        /// <summary>彻底释放所有位图（项目被移除或程序退出时在安全时机调用）。</summary>
        public void Dispose()
        {
            DropCache();
            if (GroupMembers != null)
            {
                foreach (var m in GroupMembers)
                    try { m?.Dispose(); } catch { }
                GroupMembers = null;
            }
            lock (Gdi.Lock)
            {
                if (Icon != null) { try { Icon.Dispose(); } catch { } Icon = null; }
                if (Art != null) { try { Art.Dispose(); } catch { } Art = null; }
                if (Header != null) { try { Header.Dispose(); } catch { } Header = null; }
            }
        }
    }

    internal sealed class MenuEntry
    {
        public string Text;
        public string Glyph;
        public bool Separator;
        public bool Enabled = true;
        public bool Checkable;
        public bool CheckedState;
        public bool Danger;
        public Action Action;

        public static MenuEntry Item(string text, Action action, string glyph = null) =>
            new MenuEntry { Text = text, Action = action, Glyph = glyph ?? DefaultGlyph(text) };

        public static MenuEntry Check(string text, bool isChecked, Action action, string glyph = null) =>
            new MenuEntry { Text = text, Checkable = true, CheckedState = isChecked, Action = action, Glyph = glyph ?? DefaultGlyph(text) };

        public static MenuEntry DangerItem(string text, Action action, string glyph = null) =>
            new MenuEntry { Text = text, Danger = true, Action = action, Glyph = glyph ?? DefaultGlyph(text) };

        public static MenuEntry Sep() => new MenuEntry { Separator = true, Enabled = false };

        private static string DefaultGlyph(string t)
        {
            if (string.IsNullOrEmpty(t)) return "";
            if (t.Contains("展开分组")) return "\uE8B7";
            if (t.Contains("解散分组")) return "\uE89F";
            if (t.Contains("移出分组")) return "\uE89E";
            if (t.Contains("设置")) return "\uE713";
            if (t.Contains("刷新")) return "\uE72C";
            if (t.Contains("壁纸")) return "\uEB9F";
            if (t.Contains("自动排列")) return "\uF0E2";
            if (t.Contains("重置")) return "\uE777";
            if (t.Contains("隐藏") || t.Contains("显示")) return "\uE7B3";
            if (t.Contains("开机") || t.Contains("自启")) return "\uE7E8";
            if (t.Contains("日志")) return "\uE7C3";
            if (t.Contains("退出")) return "\uE711";
            if (t.Contains("打开文件") || t.Contains("数据目录")) return "\uE8DA";
            if (t.Contains("打开回收站") || t.Contains("清空回收站")) return "\uE74D";
            if (t.Contains("打开")) return "\uE8A7";
            if (t.Contains("属性")) return "\uE946";
            if (t.Contains("封面")) return "\uE91B";
            if (t.Contains("重命名")) return "\uE8AC";
            if (t.Contains("删除")) return "\uE74D";
            if (t.Contains("深色")) return "\uE708";
            if (t.Contains("底层") || t.Contains("壁纸层")) return "\uE81E";
            if (t.Contains("排序")) return "\uE8CB";
            if (t.Contains("动效")) return "\uE945";
            return "";
        }
    }
}
