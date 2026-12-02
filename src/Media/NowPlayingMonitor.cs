using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;
#if !TILEDESK_NO_WINRT
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;
#endif

namespace TileDesk
{
    /// <summary>「正在播放」只读状态快照（不可变发布，UI 线程完全无锁读取）。</summary>
    public sealed class NowPlayingState
    {
        public bool HasSession;
        public string SourceId = "";
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public bool Playing;
        public TimeSpan Position;
        public TimeSpan Duration;
        public DateTime SampledAt = DateTime.MinValue;
        public bool CanPrev, CanNext, CanPlay, CanPause, CanSeek;
        public Bitmap Cover;
        public Color CoverAccent = Color.FromArgb(96, 165, 250);
        public int Version;

        public TimeSpan PositionNow
        {
            get
            {
                if (!Playing || SampledAt == DateTime.MinValue) return Position;
                TimeSpan d = DateTime.Now - SampledAt;
                if (d < TimeSpan.Zero) d = TimeSpan.Zero;
                TimeSpan p = Position + d;
                if (Duration > TimeSpan.Zero && p > Duration) p = Duration;
                return p;
            }
        }

        public double Progress
        {
            get
            {
                if (Duration <= TimeSpan.Zero) return 0.0;
                double r = PositionNow.TotalSeconds / Duration.TotalSeconds;
                return r < 0 ? 0 : (r > 1 ? 1 : r);
            }
        }

        public bool HasContent => HasSession && !string.IsNullOrEmpty(Title);
        public string TrackKey => Title + "|" + Artist;
    }

    /// <summary>
    /// 事件驱动 SMTC 媒体监控器：
    ///   · 订阅 Windows SMTC 原生变更事件，告别旧版 50ms 空转 + 250ms 轮询 + 700ms 进程枚举；
    ///   · 所有控制命令（切歌/播放/暂停/跳转）通过异步回调下发，永不冻结 UI 线程；
    ///   · 修复 WinRT IRandomAccessStream 泄漏与 ManualResetEvent 超时 Use-After-Dispose 风险；
    ///   · 自动提取专辑封面主色，供播放器光晕与频谱主题联动。
    /// </summary>
    public sealed class NowPlayingMonitor : IDisposable
    {
        private readonly object sync = new object();
        private volatile NowPlayingState latest = new NowPlayingState();
        private readonly Queue<Bitmap> retired = new Queue<Bitmap>();

        private readonly AutoResetEvent refreshSignal = new AutoResetEvent(false);
        private Thread worker;
        private volatile bool running;
        private int version;

        private string coverDoneKey = "";
        private int coverTries;
        private int coverRetryAt;
        private string lastSessionSig = "";

        private float visFrom, visTo;
        private double visStartTime;
        private bool lastVisible;
        private const float VisFadeSec = 0.48f;

        public NowPlayingState Latest => latest;
        public bool Supported { get; private set; }
        public event Action StateChanged;

        public float Visibility
        {
            get
            {
                float vf, vt;
                double vs;
                lock (sync) { vf = visFrom; vt = visTo; vs = visStartTime; }
                if (vs <= 0) return vt;
                float t = Ease.Clamp01((float)((Clock.Now - vs) / VisFadeSec));
                return vf + (vt - vf) * Ease.OutCubic(t);
            }
        }

        public void Start()
        {
            if (running) return;
            running = true;
            worker = new Thread(Loop)
            {
                IsBackground = true,
                Name = "TileDesk-NowPlaying"
            };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        public void Stop()
        {
            running = false;
            try { refreshSignal.Set(); } catch { }
            try { if (worker != null && worker.IsAlive) worker.Join(1200); } catch { }
            worker = null;
        }

        public void DrainRetired()
        {
            while (true)
            {
                Bitmap b = null;
                lock (sync) { if (retired.Count > 0) b = retired.Dequeue(); }
                if (b == null) return;
                lock (Gdi.Lock) { try { b.Dispose(); } catch { } }
            }
        }

        public void Dispose()
        {
            Stop();
            try { refreshSignal.Dispose(); } catch { }
            lock (sync)
            {
                var cur = latest;
                if (cur?.Cover != null)
                {
                    lock (Gdi.Lock) { try { cur.Cover.Dispose(); } catch { } }
                }
                while (retired.Count > 0)
                {
                    var b = retired.Dequeue();
                    lock (Gdi.Lock) { try { b.Dispose(); } catch { } }
                }
            }
        }

#if TILEDESK_NO_WINRT
        public void Previous() { }
        public void Next() { }
        public void TogglePlayPause() { }
        public void Seek(TimeSpan to) { }
        private void Loop() { Supported = false; }
#else
        private GlobalSystemMediaTransportControlsSessionManager manager;
        private volatile GlobalSystemMediaTransportControlsSession currentSession;
        private GlobalSystemMediaTransportControlsSession subscribedSession;

        public void Previous() => FireAsync("上一首", s => s.TrySkipPreviousAsync());
        public void Next() => FireAsync("下一首", s => s.TrySkipNextAsync());
        public void TogglePlayPause() => FireAsync("播放/暂停", s => s.TryTogglePlayPauseAsync());

        public void Seek(TimeSpan to)
        {
            if (to < TimeSpan.Zero) to = TimeSpan.Zero;
            long ticks = (long)(to.TotalSeconds * 10000000.0);
            FireAsync("跳转", s => s.TryChangePlaybackPositionAsync(ticks));
        }

        private void FireAsync(string what, Func<GlobalSystemMediaTransportControlsSession, IAsyncOperation<bool>> call)
        {
            var s = currentSession;
            if (s == null) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    bool ok = WaitSafe(call(s), 2500);
                    Config.Log($"媒体控制[{what}] -> {(ok ? "成功" : "被拒绝")}");
                    refreshSignal.Set();
                }
                catch (Exception ex) { Config.Log($"媒体控制[{what}]异常: {ex.Message}"); }
            });
        }

        private void Loop()
        {
            Config.Log($"线程[NowPlaying] TID={Native.GetCurrentThreadId()}");
            while (running)
            {
                try
                {
                    EnsureManager();
                    if (manager != null) PollOnce();
                }
                catch (Exception ex)
                {
                    Config.Log("NowPlaying 监控异常: " + ex.Message);
                    DetachSessionEvents();
                    manager = null;
                }

                // 事件驱动唤醒：平时每 2 秒低频校准一次（同步进度条与新会话），几乎 0% CPU
                int waitMs = (coverTries > 0 && coverTries < 12) ? 900 : 2000;
                refreshSignal.WaitOne(waitMs);
            }
            DetachSessionEvents();
            DetachManagerEvents();
        }

        private void EnsureManager()
        {
            if (manager != null) return;
            manager = WaitSafe(GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), 4000);
            Supported = manager != null;
            if (manager != null)
            {
                manager.SessionsChanged += OnSessionsChanged;
                manager.CurrentSessionChanged += OnCurrentSessionChanged;
                Config.Log("NowPlaying: SMTC 事件驱动监控已就绪");
            }
        }

        private void DetachManagerEvents()
        {
            if (manager == null) return;
            try
            {
                manager.SessionsChanged -= OnSessionsChanged;
                manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            }
            catch { }
        }

        private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
        {
            try { refreshSignal.Set(); } catch { }
        }

        private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        {
            try { refreshSignal.Set(); } catch { }
        }

        private void AttachSessionEvents(GlobalSystemMediaTransportControlsSession s)
        {
            if (ReferenceEquals(subscribedSession, s)) return;
            DetachSessionEvents();
            subscribedSession = s;
            if (s == null) return;
            try
            {
                s.PlaybackInfoChanged += OnSessionPlaybackChanged;
                s.MediaPropertiesChanged += OnSessionMediaChanged;
                s.TimelinePropertiesChanged += OnSessionTimelineChanged;
            }
            catch { }
        }

        private void DetachSessionEvents()
        {
            var s = subscribedSession;
            subscribedSession = null;
            if (s == null) return;
            try
            {
                s.PlaybackInfoChanged -= OnSessionPlaybackChanged;
                s.MediaPropertiesChanged -= OnSessionMediaChanged;
                s.TimelinePropertiesChanged -= OnSessionTimelineChanged;
            }
            catch { }
        }

        private void OnSessionPlaybackChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs a)
        {
            try { refreshSignal.Set(); } catch { }
        }

        private void OnSessionMediaChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs a)
        {
            try { refreshSignal.Set(); } catch { }
        }

        private void OnSessionTimelineChanged(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs a)
        {
            try { refreshSignal.Set(); } catch { }
        }

        private void PollOnce()
        {
            GlobalSystemMediaTransportControlsSession found = PickBestSession();
            currentSession = found;
            AttachSessionEvents(found);

            var prev = latest;
            var next = new NowPlayingState { HasSession = found != null };

            if (found != null)
            {
                try
                {
                    next.SourceId = found.SourceAppUserModelId ?? "";
                    var info = found.GetPlaybackInfo();
                    if (info != null)
                    {
                        next.Playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                        if (info.Controls != null)
                        {
                            next.CanPrev = info.Controls.IsPreviousEnabled;
                            next.CanNext = info.Controls.IsNextEnabled;
                            next.CanPlay = info.Controls.IsPlayEnabled;
                            next.CanPause = info.Controls.IsPauseEnabled;
                            next.CanSeek = info.Controls.IsPlaybackPositionEnabled;
                        }
                    }

                    var tl = found.GetTimelineProperties();
                    if (tl != null)
                    {
                        next.Position = tl.Position;
                        next.Duration = tl.EndTime > tl.StartTime ? tl.EndTime - tl.StartTime : tl.EndTime;
                        next.SampledAt = DateTime.Now;
                    }

                    var props = WaitSafe(found.TryGetMediaPropertiesAsync(), 2500);
                    if (props != null)
                    {
                        next.Title = props.Title ?? "";
                        next.Artist = props.Artist ?? "";
                        next.Album = props.AlbumTitle ?? "";

                        string key = next.TrackKey;
                        if (!string.Equals(coverDoneKey, key, StringComparison.Ordinal))
                        {
                            if (!string.Equals(prev.TrackKey, key, StringComparison.Ordinal))
                            {
                                coverTries = 0;
                                coverRetryAt = 0;
                            }
                            if (coverTries < 12 && Clock.Passed(coverRetryAt, 0))
                            {
                                Bitmap got = FetchCover(props);
                                if (got != null)
                                {
                                    next.Cover = got;
                                    next.CoverAccent = ColorUtils.Dominant(got, Color.FromArgb(96, 165, 250), vivid: true);
                                    coverDoneKey = key;
                                    coverTries = 0;
                                }
                                else
                                {
                                    coverTries++;
                                    coverRetryAt = Clock.NowMs + 900;
                                }
                            }
                        }
                        else
                        {
                            next.Cover = prev.Cover;
                            next.CoverAccent = prev.CoverAccent;
                        }
                    }
                }
                catch (Exception ex) { Config.Log("读取 SMTC 会话状态失败: " + ex.Message); }
            }

            bool show = next.HasContent;
            if (show != lastVisible)
            {
                float curVis = Visibility;
                lock (sync)
                {
                    visFrom = curVis;
                    visTo = show ? 1f : 0f;
                    visStartTime = Clock.Now;
                }
                lastVisible = show;
            }

            if (Differs(prev, next))
            {
                lock (sync)
                {
                    if (prev.Cover != null && !ReferenceEquals(prev.Cover, next.Cover))
                        retired.Enqueue(prev.Cover);
                    next.Version = ++version;
                    latest = next;
                }
                try { StateChanged?.Invoke(); } catch { }
            }
        }

        private GlobalSystemMediaTransportControlsSession PickBestSession()
        {
            IReadOnlyList<GlobalSystemMediaTransportControlsSession> list = manager.GetSessions();
            if (list == null || list.Count == 0) return null;

            GlobalSystemMediaTransportControlsSession playingAny = null;
            GlobalSystemMediaTransportControlsSession preferred = null;
            GlobalSystemMediaTransportControlsSession fallback = null;
            var sig = new StringBuilder();

            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                string id = s.SourceAppUserModelId ?? "";
                bool isPlaying = false;
                try
                {
                    var pi = s.GetPlaybackInfo();
                    isPlaying = pi != null && pi.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                }
                catch { }
                sig.Append(id).Append(isPlaying ? "(Play) " : "(Idle) ");

                if (isPlaying && playingAny == null) playingAny = s;
                if (id.IndexOf("QQMusic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("cloudmusic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("Spotify", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (isPlaying) preferred = s;
                    else if (preferred == null) preferred = s;
                }
                if (fallback == null) fallback = s;
            }

            string sNow = sig.ToString().Trim();
            if (!string.Equals(sNow, lastSessionSig, StringComparison.Ordinal))
            {
                lastSessionSig = sNow;
                Config.Log("SMTC 会话: " + (sNow.Length > 0 ? sNow : "（无）"));
            }

            // 优先正在播放的会话，其次首选音乐播放器，最后兜底任意活跃会话
            if (playingAny != null) return playingAny;
            return preferred ?? fallback;
        }

        private static bool Differs(NowPlayingState a, NowPlayingState b)
        {
            if (a.HasSession != b.HasSession || a.Playing != b.Playing) return true;
            if (a.Title != b.Title || a.Artist != b.Artist || a.Album != b.Album) return true;
            if (a.Duration != b.Duration || !ReferenceEquals(a.Cover, b.Cover)) return true;
            if (a.CanPrev != b.CanPrev || a.CanNext != b.CanNext || a.CanSeek != b.CanSeek) return true;
            double drift = Math.Abs((a.PositionNow - b.Position).TotalSeconds);
            return drift > 1.2;
        }

        private static Bitmap FetchCover(GlobalSystemMediaTransportControlsSessionMediaProperties props)
        {
            if (props.Thumbnail == null) return null;
            IRandomAccessStreamWithContentType stream = null;
            try
            {
                stream = WaitSafe(props.Thumbnail.OpenReadAsync(), 3000);
                if (stream == null) return null;
                uint size = (uint)stream.Size;
                if (size == 0 || size > 8 * 1024 * 1024) return null;

                byte[] data;
                using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                {
                    uint loaded = WaitSafe(reader.LoadAsync(size), 3000);
                    if (loaded < 4) return null;
                    data = new byte[loaded];
                    reader.ReadBytes(data);
                }

                lock (Gdi.Lock)
                {
                    using (var ms = new MemoryStream(data))
                    using (var raw = new Bitmap(ms))
                    {
                        var copy = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppPArgb);
                        using (var g = Graphics.FromImage(copy))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(raw, 0, 0, copy.Width, copy.Height);
                        }
                        return copy;
                    }
                }
            }
            catch (Exception ex) { Config.Log("取专辑封面失败: " + ex.Message); return null; }
            finally
            {
                try { stream?.Dispose(); } catch { }
            }
        }

        /// <summary>安全等待 WinRT IAsyncOperation：彻底杜绝超时释放 Event 后异步回调触发 ObjectDisposedException。</summary>
        private static T WaitSafe<T>(IAsyncOperation<T> op, int timeoutMs)
        {
            if (op == null) return default(T);
            var gate = new SafeWaitGate();
            op.Completed = (o, s) => gate.Signal();
            bool ok = gate.Wait(timeoutMs);
            gate.ReleaseCaller();
            if (!ok) return default(T);
            try { return op.Status == AsyncStatus.Completed ? op.GetResults() : default(T); }
            catch { return default(T); }
        }

        private sealed class SafeWaitGate
        {
            private readonly ManualResetEvent ev = new ManualResetEvent(false);
            private int refs = 2; // 1 = caller, 1 = callback

            public void Signal()
            {
                try { ev.Set(); } catch { }
                if (Interlocked.Decrement(ref refs) == 0)
                    try { ev.Dispose(); } catch { }
            }

            public bool Wait(int ms) => ev.WaitOne(ms);

            public void ReleaseCaller()
            {
                if (Interlocked.Decrement(ref refs) == 0)
                    try { ev.Dispose(); } catch { }
            }
        }
#endif
    }
}
