using System;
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

    /// <summary>原生 WinRT SMTC 事件驱动媒体监控（.NET 8 原生 async/await，零轮询）。</summary>
    internal sealed class NowPlayingMonitor : IDisposable
    {
        private GlobalSystemMediaTransportControlsSessionManager mgr;
        private GlobalSystemMediaTransportControlsSession session;
        private int version;
        private int coverVersion;
        private bool disposed;
        private string lastCoverKey = "";
        private string lastCoverRawSig = "";
        private string prevTrackCoverRawSig = "";
        private byte[] lastCoverBytes;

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
                if (disposed || mgr == null) return;
                mgr.CurrentSessionChanged += OnManagerSessionsChanged;
                mgr.SessionsChanged += OnManagerSessionsChanged;
                BindSession();
            }
            catch (Exception ex) { Config.LogEvent("SMTC 启动失败: " + ex.Message); }
        }

        private void OnManagerSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, object args) => BindSession();

        private void BindSession()
        {
            if (disposed || mgr == null) return;
            try
            {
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

                session = mgr.GetCurrentSession();
                if (session == null)
                {
                    var all = mgr.GetSessions();
                    if (all != null && all.Count > 0) session = all[0];
                }

                if (session != null)
                {
                    session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                    session.PlaybackInfoChanged += OnPlaybackOrTimelineChanged;
                    session.TimelinePropertiesChanged += OnPlaybackOrTimelineChanged;
                    RequestRefresh(checkCover: true);
                }
                else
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

        private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession s, object args) => RequestRefresh(checkCover: true);
        private void OnPlaybackOrTimelineChanged(GlobalSystemMediaTransportControlsSession s, object args) => RequestRefresh(checkCover: false);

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
            if (disposed || cur == null) return;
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

        private void Publish(NowPlayingState st)
        {
            Latest = st;
            try { Changed?.Invoke(st); } catch { }
        }

        public async void TogglePlayPause() { try { if (session != null) await session.TryTogglePlayPauseAsync(); } catch { } }
        public async void Previous()
        {
            try
            {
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
            CancelCoverRetry();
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
            try { refreshGate.Dispose(); } catch { }
        }
    }
}
