using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace TileDesk
{
    internal enum AiChibiKind
    {
        Gemini,
        DeepSeek,
        Gpt,
        Claude,
        Qwen,
        Grok,
        Generic
    }

    /// <summary>
    /// 后台 AI 思考完成后的桌面边缘 Chibi 模型娘探头举手提醒引擎：
    ///   · 按本轮实际使用的模型名精准匹配 6 大模型娘（哈基米 / 大肥鱼 / GPT 龙娘 / 克劳德 / 千问 / Grok Ani）+ 通用举牌小手；
    ///   · 停靠在 AI 辅助线所在边缘，严格区分底边向上探头、顶边倒挂向下探头、左侧向右探头、右侧向左镜像探头；
    ///   · 多会话不同模型陆续完成时自动排队并排探出，悬停显示正立水平气泡，左键点击直达对应会话并收回小人，右键收起。
    /// </summary>
    internal sealed class AiChibiNotifierOverlay : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        private sealed class ChibiSlot
        {
            public string SessionId;
            public string ModelName;
            public string SessionTitle;
            public AiChibiKind Kind;
            public LayeredOverlayHost Host;
            public float RevealCur;     // 0 = 藏在边缘外，1 = 完全探出
            public float RevealTarget = 1f;
            public float SlotOffsetCur; // 沿边缘排队平滑位移（物理像素）
            public float SlotOffsetTarget;
            public bool SlotOffsetInit;
            public bool Hovered;
            public float HoverScaleCur = 1f; // 悬停贴边放大系数（1.0 -> 1.14）
            public bool Dismissing;
            public double BornSec;
            public double PhaseOffset;
        }

        private sealed class SpriteAsset
        {
            public Bitmap Image;
            public bool IsDedicatedTop;
            public float AnchorLeftExt = 0.44f;  // 贴边那条边上实体最左端距中心的宽度占比
            public float AnchorRightExt = 0.44f; // 贴边那条边上实体最右端距中心的宽度占比
        }

        private readonly Config cfg;
        private readonly Func<ScreenEdge> resolveEdge;
        private readonly Action<string> onOpenSession;
        private readonly DispatcherTimer animTimer;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly List<ChibiSlot> slots = new List<ChibiSlot>();
        private readonly Dictionary<(AiChibiKind, bool), SpriteAsset> spriteCache = new Dictionary<(AiChibiKind, bool), SpriteAsset>();
        private Windows.UI.Color accent;
        private bool fullscreenSuppressed;
        private long lastFsCheckMs;
        private bool disposed;

        public AiChibiNotifierOverlay(Config config, Windows.UI.Color accentColor, Func<ScreenEdge> edgeResolver, Action<string> openSessionCallback)
        {
            cfg = config;
            accent = accentColor;
            resolveEdge = edgeResolver;
            onOpenSession = openSessionCallback;

            animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) }; // ~50fps 轻柔呼吸晃动
            animTimer.Tick += OnAnimTick;
        }

        public void SetAccent(Windows.UI.Color accentColor) => accent = accentColor;

        public static AiChibiKind ResolveKind(string modelName)
        {
            string m = (modelName ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(m)) return AiChibiKind.Generic;

            if (m.Contains("gemini") || m.Contains("gemma") || m.Contains("palm") || m.Contains("bard"))
                return AiChibiKind.Gemini;
            if (m.Contains("deepseek") || m.Contains("ds-") || m.Contains("r1-distill") || m == "r1" || m.StartsWith("r1-") || m.EndsWith("-r1"))
                return AiChibiKind.DeepSeek;
            if (m.Contains("claude") || m.Contains("sonnet") || m.Contains("opus") || m.Contains("haiku"))
                return AiChibiKind.Claude;
            if (m.Contains("qwen") || m.Contains("qwq") || m.Contains("tongyi") || m.Contains("千问"))
                return AiChibiKind.Qwen;
            if (m.Contains("grok"))
                return AiChibiKind.Grok;
            if (m.Contains("gpt") || m.Contains("chatgpt") || m.Contains("openai") ||
                m == "o1" || m.StartsWith("o1-") || m.Contains("/o1") ||
                m == "o3" || m.StartsWith("o3-") || m.Contains("/o3") ||
                m == "o4" || m.StartsWith("o4-") || m.Contains("/o4"))
                return AiChibiKind.Gpt;

            return AiChibiKind.Generic;
        }

        public static string GetDisplayName(AiChibiKind kind) => kind switch
        {
            AiChibiKind.Gemini => "哈基米",
            AiChibiKind.DeepSeek => "大肥鱼",
            AiChibiKind.Gpt => "GPT 龙娘",
            AiChibiKind.Claude => "克劳德",
            AiChibiKind.Qwen => "千问",
            AiChibiKind.Grok => "Grok Ani",
            _ => "AI 助手"
        };

        /// <summary>后台某会话完成回复后调用：按模型名在辅助线所在边缘排队探出对应 Chibi 模型娘。</summary>
        public void NotifyReplyReady(string sessionId, string modelName, string sessionTitle)
        {
            if (disposed || !cfg.enableAiAssistant) return;
            if (string.IsNullOrWhiteSpace(sessionId)) return;

            AiChibiKind kind = ResolveKind(modelName);
            ChibiSlot existing = slots.Find(s => string.Equals(s.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.ModelName = modelName ?? "";
                existing.SessionTitle = string.IsNullOrWhiteSpace(sessionTitle) ? "新对话" : sessionTitle;
                existing.Kind = kind;
                existing.Dismissing = false;
                existing.RevealTarget = 1f;
                existing.BornSec = clock.Elapsed.TotalSeconds;
            }
            else
            {
                var host = new LayeredOverlayHost(clickThrough: false, topMost: true);
                var slot = new ChibiSlot
                {
                    SessionId = sessionId,
                    ModelName = modelName ?? "",
                    SessionTitle = string.IsNullOrWhiteSpace(sessionTitle) ? "新对话" : sessionTitle,
                    Kind = kind,
                    Host = host,
                    RevealCur = 0f,
                    RevealTarget = 1f,
                    BornSec = clock.Elapsed.TotalSeconds,
                    PhaseOffset = (slots.Count * 1.15) % (Math.PI * 2.0)
                };
                host.OnClick = (_, __) =>
                {
                    string sid = slot.SessionId;
                    DismissSession(sid);
                    onOpenSession?.Invoke(sid);
                };
                host.OnRightClick = (_, __) => DismissSession(slot.SessionId);
                host.OnMouseMove = (_, __) => slot.Hovered = true;
                host.OnMouseLeave = () => slot.Hovered = false;

                slots.Add(slot);
            }

            if (!animTimer.IsEnabled) animTimer.Start();
            RenderAllSlots(0.016f);
        }

        /// <summary>用户切到或查看了某会话时调用：让对应 Chibi 优雅缩回边缘消失。</summary>
        public void DismissSession(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return;
            var slot = slots.Find(s => string.Equals(s.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
            if (slot != null)
            {
                slot.Dismissing = true;
                slot.RevealTarget = 0f;
                slot.Hovered = false;
                if (!animTimer.IsEnabled) animTimer.Start();
            }
        }

        /// <summary>配置变更时同步生效（关闭即收回，切换探头边缘方向时立即刷新队列位置）。</summary>
        public void ApplyConfig()
        {
            if (!cfg.enableAiAssistant)
            {
                DismissAll(immediate: true);
                return;
            }
            if (slots.Count > 0)
            {
                if (!animTimer.IsEnabled) animTimer.Start();
                RenderAllSlots(0.016f);
            }
        }

        public void DismissAll(bool immediate = false)
        {
            if (immediate)
            {
                animTimer.Stop();
                for (int i = 0; i < slots.Count; i++)
                    try { slots[i].Host?.Dispose(); } catch { }
                slots.Clear();
                return;
            }
            for (int i = 0; i < slots.Count; i++)
            {
                slots[i].Dismissing = true;
                slots[i].RevealTarget = 0f;
            }
            if (slots.Count > 0 && !animTimer.IsEnabled) animTimer.Start();
        }

        private void OnAnimTick(object sender, object e)
        {
            if (disposed || slots.Count == 0)
            {
                animTimer.Stop();
                return;
            }

            long nowMs = Environment.TickCount64;
            if (nowMs - lastFsCheckMs > 320)
            {
                lastFsCheckMs = nowMs;
                fullscreenSuppressed = IsFullscreenAppBlocking();
            }

            RenderAllSlots(0.020f);
        }

        private void RenderAllSlots(float dt)
        {
            Rectangle scr = Native.PrimaryScreenBounds();
            ScreenEdge edge = resolveEdge != null ? resolveEdge() : ScreenEdge.Bottom;
            bool horizontal = edge == ScreenEdge.Bottom || edge == ScreenEdge.Top;

            // 基于屏幕高宽自适应 Chibi 尺寸（4K 屏 ~146px，1080p 屏 ~94px）
            float dpiMul = Math.Clamp(scr.Height / 1080f, 0.85f, 2.2f);
            int spriteBase = (int)Math.Round(90f * dpiMul);
            int gap = (int)Math.Round(10f * dpiMul);
            int tipSpace = (int)Math.Round(34f * dpiMul); // 悬停气泡预留安全区

            // 1) 回收已完全缩回的槽位
            for (int i = slots.Count - 1; i >= 0; i--)
            {
                var s = slots[i];
                float target = fullscreenSuppressed ? 0f : s.RevealTarget;
                float speed = target > s.RevealCur ? 5.6f : 7.2f;
                s.RevealCur = MoveToward(s.RevealCur, target, speed * dt);

                if (s.Dismissing && s.RevealCur <= 0.005f)
                {
                    try { s.Host?.Dispose(); } catch { }
                    slots.RemoveAt(i);
                    continue;
                }

                // 悬停时贴边平滑等比放大，替代原本直接抬离边缘的做法
                float scaleTarget = (s.Hovered && !s.Dismissing) ? HoverScaleMax : 1f;
                s.HoverScaleCur += (scaleTarget - s.HoverScaleCur) * Math.Min(1f, dt * 13f);
                if (MathF.Abs(scaleTarget - s.HoverScaleCur) < 0.001f) s.HoverScaleCur = scaleTarget;
            }

            if (slots.Count == 0)
            {
                animTimer.Stop();
                return;
            }

            // 2) 计算排队目标位置（多会话按顺序在辅助线那一侧居中排开，自动防超屏）
            int activeCount = 0;
            for (int i = 0; i < slots.Count; i++) if (!slots[i].Dismissing) activeCount++;
            int countForLayout = Math.Max(1, activeCount);

            int maxAxisSpan = (int)((horizontal ? scr.Width : scr.Height) * 0.62);
            int step = Math.Min(spriteBase + gap, Math.Max((int)(spriteBase * 0.62f), maxAxisSpan / countForLayout));
            float totalSpan = (countForLayout - 1) * step;

            int activeIdx = 0;
            double nowSec = clock.Elapsed.TotalSeconds;
            for (int i = 0; i < slots.Count; i++)
            {
                var s = slots[i];
                if (!s.Dismissing)
                {
                    s.SlotOffsetTarget = -totalSpan * 0.5f + activeIdx * step;
                    activeIdx++;
                }
                if (!s.SlotOffsetInit)
                {
                    s.SlotOffsetCur = s.SlotOffsetTarget;
                    s.SlotOffsetInit = true;
                }
                else
                {
                    s.SlotOffsetCur += (s.SlotOffsetTarget - s.SlotOffsetCur) * Math.Min(1f, dt * 11f);
                }

                if (s.RevealCur <= 0.005f)
                {
                    if (s.Host.Visible) s.Host.SetVisible(false);
                    continue;
                }

                SpriteAsset asset = GetSprite(s.Kind, forTop: edge == ScreenEdge.Top);
                RenderSingleSlot(s, asset, scr, edge, horizontal, spriteBase, tipSpace, dpiMul, nowSec);
            }
        }

        private const float HoverScaleMax = 1.14f;
        private const float SideTiltDeg = 75f; // 左右两侧以 15° 仰角斜向上探头（顺时针倾角 75°），确保高帽/龙角角色也 100% 露全脸且 0 露边
        private const float SideScaleBoost = 1.16f;

        private void RenderSingleSlot(
            ChibiSlot s, SpriteAsset asset, Rectangle scr, ScreenEdge edge, bool horizontal,
            int spriteBase, int tipSpace, float dpiMul, double nowSec)
        {
            Bitmap sprite = asset?.Image;
            bool isDedicatedTop = asset != null && asset.IsDedicatedTop;
            float anchorLeftExt = asset?.AnchorLeftExt ?? 0.44f;
            float anchorRightExt = asset?.AnchorRightExt ?? 0.44f;
            float aspect = (sprite != null && sprite.Height > 0) ? (float)sprite.Width / sprite.Height : 1.08f;

            // 左右侧斜向上探头时略微放大 15%，让斜探出的头部与挥手视觉大小与顶/底边保持一致
            float sizeBoost = horizontal ? 1.0f : SideScaleBoost;
            float baseDrawW = spriteBase * sizeBoost * aspect;
            float baseDrawH = spriteBase * sizeBoost;

            // 窗口按最大放大态与摇晃/倾斜外接尺寸预留，防止悬停放大裁切头耳或引发窗口尺寸跳变抖动
            float maxDrawW = baseDrawW * HoverScaleMax;
            float maxDrawH = baseDrawH * HoverScaleMax;
            int bubbleW = (int)Math.Round(172f * dpiMul);
            int padEdge = (int)Math.Round(12f * dpiMul);
            int swayPad = Math.Max(padEdge, (int)Math.Ceiling(maxDrawH * 0.085f));

            int winW, winH, winX, winY;
            float sideAnchorYFrac = 0.66f;
            if (horizontal)
            {
                winW = Math.Max((int)Math.Ceiling(maxDrawW) + swayPad * 2, s.Hovered ? bubbleW : 0);
                winH = (int)Math.Ceiling(maxDrawH) + tipSpace + padEdge;
                int centerX = scr.Left + scr.Width / 2 + (int)Math.Round(s.SlotOffsetCur);
                winX = Math.Clamp(centerX - winW / 2, scr.Left, scr.Right - winW);
                winY = edge == ScreenEdge.Bottom ? (scr.Bottom - winH) : scr.Top;
            }
            else
            {
                // 左右两侧斜向上探头：计算 52° 倾斜后的水平/垂直外接包围盒，上方留足空间给斜向上扬起的头耳与呆毛
                float maxTiltRad = (SideTiltDeg + 5f) * (MathF.PI / 180f);
                float minTiltRad = (SideTiltDeg - 5f) * (MathF.PI / 180f);
                float sideSpanX = maxDrawH * MathF.Sin(maxTiltRad) + maxDrawW * 0.5f * MathF.Cos(minTiltRad);
                float upReachY = maxDrawH * MathF.Cos(minTiltRad) + maxDrawW * 0.5f * MathF.Sin(maxTiltRad);
                float downReachY = maxDrawW * MathF.Max(anchorLeftExt, anchorRightExt) * MathF.Sin(maxTiltRad) + 12f * dpiMul;

                winW = (int)Math.Ceiling(sideSpanX) + (s.Hovered ? bubbleW : tipSpace) + padEdge;
                winH = (int)Math.Ceiling(upReachY + downReachY) + padEdge * 2;
                sideAnchorYFrac = (upReachY + padEdge) / MathF.Max(1f, winH);

                int centerY = scr.Top + scr.Height / 2 + (int)Math.Round(s.SlotOffsetCur);
                winY = Math.Clamp(centerY - (int)Math.Round(winH * sideAnchorYFrac), scr.Top, scr.Bottom - winH);
                winX = edge == ScreenEdge.Left ? scr.Left : (scr.Right - winW);
            }

            // 以屏幕边缘为基座等比放大：悬停时不抬离边缘，而是饱满放大探身
            float drawW = baseDrawW * s.HoverScaleCur;
            float drawH = baseDrawH * s.HoverScaleCur;
            float hoverBlend = Math.Clamp((s.HoverScaleCur - 1f) / (HoverScaleMax - 1f), 0f, 1f);

            // 弹性探出曲线（入场带轻微 OutBack Q 弹过冲，退场平滑加速收回）
            float r = s.RevealCur;
            float revealEase = s.Dismissing
                ? (r * r)
                : EaseOutBack(r);

            // 柔和呼吸微探 + 扒边轻轻左右摇摆打招呼（悬停时摆幅平滑增强；侧边摆幅略收更稳且多露脸）
            double t = nowSec + s.PhaseOffset;
            float swayAmpDeg = horizontal ? (2.8f + 1.4f * hoverBlend) : (2.2f + 1.0f * hoverBlend);
            float swayDeg = (float)(Math.Sin(t * 2.55) * swayAmpDeg);
            float swayRad = swayDeg * (MathF.PI / 180f);
            float breathAmp = 1.2f * dpiMul;
            float breathPx = (float)(Math.Sin(t * 2.55 + 0.6) * breathAmp);

            float hiddenInset;
            float visibleReach;
            if (horizontal)
            {
                // 底边/顶边旋转角抬起补偿：确保无论常态还是悬停放大摇晃，贴边绝对零缝隙
                float halfSpan = drawW * MathF.Max(anchorLeftExt, anchorRightExt);
                float maxSwayRad = 4.5f * (MathF.PI / 180f);
                float edgeSink = halfSpan * MathF.Sin(maxSwayRad) + breathAmp + 3.0f * dpiMul;
                float visibleH = MathF.Max(drawH * 0.5f, drawH - edgeSink);
                float popDist = visibleH * revealEase + breathPx;
                float liveMinSink = halfSpan * MathF.Abs(MathF.Sin(swayRad)) + 2.5f * dpiMul;
                hiddenInset = MathF.Max(liveMinSink, drawH - popDist);
                visibleReach = MathF.Max(16f, drawH - hiddenInset);
            }
            else
            {
                // 左右两侧斜向上探头（75° 倾角 / 15° 仰角）：按真实底边贴边角点精确计算最小防露边横向沉入量，
                // 即使带高贝雷帽/高龙角的角色也能 100% 露出完整脸蛋、下巴与衣领，同时底边平切线紧藏在屏幕边界之外零露边！
                bool mirrorRight = edge == ScreenEdge.Right && s.Kind != AiChibiKind.Generic;
                float sideCornerExt = (edge == ScreenEdge.Right && !mirrorRight) ? anchorLeftExt : anchorRightExt;

                float tiltDeg = SideTiltDeg + swayDeg;
                float tiltRad = tiltDeg * (MathF.PI / 180f);
                float minTiltRad = (SideTiltDeg - 3.4f) * (MathF.PI / 180f);
                float maxTiltRad = (SideTiltDeg + 3.4f) * (MathF.PI / 180f);

                float targetSinkX = drawW * sideCornerExt * MathF.Cos(minTiltRad) + breathAmp + 1.5f * dpiMul;
                float hideOffsetX = drawH * MathF.Sin(maxTiltRad) + drawW * 0.5f * MathF.Cos(minTiltRad) + 8f * dpiMul;
                float rawInset = hideOffsetX - (hideOffsetX - targetSinkX) * revealEase - breathPx;
                float liveMinSinkX = drawW * sideCornerExt * MathF.Cos(tiltRad) + 1.2f * dpiMul;
                hiddenInset = MathF.Max(liveMinSinkX, rawInset);
                visibleReach = MathF.Max(24f, drawH * MathF.Sin(tiltRad) + drawW * 0.25f * MathF.Cos(tiltRad) - hiddenInset);
            }

            s.Host.Render(winX, winY, winW, winH, 1f, (g, bw, bh) =>
            {
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                if (sprite != null)
                {
                    var st = g.Save();
                    if (edge == ScreenEdge.Bottom)
                    {
                        // 底边：正立向上探头，底边中心作为支点轻柔摇摆
                        float anchorX = bw * 0.5f;
                        float anchorY = bh + hiddenInset;
                        g.TranslateTransform(anchorX, anchorY);
                        g.RotateTransform(swayDeg);
                        g.DrawImage(sprite, -drawW * 0.5f, -drawH, drawW, drawH);
                    }
                    else if (edge == ScreenEdge.Top)
                    {
                        // 顶边：优先使用专为顶边重绘的「倒挂垂发版」0° 原图直出（头发顺重力下垂、通用举牌文字正立）
                        float anchorX = bw * 0.5f;
                        float anchorY = -hiddenInset;
                        g.TranslateTransform(anchorX, anchorY);
                        if (isDedicatedTop)
                        {
                            g.RotateTransform(swayDeg);
                            g.DrawImage(sprite, -drawW * 0.5f, 0f, drawW, drawH);
                        }
                        else
                        {
                            g.RotateTransform(180f + swayDeg);
                            g.DrawImage(sprite, -drawW * 0.5f, -drawH, drawW, drawH);
                        }
                    }
                    else if (edge == ScreenEdge.Left)
                    {
                        // 左侧：斜向上 22° 仰角探头挥手（顺时针倾角 68°），完整露脸不横躺
                        float anchorX = -hiddenInset;
                        float anchorY = bh * sideAnchorYFrac;
                        g.TranslateTransform(anchorX, anchorY);
                        g.RotateTransform(SideTiltDeg + swayDeg);
                        g.DrawImage(sprite, -drawW * 0.5f, -drawH, drawW, drawH);
                    }
                    else
                    {
                        // 右侧：模型娘镜像对称斜向左上方探头；通用举牌含 "Done!" 文字不镜像翻转，直接逆时针斜探保持文字正向可读
                        float anchorX = bw + hiddenInset;
                        float anchorY = bh * sideAnchorYFrac;
                        g.TranslateTransform(anchorX, anchorY);
                        if (s.Kind == AiChibiKind.Generic)
                        {
                            g.RotateTransform(-(SideTiltDeg + swayDeg));
                        }
                        else
                        {
                            g.ScaleTransform(-1f, 1f);
                            g.RotateTransform(SideTiltDeg + swayDeg);
                        }
                        g.DrawImage(sprite, -drawW * 0.5f, -drawH, drawW, drawH);
                    }
                    g.Restore(st);
                }

                // 悬停时始终在屏幕内侧绘制正立水平的精致微光气泡（绝不倒立或歪斜）
                if (s.Hovered && !s.Dismissing && r > 0.65f)
                {
                    float sideBubbleCy = bh * Math.Clamp(sideAnchorYFrac - 0.24f, 0.22f, 0.55f);
                    DrawHoverBubble(g, s, edge, bw, bh, visibleReach, sideBubbleCy, dpiMul);
                }
            });

            if (!s.Host.Visible)
            {
                s.Host.SetVisible(true);
                Native.SetWindowPos(s.Host.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
        }

        private void DrawHoverBubble(Graphics g, ChibiSlot s, ScreenEdge edge, int bw, int bh, float visibleReach, float sideBubbleCy, float dpiMul)
        {
            string label = $"{GetDisplayName(s.Kind)} 回复好啦";
            string sub = string.IsNullOrWhiteSpace(s.SessionTitle) ? "" : s.SessionTitle;
            if (sub.Length > 10) sub = sub.Substring(0, 10) + "…";
            string text = string.IsNullOrEmpty(sub) ? label : $"{GetDisplayName(s.Kind)} · {sub}";

            using var font = new Font("Microsoft YaHei UI", 8.5f * dpiMul, FontStyle.Bold, GraphicsUnit.Pixel);
            SizeF sz = g.MeasureString(text, font);
            float padX = 8f * dpiMul;
            float padY = 4.5f * dpiMul;
            float pillW = Math.Min(bw - 4f, sz.Width + padX * 2f);
            float pillH = sz.Height + padY * 2f;

            float px, py;
            if (edge == ScreenEdge.Bottom)
            {
                px = (bw - pillW) * 0.5f;
                py = Math.Max(2f, bh - visibleReach - pillH - 6f * dpiMul);
            }
            else if (edge == ScreenEdge.Top)
            {
                px = (bw - pillW) * 0.5f;
                py = Math.Min(bh - pillH - 2f, visibleReach + 6f * dpiMul);
            }
            else if (edge == ScreenEdge.Left)
            {
                px = Math.Min(bw - pillW - 2f, visibleReach + 4f * dpiMul);
                py = Math.Clamp(sideBubbleCy - pillH * 0.5f, 4f, bh - pillH - 4f);
            }
            else
            {
                px = Math.Max(2f, bw - visibleReach - pillW - 4f * dpiMul);
                py = Math.Clamp(sideBubbleCy - pillH * 0.5f, 4f, bh - pillH - 4f);
            }

            using var path = RoundRect(new RectangleF(px, py, pillW, pillH), pillH * 0.5f);
            using var bg = new SolidBrush(Color.FromArgb(215, 22, 25, 35));
            using var bd = new Pen(Color.FromArgb(190, accent.R, accent.G, accent.B), Math.Max(1f, 1.1f * dpiMul));
            using var fg = new SolidBrush(Color.FromArgb(248, 250, 255));
            g.FillPath(bg, path);
            g.DrawPath(bd, path);

            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(text, font, fg, new RectangleF(px + 2f, py, pillW - 4f, pillH), sf);
        }

        private SpriteAsset GetSprite(AiChibiKind kind, bool forTop)
        {
            var key = (kind, forTop);
            if (spriteCache.TryGetValue(key, out SpriteAsset cached)) return cached;

            string baseKey = kind switch
            {
                AiChibiKind.Gemini => "gemini",
                AiChibiKind.DeepSeek => "deepseek",
                AiChibiKind.Gpt => "gpt",
                AiChibiKind.Claude => "claude",
                AiChibiKind.Qwen => "qwen",
                AiChibiKind.Grok => "grok",
                _ => "generic"
            };

            Bitmap loaded = null;
            bool dedicatedTop = false;
            var asm = typeof(AiChibiNotifierOverlay).Assembly;

            if (forTop)
            {
                loaded = TryLoadEmbeddedBitmap(asm, $"TileDesk.Assets.Chibi.chibi_{baseKey}_top.png");
                if (loaded != null) dedicatedTop = true;
            }
            if (loaded == null)
            {
                loaded = TryLoadEmbeddedBitmap(asm, $"TileDesk.Assets.Chibi.chibi_{baseKey}.png");
            }

            var asset = new SpriteAsset { Image = loaded, IsDedicatedTop = dedicatedTop };
            if (loaded != null)
                MeasureAnchorEdgeExtents(loaded, fromTopEdge: dedicatedTop, out asset.AnchorLeftExt, out asset.AnchorRightExt);

            spriteCache[key] = asset;
            return asset;
        }

        private static Bitmap TryLoadEmbeddedBitmap(System.Reflection.Assembly asm, string resName)
        {
            try
            {
                using Stream st = asm.GetManifestResourceStream(resName);
                if (st != null)
                {
                    using var tmp = new Bitmap(st);
                    return new Bitmap(tmp);
                }
            }
            catch { }
            return null;
        }

        /// <summary>精确测量贴边边缘（最底或最顶 6 行）的真实实体左右范围，用于斜向上/摇晃零露缝计算。</summary>
        private static void MeasureAnchorEdgeExtents(Bitmap bmp, bool fromTopEdge, out float leftExt, out float rightExt)
        {
            leftExt = 0.44f;
            rightExt = 0.44f;
            try
            {
                int w = bmp.Width, h = bmp.Height;
                if (w < 4 || h < 4) return;
                int yStart = fromTopEdge ? 0 : Math.Max(0, h - 6);
                int yEnd = fromTopEdge ? Math.Min(h - 1, 5) : (h - 1);
                int minX = w, maxX = -1;
                for (int y = yStart; y <= yEnd; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (bmp.GetPixel(x, y).A > 140)
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                        }
                    }
                }
                if (maxX >= minX)
                {
                    float cx = w * 0.5f;
                    leftExt = Math.Clamp((cx - minX) / w, 0.14f, 0.5f);
                    rightExt = Math.Clamp((maxX - cx) / w, 0.14f, 0.5f);
                }
            }
            catch { }
        }

        private static float EaseOutBack(float x)
        {
            x = Math.Clamp(x, 0f, 1f);
            const float c1 = 1.15f;
            const float c3 = c1 + 1f;
            float t = x - 1f;
            return 1f + c3 * t * t * t + c1 * t * t;
        }

        private static float MoveToward(float cur, float target, float maxDelta)
        {
            if (Math.Abs(target - cur) <= maxDelta) return target;
            return cur + Math.Sign(target - cur) * maxDelta;
        }

        private static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Max(1f, Math.Min(radius * 2f, Math.Min(r.Width, r.Height)));
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        private static bool IsFullscreenAppBlocking()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || !IsWindowVisible(fg)) return false;
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid == (uint)Environment.ProcessId) return false;
                foreach (IntPtr sh in Native.FindDesktopShellWindows())
                    if (sh == fg) return false;
                if (!Native.GetWindowRect(fg, out RECT rc)) return false;
                Rectangle scr = Native.PrimaryScreenBounds();
                return rc.Left <= scr.Left + 2 && rc.Top <= scr.Top + 2 &&
                       rc.Right >= scr.Right - 2 && rc.Bottom >= scr.Bottom - 2;
            }
            catch { return false; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            animTimer.Stop();
            for (int i = 0; i < slots.Count; i++)
                try { slots[i].Host?.Dispose(); } catch { }
            slots.Clear();
            foreach (var asset in spriteCache.Values)
                try { asset?.Image?.Dispose(); } catch { }
            spriteCache.Clear();
        }
    }
}
