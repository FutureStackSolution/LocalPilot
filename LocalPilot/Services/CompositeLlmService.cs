using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LocalPilot.Settings;

namespace LocalPilot.Services
{
    /// <summary>
    /// Aggregates up to 5 concurrent LLM providers (e.g. Ollama + LM Studio + OpenLLM/OpenAI)
    /// behind a single ILlmService, routing each request by qualified model prefix ("providerId::model").
    /// </summary>
    public sealed class CompositeLlmService : ILlmService
    {
        private readonly object _routeLock = new object();
        private readonly bool _autoSyncFromSettings;
        private string _lastSignature;
        private List<(ProviderEndpointProfile Profile, ILlmService Service)> _routes;
        private Dictionary<string, (ProviderEndpointProfile Profile, ILlmService Service)> _byId;
        private readonly ConcurrentDictionary<string, string> _rawModelToProviderId =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public CompositeLlmService(IEnumerable<ProviderEndpointProfile> profiles, bool autoSyncFromSettings = false)
        {
            _autoSyncFromSettings = autoSyncFromSettings;
            ApplyProfiles(profiles);
        }

        private void ApplyProfiles(IEnumerable<ProviderEndpointProfile> profiles)
        {
            var newRoutes = new List<(ProviderEndpointProfile, ILlmService)>();
            var newById = new Dictionary<string, (ProviderEndpointProfile, ILlmService)>(StringComparer.OrdinalIgnoreCase);

            if (profiles != null)
            {
                foreach (var p in profiles.Take(LocalPilotSettings.MaxProviderProfiles))
                {
                    if (p == null || !p.Enabled || string.IsNullOrWhiteSpace(p.BaseUrl)) continue;
                    var svc = LlmProviderFactory.CreateService(p.ProviderType, p.BaseUrl, p.ApiKey);
                    var entry = (p, svc);
                    newRoutes.Add(entry);
                    if (!string.IsNullOrWhiteSpace(p.Id) && !newById.ContainsKey(p.Id))
                    {
                        newById[p.Id] = entry;
                    }
                }
            }

            lock (_routeLock)
            {
                _routes = newRoutes;
                _byId = newById;
                _lastSignature = LlmProviderFactory.ComputeProfilesSignature(newRoutes.Select(r => r.Item1));
            }
        }

        private (List<(ProviderEndpointProfile Profile, ILlmService Service)> Routes, Dictionary<string, (ProviderEndpointProfile Profile, ILlmService Service)> ById) GetRoutesSnapshot()
        {
            if (_autoSyncFromSettings)
            {
                var current = LocalPilotSettings.Instance.GetEffectiveProviders();
                string sig = LlmProviderFactory.ComputeProfilesSignature(current);
                if (!string.Equals(sig, _lastSignature, StringComparison.Ordinal))
                {
                    ApplyProfiles(current);
                }
            }

            lock (_routeLock)
            {
                return (_routes.ToList(), new Dictionary<string, (ProviderEndpointProfile, ILlmService)>(_byId, StringComparer.OrdinalIgnoreCase));
            }
        }

        public IReadOnlyList<(ProviderEndpointProfile Profile, ILlmService Service)> Routes => GetRoutesSnapshot().Routes;

        public bool CircuitBreakerTripped
        {
            get
            {
                var routes = GetRoutesSnapshot().Routes;
                return routes.Count == 0 || routes.All(r => r.Service.CircuitBreakerTripped);
            }
        }

        public void UpdateBaseUrl(string baseUrl)
        {
            var routes = GetRoutesSnapshot().Routes;
            if (routes.Count > 0)
            {
                routes[0].Service.UpdateBaseUrl(baseUrl);
            }
        }

        public (ProviderEndpointProfile Profile, ILlmService Service, string RawModel) ResolveRoute(string qualifiedModel)
        {
            var (routes, byId) = GetRoutesSnapshot();
            if (routes.Count == 0)
                return (null, LlmProviderFactory.CreateService(LlmProviderType.Ollama, "http://localhost:11434"), qualifiedModel);

            if (LlmProviderFactory.TrySplitQualifiedModel(qualifiedModel, out string providerId, out string rawModel))
            {
                if (byId.TryGetValue(providerId, out var matched))
                {
                    return (matched.Profile, matched.Service, rawModel);
                }

                var byName = routes.FirstOrDefault(r =>
                    string.Equals(r.Profile.Name, providerId, StringComparison.OrdinalIgnoreCase));
                if (byName.Service != null)
                {
                    return (byName.Profile, byName.Service, rawModel);
                }

                return (routes[0].Profile, routes[0].Service, rawModel);
            }

            if (!string.IsNullOrEmpty(qualifiedModel) &&
                _rawModelToProviderId.TryGetValue(qualifiedModel, out string mappedId) &&
                byId.TryGetValue(mappedId, out var mappedRoute))
            {
                return (mappedRoute.Profile, mappedRoute.Service, qualifiedModel);
            }

            return (routes[0].Profile, routes[0].Service, qualifiedModel);
        }

        public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
        {
            var routes = GetRoutesSnapshot().Routes;
            if (routes.Count == 0) return false;
            var checks = routes.Select(r => SafeIsAvailableAsync(r.Service, ct)).ToArray();
            var results = await Task.WhenAll(checks).ConfigureAwait(false);
            return results.Any(ok => ok);
        }

        private static async Task<bool> SafeIsAvailableAsync(ILlmService service, CancellationToken ct)
        {
            try { return await service.IsAvailableAsync(ct).ConfigureAwait(false); }
            catch { return false; }
        }

        public async Task<List<string>> GetAvailableModelsAsync(CancellationToken ct = default)
        {
            var routes = GetRoutesSnapshot().Routes;
            if (routes.Count == 0) return new List<string>();

            var tasks = routes.Select(async route =>
            {
                try
                {
                    using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
                        var models = await route.Service.GetAvailableModelsAsync(timeoutCts.Token).ConfigureAwait(false);
                        return (route.Profile, Models: models ?? new List<string>());
                    }
                }
                catch
                {
                    return (route.Profile, Models: new List<string>());
                }
            }).ToArray();

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var combined = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var res in results)
            {
                foreach (var raw in res.Models)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    _rawModelToProviderId.TryAdd(raw, res.Profile.Id);
                    string qualified = LlmProviderFactory.FormatQualifiedModel(res.Profile.Id, raw);
                    if (seen.Add(qualified))
                    {
                        combined.Add(qualified);
                    }
                }
            }

            return combined;
        }

        public Task WarmupAsync(string model, CancellationToken ct = default)
        {
            var (_, service, raw) = ResolveRoute(model);
            return service.WarmupAsync(raw, ct);
        }

        public async Task<VramStatus> GetVramStatusAsync(CancellationToken ct = default)
        {
            var routes = GetRoutesSnapshot().Routes;
            if (routes.Count == 0) return new VramStatus { IsHealthy = false };

            var tasks = routes.Select(async r =>
            {
                try { return await r.Service.GetVramStatusAsync(ct).ConfigureAwait(false); }
                catch { return new VramStatus { IsHealthy = false }; }
            }).ToArray();

            var statuses = await Task.WhenAll(tasks).ConfigureAwait(false);
            return new VramStatus
            {
                IsHealthy = statuses.Any(s => s != null && s.IsHealthy),
                TotalVramUsedMb = statuses.Where(s => s != null).Sum(s => s.TotalVramUsedMb),
                ActiveModelsCount = statuses.Where(s => s != null).Sum(s => s.ActiveModelsCount)
            };
        }

        public async IAsyncEnumerable<string> StreamCompletionAsync(
            string model,
            string prompt,
            OllamaOptions options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var (_, service, raw) = ResolveRoute(model);
            await foreach (var token in service.StreamCompletionAsync(raw, prompt, options, ct).ConfigureAwait(false))
            {
                yield return token;
            }
        }

        public async IAsyncEnumerable<string> StreamChatAsync(
            string model,
            List<ChatMessage> messages,
            OllamaOptions options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var (_, service, raw) = ResolveRoute(model);
            await foreach (var token in service.StreamChatAsync(raw, messages, options, ct).ConfigureAwait(false))
            {
                yield return token;
            }
        }

        public async IAsyncEnumerable<ChatStreamResult> StreamChatWithToolsAsync(
            string model,
            List<ChatMessage> messages,
            List<OllamaToolDefinition> tools = null,
            OllamaOptions options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var (_, service, raw) = ResolveRoute(model);
            await foreach (var item in service.StreamChatWithToolsAsync(raw, messages, tools, options, ct).ConfigureAwait(false))
            {
                yield return item;
            }
        }

        public Task<string> ChatAsync(string model, List<ChatMessage> messages, OllamaOptions options = null, CancellationToken ct = default)
        {
            var (_, service, raw) = ResolveRoute(model);
            return service.ChatAsync(raw, messages, options, ct);
        }

        public Task<float[]> GetEmbeddingsAsync(string model, string prompt, CancellationToken ct = default)
        {
            var (_, service, raw) = ResolveRoute(model);
            return service.GetEmbeddingsAsync(raw, prompt, ct);
        }

        public Task<List<float[]>> GetEmbeddingsBatchAsync(string model, List<string> prompts, CancellationToken ct = default)
        {
            var (_, service, raw) = ResolveRoute(model);
            return service.GetEmbeddingsBatchAsync(raw, prompts, ct);
        }

        public async Task<int> UnloadAllModelsAsync(CancellationToken ct = default)
        {
            var routes = GetRoutesSnapshot().Routes;
            if (routes.Count == 0) return 0;
            var tasks = routes.Select(async r =>
            {
                try { return await r.Service.UnloadAllModelsAsync(ct).ConfigureAwait(false); }
                catch { return 0; }
            }).ToArray();
            var counts = await Task.WhenAll(tasks).ConfigureAwait(false);
            return counts.Sum();
        }
    }
}
