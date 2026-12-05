using System.Text.Json;

namespace TwinQuota.Core;

public sealed class TwinQuotaMonitor
{
    private static readonly TimeSpan DefaultEndpointCacheTtl = TimeSpan.FromSeconds(60);

    private readonly LanguageServerEndpointDiscovery _endpointDiscovery;
    private readonly AntigravityInstallationDetector _installationDetector;
    private readonly AntigravityRpcClient _rpcClient;
    private readonly SnapshotCache _cache;
    private readonly ActiveModelObservationStore _activeModelStore;
    private readonly TimeSpan _endpointCacheTtl;
    private readonly Func<DateTimeOffset> _utcNowProvider;
    private readonly object _endpointCacheLock = new();
    private IReadOnlyList<LanguageServerEndpoint> _cachedEndpoints = [];
    private IReadOnlyList<ProductStatus> _cachedProducts = [];
    private DateTimeOffset _endpointsDiscoveredAt = DateTimeOffset.MinValue;

    public TwinQuotaMonitor(
        LanguageServerEndpointDiscovery? endpointDiscovery = null,
        AntigravityInstallationDetector? installationDetector = null,
        AntigravityRpcClient? rpcClient = null,
        AntigravityCliClient? cliClient = null,
        SnapshotCache? cache = null,
        ActiveModelObservationStore? activeModelStore = null,
        TimeSpan? endpointCacheTtl = null,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _endpointDiscovery = endpointDiscovery ?? new LanguageServerEndpointDiscovery();
        _installationDetector = installationDetector ?? new AntigravityInstallationDetector();
        _rpcClient = rpcClient ?? new AntigravityRpcClient();
        _cache = cache ?? new SnapshotCache();
        _activeModelStore = activeModelStore ?? new ActiveModelObservationStore();
        _endpointCacheTtl = endpointCacheTtl ?? DefaultEndpointCacheTtl;
        _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<TwinQuotaSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var observedModel = await _activeModelStore.LoadAsync(cancellationToken).ConfigureAwait(false);

        if (TryGetCachedEndpoints(out var cachedEndpoints, out var cachedProducts))
        {
            var cachedResult = await TryRefreshFromEndpointsAsync(
                cachedEndpoints,
                cachedProducts,
                observedModel,
                cancellationToken).ConfigureAwait(false);
            if (cachedResult.Snapshot is not null)
            {
                UpdateCachedEndpoints(
                    PromoteEndpoint(cachedEndpoints, cachedResult.SucceededEndpoint!),
                    cachedProducts,
                    refreshTimestamp: false);
                await TrySaveCacheAsync(cachedResult.Snapshot, cancellationToken).ConfigureAwait(false);
                return cachedResult.Snapshot;
            }

            ClearEndpointCache();
        }

        var endpoints = await _endpointDiscovery.DiscoverAsync(cancellationToken).ConfigureAwait(false);
        var products = _installationDetector.Detect(endpoints);
        var discoveredResult = await TryRefreshFromEndpointsAsync(
            endpoints,
            products,
            observedModel,
            cancellationToken).ConfigureAwait(false);
        if (discoveredResult.Snapshot is not null)
        {
            UpdateCachedEndpoints(
                PromoteEndpoint(endpoints, discoveredResult.SucceededEndpoint!),
                products,
                refreshTimestamp: true);
            await TrySaveCacheAsync(discoveredResult.Snapshot, cancellationToken).ConfigureAwait(false);
            return discoveredResult.Snapshot;
        }

        ClearEndpointCache();
        var failures = discoveredResult.Failures;

        var cached = await _cache.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            return cached with
            {
                IsLive = false,
                Products = products,
                Message = "Showing the last successful snapshot. Start Antigravity and refresh for live data."
            };
        }

        var fallbackModels = observedModel is { ModelId.Length: > 0 }
            ? new[] { CreateObservedFallbackModel(observedModel.ModelId) }
            : Array.Empty<ModelAvailability>();
        var fallbackContext = observedModel is { ModelId.Length: > 0 }
            ? ContextUsageCalculator.Calculate(observedModel.ConversationId, observedModel.ModelId)
            : null;
        var message = failures.Count > 0
            ? "Antigravity was detected, but live data could not be read. " + string.Join(" | ", failures)
            : "Start Antigravity 2.0, Antigravity IDE, or Antigravity CLI, then refresh.";
        return new TwinQuotaSnapshot(DateTimeOffset.Now, false, null, products, [], fallbackModels, message)
        {
            ActiveModelId = observedModel?.ModelId,
            ContextUsage = fallbackContext
        };
    }

    private async Task<(TwinQuotaSnapshot? Snapshot, LanguageServerEndpoint? SucceededEndpoint, List<string> Failures)>
        TryRefreshFromEndpointsAsync(
            IReadOnlyList<LanguageServerEndpoint> endpoints,
            IReadOnlyList<ProductStatus> products,
            ActiveModelObservation? observedModel,
            CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        foreach (var endpoint in endpoints)
        {
            try
            {
                var quotaTask = _rpcClient.GetQuotaSummaryAsync(endpoint, cancellationToken);
                var modelsTask = _rpcClient.GetAvailableModelsAsync(endpoint, cancellationToken);
                var contextUsageTask = observedModel?.ConversationId is { Length: > 0 } conversationId
                    ? TryGetCurrentContextUsageAsync(endpoint, conversationId, cancellationToken)
                    : Task.FromResult<ContextWindowUsage?>(null);
                await Task.WhenAll(quotaTask, modelsTask).ConfigureAwait(false);
                var quotaGroups = AntigravityResponseParser.ParseQuotaSummary(await quotaTask.ConfigureAwait(false));
                var modelsJson = await modelsTask.ConfigureAwait(false);
                var modelResolution = ActiveModelResolver.Resolve(modelsJson, observedModel);
                var models = modelResolution.Models;
                var activeModel = modelResolution.ActiveModel;

                var liveContextUsage = await contextUsageTask.ConfigureAwait(false);
                var contextLimit = activeModel?.MaxTokens;
                var contextUsage = liveContextUsage is { } liveUsage
                    ? ContextUsage.Create(
                        liveUsage.UsedTokens,
                        liveUsage.MaxTokens is > 0
                            ? liveUsage.MaxTokens.Value
                            : contextLimit is > 0
                                ? contextLimit.Value
                            : ContextUsageCalculator.GetModelContextLimit(activeModel?.Id ?? observedModel?.ModelId))
                    : ContextUsageCalculator.Calculate(
                        observedModel?.ConversationId,
                        activeModel?.Id ?? observedModel?.ModelId,
                        modelContextLimit: contextLimit);

                var snapshot = new TwinQuotaSnapshot(
                    DateTimeOffset.Now,
                    true,
                    SurfaceName(endpoint.Surface),
                    products,
                    quotaGroups,
                    models,
                    null)
                {
                    ActiveModelId = activeModel?.Id,
                    ContextUsage = contextUsage
                };
                return (snapshot, endpoint, failures);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException)
            {
                failures.Add($"{SurfaceName(endpoint.Surface)}: {exception.Message}");
            }
        }

        return (null, null, failures);
    }

    private bool TryGetCachedEndpoints(
        out IReadOnlyList<LanguageServerEndpoint> endpoints,
        out IReadOnlyList<ProductStatus> products)
    {
        lock (_endpointCacheLock)
        {
            if (_cachedEndpoints.Count > 0 && _utcNowProvider() - _endpointsDiscoveredAt < _endpointCacheTtl)
            {
                endpoints = _cachedEndpoints;
                products = _cachedProducts;
                return true;
            }
        }

        endpoints = [];
        products = [];
        return false;
    }

    private void UpdateCachedEndpoints(
        IReadOnlyList<LanguageServerEndpoint> endpoints,
        IReadOnlyList<ProductStatus> products,
        bool refreshTimestamp)
    {
        lock (_endpointCacheLock)
        {
            _cachedEndpoints = endpoints;
            _cachedProducts = products;
            if (refreshTimestamp)
            {
                _endpointsDiscoveredAt = _utcNowProvider();
            }
        }
    }

    private void ClearEndpointCache()
    {
        lock (_endpointCacheLock)
        {
            _cachedEndpoints = [];
            _cachedProducts = [];
            _endpointsDiscoveredAt = DateTimeOffset.MinValue;
        }
    }

    private static IReadOnlyList<LanguageServerEndpoint> PromoteEndpoint(
        IReadOnlyList<LanguageServerEndpoint> endpoints,
        LanguageServerEndpoint preferred)
    {
        if (endpoints.Count <= 1 || endpoints[0] == preferred)
        {
            return endpoints;
        }

        var reordered = new List<LanguageServerEndpoint>(endpoints.Count) { preferred };
        foreach (var endpoint in endpoints)
        {
            if (endpoint != preferred)
            {
                reordered.Add(endpoint);
            }
        }

        return reordered;
    }

    private static ModelAvailability CreateObservedFallbackModel(string modelId)
    {
        var provider = modelId.Contains("claude", StringComparison.OrdinalIgnoreCase)
            ? "Anthropic"
            : modelId.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                ? "OpenAI"
                : modelId.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                    ? "Google"
                    : "Other";
        var displayName = FormatObservedModelDisplayName(modelId);
        return new ModelAvailability(modelId, displayName, provider, null, null);
    }

    private static string FormatObservedModelDisplayName(string modelId)
    {
        var tokens = modelId.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return modelId;
        }

        var parts = tokens.Select(token =>
            token.Equals("gpt", StringComparison.OrdinalIgnoreCase)
                ? "GPT"
                : char.ToUpperInvariant(token[0]) + token[1..].ToLowerInvariant()).ToArray();
        if (parts.Length >= 2 && parts[^1] is "Low" or "Medium" or "High" or "Thinking")
        {
            return $"{string.Join(' ', parts[..^1])} ({parts[^1]})";
        }

        return string.Join(' ', parts);
    }

    private static string SurfaceName(AntigravitySurface surface) => surface switch
    {
        AntigravitySurface.Desktop2 => "Antigravity 2.0",
        AntigravitySurface.Ide => "Antigravity IDE",
        AntigravitySurface.Cli => "Antigravity CLI",
        AntigravitySurface.VsCode => "Antigravity for VS Code",
        _ => "Antigravity"
    };

    private async Task TrySaveCacheAsync(TwinQuotaSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            await _cache.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task<ContextWindowUsage?> TryGetCurrentContextUsageAsync(
        LanguageServerEndpoint endpoint,
        string conversationId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _rpcClient.GetCurrentContextUsageAsync(endpoint, conversationId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }
}
