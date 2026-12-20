using System.Net;
using System.Text;
using System.Text.Json;
using VendorSyncAI.Core;
using VendorSyncAI.Providers;

namespace VendorSyncAI.Tests;

public sealed class OllamaProviderTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            => send(request, cancellation);
    }

    private static HttpResponseMessage JsonReply(string body, HttpStatusCode status = HttpStatusCode.OK, string mediaType = "application/json")
        => new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    [Fact]
    public void OllamaPresetDefaultsAndLoopbackValidation()
    {
        var preset = ProviderPreset.For(ProviderKind.Ollama);
        Assert.Equal("Ollama (Local)", preset.Name);
        Assert.Equal("http://localhost:11434/v1", preset.BaseUrl);
        Assert.Equal(ApiProtocol.ChatCompletions, preset.Protocol);
        Assert.Equal("qwen3:8b", preset.Model);
        Assert.Equal("qwen3:8b", ProviderPreset.DesktopDefaultModel(ProviderKind.Ollama));
        Assert.True(ProviderPreset.IsSupported(ProviderKind.Ollama));

        var cfg = ProviderConfiguration.From(preset.Name, "http://127.0.0.1:11434/v1", "qwen3:8b", 30, ApiProtocol.ChatCompletions);
        Assert.Equal("http://127.0.0.1:11434/v1/chat/completions", cfg.Destination.AbsoluteUri);

        Assert.Throws<ArgumentException>(() =>
            ProviderConfiguration.From("Remote", "http://provider.invalid/v1", "qwen3:8b", 30, ApiProtocol.ChatCompletions));

        Assert.True(SessionCredential.IsPlaceholderCredential("ollama"));
        Assert.False(SessionCredential.IsPlaceholderCredential("sk-real-secret"));
        using var cred = new SessionCredential(cfg, "ollama");
        Assert.False(cred.MatchesContent("ollama is running locally"));
    }

    [Fact]
    public async Task OllamaCatalogParsesApiTagsAndVisionCapability()
    {
        Assert.Equal("http://localhost:11434/api/tags", ModelCatalog.GetDestination(ProviderKind.Ollama));
        Assert.Equal("http://127.0.0.1:11434/api/tags", ModelCatalog.GetDestination(ProviderKind.Ollama, "http://127.0.0.1:11434/v1"));
        Assert.False(ModelCatalog.SupportsImageByDefault(ProviderKind.Ollama, "qwen3:8b"));
        Assert.True(ModelCatalog.SupportsImageByDefault(ProviderKind.Ollama, "qwen3-vl:8b"));

        var models = await ModelCatalog.ListAsync(ProviderKind.Ollama, "", 10, default, new Handler((req, _) =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("http://localhost:11434/api/tags", req.RequestUri!.AbsoluteUri);
            Assert.Null(req.Headers.Authorization);
            return Task.FromResult(JsonReply("""
                {"models":[{"name":"qwen3:8b","size":5225388164},{"name":"ollama-helper:latest","size":123}]}
                """));
        }));

        Assert.Equal(["ollama-helper:latest", "qwen3:8b"], models.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task OllamaChatCompletionsStripsThinkAndPassesReasoningEffort()
    {
        var cfg = ProviderConfiguration.From("Ollama (Local)", "http://localhost:11434/v1", "qwen3:8b", 30, ApiProtocol.ChatCompletions);
        using var cred = new SessionCredential(cfg, "ollama");
        using var conn = new ProviderConnection(cfg, cred, new Handler(async (req, ct) =>
        {
            Assert.Equal("http://localhost:11434/v1/chat/completions", req.RequestUri!.AbsoluteUri);
            string body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("none", doc.RootElement.GetProperty("reasoning_effort").GetString());
            return JsonReply("""
                {"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"<think>internal reasoning</think>\n\n{\"name\":\"VayuCloud\"}"}}]}
                """);
        }));

        var reply = await conn.ContinueAsync(
            new AgentRequest("Extract ollama details", [], [], [], 32_768, 4096) { ReasoningEffort = "none" },
            default);
        Assert.Equal("{\"name\":\"VayuCloud\"}", reply.Text);
    }

    [Fact]
    public async Task OllamaFunctionArgumentsCanBeObjectsAndSchemaEchoNeverStreams()
    {
        var cfg = ProviderConfiguration.From("Ollama (Local)", "http://localhost:11434/v1", "qwen3:8b", 30, ApiProtocol.ChatCompletions);
        using var cred = new SessionCredential(cfg, "ollama");
        var turn = new AgentRequest("list", [], [new ToolSchema("fs.list", "fs_list", "List files", """{"type":"object"}""")], [], 32768, 4096);
        int n = 0;
        using var conn = new ProviderConnection(cfg, cred, new Handler(async (req, ct) =>
        {
            using var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            var schema = doc.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters");
            Assert.Equal(JsonValueKind.Object, schema.GetProperty("properties").ValueKind);
            if (++n == 1) return JsonReply("""
                {"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"function":{"name":"fs_list","arguments":{"path":"."}}}]}}]}
                """);
            return JsonReply("""
                data: {"choices":[{"delta":{"content":"{\"type\": \"fun"}}]}

                data: {"choices":[{"delta":{"content":"ction\", \"function\": {fs_list"}}]}

                data: [DONE]

                """ + "\n", mediaType: "text/event-stream");
        }));
        var call = Assert.Single((await conn.ContinueAsync(turn, default)).Calls);
        Assert.Equal("fs.list", call.Name);
        Assert.Equal("""{"path":"."}""", call.Arguments);
        var deltas = new List<string>();
        var reply = await conn.ContinueStreamingAsync(turn, delta => deltas.Add(delta.TextDelta), default);
        Assert.DoesNotContain("fs_list", reply.Text);
        Assert.DoesNotContain("{", string.Concat(deltas));
        Assert.Empty(reply.Calls);
    }

    [Fact]
    public async Task ColdOllamaRetriesOnceAndSendsInteractiveDefaults()
    {
        var cfg = ProviderConfiguration.From("Ollama (Local)", "http://localhost:11434/v1", "qwen3:8b", 30, ApiProtocol.ChatCompletions);
        using var cred = new SessionCredential(cfg, "ollama");
        int requests = 0;
        using var conn = new ProviderConnection(cfg, cred, new Handler(async (req, ct) =>
        {
            using var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            Assert.False(doc.RootElement.GetProperty("think").GetBoolean());
            Assert.Equal("none", doc.RootElement.GetProperty("reasoning_effort").GetString());
            Assert.Equal(4096, doc.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
            Assert.Equal("30m", doc.RootElement.GetProperty("keep_alive").GetString());
            if (++requests == 1) return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
            return JsonReply("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"Ready."}}]}""");
        }));
        var reply = await conn.ContinueAsync(new AgentRequest("Say ready", [], [], [], 32768, 4096), default);
        Assert.Equal("Ready.", reply.Text);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OllamaStreamingStripsThinkBlocksFromFinalReply()
    {
        var cfg = ProviderConfiguration.From("Ollama (Local)", "http://localhost:11434/v1", "qwen3:8b", 30, ApiProtocol.ChatCompletions);
        using var cred = new SessionCredential(cfg, "ollama");
        string sse = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"content\":\"<think>step\"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"</think>\\n\\nReady.\"},\"finish_reason\":\"stop\"}]}",
            "",
            "data: [DONE]",
            ""
        ]);

        using var conn = new ProviderConnection(cfg, cred, new Handler((_, _) =>
            Task.FromResult(JsonReply(sse, mediaType: "text/event-stream"))));

        var deltas = new List<string>();
        var reply = await conn.ContinueStreamingAsync(
            new AgentRequest("Say ready", [], [], [], 32_768, 4096),
            d => deltas.Add(d.TextDelta),
            default);
        Assert.Equal("Ready.", reply.Text);
        Assert.NotEmpty(deltas);
    }
}
