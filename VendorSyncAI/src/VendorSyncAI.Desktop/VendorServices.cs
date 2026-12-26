using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VendorSyncAI.Desktop;

internal sealed record VendorKeys(string Hindsight = "", string Url = "https://api.hindsight.ai",
    string Bank = "vendorsync-org-bank", string Provider = "local", string Model = "qwen3:8b",
    string OpenAI = "", string Anthropic = "", string Gemini = "", string Grok = "")
{
    public override string ToString() => "Vendor credentials [redacted]";
    internal static string Vault => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VendorSync AI", "providers.dpapi");

    internal static VendorKeys Load(string path)
    {
        if (!File.Exists(path)) return new();
        byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<VendorKeys>(bytes) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Save(string path)
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || string.IsNullOrWhiteSpace(Bank) ||
            string.IsNullOrWhiteSpace(Model)) throw new ArgumentException("Check HTTPS URL, bank ID and model.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(this);
        try
        {
            File.WriteAllBytes(path + ".tmp", ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(path + ".tmp", path, true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Configure(ProcessStartInfo info)
    {
        var env = info.Environment;
        env["HINDSIGHT_API_KEY"] = Hindsight;
        env["HINDSIGHT_API_URL"] = Url;
        env["HINDSIGHT_BANK_ID"] = Bank;
        env["LLM_PROVIDER"] = Provider;
        env["CHATGPT_MODEL"] = Model;
        if (Provider == "ollama" && !string.IsNullOrWhiteSpace(Model)) env["OLLAMA_MODEL"] = Model;
        if (Provider == "openai") env["OPENAI_API_KEY"] = OpenAI;
        if (Provider == "anthropic") env["ANTHROPIC_API_KEY"] = Anthropic;
        if (Provider == "gemini") env["GEMINI_API_KEY"] = Gemini;
        if (Provider == "grok") env["GROK_API_KEY"] = Grok;
    }
}

internal sealed class VendorServices : IDisposable
{
    internal static string Locate()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var root = Path.Combine(dir.FullName, "VENDORSYNC_AI");
            if (File.Exists(Path.Combine(root, "services.ini"))) return root;
        }
        throw new DirectoryNotFoundException("VENDORSYNC_AI/services.ini not found");
    }

    internal readonly string Root, Data, Config;
    internal readonly HttpClient Api;
    private readonly HttpClient portals, website;
    internal Uri Website => website.BaseAddress!;
    private readonly string webCapability = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly List<Process> children = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly string capability = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private Process? watcher;
    internal bool OwnBackend { get; private set; }
    internal int[] ChildIds => children.Select(p => p.Id).ToArray();
    internal bool Watching => watcher is { HasExited: false };

    public VendorServices(string? config = null, string? data = null)
    {
        Root = Locate();
        Data = data ?? Path.Combine(Root, "data");
        Config = config ?? Path.Combine(Root, "services.ini");
        var values = File.ReadLines(Config).Where(s => s.Contains('=')).Select(s => s.Split('=', 2))
            .ToDictionary(p => p[0], p => p[1]);
        if (values["host"] != "127.0.0.1") throw new InvalidDataException("Loopback required");
        HttpClient Client(string port) => new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://{values["host"]}:{ushort.Parse(values[port])}/"),
            Timeout = TimeSpan.FromSeconds(45)
        };
        Api = Client("backend");
        portals = Client("portals");
        website = Client("website");
    }

    private bool fixturesEnabled;

    private Process Launch(string subdir, string program, string args, VendorKeys? keys = null, bool signed = false)
    {
        lifetime.Token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(program, args)
        {
            WorkingDirectory = Path.Combine(Root, subdir), CreateNoWindow = true, UseShellExecute = false
        };
        foreach (var name in info.Environment.Keys.Where(k => k.EndsWith("_API_KEY") || k.StartsWith("VENDORSYNC_")).ToList())
            info.Environment.Remove(name);
        info.Environment["VENDORSYNC_MANAGED"] = "1";
        if (fixturesEnabled) info.Environment["VENDORSYNC_DEMO_FIXTURES"] = "1";
        info.Environment["VENDORSYNC_CONFIG"] = Config;
        info.Environment["PYTHONUTF8"] = "1";
        info.Environment["VENDORSYNC_HEADLESS"] = "1";
        if (Data != Path.Combine(Root, "data")) info.Environment["VENDORSYNC_DATA"] = Data;
        if (signed) info.Environment["VENDORSYNC_TOKEN"] = capability;
        if (subdir is "test_website" or "backend") info.Environment["VENDORSYNC_WEB_TOKEN"] = webCapability;
        keys?.Configure(info);
        // Only the regular FastAPI host may read the local cloud credential.
        if (subdir == "backend" && Data == Path.Combine(Root, "data"))
            info.Environment["VENDORSYNC_HINDSIGHT_ENV"] = "1";
        var child = Process.Start(info) ?? throw new IOException("Service launch failed");
        children.Add(child);
        return child;
    }

    internal async Task<bool> Healthy(bool backend, bool site = false)
    {
        using var timeout = new CancellationTokenSource(1500);
        try
        {
            var response = await (site ? website : backend ? Api : portals).GetFromJsonAsync<JsonObject>(
                backend ? "api/health" : "health", timeout.Token);
            return response?["service"]?.ToString() == (site ? "vendorsync-test" : backend ? "vendorsync-backend" : "vendorsync-portals") &&
                response["status"]?.ToString() == "ok";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or ObjectDisposedException)
        { return false; }
    }

    private async Task Ready(bool backend, Process process, bool site = false)
    {
        for (int i = 0; i < 120; i++)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (process.HasExited) break;
            if (await Healthy(backend, site)) return;
            await Task.Delay(250, lifetime.Token);
        }
        throw new IOException(backend ? "Backend unavailable. Check Python environment or port." : "Portal server unavailable.");
    }

    internal async Task Start(VendorKeys keys, bool demoFixtures = false)
    {
        fixturesEnabled = demoFixtures;
        bool sandbox = Data != Path.Combine(Root, "data");
        if (sandbox && await Healthy(true))
            throw new IOException("Isolated demo requires an unused backend port.");
        if (demoFixtures && !await Healthy(false))
            await Ready(false, Launch("portals", "node.exe", "server.js"));
        if (!await Healthy(true))
        {
            Api.DefaultRequestHeaders.Add("X-VendorSync", capability);
            var python = Path.Combine(Root, "backend", ".venv312", "Scripts", "python.exe");
            var process = Launch("backend", python, "main.py", keys, true);
            OwnBackend = true;
            await Ready(true, process);
        }
        lifetime.Token.ThrowIfCancellationRequested();
        if (demoFixtures && !await Healthy(false, true))
            await Ready(false, Launch("test_website", "node.exe", "server.mjs"), true);
        var exe = Path.Combine(Root, "native_watcher", "vendorsync_watcher.exe");
        if (Config == Path.Combine(Root, "services.ini") && Data == Path.Combine(Root, "data"))
            watcher = Process.GetProcessesByName("vendorsync_watcher")
                .FirstOrDefault(p => p.MainModule?.FileName?.Equals(exe, StringComparison.OrdinalIgnoreCase) == true);
        watcher ??= Launch("native_watcher", exe, "", signed: OwnBackend);
    }

    internal async Task<JsonNode> Get(string path, CancellationToken token = default) =>
        await Api.GetFromJsonAsync<JsonNode>("api/" + path, token) ?? throw new InvalidDataException();

    internal async Task<JsonNode> Post(string path, object? body = null, CancellationToken token = default)
    {
        using var response = await Api.PostAsJsonAsync("api/" + path, body ?? new { }, token);
        var result = await response.Content.ReadFromJsonAsync<JsonNode>(token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(result?["detail"]?.ToString() ?? response.StatusCode.ToString());
        return result ?? throw new InvalidDataException();
    }

    internal async Task<JsonNode> PostForm(string path, MultipartFormDataContent form, CancellationToken token = default)
    {
        using var response = await Api.PostAsync("api/" + path, form, token);
        var result = await response.Content.ReadFromJsonAsync<JsonNode>(token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(result?["detail"]?.ToString() ?? response.StatusCode.ToString());
        return result ?? throw new InvalidDataException();
    }

    internal async IAsyncEnumerable<JsonObject> Stream([EnumeratorCancellation] CancellationToken token)
    {
        using var stream = await Api.GetStreamAsync("api/runs/stream", token);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(token) is { } line)
            if (line.StartsWith("data: ", StringComparison.Ordinal))
                yield return JsonNode.Parse(line[6..])!.AsObject();
    }

    public void Dispose()
    {
        lifetime.Cancel();
        foreach (var process in children.AsEnumerable().Reverse())
        {
            try
            {
                if (!process.HasExited) { process.Kill(true); process.WaitForExit(3000); }
            }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
        }
        if (!children.Contains(watcher!)) watcher?.Dispose();
        children.Clear();
        Api.Dispose();
        portals.Dispose();
        website.Dispose();
    }
}
