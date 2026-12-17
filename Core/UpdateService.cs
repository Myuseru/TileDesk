using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TileDesk
{
    internal sealed class UpdateCheckResult
    {
        public bool Success { get; init; }
        public bool HasUpdate { get; init; }
        public string CurrentVersion { get; init; } = AppVersion.Text;
        public string LatestVersion { get; init; } = "";
        public string ReleaseUrl { get; init; } = UpdateService.ReleasesPageUrl;
        public string DownloadUrl { get; init; } = "";
        public long ExpectedSize { get; init; }
        public string ReleaseNotes { get; init; } = "";
        public string ErrorMessage { get; init; } = "";
    }

    /// <summary>
    /// GitHub Releases 更新检测与纯单文件 EXE 原地自更新服务：
    ///   · 自动复用系统代理（兼容直连与本机代理），12 秒超时静默容错；
    ///   · 下载至临时文件并严格校验字节长度与 PE 头 (MZ)，绝不损坏运行中的本体；
    ///   · 退出释放单实例互斥锁后由轻量临时 cmd 完成原子替换并自动重启新版。
    /// </summary>
    internal static class UpdateService
    {
        public const string ReleasesPageUrl = "https://github.com/Myuseru/TileDesk/releases";
        private const string LatestReleaseApiUrl = "https://api.github.com/repos/Myuseru/TileDesk/releases/latest";

        private static readonly HttpClient Http = CreateClient();
        private static int updatingFlag;

        public static UpdateCheckResult LastResult { get; private set; }
        public static bool IsUpdating => Volatile.Read(ref updatingFlag) != 0;

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
                UseProxy = true,
                AllowAutoRedirect = true
            };
            var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd($"TileDesk/{AppVersion.Text}");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return c;
        }

        /// <summary>启动时清理上次自更新留下的临时脚本与未完成临时文件。</summary>
        public static void CleanupLeftoverFiles()
        {
            try
            {
                string cmd = Path.Combine(Config.DataDir, "apply_update.cmd");
                if (File.Exists(cmd)) File.Delete(cmd);
                string fallbackTmp = Path.Combine(Config.DataDir, "TileDesk.exe.update.tmp");
                if (File.Exists(fallbackTmp)) File.Delete(fallbackTmp);
                string exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    string sideTmp = exe + ".update.tmp";
                    if (File.Exists(sideTmp)) File.Delete(sideTmp);
                }
            }
            catch { }
        }

        /// <summary>比较远端版本号（可带 v 前缀）是否严格高于当前版本，支持 2~4 段数字。</summary>
        public static bool IsNewerVersion(string remoteTag, string currentVersion)
        {
            int[] r = ParseVersionParts(remoteTag);
            int[] c = ParseVersionParts(currentVersion);
            for (int i = 0; i < 4; i++)
            {
                if (r[i] != c[i]) return r[i] > c[i];
            }
            return false;
        }

        private static int[] ParseVersionParts(string text)
        {
            var parts = new int[4];
            if (string.IsNullOrWhiteSpace(text)) return parts;
            string clean = text.Trim().TrimStart('v', 'V');
            int dash = clean.IndexOfAny(new[] { '-', '+', ' ' });
            if (dash >= 0) clean = clean.Substring(0, dash);
            string[] segs = clean.Split('.');
            for (int i = 0; i < Math.Min(4, segs.Length); i++)
                if (int.TryParse(segs[i], out int val) && val >= 0) parts[i] = val;
            return parts;
        }

        public static async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
        {
            string apiError = "";
            try
            {
                using var resp = await Http.GetAsync(LatestReleaseApiUrl, ct);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    string tag = root.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? "") : "";
                    string htmlUrl = root.TryGetProperty("html_url", out var uEl) ? (uEl.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;
                    string body = root.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? "") : "";

                    string downloadUrl = "";
                    long expectedSize = 0;
                    if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in assets.EnumerateArray())
                        {
                            string name = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                            if (!string.Equals(name, "TileDesk.exe", StringComparison.OrdinalIgnoreCase)) continue;
                            downloadUrl = a.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                            expectedSize = a.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long sz) ? sz : 0;
                            break;
                        }
                    }

                    return FinalizeCheckResult(tag, htmlUrl, downloadUrl, expectedSize, body);
                }
                apiError = $"GitHub API 返回 {(int)resp.StatusCode}";
            }
            catch (Exception ex)
            {
                apiError = ex.Message;
            }

            // 免限流兜底：共享代理 IP 容易触发 GitHub API 60次/小时 403 限流，直接探测网页 /releases/latest 302 跳转获取最新 tag
            try
            {
                using var noRedirect = new HttpClient(new HttpClientHandler
                {
                    UseProxy = true,
                    AllowAutoRedirect = false
                })
                { Timeout = TimeSpan.FromSeconds(15) };
                noRedirect.DefaultRequestHeaders.UserAgent.ParseAdd($"TileDesk/{AppVersion.Text}");

                using var headResp = await noRedirect.GetAsync(ReleasesPageUrl + "/latest", HttpCompletionOption.ResponseHeadersRead, ct);
                string loc = headResp.Headers.Location?.ToString() ?? "";
                const string marker = "/releases/tag/";
                int idx = loc.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string tag = Uri.UnescapeDataString(loc.Substring(idx + marker.Length).Trim('/'));
                    string releaseUrl = loc.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? loc : ("https://github.com" + loc);
                    string downloadUrl = $"https://github.com/Myuseru/TileDesk/releases/download/{Uri.EscapeDataString(tag)}/TileDesk.exe";
                    return FinalizeCheckResult(tag, releaseUrl, downloadUrl, 0, "");
                }
            }
            catch (Exception ex)
            {
                apiError = string.IsNullOrEmpty(apiError) ? ex.Message : $"{apiError}；兜底检测失败：{ex.Message}";
            }

            Config.LogEvent("更新检测失败: " + apiError);
            return new UpdateCheckResult
            {
                Success = false,
                ErrorMessage = string.IsNullOrEmpty(apiError) ? "无法获取最新版本信息" : apiError
            };
        }

        private static UpdateCheckResult FinalizeCheckResult(string tag, string htmlUrl, string downloadUrl, long expectedSize, string body)
        {
            string latestVer = (tag ?? "").Trim().TrimStart('v', 'V');
            bool newer = !string.IsNullOrEmpty(latestVer) && IsNewerVersion(latestVer, AppVersion.Text);
            var result = new UpdateCheckResult
            {
                Success = true,
                HasUpdate = newer,
                CurrentVersion = AppVersion.Text,
                LatestVersion = string.IsNullOrEmpty(latestVer) ? AppVersion.Text : latestVer,
                ReleaseUrl = string.IsNullOrEmpty(htmlUrl) ? ReleasesPageUrl : htmlUrl,
                DownloadUrl = downloadUrl ?? "",
                ExpectedSize = expectedSize,
                ReleaseNotes = body ?? ""
            };
            LastResult = result;
            Config.LogEvent(newer
                ? $"更新检测: 发现新版本 v{result.LatestVersion}（当前 v{AppVersion.Text}）"
                : $"更新检测: 当前 v{AppVersion.Text} 已是最新（远端 v{result.LatestVersion}）");
            return result;
        }

        /// <summary>下载新版单文件 EXE，校验完整后启动替换脚本并请求当前实例退出重启。</summary>
        public static async Task<(bool Ok, string Error)> DownloadAndApplyUpdateAsync(
            UpdateCheckResult info,
            Action<double, string> onProgress,
            Action requestAppExit,
            CancellationToken ct = default)
        {
            if (info == null || string.IsNullOrWhiteSpace(info.DownloadUrl))
                return (false, "该 Release 未提供单文件 TileDesk.exe 下载链接");

            string currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe) || !currentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return (false, "无法定位当前可执行文件路径");

            if (Interlocked.CompareExchange(ref updatingFlag, 1, 0) != 0)
                return (false, "已有更新任务正在进行中");

            string tmpExe = null;
            try
            {
                // 优先写入当前 EXE 同目录（支持同卷原子替换），无写权限时退回数据目录
                tmpExe = currentExe + ".update.tmp";
                try
                {
                    using (File.Create(tmpExe)) { }
                    File.Delete(tmpExe);
                }
                catch
                {
                    tmpExe = Path.Combine(Config.DataDir, "TileDesk.exe.update.tmp");
                }

                onProgress?.Invoke(0.0, $"正在连接 GitHub 下载 v{info.LatestVersion}…");
                using var dlClient = new HttpClient(new HttpClientHandler
                {
                    UseProxy = true,
                    AllowAutoRedirect = true
                })
                { Timeout = TimeSpan.FromMinutes(5) };
                dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"TileDesk/{AppVersion.Text}");

                using var resp = await dlClient.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                long totalBytes = resp.Content.Headers.ContentLength ?? info.ExpectedSize;
                long received = 0;
                long lastReportMs = 0;

                using (var netStream = await resp.Content.ReadAsStreamAsync(ct))
                using (var fs = new FileStream(tmpExe, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    byte[] buf = new byte[81920];
                    int read;
                    while ((read = await netStream.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                    {
                        await fs.WriteAsync(buf, 0, read, ct);
                        received += read;
                        long now = Environment.TickCount64;
                        if (now - lastReportMs >= 80 || (totalBytes > 0 && received >= totalBytes))
                        {
                            lastReportMs = now;
                            double ratio = totalBytes > 0 ? Math.Clamp((double)received / totalBytes, 0.0, 1.0) : 0.0;
                            string label = totalBytes > 0
                                ? $"正在下载 v{info.LatestVersion}：{received / 1048576.0:F1} / {totalBytes / 1048576.0:F1} MB ({ratio * 100:F0}%)"
                                : $"正在下载 v{info.LatestVersion}：{received / 1048576.0:F1} MB";
                            onProgress?.Invoke(ratio, label);
                        }
                    }
                }

                // 完整性与 PE 头校验：文件必须 > 1MB、匹配预期大小、以 MZ 开头
                var fi = new FileInfo(tmpExe);
                if (!fi.Exists || fi.Length < 1024 * 1024)
                    throw new InvalidDataException("下载文件过小，可能被中断");
                if (info.ExpectedSize > 0 && fi.Length != info.ExpectedSize)
                    throw new InvalidDataException($"文件大小不匹配（实收 {fi.Length} / 预期 {info.ExpectedSize}）");

                byte[] header = new byte[2];
                using (var checkFs = File.OpenRead(tmpExe))
                {
                    if (checkFs.Read(header, 0, 2) != 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                        throw new InvalidDataException("下载文件不是有效的 Windows 可执行程序");
                }

                onProgress?.Invoke(1.0, "校验通过，正在应用更新并重启…");
                Config.LogEvent($"更新下载校验完成 ({fi.Length} bytes)，准备替换 {currentExe} 并重启");

                LaunchReplaceAndRestartScript(Environment.ProcessId, tmpExe, currentExe);
                requestAppExit?.Invoke();
                return (true, "");
            }
            catch (Exception ex)
            {
                Config.LogEvent("自动更新失败: " + ex.Message);
                try { if (!string.IsNullOrEmpty(tmpExe) && File.Exists(tmpExe)) File.Delete(tmpExe); } catch { }
                Interlocked.Exchange(ref updatingFlag, 0);
                return (false, ex.Message);
            }
        }

        private static void LaunchReplaceAndRestartScript(int pid, string tmpExe, string targetExe)
        {
            string scriptPath = Path.Combine(Config.DataDir, "apply_update.cmd");
            // 使用 chcp 65001 兼容含中文的目录路径；等待原进程退出并释放文件锁后覆盖重启
            string script =
                "@echo off\r\n" +
                "chcp 65001 >nul\r\n" +
                $"set \"PID={pid}\"\r\n" +
                $"set \"SRC={tmpExe}\"\r\n" +
                $"set \"DST={targetExe}\"\r\n" +
                "for /L %%i in (1,1,25) do (\r\n" +
                "  tasklist /FI \"PID eq %PID%\" /FO CSV /NH 2>nul | find \"\\\"%PID%\\\"\" >nul\r\n" +
                "  if errorlevel 1 goto replace\r\n" +
                "  ping -n 2 127.0.0.1 >nul\r\n" +
                ")\r\n" +
                ":replace\r\n" +
                "for /L %%i in (1,1,15) do (\r\n" +
                "  move /y \"%SRC%\" \"%DST%\" >nul 2>nul && goto launch\r\n" +
                "  copy /y \"%SRC%\" \"%DST%\" >nul 2>nul && (del /f /q \"%SRC%\" >nul 2>nul & goto launch)\r\n" +
                "  ping -n 2 127.0.0.1 >nul\r\n" +
                ")\r\n" +
                ":launch\r\n" +
                "start \"\" \"%DST%\"\r\n" +
                "del /f /q \"%~f0\" >nul 2>nul\r\n";

            File.WriteAllText(scriptPath, script, new UTF8Encoding(false));

            var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{scriptPath}\"\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var _ = Process.Start(psi);
        }
    }
}
