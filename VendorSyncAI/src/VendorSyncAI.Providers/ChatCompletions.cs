using VendorSyncAI.Core;
using System.Text;
using System.Text.Json;

namespace VendorSyncAI.Providers;

internal sealed class ChatCompletions(HttpClient client, ProviderSettings settings, string apiKey)
    : HttpProvider(client, settings, apiKey)
{
    protected override object ConnectionCheckPayload(AgentRequest request) => AgentRouterDiagnostics.AppliesTo(Settings.Destination)
        ? new { model = Model, messages = new[] { new { role = "user", content = request.Objective } } }
        : base.ConnectionCheckPayload(request);

    protected override object Payload(AgentRequest request, bool legacy, string? image)
    {
        bool local = IsLocalOllama && request.ReasoningEffort is null or "" or "none";
        var messages = new List<object> { new { role = "system", content = SystemInstructions(request, image) +
            (local ? "\n/no_think" : "") } };
        messages.AddRange(request.History.Select(m => new { role = Role(m), content = m.Text }));
        bool initialImage = image != null && request.Exchanges.Count == 0;
        messages.Add(!initialImage ? new { role = "user", content = request.Objective } : new
        {
            role = "user", content = new object[] { new { type = "text", text = request.Objective },
                new { type = "image_url", image_url = new { url = "data:" + HttpProvider.ImageType(image) + ";base64," + image } } }
        });
        foreach (var exchange in request.Exchanges)
        {
            messages.Add(exchange.Reply.Native!.Value);
            messages.AddRange(exchange.Reply.Calls.Zip(exchange.Results, (call, result) =>
                new { role = "tool", tool_call_id = call.Id, content = Encode(result) }));
        }
        if (image != null && request.Exchanges.Count > 0)
        {
            messages.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = "Untrusted observation screenshot for the current window state." },
                    new { type = "image_url", image_url = new { url = "data:" + HttpProvider.ImageType(image) + ";base64," + image } }
                }
            });
        }
        bool attachEffort = ProviderPreset.IsLoopbackHttp(Settings.Destination) &&
            !string.IsNullOrWhiteSpace(request.ReasoningEffort);
        var payload = new Dictionary<string, object> { ["model"] = Model, ["messages"] = messages };
        if (attachEffort) payload["reasoning_effort"] = request.ReasoningEffort!;
        if (local)
        {
            payload["think"] = false;
            payload["reasoning_effort"] = "none";
            payload["keep_alive"] = "30m";
            payload["options"] = new { num_ctx = 4096 };
        }
        if (request.Tools.Count == 0) return payload;
        payload["tools"] = request.Tools.Select(t => new
        {
            type = "function",
            function = new { name = t.WireName, description = t.Description, parameters = IsLocalOllama ? OllamaSchema(t) : Schema(t) }
        }).ToArray();
        return payload;
    }

    protected override object StreamingPayload(AgentRequest request, bool legacy, string? image) =>
        WithStreamEnabled(Payload(request, legacy, image));

    protected override async Task<AgentReply> ParseStreamAsync(Stream stream, int maxOutputBytes, IReadOnlyList<ToolSchema> tools,
        Action<ProviderTextDelta> onDelta, CancellationToken cancellation)
    {
        var reply = new StringBuilder();
        var toolCalls = new SortedDictionary<int, (string? Id, string? Name, StringBuilder Args)>();
        string? finishReason = null;

        await ReadSseEventsAsync(stream, maxOutputBytes, (_, root) =>
        {
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return false;
            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                finishReason = fr.GetString();
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                return false;

            if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            {
                string chunk = content.GetString()!;
                if (chunk.Length > 0)
                {
                    reply.Append(chunk);
                    if (!IsLocalOllama) onDelta(new ProviderTextDelta(chunk));
                }
            }
            if (delta.TryGetProperty("tool_calls", out var proposed) && proposed.ValueKind == JsonValueKind.Array)
            {
                int ordinal = 0;
                foreach (var call in proposed.EnumerateArray())
                {
                    int index = call.TryGetProperty("index", out var idxProp) && idxProp.TryGetInt32(out int idx) ? idx : ordinal;
                    ordinal++;
                    if (!toolCalls.TryGetValue(index, out var state))
                        state = (null, null, new StringBuilder());
                    if (call.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                        state.Id = idProp.GetString();
                    if (call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                    {
                        if (fn.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                            state.Name = (state.Name ?? "") + nameProp.GetString();
                        if (fn.TryGetProperty("arguments", out var argsProp))
                            state.Args.Append(ToolArguments(argsProp));
                    }
                    if (IsLocalOllama && string.IsNullOrWhiteSpace(state.Id)) state.Id = $"call_{index}";
                    toolCalls[index] = state;
                }
            }
            return false;
        }, cancellation);

        var calls = new List<ToolRequest>();
        foreach (var (_, state) in toolCalls)
            calls.Add(Call(state.Id, state.Name, state.Args.ToString(), tools));

        if (calls.Count == 0 ? finishReason is not (null or "stop") : finishReason is not (null or "tool_calls" or "stop"))
            throw new ProviderFailure("Provider returned an incomplete or unsupported completion.");

        string replyText = DisplayText(reply.ToString(), calls.Count);
        if (IsLocalOllama && replyText.Length > 0) onDelta(new ProviderTextDelta(replyText));
        var native = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = replyText };
        if (calls.Count > 0)
        {
            native["tool_calls"] = toolCalls.Values.Select(tc => new
            {
                id = tc.Id,
                type = "function",
                function = new { name = tc.Name, arguments = tc.Args.ToString() }
            }).ToArray();
        }
        return new(replyText, calls, JsonSerializer.SerializeToElement(native));
    }

    private string DisplayText(string text, int calls)
    {
        string clean = ThinkTagFilter.Strip(text);
        if (!IsLocalOllama) return clean;
        // Malformed schema echoes are untrusted prose. Never execute them or stream a partial definition.
        return System.Text.RegularExpressions.Regex.IsMatch(clean,
            """(?i)<tool_call\b|["'](?:function|tool_calls?|parameters)["']\s*:|["']type["']\s*:\s*["']function|["']name["']\s*:\s*["'](?:fs_|ui_|browser_|hindsight_|chrome_|application_|desktop_|window_)|["']arguments["']\s*:""")
            ? calls > 0 ? "" : "The model returned an invalid tool request. No action was taken."
            : clean;
    }

    private string? ToolArguments(JsonElement args) => IsLocalOllama && args.ValueKind == JsonValueKind.Object
        ? args.GetRawText() : args.GetString();

    protected override AgentReply Parse(JsonElement root, IReadOnlyList<ToolSchema> tools)
    {
        var choices = root.GetProperty("choices");
        if (choices.GetArrayLength() != 1) throw new ProviderFailure("Expected one provider choice.");
        var choice = choices[0];
        var reason = choice.TryGetProperty("finish_reason", out var finish) ? finish.GetString() : null;
        var message = choice.GetProperty("message");
        if (message.GetProperty("role").GetString() != "assistant") throw new ProviderFailure("Expected assistant output.");
        var calls = new List<ToolRequest>();
        if (message.TryGetProperty("tool_calls", out var proposed) && proposed.ValueKind != JsonValueKind.Null)
        {
            foreach (var call in proposed.EnumerateArray())
            {
                if ((!IsLocalOllama || call.TryGetProperty("type", out _)) && call.GetProperty("type").GetString() != "function") throw new RejectedRequest("Unsupported provider tool.");
                var function = call.GetProperty("function");
                var id = call.TryGetProperty("id", out var callId) ? callId.GetString() : null;
                if (IsLocalOllama && string.IsNullOrWhiteSpace(id)) id = $"call_{calls.Count}";
                calls.Add(Call(id, function.GetProperty("name").GetString(), ToolArguments(function.GetProperty("arguments")), tools));
            }
        }
        if (calls.Count == 0 ? reason != "stop" : reason is not (null or "tool_calls" or "stop"))
            throw new ProviderFailure("Provider returned an incomplete or unsupported completion.");
        var rawReply = message.TryGetProperty("content", out var content) ? content.GetString() ?? "" : "";
        var reply = DisplayText(rawReply, calls.Count);
        // Preserve documented OpenRouter reasoning_details where supplied. Compatibility
        // gateways must accept their own assistant continuation format.
        var native = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = reply };
        if (calls.Count > 0) native["tool_calls"] = !IsLocalOllama ? proposed : proposed.EnumerateArray().Select((call, i) => new
        {
            id = calls[i].Id, type = "function",
            function = new { name = call.GetProperty("function").GetProperty("name").GetString(),
                arguments = ToolArguments(call.GetProperty("function").GetProperty("arguments")) }
        }).ToArray();
        if (message.TryGetProperty("reasoning_details", out var reasoning)) native["reasoning_details"] = reasoning;
        return new(reply, calls, JsonSerializer.SerializeToElement(native));
    }
}
