using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;

namespace VendorSyncAI.Desktop;

// Reuse an existing daemon. Only a child started here belongs to the workspace.
internal sealed class LocalModelHost : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private Process? owned;
    private int disposed;
    internal Task Ready { get; private set; } = Task.CompletedTask;

    internal Task WarmAsync(Uri endpoint, string model) => Ready = StartAsync(endpoint, model, lifetime.Token);

    private async Task StartAsync(Uri endpoint, string model, CancellationToken token)
    {
        if (!endpoint.IsLoopback || endpoint.Scheme != "http" || endpoint.Port != 11434) return;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri(endpoint, "/"), Timeout = TimeSpan.FromSeconds(120) };
        try
        {
            try
            {
                using var status = await client.GetAsync("api/version", token);
                if (!status.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException)
            {
                token.ThrowIfCancellationRequested();
                string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "Ollama", "ollama.exe");
                if (!File.Exists(exe)) return;
                var info = new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true };
                info.Environment["OLLAMA_HOST"] = "127.0.0.1:11434";
                owned = Process.Start(info);
                for (int i = 0; i < 40; i++)
                {
                    await Task.Delay(250, token);
                    try { using var status = await client.GetAsync("api/version", token); break; }
                    catch (HttpRequestException) { }
                }
            }
            using var warm = await client.PostAsJsonAsync("api/generate",
                new { model, prompt = "", stream = false, think = false, keep_alive = "30m", options = new { num_ctx = 4096 } }, token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or System.ComponentModel.Win32Exception)
        {
            // A later request can retry when the local service becomes available.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        try
        {
            if (owned is { HasExited: false })
            {
                owned.Kill(entireProcessTree: true);
                owned.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        owned?.Dispose();
        lifetime.Dispose();
    }
}
