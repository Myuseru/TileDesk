using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TileDesk
{
    public enum AiProtocol
    {
        OpenAI,
        Claude,
        Gemini,
        OpenCodeGo
    }

    /// <summary>OpenCode Go 订阅网关单个模型的路由元数据（拉取模型列表时自动记录）。</summary>
    public sealed class OcModelInfo
    {
        public string Api { get; set; } = "chat-completions"; // chat-completions | messages | responses | generate-content
        public string BaseUrl { get; set; } = "";
        public List<string> Efforts { get; set; } = new List<string>();
        public bool Vision { get; set; }
    }

    public sealed class AiProfile
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "新接口方案";
        public string Protocol { get; set; } = "OpenAI"; // OpenAI | Claude | Gemini
        public string BaseUrl { get; set; } = "https://api.openai.com/v1";
        public string EncryptedApiKey { get; set; } = "";
        public string DefaultModel { get; set; } = "";
        public string SystemPrompt { get; set; } = "";
        public List<string> CachedModels { get; set; } = new List<string>();
        public Dictionary<string, OcModelInfo> OcModels { get; set; } = new Dictionary<string, OcModelInfo>(StringComparer.OrdinalIgnoreCase);

        [JsonIgnore]
        public AiProtocol ProtocolKind
        {
            get
            {
                if (string.Equals(Protocol, "OpenCodeGo", StringComparison.OrdinalIgnoreCase)) return AiProtocol.OpenCodeGo;
                if (string.Equals(Protocol, "Claude", StringComparison.OrdinalIgnoreCase)) return AiProtocol.Claude;
                if (string.Equals(Protocol, "Gemini", StringComparison.OrdinalIgnoreCase)) return AiProtocol.Gemini;
                return AiProtocol.OpenAI;
            }
        }

        public static string DefaultBaseUrlFor(string protocol)
        {
            if (string.Equals(protocol, "OpenCodeGo", StringComparison.OrdinalIgnoreCase)) return "https://opencode.ai/zen/go/v1";
            if (string.Equals(protocol, "Claude", StringComparison.OrdinalIgnoreCase)) return "https://api.anthropic.com/v1";
            if (string.Equals(protocol, "Gemini", StringComparison.OrdinalIgnoreCase)) return "https://generativelanguage.googleapis.com/v1beta";
            return "https://api.openai.com/v1";
        }
    }

    public sealed class AiAttachment
    {
        public string FileName { get; set; } = "";
        public string MimeType { get; set; } = "image/png";
    }

    public sealed class AiMessage
    {
        public string Role { get; set; } = "user"; // user | assistant
        public string Content { get; set; } = "";
        public string Reasoning { get; set; } = "";
        public List<AiAttachment> Attachments { get; set; } = new List<AiAttachment>();
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class AiSession
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Title { get; set; } = "新对话";
        public string ProfileId { get; set; } = "";
        public string Model { get; set; } = "";
        public string ReasoningEffort { get; set; } = "Medium"; // Off | Low | Medium | High
        public bool EnableWebSearch { get; set; } = false;
        public string SystemPrompt { get; set; } = "";
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
        public List<AiMessage> Messages { get; set; } = new List<AiMessage>();
    }

    /// <summary>
    /// 本地纯离线 AI 配置方案与会话持久化（零云端上传）：
    ///   · API 密钥通过 Windows 原生 DPAPI (crypt32.dll CryptProtectData) 绑定当前 Windows 用户加密落盘；
    ///   · 图片附件独立存于 %LOCALAPPDATA%\TileDesk\ai\attachments，避免 sessions.json 膨胀。
    /// </summary>
    internal static class AiDataStore
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn, string szDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true
        };

        public static string AiDir
        {
            get
            {
                string d = Path.Combine(Config.DataDir, "ai");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        public static string AttachmentDir
        {
            get
            {
                string d = Path.Combine(AiDir, "attachments");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        public static string ProfilesPath => Path.Combine(AiDir, "profiles.json");
        public static string SessionsPath => Path.Combine(AiDir, "sessions.json");

        public static string ProtectSecret(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] bytes = Encoding.UTF8.GetBytes(plain);
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                var blobIn = new DATA_BLOB { cbData = bytes.Length, pbData = ptr };
                if (CryptProtectData(ref blobIn, "TileDeskAiKey", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out DATA_BLOB blobOut))
                {
                    try
                    {
                        byte[] enc = new byte[blobOut.cbData];
                        Marshal.Copy(blobOut.pbData, enc, 0, enc.Length);
                        return "dpapi:" + Convert.ToBase64String(enc);
                    }
                    finally { if (blobOut.pbData != IntPtr.Zero) LocalFree(blobOut.pbData); }
                }
            }
            catch { }
            finally { Marshal.FreeHGlobal(ptr); }
            return "";
        }

        public static string UnprotectSecret(string protectedText)
        {
            if (string.IsNullOrWhiteSpace(protectedText)) return "";
            if (!protectedText.StartsWith("dpapi:", StringComparison.Ordinal)) return protectedText;
            try
            {
                byte[] enc = Convert.FromBase64String(protectedText.Substring(6));
                IntPtr ptr = Marshal.AllocHGlobal(enc.Length);
                try
                {
                    Marshal.Copy(enc, 0, ptr, enc.Length);
                    var blobIn = new DATA_BLOB { cbData = enc.Length, pbData = ptr };
                    if (CryptUnprotectData(ref blobIn, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out DATA_BLOB blobOut))
                    {
                        try
                        {
                            byte[] plain = new byte[blobOut.cbData];
                            Marshal.Copy(blobOut.pbData, plain, 0, plain.Length);
                            return Encoding.UTF8.GetString(plain);
                        }
                        finally { if (blobOut.pbData != IntPtr.Zero) LocalFree(blobOut.pbData); }
                    }
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { }
            return "";
        }

        public static List<AiProfile> LoadProfiles()
        {
            try
            {
                if (File.Exists(ProfilesPath))
                {
                    var list = JsonSerializer.Deserialize<List<AiProfile>>(File.ReadAllText(ProfilesPath, Encoding.UTF8), JsonOpts);
                    if (list != null && list.Count > 0) return list;
                }
            }
            catch { }

            var defaults = new List<AiProfile>
            {
                new AiProfile { Name = "OpenAI / 兼容中转", Protocol = "OpenAI", BaseUrl = "https://api.openai.com/v1" },
                new AiProfile { Name = "Claude (Anthropic)", Protocol = "Claude", BaseUrl = "https://api.anthropic.com/v1" },
                new AiProfile { Name = "Gemini (Google AI)", Protocol = "Gemini", BaseUrl = "https://generativelanguage.googleapis.com/v1beta" }
            };
            SaveProfiles(defaults);
            return defaults;
        }

        public static void SaveProfiles(List<AiProfile> profiles)
        {
            try
            {
                string tmp = ProfilesPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(profiles ?? new List<AiProfile>(), JsonOpts), Encoding.UTF8);
                File.Move(tmp, ProfilesPath, true);
            }
            catch { }
        }

        public static List<AiSession> LoadSessions()
        {
            try
            {
                if (File.Exists(SessionsPath))
                {
                    var list = JsonSerializer.Deserialize<List<AiSession>>(File.ReadAllText(SessionsPath, Encoding.UTF8), JsonOpts);
                    if (list != null)
                    {
                        list.Sort((a, b) => b.UpdatedUtc.CompareTo(a.UpdatedUtc));
                        return list;
                    }
                }
            }
            catch { }
            return new List<AiSession>();
        }

        public static void SaveSessions(List<AiSession> sessions)
        {
            try
            {
                string tmp = SessionsPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(sessions ?? new List<AiSession>(), JsonOpts), Encoding.UTF8);
                File.Move(tmp, SessionsPath, true);
            }
            catch { }
        }

        public static AiAttachment SaveAttachmentBytes(byte[] bytes, string mimeType)
        {
            if (bytes == null || bytes.Length == 0) return null;
            string ext = mimeType switch
            {
                "image/jpeg" => ".jpg",
                "image/webp" => ".webp",
                "image/gif" => ".gif",
                _ => ".png"
            };
            string fn = Guid.NewGuid().ToString("N") + ext;
            string full = Path.Combine(AttachmentDir, fn);
            File.WriteAllBytes(full, bytes);
            return new AiAttachment { FileName = fn, MimeType = string.IsNullOrEmpty(mimeType) ? "image/png" : mimeType };
        }

        public static string GetAttachmentPath(AiAttachment att) =>
            att == null || string.IsNullOrEmpty(att.FileName) ? null : Path.Combine(AttachmentDir, att.FileName);

        public static string ReadAttachmentBase64(AiAttachment att)
        {
            try
            {
                string p = GetAttachmentPath(att);
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    return Convert.ToBase64String(File.ReadAllBytes(p));
            }
            catch { }
            return null;
        }
    }
}
