using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace TileDesk
{
    public sealed class NowPlayingState
    {
        public bool HasSession;
        public string Title = "";
        public string Artist = "";
        public bool Playing;
        public TimeSpan Position;
        public TimeSpan Duration;
        public DateTime SampledAt = DateTime.MinValue;
        public bool CanPrev, CanNext, CanPlay, CanPause;
        public byte[] CoverBytes;
        public string CoverKey = "";
        public int CoverVersion;
        public int Version;

        public TimeSpan PositionNow
        {
            get
            {
                if (!Playing || SampledAt == DateTime.MinValue) return Position;
                var p = Position + (DateTime.Now - SampledAt);
                return (Duration > TimeSpan.Zero && p > Duration) ? Duration : (p < TimeSpan.Zero ? TimeSpan.Zero : p);
            }
        }
    }

    /// <summary>原生 WinRT SMTC 多会话事件驱动监控 + 网易云音乐无 SMTC 原生兜底适配。</summary>
    internal sealed class NowPlayingMonitor : IDisposable
    {
        private GlobalSystemMediaTransportControlsSessionManager mgr;
        private GlobalSystemMediaTransportControlsSession session;
        private readonly List<GlobalSystemMediaTransportControlsSession> watchedSessions = new List<GlobalSystemMediaTransportControlsSession>();
        private readonly object bindLock = new object();

        private int version;
        private int coverVersion;
        private bool disposed;
        private string lastCoverKey = "";
        private string lastCoverRawSig = "";
        private string prevTrackCoverRawSig = "";
        private byte[] lastCoverBytes;

        // 网易云音乐无 SMTC 原生兜底状态（仅在无播放中 SMTC 会话时按需激活）
        private readonly NetEaseFallbackMonitor netEaseFallback = new NetEaseFallbackMonitor();
        private Timer fallbackTimer;
        private int fallbackBusy;
        private volatile bool usingNetEaseFallback;
        private IntPtr netEaseHwnd;
        private string netEaseTrackKey = "";
        private bool netEasePlaying;
        private TimeSpan netEaseDuration;
        private CancellationTokenSource netEaseCoverCts;

        // 串行化刷新 + 合并短时间突发事件，彻底消除切歌并发竞态覆盖
        private readonly SemaphoreSlim refreshGate = new SemaphoreSlim(1, 1);
        private int refreshQueued;
        private int queuedCheckCover;
        private CancellationTokenSource coverRetryCts;

        private static readonly int[] MissingCoverDelaysMs = { 200, 300, 500, 800, 1200, 1800, 2500 };
        private static readonly int[] StaleCoverDelaysMs = { 250, 450, 800, 1400, 2200 };

        public volatile NowPlayingState Latest = new NowPlayingState();
        public event Action<NowPlayingState> Changed;

        public async void Start()
        {
            try
            {
                mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (disposed) return;
                if (mgr != null)
                {
                    mgr.CurrentSessionChanged += OnManagerSessionsChanged;
                    mgr.SessionsChanged += OnManagerSessionsChanged;
                    BindSession();
                }
            }
            catch (Exception ex) { Config.LogEvent("SMTC 启动失败: " + ex.Message); }

            if (!disposed)
            {
                // 1.4s 轻量兜底巡检：有正在播放的 SMTC 会话时 1 行直接返回（0 开销）；否则探测网易云客户端
                fallbackTimer = new Timer(_ => PollNetEaseFallback(), null, 600, 1400);
            }
        }

        private void OnManagerSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, object args) => BindSession();

        private void OnOtherSessionPlaybackChanged(GlobalSystemMediaTransportControlsSession s, object args)
        {
            if (disposed) return;
            try
            {
                var pb = s?.GetPlaybackInfo();
                if (pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing && !ReferenceEquals(s, session))
                    BindSession();
            }
            catch { }
        }

        private static GlobalSystemMediaTransportControlsSession SelectBestSession(
            GlobalSystemMediaTransportControlsSession current,
            IReadOnlyList<GlobalSystemMediaTransportControlsSession> all)
        {
            static bool IsPlaying(GlobalSystemMediaTransportControlsSession s)
            {
                try { return s?.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
                catch { return false; }
            }

            if (current != null && IsPlaying(current)) return current;

            if (all != null && all.Count > 0)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    if (IsPlaying(all[i])) return all[i];
                }
            }

            if (current != null) return current;
            return (all != null && all.Count > 0) ? all[0] : null;
        }

        private void BindSession()
        {
            if (disposed || mgr == null) return;
            lock (bindLock)
            {
                if (disposed || mgr == null) return;
                try
                {
                    UnbindWatchedSessionsLocked();
                    if (session != null)
                    {
                        try
                        {
                            session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                            session.PlaybackInfoChanged -= OnPlaybackOrTimelineChanged;
                            session.TimelinePropertiesChanged -= OnPlaybackOrTimelineChanged;
                        }
                        catch { }
                    }

                    var current = mgr.GetCurrentSession();
                    IReadOnlyList<GlobalSystemMediaTransportControlsSession> all = null;
                    try { all = mgr.GetSessions(); } catch { }

                    session = SelectBestSession(current, all);

                    if (all != null)
                    {
                        for (int i = 0; i < all.Count; i++)
                        {
                            var s = all[i];
                            if (s == null || ReferenceEquals(s, session)) continue;
                            try
                            {
                                s.PlaybackInfoChanged += OnOtherSessionPlaybackChanged;
                                watchedSessions.Add(s);
                            }
                            catch { }
                        }
                    }

                    if (session != null)
                    {
                        session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                        session.PlaybackInfoChanged += OnPlaybackOrTimelineChanged;
                        session.TimelinePropertiesChanged += OnPlaybackOrTimelineChanged;
                        if (IsSessionPlaying(session) && usingNetEaseFallback)
                        {
                            usingNetEaseFallback = false;
                            CancelNetEaseCover();
                        }
                        if (!usingNetEaseFallback)
                            RequestRefresh(checkCover: true);
                    }
                    else if (!usingNetEaseFallback)
                    {
                        CancelCoverRetry();
                        lastCoverKey = "";
                        lastCoverRawSig = "";
                        prevTrackCoverRawSig = "";
                        lastCoverBytes = null;
                        Publish(new NowPlayingState { Version = ++version });
                    }
                }
                catch { }
            }
        }

        private void UnbindWatchedSessionsLocked()
        {
            for (int i = 0; i < watchedSessions.Count; i++)
            {
                try { watchedSessions[i].PlaybackInfoChanged -= OnOtherSessionPlaybackChanged; } catch { }
            }
            watchedSessions.Clear();
        }

        private static bool IsSessionPlaying(GlobalSystemMediaTransportControlsSession s)
        {
            if (s == null) return false;
            try { return s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
            catch { return false; }
        }

        private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession s, object args)
        {
            if (usingNetEaseFallback && !IsSessionPlaying(s)) return;
            RequestRefresh(checkCover: true);
        }

        private void OnPlaybackOrTimelineChanged(GlobalSystemMediaTransportControlsSession s, object args)
        {
            if (IsSessionPlaying(s) && usingNetEaseFallback)
            {
                usingNetEaseFallback = false;
                CancelNetEaseCover();
                RequestRefresh(checkCover: true);
                return;
            }
            if (!usingNetEaseFallback) RequestRefresh(checkCover: false);
        }

        private void RequestRefresh(bool checkCover)
        {
            if (disposed) return;
            if (checkCover) Interlocked.Exchange(ref queuedCheckCover, 1);
            if (Interlocked.Exchange(ref refreshQueued, 1) == 0)
                _ = DrainRefreshQueueAsync();
        }

        private async Task DrainRefreshQueueAsync()
        {
            try
            {
                while (!disposed)
                {
                    await refreshGate.WaitAsync();
                    try
                    {
                        if (disposed) return;
                        Interlocked.Exchange(ref refreshQueued, 0);
                        bool checkCover = Interlocked.Exchange(ref queuedCheckCover, 0) != 0;
                        await RefreshStateCoreAsync(checkCover);
                    }
                    finally
                    {
                        try { refreshGate.Release(); } catch { }
                    }

                    if (Volatile.Read(ref refreshQueued) == 0) break;
                }
            }
            catch (ObjectDisposedException) { }
            catch { }
        }

        private async Task RefreshStateCoreAsync(bool forceCheckCover)
        {
            var cur = session;
            if (disposed || cur == null || usingNetEaseFallback) return;
            try
            {
                var media = await cur.TryGetMediaPropertiesAsync();
                var pb = cur.GetPlaybackInfo();
                var tl = cur.GetTimelineProperties();

                string title = (media?.Title ?? "").Trim();
                string artist = (media?.Artist ?? "").Trim();
                string cKey = title + "|" + artist;
                bool keyChanged = cKey != lastCoverKey;

                if (keyChanged)
                {
                    // 切歌瞬间记录上一首封面指纹，用于识别播放器滞后返回的“旧封面”
                    CancelCoverRetry();
                    prevTrackCoverRawSig = lastCoverRawSig;
                    lastCoverKey = cKey;
                }

                // 只要切歌、收到 MediaPropertiesChanged、或当前封面缺失，都校验 Thumbnail 原始字节指纹
                if (keyChanged || forceCheckCover || lastCoverBytes == null)
                {
                    var thumb = await ReadThumbnailIfChangedAsync(media?.Thumbnail, lastCoverRawSig);
                    if (thumb.HasImage)
                    {
                        if (!thumb.Unchanged && thumb.PngBytes != null && thumb.PngBytes.Length > 32)
                        {
                            lastCoverBytes = thumb.PngBytes;
                            lastCoverRawSig = thumb.RawSig;
                            coverVersion++;
                        }

                        // 若切歌瞬间拿到的仍是上一首歌同指纹封面，先展示防闪烁，同时后台低开销复查真封面是否补发
                        if (keyChanged && !string.IsNullOrEmpty(prevTrackCoverRawSig) && lastCoverRawSig == prevTrackCoverRawSig)
                        {
                            ScheduleCoverRetry(cKey, StaleCoverDelaysMs);
                        }
                        else if (!string.IsNullOrEmpty(lastCoverRawSig) && lastCoverRawSig != prevTrackCoverRawSig)
                        {
                            prevTrackCoverRawSig = "";
                            CancelCoverRetry();
                        }
                    }
                    else if (keyChanged)
                    {
                        // 切歌时播放器暂未提供封面：清掉旧歌封面并启动高响应阶梯补查
                        if (lastCoverBytes != null) coverVersion++;
                        lastCoverBytes = null;
                        lastCoverRawSig = "";
                        if (!string.IsNullOrEmpty(title))
                            ScheduleCoverRetry(cKey, MissingCoverDelaysMs);
                    }
                    else if (lastCoverBytes == null && !string.IsNullOrEmpty(title) && coverRetryCts == null)
                    {
                        ScheduleCoverRetry(cKey, MissingCoverDelaysMs);
                    }
                }

                bool playing = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var ctrl = pb?.Controls;
                Publish(new NowPlayingState
                {
                    HasSession = !string.IsNullOrEmpty(title) || playing,
                    Title = string.IsNullOrEmpty(title) ? "正在播放" : title,
                    Artist = artist,
                    Playing = playing,
                    Position = tl?.Position ?? TimeSpan.Zero,
                    Duration = tl?.EndTime ?? TimeSpan.Zero,
                    SampledAt = DateTime.Now,
                    CanPrev = ctrl?.IsPreviousEnabled ?? true,
                    CanNext = ctrl?.IsNextEnabled ?? true,
                    CanPlay = ctrl?.IsPlayEnabled ?? true,
                    CanPause = ctrl?.IsPauseEnabled ?? true,
                    CoverBytes = lastCoverBytes,
                    CoverKey = cKey,
                    CoverVersion = coverVersion,
                    Version = ++version
                });
            }
            catch { }
        }

        private void ScheduleCoverRetry(string expectedKey, int[] delaysMs)
        {
            CancelCoverRetry();
            if (disposed || string.IsNullOrEmpty(expectedKey)) return;

            var cts = new CancellationTokenSource();
            coverRetryCts = cts;
            CancellationToken ct = cts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (int delay in delaysMs)
                    {
                        if (disposed || ct.IsCancellationRequested || lastCoverKey != expectedKey) return;
                        await Task.Delay(delay, ct);
                        if (disposed || ct.IsCancellationRequested || lastCoverKey != expectedKey) return;
                        RequestRefresh(checkCover: true);
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    Interlocked.CompareExchange(ref coverRetryCts, null, cts);
                    try { cts.Dispose(); } catch { }
                }
            });
        }

        private void CancelCoverRetry()
        {
            var cts = Interlocked.Exchange(ref coverRetryCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        private readonly struct ThumbReadResult
        {
            public readonly bool HasImage;
            public readonly bool Unchanged;
            public readonly string RawSig;
            public readonly byte[] PngBytes;

            public ThumbReadResult(bool hasImage, bool unchanged, string rawSig, byte[] pngBytes)
            {
                HasImage = hasImage;
                Unchanged = unchanged;
                RawSig = rawSig;
                PngBytes = pngBytes;
            }
        }

        /// <summary>
        /// 先对 SMTC 原始缩略图流做极轻量指纹比对（未变化直接跳过解码），变化时再用 WinRT WIC
        /// 硬件解码（兼容 WebP/AVIF/JPG/PNG/BMP）并重编码为标准 PNG。
        /// </summary>
        private static async Task<ThumbReadResult> ReadThumbnailIfChangedAsync(IRandomAccessStreamReference thumbRef, string currentRawSig)
        {
            if (thumbRef == null) return default;
            try
            {
                using IRandomAccessStreamWithContentType s = await thumbRef.OpenReadAsync();
                if (s == null || s.Size == 0 || s.Size > 8 * 1024 * 1024) return default;

                // 注意：CsWinRT 的 AsStreamForRead() 适配器在 Dispose 时会关闭底层 WinRT 流 s，
                // 因此必须保持与 s 同级作用域，避免后续 s.Seek(0) + BitmapDecoder.CreateAsync(s) 抛 ObjectDisposedException！
                using var srcStream = s.AsStreamForRead();
                byte[] rawBytes;
                using (var rawMs = new MemoryStream((int)Math.Min(s.Size, 512 * 1024)))
                {
                    await srcStream.CopyToAsync(rawMs);
                    rawBytes = rawMs.ToArray();
                }
                if (rawBytes.Length <= 32) return default;

                string rawSig = ComputeRawSig(rawBytes);
                if (!string.IsNullOrEmpty(currentRawSig) && rawSig == currentRawSig)
                    return new ThumbReadResult(true, true, rawSig, null);

                try
                {
                    s.Seek(0);
                    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(s);
                    using SoftwareBitmap sb = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    using var outStream = new InMemoryRandomAccessStream();
                    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
                    encoder.SetSoftwareBitmap(sb);
                    await encoder.FlushAsync();
                    outStream.Seek(0);
                    using var outRead = outStream.AsStreamForRead();
                    using var pngMs = new MemoryStream();
                    await outRead.CopyToAsync(pngMs);
                    byte[] png = pngMs.ToArray();
                    return new ThumbReadResult(true, false, rawSig, png.Length > 32 ? png : rawBytes);
                }
                catch
                {
                    return new ThumbReadResult(true, false, rawSig, rawBytes);
                }
            }
            catch { return default; }
        }

        private static string ComputeRawSig(byte[] data)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < data.Length; i++)
            {
                h ^= data[i];
                h *= 1099511628211UL;
            }
            return $"{data.Length}:{h:X16}";
        }

        private void PollNetEaseFallback(bool ignoreSilenceGrace = false)
        {
            if (disposed || Interlocked.CompareExchange(ref fallbackBusy, 1, 0) != 0) return;
            try
            {
                // 只要原生 SMTC 有正在播放的会话，完全以原生 SMTC 为准（0 额外开销）
                if (IsSessionPlaying(session))
                {
                    if (usingNetEaseFallback)
                    {
                        usingNetEaseFallback = false;
                        netEaseHwnd = IntPtr.Zero;
                        netEaseTrackKey = "";
                        CancelNetEaseCover();
                        RequestRefresh(checkCover: true);
                    }
                    return;
                }

                if (netEaseFallback.TryProbe(out NetEaseTrackInfo ncm, ignoreSilenceGrace))
                {
                    // 若存在暂停中的 SMTC 会话，仅在网易云正在真实出声播放（或已处于网易云模式）时接管
                    if (session != null && !ncm.Playing && !usingNetEaseFallback)
                        return;

                    string key = ncm.Title + "|" + ncm.Artist;
                    bool entered = !usingNetEaseFallback;
                    bool trackChanged = entered || !string.Equals(key, netEaseTrackKey, StringComparison.Ordinal);
                    bool stateChanged = trackChanged || ncm.Playing != netEasePlaying;

                    usingNetEaseFallback = true;
                    netEaseHwnd = ncm.Hwnd;
                    netEasePlaying = ncm.Playing;

                    if (trackChanged)
                    {
                        CancelCoverRetry();
                        CancelNetEaseCover();
                        netEaseTrackKey = key;
                        netEaseDuration = TimeSpan.Zero;
                        lastCoverKey = key;
                        lastCoverRawSig = "";
                        prevTrackCoverRawSig = "";
                        if (lastCoverBytes != null) { lastCoverBytes = null; coverVersion++; }
                        ScheduleNetEaseCoverFetch(ncm.Title, ncm.Artist, key);
                    }

                    if (stateChanged)
                        PublishNetEaseState(ncm.Title, ncm.Artist, ncm.Playing, key);
                }
                else if (usingNetEaseFallback)
                {
                    usingNetEaseFallback = false;
                    netEaseHwnd = IntPtr.Zero;
                    netEaseTrackKey = "";
                    netEasePlaying = false;
                    netEaseDuration = TimeSpan.Zero;
                    netEaseFallback.ResetAudioGrace();
                    CancelNetEaseCover();

                    if (session != null)
                    {
                        RequestRefresh(checkCover: true);
                    }
                    else
                    {
                        lastCoverKey = "";
                        lastCoverRawSig = "";
                        prevTrackCoverRawSig = "";
                        lastCoverBytes = null;
                        Publish(new NowPlayingState { Version = ++version });
                    }
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref fallbackBusy, 0);
            }
        }

        private void PublishNetEaseState(string title, string artist, bool playing, string key)
        {
            Publish(new NowPlayingState
            {
                HasSession = true,
                Title = title,
                Artist = artist,
                Playing = playing,
                Position = TimeSpan.Zero,
                Duration = netEaseDuration,
                SampledAt = DateTime.Now,
                CanPrev = true,
                CanNext = true,
                CanPlay = true,
                CanPause = true,
                CoverBytes = lastCoverBytes,
                CoverKey = key,
                CoverVersion = coverVersion,
                Version = ++version
            });
        }

        private void ScheduleNetEaseCoverFetch(string title, string artist, string expectedKey)
        {
            CancelNetEaseCover();
            if (disposed || string.IsNullOrWhiteSpace(title)) return;
            var cts = new CancellationTokenSource();
            netEaseCoverCts = cts;
            CancellationToken ct = cts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    int[] delays = { 0, 1800 };
                    foreach (int delay in delays)
                    {
                        if (delay > 0) await Task.Delay(delay, ct);
                        if (disposed || ct.IsCancellationRequested || !usingNetEaseFallback || netEaseTrackKey != expectedKey) return;

                        var (cover, dur) = await NetEaseFallbackMonitor.TryFetchCoverAndDurationAsync(title, artist, ct);
                        if (disposed || ct.IsCancellationRequested || !usingNetEaseFallback || netEaseTrackKey != expectedKey) return;

                        bool updated = false;
                        if (dur > TimeSpan.Zero && dur != netEaseDuration)
                        {
                            netEaseDuration = dur;
                            updated = true;
                        }
                        if (cover != null && cover.Length > 32)
                        {
                            lastCoverBytes = cover;
                            lastCoverRawSig = ComputeRawSig(cover);
                            coverVersion++;
                            updated = true;
                        }
                        if (updated)
                            PublishNetEaseState(title, artist, netEasePlaying, expectedKey);

                        if (cover != null && cover.Length > 32) return;
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    Interlocked.CompareExchange(ref netEaseCoverCts, null, cts);
                    try { cts.Dispose(); } catch { }
                }
            });
        }

        private void CancelNetEaseCover()
        {
            var cts = Interlocked.Exchange(ref netEaseCoverCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        private void DispatchNetEaseCommand(NetEaseMediaAction action)
        {
            IntPtr h = netEaseHwnd;
            string beforeKey = netEaseTrackKey;
            bool beforePlaying = netEasePlaying;

            if (action == NetEaseMediaAction.PlayPause)
                netEaseFallback.ResetAudioGrace();

            NetEaseFallbackMonitor.SendMediaCommand(h, action, sendGlobalKeyFallback: false);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(420);
                    if (disposed || !usingNetEaseFallback) return;
                    PollNetEaseFallback(ignoreSilenceGrace: action == NetEaseMediaAction.PlayPause);

                    // 若定向 WM_APPCOMMAND 未被该客户端版本响应，且无其他 SMTC 正在播放，轻发一次系统媒体键兜底
                    bool unchanged = action == NetEaseMediaAction.PlayPause
                        ? (netEasePlaying == beforePlaying)
                        : string.Equals(netEaseTrackKey, beforeKey, StringComparison.Ordinal);
                    if (unchanged && !IsSessionPlaying(session))
                    {
                        if (action == NetEaseMediaAction.PlayPause) netEaseFallback.ResetAudioGrace();
                        NetEaseFallbackMonitor.SendMediaCommand(IntPtr.Zero, action, sendGlobalKeyFallback: true);
                        await Task.Delay(420);
                        if (!disposed) PollNetEaseFallback(ignoreSilenceGrace: action == NetEaseMediaAction.PlayPause);
                    }
                }
                catch { }
            });
        }

        private void Publish(NowPlayingState st)
        {
            Latest = st;
            try { Changed?.Invoke(st); } catch { }
        }

        public async void TogglePlayPause()
        {
            try
            {
                if (usingNetEaseFallback) { DispatchNetEaseCommand(NetEaseMediaAction.PlayPause); return; }
                if (session != null) await session.TryTogglePlayPauseAsync();
            }
            catch { }
        }
        public async void Previous()
        {
            try
            {
                if (usingNetEaseFallback) { DispatchNetEaseCommand(NetEaseMediaAction.Previous); return; }
                if (session != null)
                {
                    await session.TrySkipPreviousAsync();
                    _ = Task.Delay(320).ContinueWith(_ => RequestRefresh(checkCover: true));
                }
            }
            catch { }
        }
        public async void Next()
        {
            try
            {
                if (usingNetEaseFallback) { DispatchNetEaseCommand(NetEaseMediaAction.Next); return; }
                if (session != null)
                {
                    await session.TrySkipNextAsync();
                    _ = Task.Delay(320).ContinueWith(_ => RequestRefresh(checkCover: true));
                }
            }
            catch { }
        }

        public void Dispose()
        {
            disposed = true;
            try { fallbackTimer?.Dispose(); } catch { }
            fallbackTimer = null;
            CancelCoverRetry();
            CancelNetEaseCover();
            lock (bindLock)
            {
                UnbindWatchedSessionsLocked();
                if (mgr != null)
                {
                    try
                    {
                        mgr.CurrentSessionChanged -= OnManagerSessionsChanged;
                        mgr.SessionsChanged -= OnManagerSessionsChanged;
                    }
                    catch { }
                    mgr = null;
                }
                if (session != null)
                {
                    try
                    {
                        session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                        session.PlaybackInfoChanged -= OnPlaybackOrTimelineChanged;
                        session.TimelinePropertiesChanged -= OnPlaybackOrTimelineChanged;
                    }
                    catch { }
                    session = null;
                }
            }
            try { refreshGate.Dispose(); } catch { }
        }
    }
}
