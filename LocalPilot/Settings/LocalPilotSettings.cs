using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalPilot.Settings
{
    /// <summary>
    /// All user-configurable settings for LocalPilot.
    /// Values are persisted by Visual Studio's settings storage.
    /// </summary>
    public enum PerformanceMode
    {
        Fast,
        Standard,
        HighAccuracy
    }

    public enum LlmProviderType
    {
        Ollama = 0,
        OpenAiCompatible = 1
    }

    [Serializable]
    public class ProviderEndpointProfile
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public LlmProviderType ProviderType { get; set; } = LlmProviderType.Ollama;
        public string BaseUrl { get; set; } = "";
        public string ApiKey { get; set; } = "";
        public bool Enabled { get; set; } = true;
    }

    [Serializable]
    public class LocalPilotSettings
    {
        public PerformanceMode Mode { get; set; } = PerformanceMode.Standard;

        // ── Connection ─────────────────────────────────────────────────────────
        public const int MaxProviderProfiles = 5;
        public LlmProviderType ProviderType { get; set; } = LlmProviderType.Ollama;
        public string OllamaBaseUrl         { get; set; } = "http://localhost:11434";
        public string OpenAiBaseUrl         { get; set; } = "https://api.openai.com/v1";
        public string OpenAiApiKey          { get; set; } = "";
        public List<ProviderEndpointProfile> Providers { get; set; } = new List<ProviderEndpointProfile>();

        /// <summary>
        /// Returns up to 5 enabled provider profiles. Falls back to the legacy
        /// primary ProviderType/BaseUrl fields if Providers has not been configured yet.
        /// </summary>
        public List<ProviderEndpointProfile> GetEffectiveProviders()
        {
            var result = new List<ProviderEndpointProfile>();
            if (Providers != null && Providers.Count > 0)
            {
                int index = 1;
                foreach (var p in Providers.Take(MaxProviderProfiles))
                {
                    if (p == null || !p.Enabled || string.IsNullOrWhiteSpace(p.BaseUrl))
                    {
                        index++;
                        continue;
                    }

                    string id = string.IsNullOrWhiteSpace(p.Id) ? $"provider-{index}" : p.Id.Trim();
                    string name = string.IsNullOrWhiteSpace(p.Name)
                        ? (p.ProviderType == LlmProviderType.Ollama ? "Ollama" : "OpenAI")
                        : p.Name.Trim();

                    result.Add(new ProviderEndpointProfile
                    {
                        Id = id,
                        Name = name,
                        ProviderType = p.ProviderType,
                        BaseUrl = p.BaseUrl.Trim(),
                        ApiKey = p.ApiKey?.Trim() ?? "",
                        Enabled = true
                    });
                    index++;
                }
            }

            if (result.Count == 0)
            {
                string url = ProviderType == LlmProviderType.Ollama ? OllamaBaseUrl : OpenAiBaseUrl;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    result.Add(new ProviderEndpointProfile
                    {
                        Id = ProviderType == LlmProviderType.Ollama ? "ollama" : "openai",
                        Name = ProviderType == LlmProviderType.Ollama ? "Ollama" : "OpenAI",
                        ProviderType = ProviderType,
                        BaseUrl = url.Trim(),
                        ApiKey = ProviderType == LlmProviderType.OpenAiCompatible ? (OpenAiApiKey?.Trim() ?? "") : "",
                        Enabled = true
                    });
                }
            }

            return result;
        }

        // ── Models ─────────────────────────────────────────────────────────────
        public string CompletionModel  { get; set; } = "";
        public string ChatModel        { get; set; } = "";
        public string EmbeddingModel   { get; set; } = "";
        public string ExplainModel     { get; set; } = "";
        public string RefactorModel    { get; set; } = "";
        public string DocModel         { get; set; } = "";
        public string ReviewModel      { get; set; } = "";

        /// <summary>
        /// Returns true if the configured ChatModel looks like a dedicated embedding model.
        /// Embedding models don't support /api/chat and will return HTTP 400 if used for it.
        /// </summary>
        public bool ChatModelIsEmbeddingModel
        {
            get
            {
                if (string.IsNullOrEmpty(ChatModel)) return false;
                int sep = ChatModel.IndexOf("::", StringComparison.Ordinal);
                string raw = sep >= 0 ? ChatModel.Substring(sep + 2) : ChatModel;
                return raw.IndexOf("embed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       raw.IndexOf("nomic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       raw.IndexOf("bge-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       raw.IndexOf("e5-", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        // ── Inline completion behaviour ────────────────────────────────────────
        public bool   EnableInlineCompletion { get; set; } = true;
        public int    CompletionDelayMs      { get; set; } = 600;   // debounce
        public int    MaxCompletionTokens    { get; set; } = 256;

        public bool   ShowCompletionGhost    { get; set; } = true;  // ghost-text


        // ── Chat panel ─────────────────────────────────────────────────────────
        public int    ChatHistoryMaxItems { get; set; } = 50;
        public float  Temperature         { get; set; } = 0.7f;
        public int    MaxChatTokens       { get; set; } = 4096;

        // ── Inference Limits ──────────────────────────────────────────────────
        /// <summary>Ollama num_ctx: KV-cache size in tokens. Lower = less RAM + faster prefill. 4096 is optimal for CPU-only.</summary>
        public int    ContextWindowSize   { get; set; } = 4096;
        /// <summary>Ollama num_predict: Max tokens the model will generate per turn. 1024 is plenty for chat + completions.</summary>
        public int    MaxOutputTokens     { get; set; } = 1024;
        /// <summary>Ollama request timeout in seconds. 0 uses automatic dynamic calculation.</summary>
        public int    RequestTimeoutSeconds { get; set; } = 0;
        public string KeepAliveDuration { get; set; } = "15m";

        /// <summary>
        /// Returns a safe, validated keep_alive duration string for Ollama.
        /// Defaults to "15m" if null, empty, or whitespace. Normalizes raw integer seconds.
        /// </summary>
        public string GetEffectiveKeepAlive()
        {
            if (string.IsNullOrWhiteSpace(KeepAliveDuration)) return "15m";
            string val = KeepAliveDuration.Trim();
            if (int.TryParse(val, out int num))
            {
                if (num == -1) return "-1";
                if (num == 0) return "0";
                if (num > 0) return $"{num}s";
            }
            return val;
        }

        // ── Agent ─────────────────────────────────────────────────────────────
        public bool   AutonomousModeEnabled    { get; set; } = true;
        public bool   RequireApprovalForWrites { get; set; } = true;
        public bool   EnableExplain      { get; set; } = true;
        public bool   EnableRefactor     { get; set; } = true;
        public bool   EnableDocGen       { get; set; } = true;
        public bool   EnableReview       { get; set; } = true;
        public bool   EnableFix          { get; set; } = true;
        public bool   EnableUnitTest     { get; set; } = true;
        public bool   EnableAutoFixOnBuildFailure { get; set; } = true;

        // ── Workspace Snapshot ────────────────────────────────────────────────
        public bool   EnableProjectMap   { get; set; } = true;
        public int    BackgroundIndexingConcurrency { get; set; } = 2; // Raised from 2: safe on multi-core CPUs since embedding requests are I/O-bound (HTTP round-trips)

        // ── UI Preferences ────────────────────────────────────────────────────

        public string AccentColor        { get; set; } = "#7C6AF7";    // purple
        public bool   ShowStatusBar      { get; set; } = true;
        public bool   EnableLogging      { get; set; } = false;
        public double ZoomFactor          { get; set; } = 1.0;

        // ── Singleton ─────────────────────────────────────────────────────────
        private static LocalPilotSettings _instance;
        public  static LocalPilotSettings Instance
            => _instance ??= new LocalPilotSettings();

        public static void UpdateInstance(LocalPilotSettings updated)
        {
            _instance = updated;
        }

    }
}
