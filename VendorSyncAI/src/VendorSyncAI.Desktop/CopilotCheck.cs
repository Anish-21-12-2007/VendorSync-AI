using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Controls;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

internal sealed partial class WorkspaceViewModel
{
    // Only called by --isolated-demo --live-check --copilot-check. No operator bank,
    // vendor service, signed-in Chrome session or external form participates.
    private async Task CheckCopilotAsync(MainWindow window, Func<string, string, Task<string>> say,
        Action<bool, string> check, CancellationToken ct)
    {
        if (hindsightClient == null || hindsightClient.Config.IsCloudConfigured || AttachSignedIn)
            throw new InvalidOperationException();
        int speech = 0;
        EnsureVoiceCoordinator().SpokenResponseStarted += (_, _) => Interlocked.Increment(ref speech);
        check(hindsightClient.GetCachedItems().Count == 0 && SavedLinks.Count == 0, "empty start");
        var origin = thread;
        await say("I am human and my name is Anish", "mixed facts");
        NewThread();
        check(await say("What is my name?", "name") == "Anish" && await say("what am I?", "description") == "human", "cross-chat");
        check(DeleteConversation(origin), "delete temp chat");
        await MemoryDeletion;
        check(hindsightClient.GetCachedItems().Count == 0 && await hindsightClient.RecallUserFirstNameAsync(ct) == null, "cascade");
        string arithmetic = await say("What is eleven plus six? Answer using digits only.", "local inference");
        check(arithmetic.Contains("17") && Runs.First().DisplayState != "Objective unverified", "Ollama answer");
        string listing = await say("List my Chrome profiles", "fresh profile list");
        var profiles = new[] { ("Sai vedh", "Profile 6"), ("Perplexity", "Profile 3") };
        var profileChat = thread;
        foreach (var (name, directory) in profiles)
        {
            check(listing.Contains(directory) && ChromeLauncher.ResolveProfile(name).ProfileDirectory == directory, "Local State " + directory);
            await say($"use {name} profile from now on", "switch " + directory);
            await ui.InvokeAsync(() => window.UpdateLayout(), System.Windows.Threading.DispatcherPriority.ContextIdle);
            check(Descendants<TextBlock>(window).Any(t => t.IsVisible && t.Text == LearnedChromeProfileLabel &&
                t.Text.Contains(directory)), "rendered sidebar " + directory);
        }
        NewThread();
        check(DeleteConversation(profileChat), "delete synthetic preferences");
        await MemoryDeletion;

        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        string root = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add(root);
        server.Start();
        int submissions = 0;
        async Task Serve()
        {
            while (server.IsListening)
            {
                var request = await server.GetContextAsync().ConfigureAwait(false);
                if (request.Request.HttpMethod != "GET" || request.Request.Url?.AbsolutePath == "/submit") Interlocked.Increment(ref submissions);
                request.Response.ContentType = "text/html";
                await request.Response.OutputStream.WriteAsync("""
                    <title>Intake fixture</title><body><h1>Amber orchard</h1>
                    <form action="/submit" method="post">
                    <label for="name">Full name</label><input id="name" required>
                    <label for="city">City</label><input id="city" required>
                    <button>Submit</button></form></body>
                    """u8.ToArray(), ct);
                request.Response.Close();
            }
        }
        var serving = Serve();
        try
        {
            string first = root + "form-a?fixture=1", second = root + "form-b";
            await say("My name is Alex", "synthetic name");
            string prompt = await say("Fill this form " + first, "chat paste");
            check(CurrentSessionFormUrl == first && !thread.Messages.Any(m => m.Text.Contains(first)), "private URL retained");
            check(prompt.Contains("City") && prompt.Contains('?') && AutopilotAutoFilledCount == 1, "missing city");
            string reply = await say("London", "answer");
            check(reply.Contains("Saved 1") && AutopilotAutoFilledCount == 2, "verified saved count");
            async Task Verify(string label)
            {
                var page = await chromeAutopilot!.InspectCurrentPageAsync(ct);
                check(page.Fields.Select(f => f.CurrentValue).SequenceEqual(["Alex", "London"]), label);
            }
            await Verify("first DOM readback");
            int savedBeforeQuestion = AutopilotAutoFilledCount;
            int submissionsBeforeQuestion = submissions;
            string followUp = await say("do you need any info?", "form follow-up question");
            check(!string.IsNullOrWhiteSpace(followUp) && AutopilotAutoFilledCount == savedBeforeQuestion &&
                submissions == submissionsBeforeQuestion, "follow-up question leaves form unchanged");
            await Verify("DOM readback after follow-up");
            string tab = await say("What is on my active Chrome tab?", "inspect");
            check(tab.Contains("Amber orchard") && tab.Contains("Intake fixture"), "CDP visible DOM");
            string screen = await say("What is on my screen?", "screen");
            check(screen.Contains("Intake fixture"), "actual screen");
            var fixtureWindow = await Task.Run(() => DesktopTarget.Discover([], ct).FirstOrDefault(w =>
                w.Application == "Google Chrome" && w.Title.Contains("Intake fixture")), ct);
            check(fixtureWindow != null && (await InspectWindowAsync(fixtureWindow, ct)).Contains("Intake fixture"), "Chrome window UIA");
            NewThread();
            await say("Save link Intake " + second, "save link");
            check(SavedLinks.Count == 1, "link added");
            await say("Open saved link Intake", "open saved link");
            check(chromeAutopilot?.CurrentUrl == second && AutopilotAutoFilledCount == 2, "second form reuse");
            await Verify("second DOM readback");
            await say("Delete saved link Intake", "remove saved link");
            check(SavedLinks.Count == 0 && File.ReadAllText(linksPath) == "[]", "link deleted");
            await say("My favorite color is violet", "color fact");
            var semantic = await TryMatchRemainingFieldsWithLlmAsync((VendorSyncAI.Core.IAgentProvider)profile!.Connection!,
                [new("fixture", "Which colour do you like best?", "text", "", true, [])], ct);
            check(semantic.Values.Contains("violet"), "qwen semantic field lookup");
            chromeAutopilot!.Stop();
            await CheckProfileTabsAsync(profiles, first, check, ct);
        }
        finally
        {
            server.Stop();
            try { await serving; } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
            check(submissions == 0, "no submissions");
            check(speech == 0, "typed silence");
        }
    }

    private static async Task CheckProfileTabsAsync((string Name, string Directory)[] profiles, string url,
        Action<bool, string> check, CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("vendorsync-profile-check-");
        var start = new ProcessStartInfo(ChromeLauncher.DiscoverChromeExecutable()!) { UseShellExecute = false };
        foreach (string arg in new[] { "--user-data-dir=" + temp.FullName, "--remote-debugging-port=0",
            "--disable-background-networking", "--no-first-run", "--no-default-browser-check", "about:blank" })
            start.ArgumentList.Add(arg);
        using var browser = Process.Start(start)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            while (!File.Exists(Path.Combine(temp.FullName, "DevToolsActivePort"))) await Task.Delay(100, deadline.Token);
            string state = Path.Combine(temp.FullName, "Fixture State");
            File.WriteAllText(state, JsonSerializer.Serialize(new { profile = new {
                info_cache = profiles.ToDictionary(p => p.Directory, p => new { name = p.Name }) } }));
            foreach (var (name, directory) in profiles)
            {
                using var tab = new ChromeFormAutopilot();
                var error = await tab.VerifyNavigationAsync(name, url, state, deadline.Token);
                string stage = error == null ? "loaded" : error.Contains("identify") ? "marker" :
                    error.Contains("profile") ? "profile verification" : error.Contains("CDP") ? "CDP" : "navigation";
                check(error == null && tab.CurrentTitle == "Intake fixture" && await tab.CheckIsolatedProfileAsync(directory, deadline.Token),
                    "isolated Chrome navigation " + directory + " " + stage);
            }
        }
        finally
        {
            if (!browser.HasExited) browser.Kill(true);
            await browser.WaitForExitAsync();
            try { temp.Delete(true); } catch (IOException) { }
        }
    }
}
