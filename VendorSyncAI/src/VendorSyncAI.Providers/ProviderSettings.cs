using VendorSyncAI.Core;
namespace VendorSyncAI.Providers;

public enum ApiProtocol { ChatCompletions, Responses, Gemini, AnthropicMessages }
// These numeric values are persisted in the local profile and credential binding.
public enum ProviderKind { Gemini = 0, OpenAI = 1, LegacyAgentRouter = 2, Custom = 3, Anthropic = 4, OpenRouter = 5, Grok = 6, Ollama = 7 }

public sealed record ProviderChoice(ProviderKind Kind, string Label);

public sealed record ProviderPreset(string Name, string BaseUrl, ApiProtocol Protocol, string Model = "")
{
    public const string OllamaDefaultBaseUrl = "http://localhost:11434/v1";
    public const string OllamaDefaultModel = "qwen3:8b";
    public const string OllamaPlaceholderKey = "ollama";

    public static IReadOnlyList<ProviderChoice> Choices { get; } = Array.AsReadOnly<ProviderChoice>([
        new(ProviderKind.OpenAI, "OpenAI"),
        new(ProviderKind.Anthropic, "Anthropic (Claude)"),
        new(ProviderKind.Gemini, "Google Gemini")]);

    public static IReadOnlyList<ProviderChoice> DesktopChoices { get; } = Array.AsReadOnly<ProviderChoice>([
        new(ProviderKind.Ollama, "Ollama (Local)"),
        new(ProviderKind.Gemini, "Google Gemini"),
        new(ProviderKind.Grok, "Grok (xAI)"),
        new(ProviderKind.OpenAI, "OpenAI"),
        new(ProviderKind.Anthropic, "Anthropic (Claude)")]);

    public static bool IsSupported(ProviderKind kind) =>
        kind is ProviderKind.Ollama or ProviderKind.OpenAI or ProviderKind.Anthropic or ProviderKind.Gemini or ProviderKind.Grok;

    public static bool IsLoopbackHttp(Uri uri) =>
        uri.IsAbsoluteUri && uri.IsLoopback && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static string NormalizeOllamaBaseUrl(string? rawBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(rawBaseUrl))
            return OllamaDefaultBaseUrl;
        string trimmed = rawBaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !IsLoopbackHttp(uri) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\'))
            return OllamaDefaultBaseUrl;
        if (string.IsNullOrEmpty(uri.AbsolutePath.Trim('/')))
            return trimmed + "/v1";
        return trimmed;
    }

    public static ProviderPreset Select(string choice) =>
        int.TryParse(choice, out int number) && number >= 1 && number <= Choices.Count
            ? For(Choices[number - 1].Kind)
            : throw new ArgumentException("Select a supported provider.");

    public static ProviderPreset For(ProviderKind kind) => kind switch
    {
        ProviderKind.Ollama => new("Ollama (Local)", OllamaDefaultBaseUrl, ApiProtocol.ChatCompletions, OllamaDefaultModel),
        ProviderKind.Gemini => new("Google Gemini", "https://generativelanguage.googleapis.com/v1beta", ApiProtocol.Gemini, "gemini-3.1-flash-lite"),
        ProviderKind.Grok => new("Grok (xAI)", "https://api.x.ai/v1", ApiProtocol.ChatCompletions, "grok-3-mini"),
        ProviderKind.OpenAI => new("OpenAI", "https://api.openai.com/v1", ApiProtocol.Responses),
        ProviderKind.Anthropic => new("Anthropic Claude API", "https://api.anthropic.com/v1", ApiProtocol.AnthropicMessages),
        _ => throw new ArgumentException("Select a supported provider.")
    };

    public static string DesktopDefaultModel(ProviderKind kind) => kind switch
    {
        ProviderKind.Ollama => OllamaDefaultModel,
        ProviderKind.Gemini => "gemini-2.5-flash",
        ProviderKind.Grok => "grok-3-mini",
        ProviderKind.OpenAI => "gpt-4.1-mini",
        ProviderKind.Anthropic => "claude-sonnet-4-20250514",
        _ => ""
    };

    public static IReadOnlyList<ApiProtocol> Protocols(ProviderKind kind) =>
        kind == ProviderKind.OpenAI ? [ApiProtocol.Responses, ApiProtocol.ChatCompletions] : [For(kind).Protocol];
}

internal sealed record ProviderSettings(string Name, Uri Destination, string Model, TimeSpan Timeout, ApiProtocol Protocol)
{
    public const int DefaultSeconds = ProviderConfiguration.DefaultSeconds;
    internal bool NativeFunctions { get; init; } = true;
    internal ImageRoute? VisionRoute { get; init; }
    internal int? AnthropicMaxTokens { get; init; }
    internal string? GeminiThinkingLevel { get; init; }

    public static ProviderSettings From(string name, string baseUrl, string model, int seconds,
        ApiProtocol protocol = ApiProtocol.ChatCompletions)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(model) || seconds is < 1 or > 120
            || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (protocol == ApiProtocol.ChatCompletions && ProviderPreset.IsLoopbackHttp(uri)))
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || baseUrl.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')
            || name.Length > 120 || name.Any(char.IsControl) || model.Length > 256 || model.Any(char.IsControl))
            throw new ArgumentException("Supply a provider, exact model, HTTPS (or loopback Ollama) base URL without credentials, query or fragment, and a timeout of 1-120 seconds.");

        if (protocol == ApiProtocol.Gemini && (model is "." or ".." ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
            throw new ArgumentException("Enter a bare Gemini model identifier.");
        if (protocol is ApiProtocol.ChatCompletions or ApiProtocol.Responses && AgentRouterDiagnostics.IsHost(uri) &&
            uri.AbsolutePath.TrimEnd('/') is "" or "/v1/chat/completions" or "/v1/responses")
            throw new ArgumentException("Enter the Agent Router HTTPS base URL ending in /v1. VendorSync AI adds the protocol path.");
        var route = protocol switch
        {
            ApiProtocol.ChatCompletions => "/chat/completions",
            ApiProtocol.Responses => "/responses",
            ApiProtocol.Gemini => $"/models/{model}:generateContent",
            ApiProtocol.AnthropicMessages => "/messages",
            _ => throw new ArgumentException("Unsupported API protocol.")
        };
        return new(name, new Uri(uri.AbsoluteUri.TrimEnd('/') + route), model, TimeSpan.FromSeconds(seconds), protocol);
    }
}
