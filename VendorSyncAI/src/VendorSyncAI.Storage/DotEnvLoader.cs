using System.Text;
using VendorSyncAI.Providers;

namespace VendorSyncAI.Storage;

public sealed record HindsightConfig(
    string ApiKey,
    string ApiUrl,
    string BankId,
    string? EnvFilePath,
    string? OpenAiApiKey = null,
    string? AnthropicApiKey = null,
    string? GeminiApiKey = null,
    string? GrokApiKey = null,
    string? DefaultModel = null,
    string? OllamaBaseUrl = null,
    string? OllamaModel = null)
{
    public override string ToString() => "Hindsight configuration [redacted]";
    public bool IsCloudConfigured => !string.IsNullOrWhiteSpace(ApiKey) &&
        Uri.TryCreate(ApiUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    public string MaskedApiKey => string.IsNullOrWhiteSpace(ApiKey)
        ? "Not set"
        : "••••";
}

public static class DotEnvLoader
{
    public static HindsightConfig Load(string? explicitRoot = null)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? envPath = FindEnvFile(explicitRoot);
        if (envPath != null)
        {
            foreach (var rawLine in File.ReadAllLines(envPath, Encoding.UTF8))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
                    line = line[7..].TrimStart();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim();
                string value = line[(eq + 1)..].Trim();
                if (value.Length >= 2 &&
                    ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                {
                    value = value[1..^1];
                }
                values[key] = value;
            }
        }

        string Get(string name, string fallback = "")
        {
            if (values.TryGetValue(name, out var fileVal) && !string.IsNullOrWhiteSpace(fileVal))
                return fileVal.Trim();
            var envVal = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(envVal) ? fallback : envVal.Trim();
        }

        string url = Get("HINDSIGHT_API_URL", "https://api.hindsight.ai").TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            url = "https://api.hindsight.ai";

        string bankId = Get("HINDSIGHT_BANK_ID", "vendorsync-org-bank");
        if (string.IsNullOrWhiteSpace(bankId)) bankId = "vendorsync-org-bank";

        string grokKey = Get("GROK_API_KEY") is { Length: > 0 } g ? g : Get("XAI_API_KEY");
        string ollamaBaseUrl = ProviderPreset.NormalizeOllamaBaseUrl(Get("OLLAMA_BASE_URL"));
        string ollamaModel = NullIfEmpty(Get("OLLAMA_MODEL")) ?? ProviderPreset.OllamaDefaultModel;

        return new HindsightConfig(
            ApiKey: Get("HINDSIGHT_API_KEY"),
            ApiUrl: url,
            BankId: bankId,
            EnvFilePath: envPath,
            OpenAiApiKey: NullIfEmpty(Get("OPENAI_API_KEY")),
            AnthropicApiKey: NullIfEmpty(Get("ANTHROPIC_API_KEY")),
            GeminiApiKey: NullIfEmpty(Get("GEMINI_API_KEY")),
            GrokApiKey: NullIfEmpty(grokKey),
            DefaultModel: NullIfEmpty(Get("VENDORSYNC_MODEL") is { Length: > 0 } m ? m : Get("CHATGPT_MODEL")),
            OllamaBaseUrl: ollamaBaseUrl,
            OllamaModel: ollamaModel);
    }

    public static string? FindEnvFile(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            string direct = Path.Combine(Path.GetFullPath(explicitRoot), ".env");
            if (File.Exists(direct) && !IsReparse(direct)) return direct;
            return null;
        }

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            var dir = new DirectoryInfo(Path.GetFullPath(start));
            for (int depth = 0; dir != null && depth < 8; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, ".env");
                if (File.Exists(candidate) && !IsReparse(candidate))
                    return candidate;
                if (File.Exists(Path.Combine(dir.FullName, "VendorSyncAI.slnx")))
                    break;
            }
        }
        return null;
    }

    private static bool IsReparse(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
