using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GpuSuite.App.ViewModels;
using GpuSuite.Core.Config;
using GpuSuite.Core.Diagnostics;
using GpuSuite.Core.Remote;
using GpuSuite.Engine.Automation;
using GpuSuite.Engine.Vision;
using Xunit;

namespace GpuSuite.Tests;

public sealed class SettingsVisionModelTests
{
    [Fact]
    public void ProbeStatusChecksTheEditedCustomAiModelInsteadOfTheOldDefault()
    {
        var status = new Gx10Status
        {
            Reachable = true,
            Version = "test",
            Models = [new Gx10Model { Name = "qwen2.5vl:7b" }]
        };

        string result = SettingsViewModel.DescribeReachableStatus(status, "gemma3:12b");

        Assert.Contains("'gemma3:12b' NOT pulled", result);
        Assert.DoesNotContain("'qwen2.5vl:7b' present", result);
    }

    [Fact]
    public void SettingsViewExposesTheModelUsedByTheCustomAiProbe()
    {
        string root = RepoRoot();
        string xaml = File.ReadAllText(Path.Combine(root, "src", "GpuSuite.App", "Views", "SettingsView.xaml"));

        Assert.Contains("Config.NavSupervisorVisionModel", xaml);
        Assert.Contains("CUSTOM AI VISION MODEL", xaml);
        Assert.Contains("These separate custom-local fields are used only by the Custom local Ollama option", xaml);
    }

    [Fact]
    public void SettingsViewExposesClusterSelectionAndRelayFields()
    {
        string xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "GpuSuite.App", "Views", "SettingsView.xaml"));
        Assert.Contains("IsComputeCluster", xaml);
        Assert.Contains("Config.ClusterVisionEndpoint", xaml);
        Assert.Contains("Config.ClusterVisionModel", xaml);
    }

    private static string RepoRoot()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "GpuTestSuite.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}

// The key is injected, so a developer's saved cluster credential is never read or sent to the test relay.
public sealed class ClusterVisionTests
{
    private readonly string _testKey = $"loopback-test-{Guid.NewGuid():N}";

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task ResolveBackendRequiresAuthenticatedHttp200(HttpStatusCode status)
    {
        bool acceptedKey = status != HttpStatusCode.Unauthorized;
        using var relay = new LoopbackRelay(acceptedKey ? _testKey : "different-test-key");
        using var log = new RunLogger(null, echoToConsole: false);
        var cfg = ClusterConfig(relay.Endpoint + "///");
        var health = relay.ReplyAsync(acceptedKey ? status : HttpStatusCode.OK);

        var backend = VisionNavSupervisor.ResolveBackend(cfg, log, () => _testKey);

        var request = await health;
        Assert.Equal("GET", request.Method);
        Assert.Equal("/health", request.Path);
        Assert.Equal(acceptedKey, request.Authorized);
        Assert.All(log.Timeline, entry => Assert.DoesNotContain(_testKey, entry.Message));
        if (status == HttpStatusCode.OK)
        {
            Assert.Equal(VisionNavSupervisor.VisionComputeSource.Cluster, backend.Source);
            Assert.Equal(VisionNavSupervisor.VisionApiProvider.OpenAi, backend.Provider);
            Assert.Equal(relay.Endpoint + "/v1", backend.Endpoint);
            Assert.Equal("cluster-qwen4-35b-a3b", backend.Model);
            Assert.Equal("none", backend.Effort);
            Assert.True(backend.Gpu);
        }
        else
        {
            AssertLocalFallback(backend, log);
        }
    }

    [Theory]
    [InlineData(false, "http://relay.example:19980")]
    [InlineData(true, "")]
    [InlineData(true, "invalid-relay-url")]
    public void ResolveBackendFallsBackWithoutUsableRelayConfiguration(bool hasKey, string endpoint)
    {
        using var log = new RunLogger(null, echoToConsole: false);

        var backend = VisionNavSupervisor.ResolveBackend(ClusterConfig(endpoint), log, () => hasKey ? _testKey : null);

        AssertLocalFallback(backend, log);
        if (!hasKey) Assert.Contains(log.Timeline, entry => entry.Message.Contains("bearer key is missing"));
        Assert.All(log.Timeline, entry => Assert.DoesNotContain(_testKey, entry.Message));
    }

    [Fact]
    public async Task AutoDoesNotProbeTheConfiguredCluster()
    {
        using var relay = new LoopbackRelay(_testKey);
        using var log = new RunLogger(null, echoToConsole: false);
        var cfg = ClusterConfig(relay.Endpoint);
        cfg.VisionCompute = "auto";
        cfg.Gx10Endpoint = relay.Endpoint;
        var ollama = relay.ReplyAsync(HttpStatusCode.OK, requireBearer: false);

        var backend = VisionNavSupervisor.ResolveBackend(cfg, log, () => throw new InvalidOperationException("auto read the cluster key"));

        Assert.Equal(VisionNavSupervisor.VisionComputeSource.Gx10, backend.Source);
        var request = await ollama;
        Assert.Equal("/api/version", request.Path);
        Assert.False(request.Authorized);
    }

    [Fact]
    public async Task ClusterSendsOneImageWithThinkingDisabledAndKeepsKeyOutOfLogs()
    {
        using var relay = new LoopbackRelay(_testKey);
        using var log = new RunLogger(null, echoToConsole: false);
        var cfg = ClusterConfig(relay.Endpoint);
        cfg.ClusterVisionModel = " ";
        cfg.NavSupervisorVisionModel = "fallback-vision-model";
        var health = relay.ReplyAsync(HttpStatusCode.OK);
        var backend = VisionNavSupervisor.ResolveBackend(cfg, log, () => _testKey);
        Assert.True((await health).Authorized);
        Assert.Equal(cfg.NavSupervisorVisionModel, backend.Model);
        var grabber = new CaptureCardGrabber(null, "", log);
        var supervisor = new VisionNavSupervisor(backend, grabber, 800, log);
        var completion = relay.ReplyAsync(HttpStatusCode.OK, answer: $"DONE {_testKey}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        string? decision = await supervisor.RequestDecisionAsync("Find the menu", "AQID", timeout.Token);
        var request = await completion;
        await supervisor.UnloadAsync(timeout.Token);

        Assert.Equal("DONE [redacted]", decision);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1/chat/completions", request.Path);
        Assert.True(request.Authorized);
        Assert.DoesNotContain(_testKey, request.Body);
        using var doc = JsonDocument.Parse(request.Body);
        var body = doc.RootElement;
        Assert.Equal("fallback-vision-model", body.GetProperty("model").GetString());
        Assert.Equal(32, body.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0.1, body.GetProperty("temperature").GetDouble());
        Assert.Equal("none", body.GetProperty("reasoning_effort").GetString());
        Assert.False(body.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        var message = Assert.Single(body.GetProperty("messages").EnumerateArray());
        var parts = message.GetProperty("content");
        Assert.Equal(2, parts.GetArrayLength());
        Assert.Equal("text", parts[0].GetProperty("type").GetString());
        Assert.Equal("Find the menu", parts[0].GetProperty("text").GetString());
        Assert.Equal("image_url", parts[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQID", parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Contains(log.Timeline, entry => entry.Message.Contains("no local model to unload"));
        Assert.All(log.Timeline, entry => Assert.DoesNotContain(_testKey, entry.Message));
    }

    private static SuiteConfig ClusterConfig(string endpoint) => new()
    {
        VisionCompute = "cluster",
        ClusterVisionEndpoint = endpoint,
        NavSupervisorVisionGpu = "off",
        NavSupervisorRemoteFallbackEndpoint = ""
    };

    private static void AssertLocalFallback(VisionNavSupervisor.VisionBackend backend, RunLogger log)
    {
        Assert.Equal(VisionNavSupervisor.VisionComputeSource.LocalCpu, backend.Source);
        Assert.Equal(VisionNavSupervisor.VisionApiProvider.Ollama, backend.Provider);
        Assert.Null(backend.ApiKey);
        Assert.Contains(log.Timeline, entry => entry.Level == LogLevel.Warn && entry.Message.Contains("falling back safely"));
    }

    private sealed record RelayRequest(string Method, string Path, bool Authorized, string Body);

    private sealed class LoopbackRelay : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _key;
        public string Endpoint { get; }

        public LoopbackRelay(string key)
        {
            _key = key;
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            Endpoint = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Endpoint + "/");
            _listener.Start();
        }

        public async Task<RelayRequest> ReplyAsync(HttpStatusCode status, string? answer = null, bool requireBearer = true)
        {
            var context = await _listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            try
            {
                var request = context.Request;
                bool authorized = request.Headers["Authorization"] == $"Bearer {_key}";
                using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
                string body = await reader.ReadToEndAsync().ConfigureAwait(false);
                var response = context.Response;
                response.StatusCode = (int)(authorized || !requireBearer ? status : HttpStatusCode.Unauthorized);
                if (answer is not null)
                {
                    string json = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer } } } });
                    byte[] bytes = Encoding.UTF8.GetBytes(json);
                    response.ContentType = "application/json";
                    response.ContentLength64 = bytes.Length;
                    await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                }
                else
                {
                    response.ContentLength64 = 0;
                }
                return new(request.HttpMethod, request.RawUrl ?? "", authorized, body);
            }
            finally
            {
                context.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
