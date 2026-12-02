using System;
using System.Linq;
using System.Text;
using LocalPilot.Settings;

namespace LocalPilot.Services
{
    /// <summary>
    /// Factory for creating and retrieving the active ILlmService provider instance
    /// based on current user settings (supporting up to 5 concurrent providers).
    /// </summary>
    public static class LlmProviderFactory
    {
        public const string ModelSeparator = "::";

        private static ILlmService _currentService;
        private static string _lastSignature;
        private static readonly object _lock = new object();

        /// <summary>
        /// Retrieves the active LLM service instance configured by LocalPilotSettings.
        /// Uses CompositeLlmService to route up to 5 enabled providers simultaneously.
        /// </summary>
        public static string ComputeProfilesSignature(System.Collections.Generic.IEnumerable<ProviderEndpointProfile> profiles)
        {
            var sigBuilder = new StringBuilder();
            if (profiles != null)
            {
                foreach (var p in profiles)
                {
                    if (p == null) continue;
                    sigBuilder.Append(p.Id).Append('|')
                              .Append((int)p.ProviderType).Append('|')
                              .Append(p.BaseUrl).Append('|')
                              .Append(p.ApiKey).Append('|')
                              .Append(p.Enabled).Append(';');
                }
            }
            return sigBuilder.ToString();
        }

        public static ILlmService GetService()
        {
            var settings = LocalPilotSettings.Instance;
            var profiles = settings.GetEffectiveProviders();
            string signature = ComputeProfilesSignature(profiles);

            lock (_lock)
            {
                if (_currentService == null || !string.Equals(_lastSignature, signature, StringComparison.Ordinal))
                {
                    _lastSignature = signature;
                    _currentService = new CompositeLlmService(profiles, autoSyncFromSettings: true);
                }
                return _currentService;
            }
        }

        public static string FormatQualifiedModel(string providerId, string rawModel)
        {
            if (string.IsNullOrWhiteSpace(rawModel)) return rawModel;
            if (string.IsNullOrWhiteSpace(providerId)) return rawModel;
            if (rawModel.IndexOf(ModelSeparator, StringComparison.Ordinal) >= 0) return rawModel;
            return $"{providerId.Trim()}{ModelSeparator}{rawModel.Trim()}";
        }

        public static bool TrySplitQualifiedModel(string qualifiedModel, out string providerId, out string rawModel)
        {
            providerId = null;
            rawModel = qualifiedModel;
            if (string.IsNullOrWhiteSpace(qualifiedModel)) return false;

            int idx = qualifiedModel.IndexOf(ModelSeparator, StringComparison.Ordinal);
            if (idx <= 0) return false;

            providerId = qualifiedModel.Substring(0, idx).Trim();
            rawModel = qualifiedModel.Substring(idx + ModelSeparator.Length).Trim();
            return !string.IsNullOrEmpty(providerId) && !string.IsNullOrEmpty(rawModel);
        }

        public static ProviderEndpointProfile ResolveProfileForModel(string qualifiedModel)
        {
            var profiles = LocalPilotSettings.Instance.GetEffectiveProviders();
            if (profiles.Count == 0) return null;

            if (TrySplitQualifiedModel(qualifiedModel, out string providerId, out _))
            {
                var match = profiles.FirstOrDefault(p =>
                    string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.Name, providerId, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }

            return profiles[0];
        }

        /// <summary>
        /// Creates a new isolated LLM service instance for a specific provider and endpoint configuration.
        /// </summary>
        public static ILlmService CreateService(LlmProviderType provider, string baseUrl, string apiKey = "")
        {
            if (provider == LlmProviderType.OpenAiCompatible)
            {
                return new OpenAiService(baseUrl, apiKey);
            }
            return new OllamaService(baseUrl);
        }
    }
}
