using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace TileDesk
{
    /// <summary>基于 Stopwatch 的单调高精度时钟（永不回退，毫秒精度）。</summary>
    internal static class Clock
    {
        private static readonly double freq = Stopwatch.Frequency;
        private static readonly long t0 = Stopwatch.GetTimestamp();

        public static double Now => (Stopwatch.GetTimestamp() - t0) / freq;
        public static int NowMs => unchecked((int)((Stopwatch.GetTimestamp() - t0) * 1000L / (long)freq));
        public static bool Passed(int stampMs, int ms) => unchecked(NowMs - stampMs) >= ms;
    }

    /// <summary>
    /// 高精度绝对相位帧时钟。
    /// 修复了旧版两个缺陷：
    ///   1. Kick() 原先只唤醒重排计时器反而推迟了帧；现在 Kick() 会立刻向 UI 线程投递一帧。
    ///   2. 改用微秒级（100ns 单位）精确间隔，消除 60Hz 被整毫秒量化成 17ms (58.8Hz) 的相位漂移，
    ///      并支持高刷屏动态自适应（60Hz ~ 120Hz）。空闲时 rate = 0 彻底休眠，0% CPU。
    /// </summary>
    internal sealed class FrameClock : IDisposable
    {
        public const uint WM_APP_FRAME = 0x8000 + 0x51;

        private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
        private const uint TIMER_ALL_ACCESS = 0x1F0003;
        private const uint WAIT_OBJECT_0 = 0;
        private const uint WAIT_TIMEOUT = 258;
        private const uint INFINITE = 0xFFFFFFFF;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWaitableTimerEx(IntPtr attrs, string name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period,
            IntPtr completion, IntPtr arg, bool resume);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateEvent(IntPtr attrs, bool manualReset, bool initialState, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles, bool waitAll, uint ms);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetEvent(IntPtr h);

        private readonly IntPtr wakeEvent, stopEvent, timer;
        private readonly IntPtr targetHwnd;
        private readonly uint frameMsg;
        private Thread thread;
        private volatile bool running = true;
        private volatile int targetFps;
        private int pending;
        private int disposed;

        public bool HighResolution { get; }
        public int Rate => targetFps;

        public FrameClock(IntPtr hwnd, string threadName = "TileDesk-FrameClock", uint msg = WM_APP_FRAME)
        {
            targetHwnd = hwnd;
            frameMsg = msg;
            wakeEvent = CreateEvent(IntPtr.Zero, false, false, null);
            stopEvent = CreateEvent(IntPtr.Zero, true, false, null);
            timer = CreateWaitableTimerEx(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            HighResolution = timer != IntPtr.Zero;
            if (!HighResolution) timer = CreateWaitableTimerEx(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);

            thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = threadName,
                Priority = ThreadPriority.AboveNormal
            };
            thread.Start();
        }

        public void SetRate(int fps)
        {
            if (fps < 0) fps = 0;
            if (fps > 144) fps = 144;
            if (fps == targetFps) return;
            targetFps = fps;
            if (running) SetEvent(wakeEvent);
        }

        /// <summary>立即向 UI 线程补投一帧（用于输入响应，实现零首帧延迟）。</summary>
        public void Kick()
        {
            if (!running) return;
            Post();
        }

        private void Loop()
        {
            Config.Log($"线程[{thread?.Name}] TID={Native.GetCurrentThreadId()}");
            IntPtr[] handles = { wakeEvent, timer, stopEvent };
            long freq = Stopwatch.Frequency;
            long nextTick = 0;

            while (running)
            {
                int fps = targetFps;
                if (fps <= 0)
                {
                    nextTick = 0;
                    WaitForMultipleObjects(3, handles, false, INFINITE);
                    continue;
                }

                long periodTicks = Math.Max(1, freq / fps);
                long now = Stopwatch.GetTimestamp();
                if (nextTick == 0 || now - nextTick > periodTicks * 4)
                    nextTick = now + periodTicks;
                else
                    nextTick += periodTicks;

                long waitTicks = nextTick - now;
                if (waitTicks <= 0)
                {
                    nextTick = now + periodTicks;
                    Post();
                    waitTicks = periodTicks;
                }

                long wait100ns = (long)((waitTicks * 10000000.0) / freq);
                if (wait100ns < 1000) wait100ns = 1000;
                long due = -wait100ns;
                SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);

                uint maxWaitMs = (uint)Math.Max(50, (wait100ns / 10000) * 3 + 30);
                uint r = WaitForMultipleObjects(3, handles, false, maxWaitMs);
                if (!running || r == WAIT_OBJECT_0 + 2) break;
                if (r == WAIT_OBJECT_0 + 1 || r == WAIT_TIMEOUT)
                {
                    if (targetFps <= 0) continue;
                    Post();
                }
                else if (r == WAIT_OBJECT_0)
                {
                    nextTick = 0;
                }
            }
        }

        private void Post()
        {
            if (Interlocked.CompareExchange(ref pending, 1, 0) != 0) return;
            if (targetHwnd == IntPtr.Zero || !running) { Interlocked.Exchange(ref pending, 0); return; }
            if (!Native.PostMessage(targetHwnd, frameMsg, IntPtr.Zero, IntPtr.Zero))
                Interlocked.Exchange(ref pending, 0);
        }

        public void FrameConsumed() => Interlocked.Exchange(ref pending, 0);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            running = false;
            try { SetEvent(stopEvent); } catch { }
            bool exited = false;
            try { if (thread != null) exited = thread.Join(800); } catch { }
            thread = null;
            if (exited)
            {
                if (wakeEvent != IntPtr.Zero) CloseHandle(wakeEvent);
                if (stopEvent != IntPtr.Zero) CloseHandle(stopEvent);
                if (timer != IntPtr.Zero) CloseHandle(timer);
            }
        }
    }
}
