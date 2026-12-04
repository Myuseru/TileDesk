using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TileDesk
{
    /// <summary>
    /// 高性能系统音频频谱引擎（WASAPI 回环采集 + 原地基-2 FFT + Peak Hold 峰值帽）。
    ///
    /// 4.0 关键性能重构（彻底根除旧版 5ms 轮询烧掉近万秒 CPU 的元凶）：
    ///   1. 支持按需挂起/恢复（SetActiveConsumer）：关闭频谱或被全屏遮挡时采集线程真正 WaitOne 休眠，0% CPU；
    ///   2. 自适应退避：活跃音乐 12ms 步进，连续静音自动退避到 80ms；
    ///   3. 直接 Marshal.Copy(IntPtr, float[], ...) 消除多余的 byte[] + BlockCopy 双拷贝；
    ///   4. 所有 4 个 WASAPI COM 对象全部 Marshal.ReleaseComObject 零泄漏；
    ///   5. 修复 cfg.spectrumFall 失联 Bug，将 Math.Sin / Math.Exp 全部提到循环外，静音时平滑归零；
    ///   6. 新增 Peak Hold（峰值悬浮帽）数组，赋予频谱现代物理重力回落质感。
    /// </summary>
    internal static class AudioSpectrum
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                         [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity,
                           IntPtr format, IntPtr sessionGuid);
            int GetBufferSize(out int frames);
            int GetStreamLatency(out long latency);
            int GetCurrentPadding(out int padding);
            int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            int GetMixFormat(out IntPtr format);
            int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
            int Start();
            int Stop();
            int Reset();
            int SetEventHandle(IntPtr handle);
            int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePos, out long qpcPos);
            int ReleaseBuffer(int frames);
            int GetNextPacketSize(out int frames);
        }

        [DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr p);

        private const int eRender = 0, eMultimedia = 1, CLSCTX_ALL = 23;
        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

        private const int FFT_SIZE = 2048;
        private const int RING = FFT_SIZE * 2;

        private static readonly float[] ring = new float[RING];
        private static volatile int writePos;
        private static volatile int channels = 2;
        private static volatile int sampleRate = 48000;
        private static volatile bool running;
        private static volatile bool consumerActive = true;
        private static readonly ManualResetEventSlim activeGate = new ManualResetEventSlim(true);
        private static Thread thread;
        private static volatile bool ready;
        private static int failCount;

        private static float[] bands = new float[0];
        private static float[] bandRaw = new float[0];
        private static float[] peaks = new float[0];
        private static float[] peakVel = new float[0];
        private static float[] sinWeight = new float[0];
        private static int lastBandTick;
        private static volatile float level;
        private static int lastLoudTick;

        private static readonly float[] fftRe = new float[FFT_SIZE];
        private static readonly float[] fftIm = new float[FFT_SIZE];
        private static readonly float[] window = new float[FFT_SIZE];
        private static readonly float[] mag = new float[FFT_SIZE / 2];
        private static readonly float[] magSmooth = new float[FFT_SIZE / 2];
        private static int lastFftTick;
        private static bool windowReady;
        private static int[] bitrev;

        private static int[] bandLo = new int[0], bandHi = new int[0];
        private static int bandMapFor = -1, bandMapRate = -1;

        public static volatile float FallSec = 0.12f;
        public static bool Ready => ready;
        public static float Level => level;
        public static float[] Peaks => peaks;

        /// <summary>当前是否有声音或频谱尚未完全归零（保留 1.8s 尾巴让柱子和峰值帽优雅落到底部）。</summary>
        public static bool Active
        {
            get
            {
                int now = Clock.NowMs;
                if (level > 0.0005f) lastLoudTick = now;
                return lastLoudTick != 0 && unchecked(now - lastLoudTick) < 1800;
            }
        }

        /// <summary>设置是否需要采集（关闭频谱或窗口完全被遮挡时置 false，采集线程立刻进入 0% CPU 深度休眠）。</summary>
        public static void SetConsumerActive(bool active)
        {
            if (consumerActive == active) return;
            consumerActive = active;
            if (active) activeGate.Set();
            else activeGate.Reset();
        }

        public static void Start()
        {
            if (running || failCount > 6) return;
            running = true;
            thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "TileDesk-Spectrum",
                Priority = ThreadPriority.BelowNormal
            };
            thread.Start();
        }

        public static void Stop()
        {
            running = false;
            activeGate.Set();
            try { thread?.Join(500); } catch { }
            thread = null;
        }

        private static void Loop()
        {
            Config.Log($"线程[AudioSpectrum] TID={Environment.CurrentManagedThreadId}");
            int attempt = 0;
            while (running)
            {
                if (!consumerActive)
                {
                    level = 0f;
                    activeGate.Wait(500);
                    continue;
                }
                CaptureSession();
                if (!running) break;
                ready = false;
                level = 0f;
                if (!consumerActive) continue;
                attempt++;
                if (attempt > 30 || failCount > 8) { Config.Log("频谱: 重连次数过多，暂停采集"); break; }
                for (int i = 0; i < 15 && running && consumerActive; i++) Thread.Sleep(100);
            }
        }

        private static void CaptureSession()
        {
            object enObj = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            try
            {
                enObj = new MMDeviceEnumeratorComObject();
                var en = (IMMDeviceEnumerator)enObj;
                if (en.GetDefaultAudioEndpoint(eRender, eMultimedia, out dev) != 0 || dev == null) { Fail(); return; }

                Guid iid = IID_IAudioClient;
                if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object o) != 0 || o == null) { Fail(); return; }
                client = (IAudioClient)o;

                if (client.GetMixFormat(out IntPtr fmt) != 0 || fmt == IntPtr.Zero) { Fail(); return; }
                try
                {
                    short tag = Marshal.ReadInt16(fmt, 0);
                    int ch = Marshal.ReadInt16(fmt, 2);
                    int sr = Marshal.ReadInt32(fmt, 4);
                    short bits = Marshal.ReadInt16(fmt, 14);
                    channels = ch < 1 ? 2 : ch;
                    sampleRate = sr < 8000 ? 48000 : sr;
                    if (bits != 32 || (tag != 3 && tag != unchecked((short)0xFFFE))) { Fail(); return; }

                    // WASAPI Loopback 在大多数设备上不支持 EventCallback，直接使用 Shared Loopback + 自适应休眠
                    int hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                        1000000L, 0L, fmt, IntPtr.Zero);
                    if (hr != 0) { Fail(); return; }
                }
                finally { CoTaskMemFree(fmt); }

                Guid capIid = IID_IAudioCaptureClient;
                if (client.GetService(ref capIid, out object capObj) != 0 || capObj == null) { Fail(); return; }
                capture = (IAudioCaptureClient)capObj;
                if (client.Start() != 0) { Fail(); return; }

                ready = true;
                failCount = 0;
                Config.Log($"频谱: WASAPI 回环已启动 {sampleRate}Hz {channels}ch（自适应休眠）");

                float[] conv = new float[0];
                int silentStreak = 0;

                while (running && consumerActive)
                {
                    if (capture.GetNextPacketSize(out int packet) != 0) break;
                    if (packet == 0)
                    {
                        silentStreak++;
                        // 活跃音频 12ms 步进（流畅 60fps），静音退避至 45ms，兼顾低功耗与开歌瞬时响应
                        int sleepMs = silentStreak > 60 ? 45 : (silentStreak > 20 ? 24 : 12);
                        Thread.Sleep(sleepMs);
                        if (silentStreak > 8) level *= 0.80f;
                        continue;
                    }

                    bool anyLoud = false;
                    int drained = 0;
                    while (packet > 0 && running && consumerActive && drained++ < 16)
                    {
                        int hrBuf = capture.GetBuffer(out IntPtr data, out int frames, out int pflags, out _, out _);
                        if (hrBuf != 0)
                        {
                            Thread.Sleep(12);
                            break;
                        }
                        if (frames <= 0)
                        {
                            capture.ReleaseBuffer(0);
                            Thread.Sleep(12);
                            break;
                        }
                        try
                        {
                            if (frames > 0 && data != IntPtr.Zero)
                            {
                                bool silent = (pflags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                                int wp = writePos;
                                if (silent)
                                {
                                    for (int f = 0; f < frames; f++)
                                    {
                                        ring[wp] = 0f;
                                        wp = (wp + 1) & (RING - 1);
                                    }
                                    writePos = wp;
                                    level *= 0.82f;
                                }
                                else
                                {
                                    int ch = channels;
                                    int total = frames * ch;
                                    if (conv.Length < total) conv = new float[total];
                                    // 直接拷入 float[]，省去 byte[] 中间缓冲与 BlockCopy
                                    Marshal.Copy(data, conv, 0, total);

                                    double sum = 0;
                                    if (ch == 2)
                                    {
                                        for (int f = 0; f < frames; f++)
                                        {
                                            int i = f << 1;
                                            float v = (conv[i] + conv[i + 1]) * 0.5f;
                                            ring[wp] = v;
                                            wp = (wp + 1) & (RING - 1);
                                            sum += (double)v * v;
                                        }
                                    }
                                    else
                                    {
                                        float invCh = 1f / ch;
                                        for (int f = 0; f < frames; f++)
                                        {
                                            int b = f * ch;
                                            float s = 0f;
                                            for (int c = 0; c < ch; c++) s += conv[b + c];
                                            float v = s * invCh;
                                            ring[wp] = v;
                                            wp = (wp + 1) & (RING - 1);
                                            sum += (double)v * v;
                                        }
                                    }
                                    writePos = wp;
                                    double rms = Math.Sqrt(sum / Math.Max(1, frames));
                                    float lv = level + (float)((rms - level) * 0.38);
                                    level = lv > 1f ? 1f : lv;
                                    if (rms > 0.0015) anyLoud = true;
                                }
                            }
                        }
                        finally { capture.ReleaseBuffer(frames); }
                        if (capture.GetNextPacketSize(out packet) != 0) break;
                    }

                    if (anyLoud) silentStreak = 0;
                    else silentStreak++;
                }
            }
            catch (Exception ex)
            {
                Config.Log("频谱采集异常: " + ex.Message);
                Fail();
            }
            finally
            {
                try { client?.Stop(); } catch { }
                ReleaseCom(capture);
                ReleaseCom(client);
                ReleaseCom(dev);
                ReleaseCom(enObj);
                ready = false;
            }
        }

        private static void ReleaseCom(object o)
        {
            if (o != null && Marshal.IsComObject(o))
            {
                try { Marshal.ReleaseComObject(o); } catch { }
            }
        }

        private static void Fail() { failCount++; ready = false; }

        public static float[] Bands(int n)
        {
            n = Math.Max(8, Math.Min(128, n));
            if (bands.Length != n)
            {
                bands = new float[n];
                bandRaw = new float[n];
                peaks = new float[n];
                peakVel = new float[n];
                sinWeight = new float[n];
                bandMapFor = -1;
            }

            int now = Clock.NowMs;
            float dt = lastBandTick == 0 ? 0.016f : Math.Min(0.15f, Math.Max(0.001f, unchecked(now - lastBandTick) / 1000f));
            lastBandTick = now;

            EnsureBandMap(n);

            float kAttack = 1f - (float)Math.Exp(-dt / 0.016f);
            float kFall = 1f - (float)Math.Exp(-dt / Math.Max(0.025f, FallSec));

            if (!ready || level <= 0.0002f)
            {
                // 静音时让柱子和峰值帽优雅归零，不再悬停卡死
                for (int i = 0; i < n; i++)
                {
                    bands[i] += (0f - bands[i]) * kFall;
                    if (bands[i] < 0.002f) bands[i] = 0f;
                    UpdatePeak(i, bands[i], dt);
                }
                return bands;
            }

            if (unchecked(now - lastFftTick) >= 15)
            {
                ComputeFft();
                lastFftTick = now;
            }

            float invNorm = 1f / (FFT_SIZE * 0.25f);
            for (int b = 0; b < n; b++)
            {
                int i0 = bandLo[b], i1 = bandHi[b];
                float sum = 0f;
                for (int i = i0; i < i1; i++) sum += mag[i];
                float avg = sum / Math.Max(1, i1 - i0);
                float db = 20f * (float)Math.Log10(avg * invNorm + 1e-7f);
                float v = (db + 62f) / 62f;
                if (v < 0f) v = 0f; else if (v > 1f) v = 1f;
                bandRaw[b] = v * sinWeight[b];
            }

            // 两遍轻量横向平滑（柔和波形感）
            for (int pass = 0; pass < 2; pass++)
            {
                float prev = bandRaw[0];
                for (int b = 0; b < n; b++)
                {
                    float cur = bandRaw[b];
                    float next = b < n - 1 ? bandRaw[b + 1] : cur;
                    bandRaw[b] = (prev + 2f * cur + next) * 0.25f;
                    prev = cur;
                }
            }

            for (int b = 0; b < n; b++)
            {
                float target = bandRaw[b];
                float k = target > bands[b] ? kAttack : kFall;
                bands[b] += (target - bands[b]) * k;
                UpdatePeak(b, bands[b], dt);
            }
            return bands;
        }

        private static void UpdatePeak(int i, float cur, float dt)
        {
            if (cur >= peaks[i])
            {
                peaks[i] = cur;
                peakVel[i] = 0f;
            }
            else
            {
                // 物理重力加速下落，滞留一瞬后轻盈下坠
                peakVel[i] += 1.85f * dt;
                peaks[i] -= peakVel[i] * dt;
                if (peaks[i] < cur) { peaks[i] = cur; peakVel[i] = 0f; }
                if (peaks[i] < 0f) { peaks[i] = 0f; peakVel[i] = 0f; }
            }
        }

        private static void EnsureBandMap(int n)
        {
            int sr = sampleRate;
            if (bandMapFor == n && bandMapRate == sr) return;
            bandMapFor = n;
            bandMapRate = sr;

            bandLo = new int[n];
            bandHi = new int[n];
            double fMin = 40.0, fMax = Math.Min(16000.0, sr * 0.5 - 1);
            double binHz = (double)sr / FFT_SIZE;
            int half = FFT_SIZE / 2;

            for (int b = 0; b < n; b++)
            {
                double f0 = fMin * Math.Pow(fMax / fMin, (double)b / n);
                double f1 = fMin * Math.Pow(fMax / fMin, (double)(b + 1) / n);
                int i0 = Math.Max(1, (int)Math.Floor(f0 / binHz));
                int i1 = Math.Min(half, Math.Max(i0 + 1, (int)Math.Ceiling(f1 / binHz)));
                bandLo[b] = i0;
                bandHi[b] = i1;
                sinWeight[b] = 0.62f + 0.38f * (float)Math.Sin(Math.PI * ((double)b / n));
            }
        }

        private static void ComputeFft()
        {
            if (!windowReady)
            {
                for (int i = 0; i < FFT_SIZE; i++)
                    window[i] = 0.5f * (1f - (float)Math.Cos(2.0 * Math.PI * i / (FFT_SIZE - 1)));
                windowReady = true;
            }

            int start = (writePos - FFT_SIZE) & (RING - 1);
            for (int i = 0; i < FFT_SIZE; i++)
            {
                fftRe[i] = ring[(start + i) & (RING - 1)] * window[i];
                fftIm[i] = 0f;
            }
            Fft(fftRe, fftIm);

            int half = FFT_SIZE / 2;
            for (int i = 0; i < half; i++)
            {
                float m0 = (float)Math.Sqrt(fftRe[i] * fftRe[i] + fftIm[i] * fftIm[i]);
                float kk = m0 > magSmooth[i] ? 0.58f : 0.24f;
                magSmooth[i] += (m0 - magSmooth[i]) * kk;
                mag[i] = magSmooth[i];
            }
        }

        private static void Fft(float[] r, float[] im)
        {
            int n = r.Length;
            if (bitrev == null || bitrev.Length != n)
            {
                bitrev = new int[n];
                int bits = 0;
                while ((1 << bits) < n) bits++;
                for (int i = 0; i < n; i++)
                {
                    int x = i, y = 0;
                    for (int b = 0; b < bits; b++) { y = (y << 1) | (x & 1); x >>= 1; }
                    bitrev[i] = y;
                }
            }

            for (int i = 0; i < n; i++)
            {
                int j = bitrev[i];
                if (i < j)
                {
                    float t = r[i]; r[i] = r[j]; r[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                float wr = (float)Math.Cos(ang), wi = (float)Math.Sin(ang);
                int half = len >> 1;
                for (int i = 0; i < n; i += len)
                {
                    float cr = 1f, ci = 0f;
                    for (int k = 0; k < half; k++)
                    {
                        int a = i + k, b = i + k + half;
                        float xr = r[b] * cr - im[b] * ci;
                        float xi = r[b] * ci + im[b] * cr;
                        r[b] = r[a] - xr; im[b] = im[a] - xi;
                        r[a] += xr; im[a] += xi;
                        float ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }
    }
}
