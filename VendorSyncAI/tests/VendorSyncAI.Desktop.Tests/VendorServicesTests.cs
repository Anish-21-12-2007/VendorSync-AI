using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using VendorSyncAI.Desktop;
using Xunit.Abstractions;

public class VendorServicesTests(ITestOutputHelper log)
{
    [Fact]
    public void ProvidersAreUserEncrypted()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "keys");
            var keys = new VendorKeys(OpenAI: "not-a-real-secret", Provider: "openai");
            keys.Save(file);
            Assert.DoesNotContain(keys.OpenAI, File.ReadAllText(file));
            Assert.Equal(keys, VendorKeys.Load(file));
            Assert.Throws<ArgumentException>(() => (keys with { Url = "http://example.org" }).Save(file));
            var start = new ProcessStartInfo();
            keys.Configure(start);
            Assert.Equal(keys.OpenAI, start.Environment["OPENAI_API_KEY"]);
            Assert.DoesNotContain(keys.OpenAI, start.Arguments);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task DesktopOwnsColdAndWarmRuns()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var config = Path.Combine(dir.FullName, "services.ini");
            using (var a = new TcpListener(IPAddress.Loopback, 0))
            using (var c = new TcpListener(IPAddress.Loopback, 0))
            using (var b = new TcpListener(IPAddress.Loopback, 0))
            {
                a.Start(); b.Start(); c.Start();
                File.WriteAllText(config, $"[services]\nhost=127.0.0.1\nbackend={((IPEndPoint)a.LocalEndpoint).Port}\nportals={((IPEndPoint)b.LocalEndpoint).Port}\nwebsite={((IPEndPoint)c.LocalEndpoint).Port}\n");
            }
            using (var normal = new VendorServices(config, dir.FullName))
            {
                await normal.Start(new());
                Assert.Equal(2, normal.ChildIds.Length);
                Assert.True(normal.Watching);
                Assert.False(await normal.Healthy(false));
                Assert.False(await normal.Healthy(false, true));
            }
            int[] ids;
            using (var host = new VendorServices(config, dir.FullName))
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var ct = deadline.Token;
                await host.Start(new(), demoFixtures: true);
                ids = host.ChildIds;
                Assert.Equal(4, ids.Length);
                Assert.True(await host.Healthy(false, true));
                Assert.True(host.Watching);
                using var unsigned = new System.Net.Http.HttpClient();
                using var denied = await unsigned.GetAsync(new Uri(host.Api.BaseAddress!, "api/dossier"), ct);
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
                await host.Post("reset-demo", new { cold_start = true }, ct);
                for (int i = 0; i < 2; i++)
                {
                    var run = await host.Post("runs/start", new { mode = "full_demo" }, ct);
                    var seen = new HashSet<string>();
                    bool completed = false;
                    await foreach (var state in host.Stream(ct))
                    {
                        if (state["run_id"]?.ToString() != run["run_id"]!.ToString()) continue;
                        if (state["pending"] is JsonObject q && seen.Add(q["id"]!.ToString()))
                        {
                            Assert.NotNull(q["hint"]);
                            await host.Post("runs/answer", new { question_id = q["id"]!.ToString(), answer = q["hint"]!.ToString() }, ct);
                        }
                        if (state["active"]!.GetValue<bool>()) continue;
                        log.WriteLine(state.ToJsonString());
                        Assert.Equal("completed", state["status"]!.ToString());
                        var results = state["results"]!.AsArray();
                        Assert.Equal(["portal-1","portal-2","portal-3"], results.Select(r => r!["portal_name"]!.ToString()).ToArray());
                        Assert.Equal(i == 0 ? 1 : 0, results[1]!["rejections_recovered"]!.GetValue<int>());
                        completed = true;
                        break;
                    }
                    Assert.True(completed);
                    Assert.True(i == 0 ? seen.Count > 0 : seen.Count == 0);
                }
                var metrics = await host.Get("metrics", ct);
                log.WriteLine(metrics.ToJsonString());
                Assert.Equal(0, metrics["question_curve"]![1]!.GetValue<int>());
                Assert.NotEmpty((await host.Get("dossier", ct))["rules"]!.AsArray());
                var files = (await host.Get("receipts", ct)).AsArray();
                Assert.Equal(6, files.Count);
                foreach (var receipt in files)
                {
                    var path = receipt!["receipt"]!.ToString();
                    Assert.True(File.Exists(Path.ChangeExtension(path, ".txt")));
                    Assert.Contains("submitted_fields", File.ReadAllText(path));
                }
                Assert.Equal(7, File.ReadAllLines(Path.Combine(dir.FullName, "submissions_history.csv")).Length);
            }
            foreach (int id in ids) Assert.Throws<ArgumentException>(() => Process.GetProcessById(id));
        }
        finally { dir.Delete(true); }
    }
}
