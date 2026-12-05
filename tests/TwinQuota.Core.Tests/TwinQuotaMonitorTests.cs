using System.Net;
using TwinQuota.Core;

namespace TwinQuota.Core.Tests;

public sealed class TwinQuotaMonitorTests
{
    private const string QuotaSummaryResponse = """
        {
          "response": {
            "groups": [
              {
                "displayName": "Gemini",
                "buckets": [
                  {
                    "bucketId": "5h",
                    "displayName": "5 hours",
                    "window": "5h",
                    "remainingFraction": 0.75
                  }
                ]
              }
            ]
          }
        }
        """;

    private const string AvailableModelsResponse = """
        {
          "response": {
            "defaultAgentModelId": "gemini-4-neon-medium",
            "models": {
              "gemini-4-neon-medium": {
                "displayName": "Gemini 4 Neon (Medium)",
                "modelProvider": "MODEL_PROVIDER_GOOGLE",
                "maxTokens": 1000000
              }
            }
          }
        }
        """;

    [Fact]
    public async Task ReusesCachedEndpointWithinTtlAndRediscoversAfterExpiry()
    {
        var directory = Path.Combine(Path.GetTempPath(), "TwinQuotaTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var discoveryCount = 0;
            var now = new DateTimeOffset(2026, 12, 5, 1, 0, 0, TimeSpan.Zero);
            var discovery = new LanguageServerEndpointDiscovery(
                roamingAppData: directory,
                userProfile: directory,
                processReader: _ =>
                {
                    discoveryCount++;
                    return Task.FromResult(
                        "[{\"ProcessId\":100,\"CommandLine\":\"agy.exe --hub --hub-port=54321 --csrf_token secret-1 --app_data_dir antigravity\"}]");
                });
            var rpcClient = new AntigravityRpcClient(new HttpClient(new StubHandler(request =>
                CreateRpcResponse(request.RequestUri!.AbsolutePath))));
            var monitor = new TwinQuotaMonitor(
                discovery,
                new AntigravityInstallationDetector(directory, directory, directory),
                rpcClient,
                cache: new SnapshotCache(Path.Combine(directory, "snapshot.json")),
                activeModelStore: new ActiveModelObservationStore(Path.Combine(directory, "active-model.json")),
                endpointCacheTtl: TimeSpan.FromSeconds(60),
                utcNowProvider: () => now);

            var first = await monitor.RefreshAsync();
            now = now.AddSeconds(10);
            var second = await monitor.RefreshAsync();
            now = now.AddSeconds(55);
            var third = await monitor.RefreshAsync();

            Assert.True(first.IsLive);
            Assert.True(second.IsLive);
            Assert.True(third.IsLive);
            Assert.Equal(2, discoveryCount);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task InvalidatesCachedEndpointAndRediscoversImmediatelyOnRpcFailure()
    {
        var directory = Path.Combine(Path.GetTempPath(), "TwinQuotaTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var discoveryCount = 0;
            var activePort = 54321;
            var discovery = new LanguageServerEndpointDiscovery(
                roamingAppData: directory,
                userProfile: directory,
                processReader: _ =>
                {
                    discoveryCount++;
                    return Task.FromResult(
                        $"[{{ \"ProcessId\": 100, \"CommandLine\": \"agy.exe --hub --hub-port={activePort} --csrf_token secret-{discoveryCount} --app_data_dir antigravity\" }}]");
                });
            var rpcClient = new AntigravityRpcClient(new HttpClient(new StubHandler(request =>
            {
                if (request.RequestUri!.Port != activePort)
                {
                    throw new HttpRequestException("Connection refused");
                }

                return CreateRpcResponse(request.RequestUri.AbsolutePath);
            })));
            var monitor = new TwinQuotaMonitor(
                discovery,
                new AntigravityInstallationDetector(directory, directory, directory),
                rpcClient,
                cache: new SnapshotCache(Path.Combine(directory, "snapshot.json")),
                activeModelStore: new ActiveModelObservationStore(Path.Combine(directory, "active-model.json")),
                endpointCacheTtl: TimeSpan.FromSeconds(60));

            var first = await monitor.RefreshAsync();
            activePort = 54322;
            var second = await monitor.RefreshAsync();

            Assert.True(first.IsLive);
            Assert.True(second.IsLive);
            Assert.Equal(2, discoveryCount);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ReturnsLiveSnapshotEvenWhenCacheSaveFails()
    {
        var directory = Path.Combine(Path.GetTempPath(), "TwinQuotaTests", Guid.NewGuid().ToString("N"));
        var blockedCachePath = Path.Combine(directory, "snapshot.json");
        Directory.CreateDirectory(blockedCachePath);
        try
        {
            var discovery = new LanguageServerEndpointDiscovery(
                roamingAppData: directory,
                userProfile: directory,
                processReader: _ => Task.FromResult(
                    "[{\"ProcessId\":100,\"CommandLine\":\"agy.exe --hub --hub-port=54321 --csrf_token secret-1 --app_data_dir antigravity\"}]"));
            var rpcClient = new AntigravityRpcClient(new HttpClient(new StubHandler(request =>
                CreateRpcResponse(request.RequestUri!.AbsolutePath))));
            var monitor = new TwinQuotaMonitor(
                discovery,
                new AntigravityInstallationDetector(directory, directory, directory),
                rpcClient,
                cache: new SnapshotCache(blockedCachePath),
                activeModelStore: new ActiveModelObservationStore(Path.Combine(directory, "active-model.json")));

            var snapshot = await monitor.RefreshAsync();

            Assert.True(snapshot.IsLive);
            Assert.Equal("gemini-4-neon-medium", snapshot.ActiveModelId);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static HttpResponseMessage CreateRpcResponse(string path) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                path.EndsWith("/RetrieveUserQuotaSummary", StringComparison.Ordinal)
                    ? QuotaSummaryResponse
                    : AvailableModelsResponse)
        };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responseFactory(request));
    }
}
