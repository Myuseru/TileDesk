using System;
using System.IO;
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
        private byte[] lastCoverBytes;
        private bool coverRetryScheduled;

        public volatile NowPlayingState Latest = new NowPlayingState();
        public event Action<NowPlayingState> Changed;

        public async void Start()
        {
            try
            {
                mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (disposed || mgr == null) return;
                mgr.CurrentSessionChanged += (s, e) => BindSession();
                mgr.SessionsChanged += (s, e) => BindSession();
                BindSession();
            }
            catch (Exception ex) { Config.LogEvent("SMTC 启动失败: " + ex.Message); }
        }

        private void BindSession()
        {
            if (disposed || mgr == null) return;
            try
            {
                if (session != null)
                {
                    try
                    {
                        session.MediaPropertiesChanged -= OnSessionChanged;
                        session.PlaybackInfoChanged -= OnSessionChanged;
                        session.TimelinePropertiesChanged -= OnSessionChanged;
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
                    session.MediaPropertiesChanged += OnSessionChanged;
                    session.PlaybackInfoChanged += OnSessionChanged;
                    session.TimelinePropertiesChanged += OnSessionChanged;
                    _ = RefreshStateAsync();
                }
                else
                {
                    Publish(new NowPlayingState { Version = ++version });
                }
            }
            catch { }
        }

        private void OnSessionChanged(GlobalSystemMediaTransportControlsSession s, object args) => _ = RefreshStateAsync();

        private async Task RefreshStateAsync()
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
                byte[] cover = keyChanged ? null : lastCoverBytes;

                // 关键修复 1：切歌时许多播放器先发标题再异步补发 Thumbnail，不能因为首次 Thumbnail 为空就锁死 cKey！
                if (keyChanged || lastCoverBytes == null)
                {
                    if (media?.Thumbnail != null)
                    {
                        byte[] decoded = await ReadThumbnailAsPngAsync(media.Thumbnail);
                        if (decoded != null && decoded.Length > 32)
                        {
                            cover = decoded;
                            coverVersion++;
                        }
                    }
                    lastCoverKey = cKey;
                    lastCoverBytes = cover;

                    // 若当前有歌但封面尚未就绪，延迟 750ms 主动再补查一次（应对网易云/QQ音乐/浏览器异步加载封面）
                    if (cover == null && !string.IsNullOrEmpty(title) && !coverRetryScheduled)
                    {
                        coverRetryScheduled = true;
                        _ = Task.Delay(750).ContinueWith(_ =>
                        {
                            coverRetryScheduled = false;
                            if (!disposed) _ = RefreshStateAsync();
                        });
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
                    CoverBytes = cover,
                    CoverKey = cKey,
                    CoverVersion = coverVersion,
                    Version = ++version
                });
            }
            catch { }
        }

        /// <summary>
        /// 关键修复 2：用 WinRT WIC BitmapDecoder 硬件解码 SMTC 缩略图（原生支持 WebP/AVIF/JPG/PNG/BMP）
        /// 并重编码为标准 PNG，彻底解决浏览器/网易云/Spotify 返回 WebP 导致 GDI+ 无法显示封面的问题！
        /// </summary>
        private static async Task<byte[]> ReadThumbnailAsPngAsync(IRandomAccessStreamReference thumbRef)
        {
            try
            {
                using IRandomAccessStreamWithContentType s = await thumbRef.OpenReadAsync();
                if (s == null || s.Size == 0 || s.Size > 8 * 1024 * 1024) return null;

                try
                {
                    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(s);
                    using SoftwareBitmap sb = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    using var outStream = new InMemoryRandomAccessStream();
                    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
                    encoder.SetSoftwareBitmap(sb);
                    await encoder.FlushAsync();
                    outStream.Seek(0);
                    using var ms = new MemoryStream();
                    await outStream.AsStreamForRead().CopyToAsync(ms);
                    return ms.ToArray();
                }
                catch
                {
                    s.Seek(0);
                    using var ms = new MemoryStream();
                    await s.AsStreamForRead().CopyToAsync(ms);
                    return ms.ToArray();
                }
            }
            catch { return null; }
        }

        private void Publish(NowPlayingState st)
        {
            Latest = st;
            try { Changed?.Invoke(st); } catch { }
        }

        public async void TogglePlayPause() { try { if (session != null) await session.TryTogglePlayPauseAsync(); } catch { } }
        public async void Previous() { try { if (session != null) await session.TrySkipPreviousAsync(); } catch { } }
        public async void Next() { try { if (session != null) await session.TrySkipNextAsync(); } catch { } }

        public void Dispose()
        {
            disposed = true;
            if (session != null)
            {
                try
                {
                    session.MediaPropertiesChanged -= OnSessionChanged;
                    session.PlaybackInfoChanged -= OnSessionChanged;
                    session.TimelinePropertiesChanged -= OnSessionChanged;
                }
                catch { }
                session = null;
            }
        }
    }
}
