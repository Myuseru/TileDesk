using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TileDesk
{
    internal enum NetEaseMediaAction
    {
        PlayPause,
        Previous,
        Next
    }

    internal readonly struct NetEaseTrackInfo
    {
        public readonly IntPtr Hwnd;
        public readonly string Title;
        public readonly string Artist;
        public readonly bool Playing;

        public NetEaseTrackInfo(IntPtr hwnd, string title, string artist, bool playing)
        {
            Hwnd = hwnd;
            Title = title;
            Artist = artist;
            Playing = playing;
        }
    }

    /// <summary>
    /// 网易云音乐 Windows 客户端（2.x / 3.x）无 SMTC 时的原生兜底适配器：
    ///   1. 仅在无活跃播放中 SMTC 会话时按需调用，找不到 OrpheusBrowserHost 主窗直接 0 开销返回；
    ///   2. 通过 OrpheusBrowserHost 窗口标题解析「歌名 - 歌手」；
    ///   3. 通过 Windows Core Audio (IAudioSessionManager2 + IAudioMeterInformation) 精准判定 cloudmusic.exe 真实出声状态（零内存扫描、全量 COM 释放零泄漏）；
    ///   4. 切歌时异步只读 %LOCALAPPDATA%\NetEase\CloudMusic\webdata\file\history 解析高清专辑封面与歌曲时长；
    ///   5. 通过 WM_APPCOMMAND 定向控制播放/暂停与切歌，必要时轻量兜底系统媒体键。
    /// </summary>
    internal sealed class NetEaseFallbackMonitor
    {
        private const uint WM_APPCOMMAND = 0x0319;
        private const int APPCOMMAND_MEDIA_NEXTTRACK = 11;
        private const int APPCOMMAND_MEDIA_PREVIOUSTRACK = 12;
        private const int APPCOMMAND_MEDIA_PLAY_PAUSE = 14;
        private const ushort VK_MEDIA_NEXT_TRACK = 0xB0;
        private const ushort VK_MEDIA_PREV_TRACK = 0xB1;
        private const ushort VK_MEDIA_PLAY_PAUSE = 0xB3;

        private const int eRender = 0;
        private const int eMultimedia = 1;
        private const int CLSCTX_ALL = 23;
        private const int AudioSessionStateActive = 1;
        private static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, int clsCtx, IntPtr pParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            int GetAudioSessionControl(IntPtr guid, uint flags, out IntPtr ctrl);
            int GetSimpleAudioVolume(IntPtr guid, uint flags, out IntPtr vol);
            int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            int GetCount(out int count);
            int GetSession(int index, out IAudioSessionControl session);
        }

        [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            int GetState(out int state);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            int GetState(out int state);
            int GetDisplayName(out IntPtr name);
            int SetDisplayName(IntPtr name, IntPtr ctx);
            int GetIconPath(out IntPtr path);
            int SetIconPath(IntPtr path, IntPtr ctx);
            int GetGroupingParam(out Guid g);
            int SetGroupingParam(IntPtr g, IntPtr ctx);
            int RegisterAudioSessionNotification(IntPtr n);
            int UnregisterAudioSessionNotification(IntPtr n);
            int GetSessionIdentifier(out IntPtr id);
            int GetSessionInstanceIdentifier(out IntPtr id);
            int GetProcessId(out uint pid);
            int IsSystemSoundsSession();
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioMeterInformation
        {
            int GetPeakValue(out float peak);
        }

        private static readonly HttpClient CoverHttp = CreateCoverHttp();

        private static HttpClient CreateCoverHttp()
        {
            var c = new HttpClient(new HttpClientHandler
            {
                UseProxy = true,
                AutomaticDecompression = System.Net.DecompressionMethods.All
            })
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/jpeg, image/png, */*;q=0.5");
            return c;
        }

        private readonly StringBuilder titleBuf = new StringBuilder(512);
        private long lastAudioActiveMs;

        /// <summary>探测网易云音乐主窗与当前曲目/播放状态；未运行或无曲目返回 false。</summary>
        public bool TryProbe(out NetEaseTrackInfo info, bool ignoreSilenceGrace = false)
        {
            info = default;
            IntPtr hwnd = Native.FindWindow("OrpheusBrowserHost", null);
            if (hwnd == IntPtr.Zero) return false;

            titleBuf.Clear();
            if (Native.GetWindowText(hwnd, titleBuf, titleBuf.Capacity) <= 0) return false;
            string raw = titleBuf.ToString().Trim();
            if (string.IsNullOrEmpty(raw) ||
                string.Equals(raw, "网易云音乐", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "NetEase CloudMusic", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            ParseTitleAndArtist(raw, out string title, out string artist);
            if (string.IsNullOrEmpty(title)) return false;

            bool playing = ProbePlayingState(hwnd, ignoreSilenceGrace);
            info = new NetEaseTrackInfo(hwnd, title, artist, playing);
            return true;
        }

        private static void ParseTitleAndArtist(string raw, out string title, out string artist)
        {
            int sep = raw.LastIndexOf(" - ", StringComparison.Ordinal);
            if (sep <= 0) sep = raw.LastIndexOf(" – ", StringComparison.Ordinal);
            if (sep > 0 && sep + 3 < raw.Length)
            {
                title = raw.Substring(0, sep).Trim();
                artist = raw.Substring(sep + 3).Trim();
            }
            else
            {
                title = raw;
                artist = "";
            }
        }

        private bool ProbePlayingState(IntPtr ncmHwnd, bool ignoreSilenceGrace = false)
        {
            var pids = new HashSet<uint>();
            try
            {
                Native.GetWindowThreadProcessId(ncmHwnd, out uint mainPid);
                if (mainPid != 0) pids.Add(mainPid);

                Process[] procs = Process.GetProcessesByName("cloudmusic");
                try
                {
                    for (int i = 0; i < procs.Length; i++)
                    {
                        try { pids.Add((uint)procs[i].Id); } catch { }
                    }
                }
                finally
                {
                    for (int i = 0; i < procs.Length; i++)
                        try { procs[i].Dispose(); } catch { }
                }
            }
            catch { }

            if (pids.Count == 0) return false;

            bool hasActiveSession = false;
            bool hasAudiblePeak = false;
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            object mgrObj = null;
            IAudioSessionEnumerator se = null;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                if (en.GetDefaultAudioEndpoint(eRender, eMultimedia, out dev) != 0 || dev == null)
                    return false;
                Guid iid = IID_IAudioSessionManager2;
                if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out mgrObj) != 0 || mgrObj == null)
                    return false;
                var mgr = (IAudioSessionManager2)mgrObj;
                if (mgr.GetSessionEnumerator(out se) != 0 || se == null)
                    return false;
                if (se.GetCount(out int count) != 0 || count <= 0)
                    return false;

                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl ctrl = null;
                    try
                    {
                        if (se.GetSession(i, out ctrl) != 0 || ctrl == null) continue;
                        if (ctrl is not IAudioSessionControl2 ctrl2) continue;
                        if (ctrl2.GetProcessId(out uint pid) != 0 || !pids.Contains(pid)) continue;
                        if (ctrl2.GetState(out int state) != 0 || state != AudioSessionStateActive) continue;

                        hasActiveSession = true;
                        if (ctrl is IAudioMeterInformation meter && meter.GetPeakValue(out float peak) == 0 && peak > 0.0005f)
                        {
                            hasAudiblePeak = true;
                            break;
                        }
                    }
                    catch { }
                    finally
                    {
                        if (ctrl != null && Marshal.IsComObject(ctrl))
                            try { Marshal.FinalReleaseComObject(ctrl); } catch { }
                    }
                }
            }
            catch { }
            finally
            {
                if (se != null && Marshal.IsComObject(se)) try { Marshal.FinalReleaseComObject(se); } catch { }
                if (mgrObj != null && Marshal.IsComObject(mgrObj)) try { Marshal.FinalReleaseComObject(mgrObj); } catch { }
                if (dev != null && Marshal.IsComObject(dev)) try { Marshal.FinalReleaseComObject(dev); } catch { }
                if (en != null && Marshal.IsComObject(en)) try { Marshal.FinalReleaseComObject(en); } catch { }
            }

            long now = Environment.TickCount64;
            if (hasAudiblePeak)
            {
                lastAudioActiveMs = now;
                return true;
            }
            // 仅当会话仍处于 Active 且处于 2.2 秒静音容忍窗口内（歌曲前奏/句间停顿）才维持 Playing；主动暂停检测时跳过容忍窗
            return !ignoreSilenceGrace && hasActiveSession && (now - lastAudioActiveMs) < 2200;
        }

        public void ResetAudioGrace() => lastAudioActiveMs = 0;

        /// <summary>向网易云主窗定向发送 WM_APPCOMMAND；若需要可兜底系统媒体键。</summary>
        public static void SendMediaCommand(IntPtr ncmHwnd, NetEaseMediaAction action, bool sendGlobalKeyFallback)
        {
            if (ncmHwnd != IntPtr.Zero && Native.IsWindow(ncmHwnd))
            {
                int cmd = action switch
                {
                    NetEaseMediaAction.Previous => APPCOMMAND_MEDIA_PREVIOUSTRACK,
                    NetEaseMediaAction.Next => APPCOMMAND_MEDIA_NEXTTRACK,
                    _ => APPCOMMAND_MEDIA_PLAY_PAUSE
                };
                try { Native.PostMessage(ncmHwnd, WM_APPCOMMAND, ncmHwnd, (IntPtr)(cmd << 16)); } catch { }
            }

            if (sendGlobalKeyFallback)
            {
                ushort vk = action switch
                {
                    NetEaseMediaAction.Previous => VK_MEDIA_PREV_TRACK,
                    NetEaseMediaAction.Next => VK_MEDIA_NEXT_TRACK,
                    _ => VK_MEDIA_PLAY_PAUSE
                };
                Native.SendVirtualKey(vk);
            }
        }

        /// <summary>
        /// 只读解析网易云本地播放历史 JSON（%LOCALAPPDATA%\NetEase\CloudMusic\webdata\file\history），
        /// 按歌名/歌手匹配专辑封面 URL 与曲目时长，兼容 2.x 与 3.x 常见字段结构。
        /// </summary>
        public static async Task<(byte[] CoverBytes, TimeSpan Duration)> TryFetchCoverAndDurationAsync(string title, string artist, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(title)) return (null, TimeSpan.Zero);

            string picUrl = null;
            TimeSpan dur = TimeSpan.Zero;
            try
            {
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string[] candidates =
                {
                    Path.Combine(localApp, @"NetEase\CloudMusic\webdata\file\history"),
                    Path.Combine(localApp, @"NetEase\CloudMusic\webdata\file\playingList")
                };

                foreach (string path in candidates)
                {
                    if (ct.IsCancellationRequested) return (null, TimeSpan.Zero);
                    if (!File.Exists(path)) continue;
                    if (TryMatchTrackInJsonFile(path, title, artist, out picUrl, out dur))
                        break;
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(picUrl) || ct.IsCancellationRequested)
                return (null, dur);

            try
            {
                string url = picUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    ? "https://" + picUrl.Substring(7)
                    : picUrl;
                if (!url.Contains("param=", StringComparison.OrdinalIgnoreCase))
                    url += (url.Contains('?') ? "&" : "?") + "param=240y240";

                using var resp = await CoverHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) return (null, dur);
                if (resp.Content.Headers.ContentLength is long len && len > 2 * 1024 * 1024)
                    return (null, dur);

                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes != null && bytes.Length > 32 && bytes.Length <= 2 * 1024 * 1024)
                    return (bytes, dur);
            }
            catch { }

            return (null, dur);
        }

        private static bool TryMatchTrackInJsonFile(string path, string title, string artist, out string picUrl, out TimeSpan duration)
        {
            picUrl = null;
            duration = TimeSpan.Zero;
            try
            {
                // 只读共享打开，避免与网易云客户端写盘冲突；上限 512KB 保护大文件性能
                byte[] buf;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    int toRead = (int)Math.Min(fs.Length, 512 * 1024);
                    if (toRead < 8) return false;
                    buf = new byte[toRead];
                    int read = 0;
                    while (read < toRead)
                    {
                        int n = fs.Read(buf, read, toRead - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read < buf.Length) Array.Resize(ref buf, read);
                }

                // 若被 512KB 截断导致尾部 JSON 不完整，安全退避到最后一个完整对象结束处补 "]"
                ReadOnlyMemory<byte> jsonMem = buf;
                JsonDocument doc = null;
                try
                {
                    doc = JsonDocument.Parse(jsonMem);
                }
                catch
                {
                    int lastObjEnd = Array.LastIndexOf(buf, (byte)'}');
                    if (lastObjEnd > 2)
                    {
                        var patched = new byte[lastObjEnd + 2];
                        Buffer.BlockCopy(buf, 0, patched, 0, lastObjEnd + 1);
                        patched[lastObjEnd + 1] = (byte)']';
                        try { doc = JsonDocument.Parse(patched); } catch { }
                    }
                }
                if (doc == null) return false;

                using (doc)
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
                    string normTitle = title.Trim();
                    string normArtist = (artist ?? "").Trim();

                    int scanned = 0;
                    string titleOnlyPic = null;
                    TimeSpan titleOnlyDur = TimeSpan.Zero;

                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        if (++scanned > 40) break;
                        JsonElement track = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("track", out var tEl) && tEl.ValueKind == JsonValueKind.Object
                            ? tEl
                            : item;
                        if (track.ValueKind != JsonValueKind.Object) continue;

                        string name = ReadString(track, "name");
                        if (string.IsNullOrEmpty(name)) continue;
                        if (!string.Equals(name.Trim(), normTitle, StringComparison.OrdinalIgnoreCase)) continue;

                        string itemPic = ReadPicUrl(track);
                        TimeSpan itemDur = ReadDuration(track);

                        if (string.IsNullOrEmpty(normArtist) || ArtistMatches(track, normArtist))
                        {
                            picUrl = itemPic;
                            duration = itemDur;
                            return !string.IsNullOrEmpty(picUrl) || duration > TimeSpan.Zero;
                        }
                        if (titleOnlyPic == null && (!string.IsNullOrEmpty(itemPic) || itemDur > TimeSpan.Zero))
                        {
                            titleOnlyPic = itemPic;
                            titleOnlyDur = itemDur;
                        }
                    }

                    if (!string.IsNullOrEmpty(titleOnlyPic) || titleOnlyDur > TimeSpan.Zero)
                    {
                        picUrl = titleOnlyPic;
                        duration = titleOnlyDur;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static string ReadString(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

        private static string ReadPicUrl(JsonElement track)
        {
            if (track.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object)
            {
                string u = ReadString(alb, "picUrl");
                if (!string.IsNullOrEmpty(u)) return u;
            }
            if (track.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object)
            {
                string u = ReadString(al, "picUrl");
                if (!string.IsNullOrEmpty(u)) return u;
            }
            return ReadString(track, "picUrl");
        }

        private static TimeSpan ReadDuration(JsonElement track)
        {
            long ms = 0;
            if (track.TryGetProperty("duration", out var d1) && d1.ValueKind == JsonValueKind.Number && d1.TryGetInt64(out long v1)) ms = v1;
            else if (track.TryGetProperty("dt", out var d2) && d2.ValueKind == JsonValueKind.Number && d2.TryGetInt64(out long v2)) ms = v2;
            return ms > 1000 && ms < 3600_0000 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;
        }

        private static bool ArtistMatches(JsonElement track, string expectedArtist)
        {
            JsonElement arr;
            if (!track.TryGetProperty("artists", out arr) || arr.ValueKind != JsonValueKind.Array)
                if (!track.TryGetProperty("ar", out arr) || arr.ValueKind != JsonValueKind.Array)
                    return false;

            foreach (JsonElement a in arr.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                string n = ReadString(a, "name");
                if (!string.IsNullOrEmpty(n) && expectedArtist.IndexOf(n.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }
    }
}
