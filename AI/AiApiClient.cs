using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TileDesk
{
    /// <summary>
    /// 统一本地直连三协议 AI 客户端（OpenAI 兼容 / Claude / Gemini）：
    ///   · 自动复用系统代理、零第三方依赖；
    ///   · 支持自动拉取模型列表、SSE 流式正文 + 思考过程 (Reasoning/Thinking) 实时分离、多模态图片与推理强度控制。
    /// </summary>
    internal static class AiApiClient
    {
        private static readonly AsyncLocal<string> OcSession = new AsyncLocal<string>(); // 非 null 即 OpenCode Go 模式（稳定会话 ID）

        private static readonly object HttpLock = new object();
        private static HttpClient cachedHttp;
        private static string cachedProxySig;

        /// <summary>
        /// 实时读取 Windows 系统代理（含注册表开关/端口/按协议拆分/socks5/绕过列表及环境变量），
        /// 代理状态变化时自动重建 SocketsHttpHandler，解决开机先启或中途开关代理不生效的问题。
        /// </summary>
        private static HttpClient GetHttpClient()
        {
            var raw = ReadRawProxyConfig();
            lock (HttpLock)
            {
                if (cachedHttp != null && raw.Signature == cachedProxySig)
                    return cachedHttp;

                var handler = new SocketsHttpHandler
                {
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    AllowAutoRedirect = true,
                    ConnectTimeout = TimeSpan.FromSeconds(20),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(3),
                    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45)
                };

                IWebProxy customProxy = null;
                if (raw.ProxyEnable != 0 && !string.IsNullOrEmpty(raw.ProxyServer))
                    customProxy = SystemRegistryProxy.FromWindowsSetting(raw.ProxyServer, raw.ProxyOverride);
                else if (!string.IsNullOrEmpty(raw.EnvHttps) || !string.IsNullOrEmpty(raw.EnvHttp) || !string.IsNullOrEmpty(raw.EnvAll))
                    customProxy = SystemRegistryProxy.FromEnvironment(raw.EnvHttp, raw.EnvHttps, raw.EnvAll, raw.EnvNoProxy);

                if (customProxy != null)
                {
                    handler.UseProxy = true;
                    handler.Proxy = customProxy;
                }
                else if (!string.IsNullOrEmpty(raw.AutoConfigUrl))
                {
                    handler.UseProxy = true;
                }
                else
                {
                    handler.UseProxy = false;
                }

                // 不强行 Dispose 旧实例，避免后台正在流式输出的其它会话被中途掐断
                cachedHttp = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(6) };
                cachedProxySig = raw.Signature;
                return cachedHttp;
            }
        }

        private readonly struct RawProxyConfig
        {
            public readonly int ProxyEnable;
            public readonly string ProxyServer;
            public readonly string ProxyOverride;
            public readonly string AutoConfigUrl;
            public readonly string EnvHttps;
            public readonly string EnvHttp;
            public readonly string EnvAll;
            public readonly string EnvNoProxy;
            public readonly string Signature;

            public RawProxyConfig(int en, string srv, string ov, string pac, string eHttps, string eHttp, string eAll, string eNo)
            {
                ProxyEnable = en;
                ProxyServer = srv;
                ProxyOverride = ov;
                AutoConfigUrl = pac;
                EnvHttps = eHttps;
                EnvHttp = eHttp;
                EnvAll = eAll;
                EnvNoProxy = eNo;
                Signature = $"{en}|{srv}|{ov}|{pac}|{eHttps}|{eHttp}|{eAll}|{eNo}";
            }
        }

        private static RawProxyConfig ReadRawProxyConfig()
        {
            int proxyEnable = 0;
            string proxyServer = "";
            string proxyOverride = "";
            string autoConfigUrl = "";
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                if (key != null)
                {
                    object en = key.GetValue("ProxyEnable");
                    if (en is int iv) proxyEnable = iv;
                    else if (en != null) int.TryParse(en.ToString(), out proxyEnable);
                    proxyServer = (key.GetValue("ProxyServer") as string ?? "").Trim();
                    proxyOverride = (key.GetValue("ProxyOverride") as string ?? "").Trim();
                    autoConfigUrl = (key.GetValue("AutoConfigURL") as string ?? "").Trim();
                }
            }
            catch { }

            return new RawProxyConfig(
                proxyEnable,
                proxyServer,
                proxyOverride,
                autoConfigUrl,
                FirstEnv("HTTPS_PROXY", "https_proxy"),
                FirstEnv("HTTP_PROXY", "http_proxy"),
                FirstEnv("ALL_PROXY", "all_proxy"),
                FirstEnv("NO_PROXY", "no_proxy"));
        }

        private static string FirstEnv(string a, string b)
        {
            string v = Environment.GetEnvironmentVariable(a);
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            v = Environment.GetEnvironmentVariable(b);
            return string.IsNullOrWhiteSpace(v) ? "" : v.Trim();
        }

        private sealed class SystemRegistryProxy : IWebProxy
        {
            private readonly Uri httpUri;
            private readonly Uri httpsUri;
            private readonly Uri fallbackUri;
            private readonly bool bypassLocal;
            private readonly List<Regex> bypassPatterns;

            public ICredentials Credentials { get; set; }

            private SystemRegistryProxy(Uri http, Uri https, Uri fallback, bool bypassOnLocal, List<Regex> patterns)
            {
                httpUri = http;
                httpsUri = https;
                fallbackUri = fallback;
                bypassLocal = bypassOnLocal;
                bypassPatterns = patterns;
            }

            public static SystemRegistryProxy FromWindowsSetting(string proxyServer, string proxyOverride)
            {
                Uri http = null, https = null, socks = null, common = null;
                if (proxyServer.Contains('='))
                {
                    foreach (string part in proxyServer.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        int eq = part.IndexOf('=');
                        if (eq <= 0 || eq >= part.Length - 1) continue;
                        string scheme = part.Substring(0, eq).Trim().ToLowerInvariant();
                        string addr = part.Substring(eq + 1).Trim();
                        if (scheme == "http") http = ParseProxyUri(addr, "http");
                        else if (scheme == "https") https = ParseProxyUri(addr, "http");
                        else if (scheme == "socks" || scheme == "socks5") socks = ParseProxyUri(addr, "socks5");
                    }
                }
                else
                {
                    common = ParseProxyUri(proxyServer, "http");
                }

                Uri fallback = common ?? https ?? http ?? socks;
                if (fallback == null) return null;

                bool bypassOnLocal = true;
                var patterns = BuildBypassPatterns(proxyOverride, ref bypassOnLocal);
                return new SystemRegistryProxy(http ?? common ?? socks, https ?? common ?? http ?? socks, fallback, bypassOnLocal, patterns);
            }

            public static SystemRegistryProxy FromEnvironment(string envHttp, string envHttps, string envAll, string envNoProxy)
            {
                Uri http = ParseProxyUri(envHttp, "http");
                Uri https = ParseProxyUri(envHttps, "http");
                Uri all = ParseProxyUri(envAll, "http");
                Uri fallback = https ?? http ?? all;
                if (fallback == null) return null;

                bool bypassOnLocal = true;
                var patterns = BuildBypassPatterns((envNoProxy ?? "").Replace(',', ';'), ref bypassOnLocal);
                return new SystemRegistryProxy(http ?? all, https ?? all ?? http, fallback, bypassOnLocal, patterns);
            }

            public Uri GetProxy(Uri destination)
            {
                if (destination == null) return fallbackUri;
                if (string.Equals(destination.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                    return httpsUri ?? fallbackUri;
                return httpUri ?? fallbackUri;
            }

            public bool IsBypassed(Uri host)
            {
                if (host == null) return true;
                if (host.IsLoopback) return true;
                if (bypassLocal && !host.Host.Contains('.')) return true;

                string h = host.Host;
                string hp = $"{host.Host}:{host.Port}";
                for (int i = 0; i < bypassPatterns.Count; i++)
                {
                    if (bypassPatterns[i].IsMatch(h) || bypassPatterns[i].IsMatch(hp))
                        return true;
                }
                return false;
            }

            private static Uri ParseProxyUri(string raw, string defaultScheme)
            {
                if (string.IsNullOrWhiteSpace(raw)) return null;
                string s = raw.Trim();
                if (!s.Contains("://")) s = $"{defaultScheme}://{s}";
                return Uri.TryCreate(s, UriKind.Absolute, out Uri uri) ? uri : null;
            }

            private static List<Regex> BuildBypassPatterns(string rawList, ref bool bypassOnLocal)
            {
                var list = new List<Regex>();
                if (string.IsNullOrWhiteSpace(rawList)) return list;
                foreach (string item in rawList.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (string.Equals(item, "<local>", StringComparison.OrdinalIgnoreCase))
                    {
                        bypassOnLocal = true;
                        continue;
                    }
                    try
                    {
                        string pat = "^" + Regex.Escape(item).Replace("\\*", ".*") + "$";
                        list.Add(new Regex(pat, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                    }
                    catch { }
                }
                return list;
            }
        }

        private static string CleanBaseUrl(AiProfile profile)
        {
            string url = (profile?.BaseUrl ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(url)) url = AiProfile.DefaultBaseUrlFor(profile?.Protocol);
            return url;
        }

        /// <summary>自动从当前接口方案拉取可用模型列表。</summary>
        public static async Task<(bool Ok, List<string> Models, string Error)> FetchModelsAsync(AiProfile profile, CancellationToken ct = default)
        {
            if (profile == null) return (false, new List<string>(), "未选择接口方案");
            string apiKey = AiDataStore.UnprotectSecret(profile.EncryptedApiKey).Trim();
            if (string.IsNullOrEmpty(apiKey)) return (false, new List<string>(), "请先填写 API 密钥");

            string baseUrl = CleanBaseUrl(profile);
            if (profile.ProtocolKind == AiProtocol.OpenCodeGo)
            {
                baseUrl = NormalizeOpenCodeGoUrl(baseUrl, forModels: true);
                profile.BaseUrl = baseUrl;
            }
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, BuildModelsUrl(profile.ProtocolKind, baseUrl, apiKey));
                ApplyAuthHeaders(req, profile.ProtocolKind == AiProtocol.OpenCodeGo ? AiProtocol.OpenAI : profile.ProtocolKind, apiKey);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                using var resp = await GetHttpClient().SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                if (!resp.IsSuccessStatusCode)
                    return (false, new List<string>(), FormatHttpError((int)resp.StatusCode, body));

                var models = profile.ProtocolKind == AiProtocol.OpenCodeGo
                    ? ParseOpenCodeGoModels(profile, body)
                    : ParseModelList(profile.ProtocolKind, body);
                if (models.Count == 0)
                    return (false, models, "接口返回成功，但未解析到可用模型");

                return (true, models, "");
            }
            catch (Exception ex)
            {
                return (false, new List<string>(), ex.Message);
            }
        }

        private static string BuildModelsUrl(AiProtocol protocol, string baseUrl, string apiKey)
        {
            if (protocol == AiProtocol.Gemini)
                return $"{baseUrl}/models?pageSize=200&key={Uri.EscapeDataString(apiKey)}";
            return $"{baseUrl}/models";
        }

        private static void ApplyAuthHeaders(HttpRequestMessage req, AiProtocol protocol, string apiKey)
        {
            req.Headers.UserAgent.ParseAdd($"TileDesk/{AppVersion.Text}");
            string ocSession = OcSession.Value;
            if (ocSession != null)
            {
                // OpenCode Go 网关要求为每个对话携带稳定的 x-opencode-session，否则返回 MissingSessionID；Bearer 与各原生头同时发送以兼容各路由
                req.Headers.TryAddWithoutValidation("x-opencode-session", ocSession);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
            if (protocol == AiProtocol.OpenAI)
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
            else if (protocol == AiProtocol.Claude)
            {
                req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            }
            else if (protocol == AiProtocol.Gemini)
            {
                req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            }
        }

        /// <summary>
        /// 解析 OpenCode Go /models：仅保留 chat 类型模型，并为每个模型记录首选可用协议（chat-completions / messages / responses / generate-content）
        /// 及其专属 base_url、支持的推理强度档位，调用时按模型自动路由。
        /// </summary>
        private static List<string> ParseOpenCodeGoModels(AiProfile profile, string json)
        {
            var infos = new Dictionary<string, OcModelInfo>(StringComparer.OrdinalIgnoreCase);
            var ids = new List<string>();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return ids;

            string[] supported = { "chat-completions", "messages", "responses", "generate-content" };
            foreach (var m in data.EnumerateArray())
            {
                string id = m.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(id)) continue;
                string type = m.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "chat") : "chat";
                if (!string.Equals(type, "chat", StringComparison.OrdinalIgnoreCase)) continue;
                if (!m.TryGetProperty("api", out var api) || api.ValueKind != JsonValueKind.Object) continue;

                string rec = m.TryGetProperty("recommended_api", out var rEl) ? (rEl.GetString() ?? "") : "";
                var order = new List<string>();
                if (Array.IndexOf(supported, rec) >= 0) order.Add(rec);
                foreach (var k in supported) if (!order.Contains(k)) order.Add(k);

                string chosen = null, baseUrl = null;
                foreach (var k in order)
                {
                    if (api.TryGetProperty(k, out var node) && node.ValueKind == JsonValueKind.Object &&
                        node.TryGetProperty("base_url", out var buEl) && !string.IsNullOrWhiteSpace(buEl.GetString()))
                    {
                        chosen = k;
                        baseUrl = buEl.GetString().Trim().TrimEnd('/');
                        break;
                    }
                }
                if (chosen == null) continue;

                var info = new OcModelInfo { Api = chosen, BaseUrl = baseUrl };
                if (m.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Object &&
                    caps.TryGetProperty("reasoning", out var rs) && rs.ValueKind == JsonValueKind.Object &&
                    rs.TryGetProperty("effort", out var ef) && ef.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in ef.EnumerateArray())
                    {
                        string s = e.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) info.Efforts.Add(s.Trim().ToLowerInvariant());
                    }
                }
                if (m.TryGetProperty("modalities", out var mod) && mod.ValueKind == JsonValueKind.Object &&
                    mod.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var x in inp.EnumerateArray())
                        if ((x.GetString() ?? "").StartsWith("image/", StringComparison.OrdinalIgnoreCase)) { info.Vision = true; break; }
                }

                infos[id] = info;
                ids.Add(id);
            }

            profile.OcModels = infos;
            ids.Sort(StringComparer.OrdinalIgnoreCase);
            return ids;
        }

        private static string MapOpenCodeGoEffort(string effort, OcModelInfo info)
        {
            string e = (effort ?? "Off").Trim().ToLowerInvariant();
            if (e != "low" && e != "medium" && e != "high") return "Off";
            if (info == null || info.Efforts.Count == 0) return "Off";

            string[] want = e == "low" ? new[] { "low", "minimal" }
                          : e == "medium" ? new[] { "medium", "high" }
                          : new[] { "high", "xhigh", "max" };
            foreach (var w in want) if (info.Efforts.Contains(w)) return w;
            return e == "low" ? info.Efforts[0] : (e == "high" ? info.Efforts[info.Efforts.Count - 1] : info.Efforts[info.Efforts.Count / 2]);
        }

        /// <summary>
        /// OpenCode 官方按量计费端点（/zen/v1、/inference/openai/v1 等）与 Go 订阅端点（/zen/go/v1、/inference/go/...）
        /// 仅差一个 /go/ 路径段；只要选了 OpenCode Go 订阅协议且域名是 opencode.ai，自动归正到 Go 订阅路由，避免误扣余额报 HTTP 402。
        /// </summary>
        private static string NormalizeOpenCodeGoUrl(string url, bool forModels)
        {
            string s = (url ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(s)) return "https://opencode.ai/zen/go/v1";
            if (!Uri.TryCreate(s, UriKind.Absolute, out Uri uri)) return s;
            if (!uri.Host.Equals("opencode.ai", StringComparison.OrdinalIgnoreCase) &&
                !uri.Host.EndsWith(".opencode.ai", StringComparison.OrdinalIgnoreCase))
                return s;

            string path = uri.AbsolutePath.TrimEnd('/');
            if (forModels)
            {
                if (path.IndexOf("/go/", StringComparison.OrdinalIgnoreCase) < 0 &&
                    !path.EndsWith("/go", StringComparison.OrdinalIgnoreCase))
                    return $"{uri.Scheme}://{uri.Authority}/zen/go/v1";
                return s;
            }

            if (path.StartsWith("/inference/openai", StringComparison.OrdinalIgnoreCase))
                return $"{uri.Scheme}://{uri.Authority}/inference/go/openai{path.Substring("/inference/openai".Length)}";
            if (path.StartsWith("/inference/anthropic", StringComparison.OrdinalIgnoreCase))
                return $"{uri.Scheme}://{uri.Authority}/inference/go/anthropic{path.Substring("/inference/anthropic".Length)}";
            if (path.StartsWith("/inference/google", StringComparison.OrdinalIgnoreCase))
                return $"{uri.Scheme}://{uri.Authority}/inference/go/google{path.Substring("/inference/google".Length)}";
            if (path.Equals("/zen/v1", StringComparison.OrdinalIgnoreCase))
                return $"{uri.Scheme}://{uri.Authority}/zen/go/v1";
            return s;
        }

        private static async Task StreamOpenCodeGoAsync(
            AiProfile profile, string apiKey, string model, string effort, string systemPrompt,
            IReadOnlyList<AiMessage> history, Action<string> onThinking, Action<string> onText,
            string sessionId, CancellationToken ct)
        {
            profile.OcModels.TryGetValue(model, out OcModelInfo info);
            string api = info?.Api ?? "chat-completions";
            string rawBu = !string.IsNullOrWhiteSpace(info?.BaseUrl)
                ? info.BaseUrl
                : "https://opencode.ai/inference/go/openai/v1";
            string bu = NormalizeOpenCodeGoUrl(rawBu, forModels: false);
            string eff = MapOpenCodeGoEffort(effort, info);

            OcSession.Value = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId;
            try
            {
                switch (api)
                {
                    case "messages":
                        await StreamClaudeAsync(bu, apiKey, model, eff == "Off" ? "Off" : effort, systemPrompt, history, false, onThinking, onText, ct);
                        break;
                    case "generate-content":
                        await StreamGeminiAsync(bu, apiKey, model, eff == "Off" ? "Off" : effort, systemPrompt, history, false, onThinking, onText, ct);
                        break;
                    case "responses":
                        bool ok = await TryStreamOpenAiResponsesAsync(bu, apiKey, model, eff, systemPrompt, history, OpenAiVendor.Generic, onThinking, onText, ct, withSearchTools: false);
                        if (!ok) throw new InvalidOperationException("OpenCode Go 网关未找到该模型的 /responses 端点，请重新拉取模型列表后再试");
                        break;
                    default:
                        await StreamOpenAiChatCompletionsAsync(bu, apiKey, model, eff, systemPrompt, history, false, OpenAiVendor.Generic, onThinking, onText, ct);
                        break;
                }
            }
            finally { OcSession.Value = null; }
        }

        private static bool IsEffortToken(string eff) =>
            eff == "minimal" || eff == "low" || eff == "medium" || eff == "high" || eff == "xhigh" || eff == "max";

        private static List<string> ParseModelList(AiProtocol protocol, string json)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (protocol == AiProtocol.Gemini && root.TryGetProperty("models", out var gModels) && gModels.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in gModels.EnumerateArray())
                {
                    if (m.TryGetProperty("supportedGenerationMethods", out var methods) && methods.ValueKind == JsonValueKind.Array)
                    {
                        bool canGen = false;
                        foreach (var mt in methods.EnumerateArray())
                        {
                            if (string.Equals(mt.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase)) { canGen = true; break; }
                        }
                        if (!canGen) continue;
                    }
                    string id = m.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    if (id.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) id = id.Substring(7);
                    if (!string.IsNullOrWhiteSpace(id)) set.Add(id);
                }
            }
            else if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in data.EnumerateArray())
                {
                    string id = m.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
                    if (!string.IsNullOrWhiteSpace(id)) set.Add(id);
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in root.EnumerateArray())
                {
                    string id = m.ValueKind == JsonValueKind.String ? m.GetString() :
                        (m.TryGetProperty("id", out var idEl) ? idEl.GetString() : "");
                    if (!string.IsNullOrWhiteSpace(id)) set.Add(id);
                }
            }

            var list = new List<string>(set);
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        /// <summary>向选定方案发起流式对话，实时回调思考增量与正文增量（支持各厂商官方原生服务端联网搜索与读网页）。</summary>
        public static async Task StreamChatAsync(
            AiProfile profile,
            string model,
            string reasoningEffort,
            string systemPrompt,
            IReadOnlyList<AiMessage> history,
            Action<string> onThinkingDelta,
            Action<string> onTextDelta,
            CancellationToken ct,
            bool enableWebSearch = false,
            string sessionId = null)
        {
            if (profile == null) throw new InvalidOperationException("请先选择一个 API 接口方案");
            string apiKey = AiDataStore.UnprotectSecret(profile.EncryptedApiKey).Trim();
            if (string.IsNullOrEmpty(apiKey)) throw new InvalidOperationException("当前方案尚未配置 API 密钥，请先在接口配置中填写");
            if (string.IsNullOrWhiteSpace(model)) throw new InvalidOperationException("请先选择或填写模型名称");

            string baseUrl = CleanBaseUrl(profile);
            string effort = (reasoningEffort ?? "Off").Trim();

            if (profile.ProtocolKind == AiProtocol.OpenCodeGo)
            {
                await StreamOpenCodeGoAsync(profile, apiKey, model.Trim(), effort, systemPrompt, history, onThinkingDelta, onTextDelta, sessionId, ct);
                return;
            }

            switch (profile.ProtocolKind)
            {
                case AiProtocol.Claude:
                    await StreamClaudeAsync(baseUrl, apiKey, model.Trim(), effort, systemPrompt, history, enableWebSearch, onThinkingDelta, onTextDelta, ct);
                    break;
                case AiProtocol.Gemini:
                    await StreamGeminiAsync(baseUrl, apiKey, model.Trim(), effort, systemPrompt, history, enableWebSearch, onThinkingDelta, onTextDelta, ct);
                    break;
                default:
                    await StreamOpenAiCompatAsync(baseUrl, apiKey, model.Trim(), effort, systemPrompt, history, enableWebSearch, onThinkingDelta, onTextDelta, ct);
                    break;
            }
        }

        private enum OpenAiVendor
        {
            Generic,
            DeepSeek,
            Qwen,
            OpenAi,
            Grok
        }

        private static OpenAiVendor DetectOpenAiVendor(string baseUrl, string model)
        {
            string u = (baseUrl ?? "").ToLowerInvariant();
            string m = (model ?? "").ToLowerInvariant();

            if (u.Contains("deepseek") || m.Contains("deepseek"))
                return OpenAiVendor.DeepSeek;
            if (u.Contains("dashscope") || u.Contains("aliyuncs") || m.Contains("qwen") || m.Contains("qwq"))
                return OpenAiVendor.Qwen;
            if (u.Contains("api.x.ai") || u.Contains("x.ai/") || m.Contains("grok"))
                return OpenAiVendor.Grok;
            if (u.Contains("api.openai.com") || m.Contains("gpt-") || m == "o1" || m.StartsWith("o1-") || m == "o3" || m.StartsWith("o3-") || m == "o4" || m.StartsWith("o4-"))
                return OpenAiVendor.OpenAi;
            return OpenAiVendor.Generic;
        }

        private static async Task StreamOpenAiCompatAsync(
            string baseUrl, string apiKey, string model, string effort, string systemPrompt,
            IReadOnlyList<AiMessage> history, bool enableWebSearch, Action<string> onThinking, Action<string> onText, CancellationToken ct)
        {
            OpenAiVendor vendor = DetectOpenAiVendor(baseUrl, model);

            // OpenAI / xAI Grok 开启联网搜索时优先走标准 /responses 端点；若中转不支持 (404/405/501) 自动回退 /chat/completions
            if (enableWebSearch && (vendor == OpenAiVendor.OpenAi || vendor == OpenAiVendor.Grok))
            {
                bool routed = await TryStreamOpenAiResponsesAsync(baseUrl, apiKey, model, effort, systemPrompt, history, vendor, onThinking, onText, ct);
                if (routed) return;
            }

            await StreamOpenAiChatCompletionsAsync(baseUrl, apiKey, model, effort, systemPrompt, history, enableWebSearch, vendor, onThinking, onText, ct);
        }

        /// <summary>
        /// OpenAI / xAI Grok 标准 /responses 流式端点（支持 web_search / x_search 与视觉多模态）。
        /// 返回 false 仅表示端点不支持 (404/405/501)，调用方将自动回退至 /chat/completions。
        /// </summary>
        private static async Task<bool> TryStreamOpenAiResponsesAsync(
            string baseUrl, string apiKey, string model, string effort, string systemPrompt,
            IReadOnlyList<AiMessage> history, OpenAiVendor vendor, Action<string> onThinking, Action<string> onText, CancellationToken ct,
            bool withSearchTools = true)
        {
            var inputItems = new List<object>();
            foreach (var m in history)
            {
                if (m.Role == "user" && m.Attachments != null && m.Attachments.Count > 0)
                {
                    var contentParts = new List<object>();
                    if (!string.IsNullOrEmpty(m.Content))
                        contentParts.Add(new Dictionary<string, object> { ["type"] = "input_text", ["text"] = m.Content });
                    foreach (var att in m.Attachments)
                    {
                        string b64 = AiDataStore.ReadAttachmentBase64(att);
                        if (string.IsNullOrEmpty(b64)) continue;
                        string mime = string.IsNullOrEmpty(att.MimeType) ? "image/png" : att.MimeType;
                        contentParts.Add(new Dictionary<string, object>
                        {
                            ["type"] = "input_image",
                            ["image_url"] = $"data:{mime};base64,{b64}"
                        });
                    }
                    inputItems.Add(new Dictionary<string, object> { ["role"] = "user", ["content"] = contentParts });
                }
                else
                {
                    inputItems.Add(new Dictionary<string, object> { ["role"] = m.Role, ["content"] = m.Content ?? "" });
                }
            }

            Dictionary<string, object> BuildPayload(bool includeXSearch)
            {
                var p = new Dictionary<string, object>
                {
                    ["model"] = model,
                    ["stream"] = true,
                    ["input"] = inputItems
                };
                if (!string.IsNullOrWhiteSpace(systemPrompt))
                    p["instructions"] = systemPrompt.Trim();

                string eff = effort.ToLowerInvariant();
                if (IsEffortToken(eff))
                    p["reasoning"] = new Dictionary<string, object> { ["effort"] = eff, ["summary"] = "auto" };

                if (withSearchTools)
                {
                    var tools = new List<object> { new Dictionary<string, object> { ["type"] = "web_search" } };
                    if (includeXSearch)
                        tools.Add(new Dictionary<string, object> { ["type"] = "x_search" });
                    p["tools"] = tools;
                }
                return p;
            }

            bool tryXSearch = withSearchTools && vendor == OpenAiVendor.Grok;
            HttpResponseMessage resp = null;
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses"))
                {
                    ApplyAuthHeaders(req, AiProtocol.OpenAI, apiKey);
                    req.Content = new StringContent(JsonSerializer.Serialize(BuildPayload(tryXSearch)), Encoding.UTF8, "application/json");
                    resp = await GetHttpClient().SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                }

                // 若 x_search 不受该接口支持导致 400，则自动降级为仅 web_search 重试一次
                if ((int)resp.StatusCode == 400 && tryXSearch)
                {
                    resp.Dispose();
                    using var retryReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses");
                    ApplyAuthHeaders(retryReq, AiProtocol.OpenAI, apiKey);
                    retryReq.Content = new StringContent(JsonSerializer.Serialize(BuildPayload(false)), Encoding.UTF8, "application/json");
                    resp = await GetHttpClient().SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
                }

                int code = (int)resp.StatusCode;
                if (code == 404 || code == 405 || code == 501)
                    return false;

                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException(FormatHttpError(code, await resp.Content.ReadAsStringAsync(ct)));

                bool notedSearching = false;
                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (!ct.IsCancellationRequested)
                {
                    string line = await reader.ReadLineAsync(ct);
                    if (line == null) break;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    string data = line.Substring(5).Trim();
                    if (string.IsNullOrEmpty(data) || data == "[DONE]") continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(data);
                        var root = doc.RootElement;
                        string evType = root.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";

                        if (evType == "response.output_text.delta" && TryGetString(root, "delta", out string txt))
                            onText?.Invoke(txt);
                        else if ((evType == "response.reasoning_summary_text.delta" || evType == "response.reasoning_text.delta") && TryGetString(root, "delta", out string th))
                            onThinking?.Invoke(th);
                        else if ((evType == "response.web_search_call.searching" || evType == "response.web_search_call.in_progress") && !notedSearching)
                        {
                            notedSearching = true;
                            onThinking?.Invoke("正在联网检索实时信息…\n");
                        }
                        else if (evType == "response.failed")
                        {
                            string errMsg = data;
                            if (root.TryGetProperty("response", out var rObj) && rObj.TryGetProperty("error", out var eObj) && eObj.TryGetProperty("message", out var mEl))
                                errMsg = mEl.GetString() ?? errMsg;
                            throw new InvalidOperationException("模型返回错误：" + errMsg);
                        }
                        else if (evType == "response.completed" || evType == "response.incomplete")
                        {
                            break;
                        }
                    }
                    catch (InvalidOperationException) { throw; }
                    catch { }
                }

                return true;
            }
            finally
            {
                resp?.Dispose();
            }
        }

        private static async Task StreamOpenAiChatCompletionsAsync(
            string baseUrl, string apiKey, string model, string effort, string systemPrompt,
            IReadOnlyList<AiMessage> history, bool enableWebSearch, OpenAiVendor vendor,
            Action<string> onThinking, Action<string> onText, CancellationToken ct)
        {
            var msgs = new List<object>();
            if (!string.IsNullOrWhiteSpace(systemPrompt))
                msgs.Add(new Dictionary<string, object> { ["role"] = "system", ["content"] = systemPrompt.Trim() });

            foreach (var m in history)
            {
                if (m.Role == "user" && m.Attachments != null && m.Attachments.Count > 0)
                {
                    var parts = new List<object>();
                    if (!string.IsNullOrEmpty(m.Content))
                        parts.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = m.Content });
                    foreach (var att in m.Attachments)
                    {
                        string b64 = AiDataStore.ReadAttachmentBase64(att);
                        if (string.IsNullOrEmpty(b64)) continue;
                        string mime = string.IsNullOrEmpty(att.MimeType) ? "image/png" : att.MimeType;
                        parts.Add(new Dictionary<string, object>
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new Dictionary<string, object> { ["url"] = $"data:{mime};base64,{b64}" }
                        });
                    }
                    msgs.Add(new Dictionary<string, object> { ["role"] = "user", ["content"] = parts });
                }
                else
                {
                    msgs.Add(new Dictionary<string, object> { ["role"] = m.Role, ["content"] = m.Content ?? "" });
                }
            }

            Dictionary<string, object> BuildPayload(bool includeSecondaryTool)
            {
                var p = new Dictionary<string, object>
                {
                    ["model"] = model,
                    ["stream"] = true,
                    ["messages"] = msgs
                };

                string eff = effort.ToLowerInvariant();
                if (IsEffortToken(eff))
                    p["reasoning_effort"] = eff;

                if (enableWebSearch)
                {
                    if (vendor == OpenAiVendor.DeepSeek)
                    {
                        var dsTools = new List<object> { new Dictionary<string, object> { ["type"] = "deepseek_web_search" } };
                        if (includeSecondaryTool)
                            dsTools.Add(new Dictionary<string, object> { ["type"] = "deepseek_read_url" });
                        p["tools"] = dsTools;
                    }
                    else if (vendor == OpenAiVendor.Qwen)
                    {
                        p["enable_search"] = true;
                    }
                    else
                    {
                        p["web_search_options"] = new Dictionary<string, object>();
                    }
                }
                return p;
            }

            HttpResponseMessage resp = null;
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions"))
                {
                    ApplyAuthHeaders(req, AiProtocol.OpenAI, apiKey);
                    req.Content = new StringContent(JsonSerializer.Serialize(BuildPayload(true)), Encoding.UTF8, "application/json");
                    resp = await GetHttpClient().SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                }

                // 若 DeepSeek 某些旧模型/中转不认 deepseek_read_url 返回 400，自动降级为仅 deepseek_web_search 再试
                if (enableWebSearch && vendor == OpenAiVendor.DeepSeek && (int)resp.StatusCode == 400)
                {
                    resp.Dispose();
                    using var retryReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
                    ApplyAuthHeaders(retryReq, AiProtocol.OpenAI, apiKey);
                    retryReq.Content = new StringContent(JsonSerializer.Serialize(BuildPayload(false)), Encoding.UTF8, "application/json");
                    resp = await GetHttpClient().SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
                }

                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException(FormatHttpError((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct)));

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (!ct.IsCancellationRequested)
                {
                    string line = await reader.ReadLineAsync(ct);
                    if (line == null) break;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    string data = line.Substring(5).Trim();
                    if (string.IsNullOrEmpty(data) || data == "[DONE]") continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(data);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                            continue;
                        var ch = choices[0];
                        if (!ch.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) continue;

                        if (TryGetString(delta, "reasoning_content", out string r1) ||
                            TryGetString(delta, "reasoning", out r1) ||
                            TryGetString(delta, "thinking", out r1))
                            onThinking?.Invoke(r1);

                        if (TryGetString(delta, "content", out string c1))
                            onText?.Invoke(c1);
                    }
                    catch { }
                }
            }
            finally
            {
                resp?.Dispose();
            }
        }

        private static async Task StreamClaudeAsync(
            string baseUrl, string apiKey, string model, string effort, string systemPrompt,
            IReadOnlyList<AiMessage> history, bool enableWebSearch, Action<string> onThinking, Action<string> onText, CancellationToken ct)
        {
            int budget = effort.ToLowerInvariant() switch
            {
                "low" => 2048,
                "medium" => 6144,
                "high" => 16384,
                _ => 0
            };

            var payload = new Dictionary<string, object>
            {
                ["model"] = model,
                ["stream"] = true,
                ["max_tokens"] = budget > 0 ? budget + 8192 : 8192
            };
            if (!string.IsNullOrWhiteSpace(systemPrompt))
                payload["system"] = systemPrompt.Trim();
            if (budget > 0)
                payload["thinking"] = new Dictionary<string, object> { ["type"] = "enabled", ["budget_tokens"] = budget };
            if (enableWebSearch)
            {
                payload["tools"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "web_search_20250305",
                        ["name"] = "web_search",
                        ["max_uses"] = 5
                    }
                };
            }

            var msgs = new List<object>();
            foreach (var m in history)
            {
                if (m.Role == "user" && m.Attachments != null && m.Attachments.Count > 0)
                {
                    var blocks = new List<object>();
                    foreach (var att in m.Attachments)
                    {
                        string b64 = AiDataStore.ReadAttachmentBase64(att);
                        if (string.IsNullOrEmpty(b64)) continue;
                        string mime = string.IsNullOrEmpty(att.MimeType) ? "image/png" : att.MimeType;
                        blocks.Add(new Dictionary<string, object>
                        {
                            ["type"] = "image",
                            ["source"] = new Dictionary<string, object>
                            {
                                ["type"] = "base64",
                                ["media_type"] = mime,
                                ["data"] = b64
                            }
                        });
                    }
                    if (!string.IsNullOrEmpty(m.Content))
                        blocks.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = m.Content });
                    msgs.Add(new Dictionary<string, object> { ["role"] = "user", ["content"] = blocks });
                }
                else
                {
                    msgs.Add(new Dictionary<string, object> { ["role"] = m.Role, ["content"] = m.Content ?? "" });
                }
            }
            payload["messages"] = msgs;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/messages");
            ApplyAuthHeaders(req, AiProtocol.Claude, apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await GetHttpClient().SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(FormatHttpError((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct)));

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (!ct.IsCancellationRequested)
            {
                string line = await reader.ReadLineAsync(ct);
                if (line == null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string data = line.Substring(5).Trim();
                if (string.IsNullOrEmpty(data)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var root = doc.RootElement;
                    string type = root.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";
                    if (type == "content_block_start" && root.TryGetProperty("content_block", out var cb) && cb.ValueKind == JsonValueKind.Object)
                    {
                        string cbType = cb.TryGetProperty("type", out var ctEl) ? (ctEl.GetString() ?? "") : "";
                        if (cbType == "server_tool_use")
                            onThinking?.Invoke("正在联网检索实时信息…\n");
                    }
                    else if (type == "content_block_delta" && root.TryGetProperty("delta", out var delta))
                    {
                        string dt = delta.TryGetProperty("type", out var dtEl) ? (dtEl.GetString() ?? "") : "";
                        if (dt == "thinking_delta" && TryGetString(delta, "thinking", out string th))
                            onThinking?.Invoke(th);
                        else if (dt == "text_delta" && TryGetString(delta, "text", out string tx))
                            onText?.Invoke(tx);
                    }
                    else if (type == "error" && root.TryGetProperty("error", out var errEl))
                    {
                        string msg = errEl.TryGetProperty("message", out var mEl) ? mEl.GetString() : data;
                        throw new InvalidOperationException("Claude 返回错误：" + msg);
                    }
                }
                catch (InvalidOperationException) { throw; }
                catch { }
            }
        }

        private static async Task StreamGeminiAsync(
            string baseUrl, string apiKey, string model, string effort, string systemPrompt,
            IReadOnlyList<AiMessage> history, bool enableWebSearch, Action<string> onThinking, Action<string> onText, CancellationToken ct)
        {
            var contents = new List<object>();
            foreach (var m in history)
            {
                var parts = new List<object>();
                if (!string.IsNullOrEmpty(m.Content))
                    parts.Add(new Dictionary<string, object> { ["text"] = m.Content });
                if (m.Attachments != null)
                {
                    foreach (var att in m.Attachments)
                    {
                        string b64 = AiDataStore.ReadAttachmentBase64(att);
                        if (string.IsNullOrEmpty(b64)) continue;
                        string mime = string.IsNullOrEmpty(att.MimeType) ? "image/png" : att.MimeType;
                        parts.Add(new Dictionary<string, object>
                        {
                            ["inlineData"] = new Dictionary<string, object> { ["mimeType"] = mime, ["data"] = b64 }
                        });
                    }
                }
                if (parts.Count == 0) parts.Add(new Dictionary<string, object> { ["text"] = "" });
                contents.Add(new Dictionary<string, object>
                {
                    ["role"] = m.Role == "assistant" ? "model" : "user",
                    ["parts"] = parts
                });
            }

            int budget = effort.ToLowerInvariant() switch
            {
                "low" => 1024,
                "medium" => 4096,
                "high" => 12288,
                _ => 0
            };

            Dictionary<string, object> BuildPayload(bool includeUrlContext)
            {
                var p = new Dictionary<string, object> { ["contents"] = contents };
                if (!string.IsNullOrWhiteSpace(systemPrompt))
                {
                    p["systemInstruction"] = new Dictionary<string, object>
                    {
                        ["parts"] = new object[] { new Dictionary<string, object> { ["text"] = systemPrompt.Trim() } }
                    };
                }
                if (budget > 0)
                {
                    p["generationConfig"] = new Dictionary<string, object>
                    {
                        ["thinkingConfig"] = new Dictionary<string, object>
                        {
                            ["includeThoughts"] = true,
                            ["thinkingBudget"] = budget
                        }
                    };
                }
                if (enableWebSearch)
                {
                    var gTools = new List<object> { new Dictionary<string, object> { ["google_search"] = new Dictionary<string, object>() } };
                    if (includeUrlContext)
                        gTools.Add(new Dictionary<string, object> { ["url_context"] = new Dictionary<string, object>() });
                    p["tools"] = gTools;
                }
                return p;
            }

            string cleanModel = model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? model.Substring(7) : model;
            string url = OcSession.Value != null
                ? $"{baseUrl}/models/{Uri.EscapeDataString(cleanModel)}:streamGenerateContent?alt=sse"
                : $"{baseUrl}/models/{Uri.EscapeDataString(cleanModel)}:streamGenerateContent?alt=sse&key={Uri.EscapeDataString(apiKey)}";

            HttpResponseMessage resp = null;
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    ApplyAuthHeaders(req, AiProtocol.Gemini, apiKey);
                    req.Content = new StringContent(JsonSerializer.Serialize(BuildPayload(true)), Encoding.UTF8, "application/json");
                    resp = await GetHttpClient().SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                }

                // 若旧版 Gemini 模型不认 url_context 返回 400，自动降级为仅 google_search 重试一次
                if (enableWebSearch && (int)resp.StatusCode == 400)
                {
                    resp.Dispose();
                    using var retryReq = new HttpRequestMessage(HttpMethod.Post, url);
                    ApplyAuthHeaders(retryReq, AiProtocol.Gemini, apiKey);
                    retryReq.Content = new StringContent(JsonSerializer.Serialize(BuildPayload(false)), Encoding.UTF8, "application/json");
                    resp = await GetHttpClient().SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
                }

                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException(FormatHttpError((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct)));

                var sources = new List<(string Title, string Uri)>();
                var seenUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (!ct.IsCancellationRequested)
                {
                    string line = await reader.ReadLineAsync(ct);
                    if (line == null) break;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    string data = line.Substring(5).Trim();
                    if (string.IsNullOrEmpty(data)) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(data);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array || cands.GetArrayLength() == 0)
                            continue;
                        var cand = cands[0];

                        if (cand.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var p in parts.EnumerateArray())
                            {
                                if (!TryGetString(p, "text", out string txt)) continue;
                                bool isThought = p.TryGetProperty("thought", out var thEl) && thEl.ValueKind == JsonValueKind.True;
                                if (isThought) onThinking?.Invoke(txt);
                                else onText?.Invoke(txt);
                            }
                        }

                        if (enableWebSearch && cand.TryGetProperty("groundingMetadata", out var gm) &&
                            gm.TryGetProperty("groundingChunks", out var gChunks) && gChunks.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var ch in gChunks.EnumerateArray())
                            {
                                if (!ch.TryGetProperty("web", out var web) || web.ValueKind != JsonValueKind.Object) continue;
                                string u = web.TryGetProperty("uri", out var uEl) ? (uEl.GetString() ?? "") : "";
                                string t = web.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "") : "";
                                if (!string.IsNullOrWhiteSpace(u) && seenUris.Add(u))
                                    sources.Add((string.IsNullOrWhiteSpace(t) ? u : t, u));
                            }
                        }
                    }
                    catch { }
                }

                if (sources.Count > 0)
                {
                    var sb = new StringBuilder("\n\n---\n**参考来源：**\n");
                    int lim = Math.Min(sources.Count, 6);
                    for (int i = 0; i < lim; i++)
                        sb.AppendLine($"- [{sources[i].Title}]({sources[i].Uri})");
                    onText?.Invoke(sb.ToString());
                }
            }
            finally
            {
                resp?.Dispose();
            }
        }

        private static bool TryGetString(JsonElement el, string prop, out string value)
        {
            value = null;
            if (el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String)
            {
                string s = p.GetString();
                if (!string.IsNullOrEmpty(s)) { value = s; return true; }
            }
            return false;
        }

        private static string FormatHttpError(int status, string body)
        {
            string msg = "";
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var err))
                {
                    if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m))
                        msg = m.GetString() ?? "";
                    else if (err.ValueKind == JsonValueKind.String)
                        msg = err.GetString() ?? "";
                }
                else if (root.TryGetProperty("message", out var m2))
                {
                    msg = m2.GetString() ?? "";
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(msg))
                msg = (body ?? "").Length > 180 ? body.Substring(0, 180) + "…" : (body ?? "");
            return $"HTTP {status}: {msg}";
        }
    }
}
