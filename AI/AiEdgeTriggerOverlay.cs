using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace TileDesk
{
    internal enum ScreenEdge
    {
        Bottom,
        Top,
        Left,
        Right
    }

    /// <summary>
    /// 屏幕边缘渐显辅助线与「从边缘向屏幕中心一拉呼出」手势引擎：
    ///   · 默认自动停靠在任务栏对向的屏幕边缘（支持设置手选上下左右或关闭）；
    ///   · 全程使用点击穿透分层浮层（不抢焦点、不遮挡滚动条）；
    ///   · 鼠标靠近边缘时渐显半透明主题微光辅助线，按住左键往屏幕中心一拉即呼出亚克力 AI 会话窗口；
    ///   · 全屏游戏/全屏视频期间自动静默隐藏防误触。
    /// </summary>
    internal sealed class AiEdgeTriggerOverlay : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        private readonly Config cfg;
        private readonly LayeredOverlayHost host;
        private readonly DispatcherTimer pollTimer;
        private Windows.UI.Color accent;

        private bool enabled = true;
        private bool chatCurrentlyVisible;
        private float curAlpha;
        private float curPullRatio;
        private ScreenEdge lastEdge = ScreenEdge.Bottom;

        private bool prevLeftDown;
        private bool trackingPull;
        private bool pullFiredThisGesture;
        private POINT pullStartPt;
        private bool cachedFsBlocked;
        private long lastFsCheckMs;

        public Action<ScreenEdge> OnPullOpenRequested;
        public Func<bool> IsChatVisibleFunc;

        public AiEdgeTriggerOverlay(Config config, Windows.UI.Color accentColor)
        {
            cfg = config;
            accent = accentColor;
            host = new LayeredOverlayHost(clickThrough: true, topMost: true);
            pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };
            pollTimer.Tick += OnTick;
            ApplyConfig();
        }

        public void SetAccent(Windows.UI.Color accentColor)
        {
            accent = accentColor;
            if (curAlpha > 0.01f) RenderLine(lastEdge, curAlpha, curPullRatio);
        }

        public void ApplyConfig()
        {
            enabled = cfg.enableAiAssistant;
            if (!enabled)
            {
                pollTimer.Stop();
                trackingPull = false;
                curAlpha = 0f;
                curPullRatio = 0f;
                if (host.Visible) host.SetVisible(false);
            }
            else if (!pollTimer.IsEnabled)
            {
                pollTimer.Start();
            }
        }

        public ScreenEdge ResolveEdge()
        {
            string mode = (cfg.aiTriggerEdge ?? "Auto").Trim();
            if (string.Equals(mode, "Top", StringComparison.OrdinalIgnoreCase)) return ScreenEdge.Top;
            if (string.Equals(mode, "Bottom", StringComparison.OrdinalIgnoreCase)) return ScreenEdge.Bottom;
            if (string.Equals(mode, "Left", StringComparison.OrdinalIgnoreCase)) return ScreenEdge.Left;
            if (string.Equals(mode, "Right", StringComparison.OrdinalIgnoreCase)) return ScreenEdge.Right;

            // 默认自动取任务栏对向边缘
            Rectangle scr = Native.PrimaryScreenBounds();
            Rectangle wa = Native.PrimaryWorkingArea();
            if (wa.Top > scr.Top + 4) return ScreenEdge.Bottom;
            if (wa.Bottom < scr.Bottom - 4) return ScreenEdge.Top;
            if (wa.Left > scr.Left + 4) return ScreenEdge.Right;
            if (wa.Right < scr.Right - 4) return ScreenEdge.Left;
            return ScreenEdge.Bottom;
        }

        private void OnTick(object sender, object e)
        {
            if (!enabled) return;

            bool leftDown = Native.KeyDown(Native.VK_LBUTTON);
            bool justPressed = leftDown && !prevLeftDown;
            prevLeftDown = leftDown;

            chatCurrentlyVisible = IsChatVisibleFunc != null && IsChatVisibleFunc();
            if (chatCurrentlyVisible || IsFullscreenAppBlocking())
            {
                trackingPull = false;
                pullFiredThisGesture = false;
                FadeTo(0f, 0f, lastEdge);
                return;
            }

            if (!Native.GetCursorPos(out POINT cur)) return;
            Rectangle scr = Native.PrimaryScreenBounds();
            ScreenEdge edge = ResolveEdge();
            lastEdge = edge;

            GetEdgeMetrics(scr, edge, cur, out int distFromEdge, out bool withinSpan);

            // 1) 追踪「从屏幕边缘按住往屏幕中心拉出」手势
            if (justPressed && distFromEdge <= 14 && withinSpan)
            {
                trackingPull = true;
                pullFiredThisGesture = false;
                pullStartPt = cur;
            }
            if (!leftDown)
            {
                trackingPull = false;
                pullFiredThisGesture = false;
            }

            float targetPull = 0f;
            if (trackingPull && !pullFiredThisGesture)
            {
                GetPullComponents(edge, pullStartPt, cur, out int inwardPx, out int tangentPx);
                targetPull = Math.Clamp(inwardPx / 42f, 0f, 1f);
                // 向屏幕中心方向拉动 >= 38px 且明显不是沿边缘拖滚动条
                if (inwardPx >= 38 && tangentPx <= Math.Max(48, inwardPx * 1.5))
                {
                    pullFiredThisGesture = true;
                    trackingPull = false;
                    FadeTo(0f, 0f, edge, immediate: true);
                    OnPullOpenRequested?.Invoke(edge);
                    return;
                }
            }

            // 2) 鼠标靠近边缘时渐显半透明辅助线，远离时平滑渐隐
            bool nearEdge = (distFromEdge <= 20 && withinSpan) || trackingPull;
            float targetAlpha = nearEdge ? 1f : 0f;
            FadeTo(targetAlpha, targetPull, edge);
        }

        private void FadeTo(float targetAlpha, float targetPull, ScreenEdge edge, bool immediate = false)
        {
            float prevA = curAlpha;
            float prevP = curPullRatio;
            if (immediate)
            {
                curAlpha = targetAlpha;
                curPullRatio = targetPull;
            }
            else
            {
                float stepA = targetAlpha > curAlpha ? 0.16f : 0.11f;
                curAlpha = MoveToward(curAlpha, targetAlpha, stepA);
                curPullRatio = MoveToward(curPullRatio, targetPull, 0.22f);
            }

            if (curAlpha <= 0.005f)
            {
                curAlpha = 0f;
                curPullRatio = 0f;
                if (host.Visible) host.SetVisible(false);
                return;
            }

            if (Math.Abs(curAlpha - prevA) > 0.003f || Math.Abs(curPullRatio - prevP) > 0.005f || !host.Visible)
                RenderLine(edge, curAlpha, curPullRatio);
        }

        private void RenderLine(ScreenEdge edge, float alpha, float pullRatio)
        {
            Rectangle scr = Native.PrimaryScreenBounds();
            bool horizontal = edge == ScreenEdge.Top || edge == ScreenEdge.Bottom;
            int spanLen = Math.Clamp((int)Math.Round((horizontal ? scr.Width : scr.Height) * 0.24), 240, 520);
            // 留足垂直羽化空间，确保高斯柔光在抵达窗口四边前彻底衰减至 Alpha=0，杜绝任何硬边裁切
            int thick = 46 + (int)Math.Round(pullRatio * 18);

            int x, y, w, h;
            if (edge == ScreenEdge.Bottom)
            {
                w = spanLen; h = thick;
                x = scr.Left + (scr.Width - w) / 2;
                y = scr.Bottom - h;
            }
            else if (edge == ScreenEdge.Top)
            {
                w = spanLen; h = thick;
                x = scr.Left + (scr.Width - w) / 2;
                y = scr.Top;
            }
            else if (edge == ScreenEdge.Left)
            {
                w = thick; h = spanLen;
                x = scr.Left;
                y = scr.Top + (scr.Height - h) / 2;
            }
            else
            {
                w = thick; h = spanLen;
                x = scr.Right - w;
                y = scr.Top + (scr.Height - h) / 2;
            }

            float eased = alpha * alpha * (3f - 2f * alpha);
            host.Render(x, y, w, h, eased, (g, bw, bh) =>
            {
                // 二维可分离解析式柔光场：沿长度方向两端自然归 0，垂直方向高斯羽化至 0，四面完全无硬边
                int lenDim = horizontal ? bw : bh;
                int thkDim = horizontal ? bh : bw;

                var coreLen = new float[lenDim];
                var glowLen = new float[lenDim];
                float invHalfLen = 2f / Math.Max(1, lenDim);
                for (int i = 0; i < lenDim; i++)
                {
                    float u = (i + 0.5f) * invHalfLen - 1f; // [-1, 1]
                    float baseCurve = MathF.Max(0f, 1f - u * u);
                    // 端点绝对归 0，避免任何矩形截断感
                    coreLen[i] = MathF.Pow(baseCurve, 2.5f);
                    glowLen[i] = MathF.Pow(baseCurve, 1.8f);
                }

                float centerFromScreenEdge = 12f + pullRatio * 12f;
                bool nearMaxSide = edge == ScreenEdge.Bottom || edge == ScreenEdge.Right;
                float centerPos = nearMaxSide ? (thkDim - centerFromScreenEdge) : centerFromScreenEdge;

                float sigCore = 1.45f + pullRatio * 0.45f;
                float sigGlow = 6.0f + pullRatio * 2.4f;
                float inv2SigCore2 = 1f / (2f * sigCore * sigCore);
                float inv2SigGlow2 = 1f / (2f * sigGlow * sigGlow);

                var coreThk = new float[thkDim];
                var glowThk = new float[thkDim];
                for (int j = 0; j < thkDim; j++)
                {
                    float p = j + 0.5f;
                    float d = p - centerPos;
                    float d2 = d * d;

                    // 垂直方向双侧平滑收口，确保四面窗口边界严格衰减至 Alpha=0（多屏/边缘均零硬切线）
                    float innerDist = nearMaxSide ? p : (thkDim - p);
                    float outerDist = nearMaxSide ? (thkDim - p) : p;
                    float tIn = Math.Clamp(innerDist / 10f, 0f, 1f);
                    float tOut = Math.Clamp(outerDist / 6f, 0f, 1f);
                    float edgeTaper = (tIn * tIn * (3f - 2f * tIn)) * (tOut * tOut * (3f - 2f * tOut));

                    coreThk[j] = MathF.Exp(-d2 * inv2SigCore2) * edgeTaper;
                    glowThk[j] = MathF.Exp(-d2 * inv2SigGlow2) * edgeTaper;
                }

                float glowGain = 0.42f + pullRatio * 0.28f;
                float coreGain = 0.78f + pullRatio * 0.20f;
                float accR = accent.R, accG = accent.G, accB = accent.B;

                using var tmp = new Bitmap(bw, bh, PixelFormat.Format32bppArgb);
                var bd = tmp.LockBits(new Rectangle(0, 0, bw, bh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int stride = Math.Abs(bd.Stride);
                    byte[] px = new byte[stride * bh];

                    for (int py = 0; py < bh; py++)
                    {
                        int row = py * stride;
                        for (int pxIdx = 0; pxIdx < bw; pxIdx++)
                        {
                            int li = horizontal ? pxIdx : py;
                            int ti = horizontal ? py : pxIdx;

                            float cA = coreLen[li] * coreThk[ti] * coreGain;
                            float gA = glowLen[li] * glowThk[ti] * glowGain;
                            float outA = cA + gA * (1f - cA);
                            if (outA < 0.002f) continue;

                            float invA = 1f / outA;
                            float gWeight = gA * (1f - cA);
                            // 霜白微光芯向四周平滑过渡为主题色柔光晕
                            float r = (248f * cA + accR * gWeight) * invA;
                            float gr = (252f * cA + accG * gWeight) * invA;
                            float b = (255f * cA + accB * gWeight) * invA;

                            int o = row + pxIdx * 4;
                            px[o] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
                            px[o + 1] = (byte)Math.Clamp((int)MathF.Round(gr), 0, 255);
                            px[o + 2] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
                            px[o + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
                        }
                    }

                    Marshal.Copy(px, 0, bd.Scan0, px.Length);
                }
                finally { tmp.UnlockBits(bd); }

                g.DrawImageUnscaled(tmp, 0, 0);
            });

            if (!host.Visible)
            {
                host.SetVisible(true);
                Native.SetWindowPos(host.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
        }

        private static void GetEdgeMetrics(Rectangle scr, ScreenEdge edge, POINT cur, out int distFromEdge, out bool withinSpan)
        {
            int marginX = (int)(scr.Width * 0.14);
            int marginY = (int)(scr.Height * 0.14);
            switch (edge)
            {
                case ScreenEdge.Top:
                    distFromEdge = cur.Y - scr.Top;
                    withinSpan = cur.X >= scr.Left + marginX && cur.X <= scr.Right - marginX;
                    break;
                case ScreenEdge.Left:
                    distFromEdge = cur.X - scr.Left;
                    withinSpan = cur.Y >= scr.Top + marginY && cur.Y <= scr.Bottom - marginY;
                    break;
                case ScreenEdge.Right:
                    distFromEdge = scr.Right - 1 - cur.X;
                    withinSpan = cur.Y >= scr.Top + marginY && cur.Y <= scr.Bottom - marginY;
                    break;
                default:
                    distFromEdge = scr.Bottom - 1 - cur.Y;
                    withinSpan = cur.X >= scr.Left + marginX && cur.X <= scr.Right - marginX;
                    break;
            }
            if (distFromEdge < 0) distFromEdge = 9999;
        }

        private static void GetPullComponents(ScreenEdge edge, POINT start, POINT cur, out int inwardPx, out int tangentPx)
        {
            switch (edge)
            {
                case ScreenEdge.Top:
                    inwardPx = cur.Y - start.Y;
                    tangentPx = Math.Abs(cur.X - start.X);
                    break;
                case ScreenEdge.Left:
                    inwardPx = cur.X - start.X;
                    tangentPx = Math.Abs(cur.Y - start.Y);
                    break;
                case ScreenEdge.Right:
                    inwardPx = start.X - cur.X;
                    tangentPx = Math.Abs(cur.Y - start.Y);
                    break;
                default:
                    inwardPx = start.Y - cur.Y;
                    tangentPx = Math.Abs(cur.X - start.X);
                    break;
            }
        }

        private bool IsFullscreenAppBlocking()
        {
            long now = Environment.TickCount64;
            if (now - lastFsCheckMs < 320) return cachedFsBlocked;
            lastFsCheckMs = now;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || !IsWindowVisible(fg)) { cachedFsBlocked = false; return false; }
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid == (uint)Environment.ProcessId) { cachedFsBlocked = false; return false; }
                foreach (IntPtr sh in Native.FindDesktopShellWindows())
                    if (sh == fg) { cachedFsBlocked = false; return false; }
                if (!Native.GetWindowRect(fg, out RECT rc)) { cachedFsBlocked = false; return false; }
                Rectangle scr = Native.PrimaryScreenBounds();
                cachedFsBlocked = rc.Left <= scr.Left + 2 && rc.Top <= scr.Top + 2 &&
                                  rc.Right >= scr.Right - 2 && rc.Bottom >= scr.Bottom - 2;
                return cachedFsBlocked;
            }
            catch { cachedFsBlocked = false; return false; }
        }

        private static float MoveToward(float cur, float target, float maxDelta)
        {
            if (Math.Abs(target - cur) <= maxDelta) return target;
            return cur + Math.Sign(target - cur) * maxDelta;
        }

        public void Dispose()
        {
            pollTimer?.Stop();
            host?.Dispose();
        }
    }
}
