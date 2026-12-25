using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Threading;
using VendorSyncAI.Desktop;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;
using Xunit;
using Xunit.Abstractions;

namespace VendorSyncAI.Desktop.Tests;

public class HindsightAgentTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData("my screen")]
    [InlineData("do you see a form open in my screen?")]
    [InlineData("fill the google form I have opened")]
    [InlineData("fill the form I have open")]
    public void ActiveTabRequestsAreLocal(string text) => Assert.True(WorkspaceViewModel.ScreenRequest(text));

    private sealed class StaleRecallAfterDelete : System.Net.Http.HttpMessageHandler
    {
        public bool Deleted { get; private set; }
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == System.Net.Http.HttpMethod.Delete)
                Deleted = request.RequestUri!.AbsolutePath.EndsWith("/documents/vendorsyncai-user-identity", StringComparison.Ordinal);
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("""
                    {"success":true,"results":[{"document_id":"vendorsyncai-user-identity","text":"The user's name is First.",
                    "metadata":{"key":"user_name","value":"First","updated_at_utc":"2024-01-01T00:00:00Z"}}]}
                    """, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task StaleCloudRecallCannotResurrectADeletedIdentity()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var transport = new StaleRecallAfterDelete();
            using var http = new System.Net.Http.HttpClient(transport);
            var cfg = new HindsightConfig("fixture", "https://api.hindsight.ai", "fixture", null);
            using (var writer = new HindsightClient(cfg, root.FullName, http) { ConversationId = () => "a" })
            {
                Assert.True(await writer.RetainUserIdentityAsync("First"));
                Assert.True(await writer.DeleteConversationAsync("a"));
                Assert.True(transport.Deleted);
            }
            using var reader = new HindsightClient(cfg, root.FullName, http) { ConversationId = () => "b" };
            Assert.Null(await reader.RecallUserFirstNameAsync());
            Assert.True(await reader.RetainUserIdentityAsync("Second"));
            Assert.Equal("Second", await reader.RecallUserFirstNameAsync());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DeletingChatPreservesLaterCorrectionsAcrossRestarts()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string owner = "a";
            using (var writer = new HindsightClient(new("", "https://api.hindsight.ai", "fixture", null), root.FullName)
                { ConversationId = () => owner })
            {
                await writer.RetainUserIdentityAsync("First");
                await writer.RetainRuleAsync("greeting", "Be brief");
                await writer.RetainFormAnswerAsync("Institution", "institution", "First", "");
                owner = "b";
                await writer.RetainUserIdentityAsync("Second");
            }
            using var next = new HindsightClient(new("", "https://api.hindsight.ai", "fixture", null), root.FullName);
            Assert.True(await next.DeleteConversationAsync("a"));
            Assert.Equal("Second", await next.RecallUserFirstNameAsync());
            var last = Assert.Single(next.GetCachedItems());
            Assert.Equal("b", last.ConversationId);
            Assert.True(await next.DeleteItemAsync(last));
            Assert.Empty(next.GetCachedItems());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public Task OfflineConversationKeepsFactsAndRedactsEvents() => OnDesktop(async () =>
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "fixture", null), temp.FullName);
            vm.AttachHindsightForTest(client);
            Task<string?> Say(string text) => vm.TryExecuteHindsightChatTurnAsync(text, new RunItem("test", "fixture", Guid.NewGuid()), default);
            Assert.Contains("Local Mirror", await Say("My name is Alex"));
            vm.NewThread();
            Assert.Equal("Hi Alex", await Say("Hi"));
            Assert.Contains("Local Mirror", await Say("Rule: Use uppercase codes"));
            Assert.Contains("Local Mirror", await Say("My contact email is alex@example.test"));
            Assert.Equal("alex@example.test", (await client.LookupFormFactsAsync(["Official Email Address"]))["Official Email Address"].Value);
            Assert.Equal(HindsightClient.CanonicalizeFieldKey("Company Legal Name"), HindsightClient.CanonicalizeFieldKey("Registered Business Name"));
            var search = WorkspaceViewModel.ParseSearch("Open Chrome, select the Example User account, and search tea & coffee");
            Assert.Equal("Example User", search.Groups["profile"].Value);
            Assert.Equal("tea & coffee", search.Groups["query"].Value);
            Assert.Equal("maps", WorkspaceViewModel.ParseSearch("Search maps").Groups["query"].Value);
            Assert.All(client.GetEvents(), e =>
            {
                Assert.DoesNotContain("Alex", e.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Hindsight Cloud", e.Operation == "RETAIN" ? e.ResultSummary : "");
                Assert.Equal("local_mirror", e.Mode);
            });
        }
        finally { temp.Delete(true); }
    });

    [Fact]
    public Task StandaloneVoiceReturnsSpeechAndTranscriptAcrossThreads() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            vm.AttachHindsightForTest(new(new("", "https://api.hindsight.ai", "fixture", null), root.FullName));
            vm.Input = "My name is Alex";
            await vm.SubmitComposerAsync();
            Assert.Contains(vm.SelectedThread.Messages, m => m.IsAssistant && m.Text.Contains("Local Mirror"));
            vm.NewThread();
            vm.VoiceModeActive = true;
            vm.VoiceConversationEnabled = true;
            Assert.Equal("Hi Alex", await vm.SubmitVoiceTranscriptAsync("Hi", default));
            Assert.Contains(vm.SelectedThread.Messages, m => m.IsAssistant && m.Text == "Hi Alex");
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public async Task ConfiguredFormsInTemporaryChromeWithoutSubmission()
    {
        await OnDesktop(async () =>
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            Assert.Empty(vm.SavedLinks);
            vm.AutopilotUrlInput = "https://example.test/fixture";
            vm.ChangeLinks("Custom intake");
            vm.ChangeLinks(null, Assert.Single(vm.SavedLinks));
            Assert.Empty(vm.SavedLinks);
        });
        if (Environment.GetEnvironmentVariable("VENDORSYNC_VERIFY_PUBLIC_FORMS") != "1")
            return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var memory = new HindsightClient(new("", "https://api.hindsight.ai", "fixture", null), root.FullName);
            using var chrome = new ChromeFormAutopilot(Path.Combine(root.FullName, "chrome"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
            var token = timeout.Token;
            foreach (var input in new[] { "Fill form one", "Fill Form 2" })
            {
                var form = await chrome.NavigateAndInspectAsync(DiagnosticForms.Require(input.EndsWith('2') ? 2 : 1), token);
                log.WriteLine($"{input} · {form.Fields.Count} controls · {string.Join(", ", form.Fields.Select(f => f.Kind))}");
                Assert.False(form.RequiresSignIn);
                Assert.True(form.Fields.Count == 7);
                var hits = await memory.LookupFormFactsAsync(form.Fields.Select(f => f.Label), token);
                Assert.Equal(input.EndsWith('2') ? 7 : 0, hits.Count);
                foreach (var field in form.Fields)
                {
                    string key = HindsightClient.CanonicalizeFieldKey(field.Label);
                    string answer = hits.TryGetValue(field.Label, out var match) ? match.Value! : key switch
                    {
                        "full_name" => "Alex Example",
                        "institution" => "Example College",
                        "degree_specialization" => "BSc Computing",
                        "academic_year" => field.Options.First(),
                        "project_description" => "Synthetic demonstration",
                        "registration_number" => "12345678",
                        "date_of_birth" => "2000-01-02",
                        _ => throw new InvalidOperationException("Unexpected public field")
                    };
                    var result = await chrome.FillFieldAsync(field, answer, token);
                    Assert.True(result.Verified, "Read-back failed for " + key + " (" + result.Message + ")");
                    if (hits.Count == 0) await memory.RetainFormAnswerAsync(field.Label, key, answer, form.Url, token);
                }
            }
        }
        finally { try { root.Delete(true); } catch (IOException) { } }
    }

    [Fact]
    public Task ProfileSwitchBeatsStaleRecallAndSurvivesRestart() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string state = Path.Combine(root.FullName, "Local State");
            File.WriteAllText(state, """
                {"profile":{"last_used":"Default","info_cache":{
                    "Default":{"name":"Personal account","gaia_name":"Previous Person"},
                    "Profile 3":{"name":"Work account","shortcut_name":"Team Perplexity Browser"}}}}
                """);
            Assert.Equal("Profile 3", ChromeLauncher.ResolveProfile("pErPlExItY", state).ProfileDirectory);
            Assert.Equal("Default", ChromeLauncher.ResolveProfile("person", state).ProfileDirectory);
            Assert.False(ChromeLauncher.ResolveProfile("account", state).Found);
            Assert.False(ChromeLauncher.ResolveProfile("new.user@example.test", state).Found);
            var current = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(state))!;
            current["profile"]!["info_cache"]!["Profile 18"] = new System.Text.Json.Nodes.JsonObject
                { ["name"] = "New team", ["user_name"] = "New.User@example.test" };
            File.WriteAllText(state, current.ToJsonString());
            var added = WorkspaceViewModel.ParseSearch("Open Chrome in new.user@example.test and search sample");
            Assert.Equal("Profile 18", ChromeLauncher.ResolveProfile(added.Groups["profile"].Value, state).ProfileDirectory);
            var match = WorkspaceViewModel.ParseSearch("open Chrome in Perplexity and search tea & coffee");
            Assert.Equal("Perplexity", match.Groups["profile"].Value);
            Assert.Equal("tea & coffee", match.Groups["query"].Value);
            Assert.True(WorkspaceViewModel.TryExtractAlwaysUseChromeProfile("switch preferred profile to Perplexity", out var name));
            Assert.Equal("Perplexity", name);
            var handler = new OldResults();
            using var http = new System.Net.Http.HttpClient(handler);
            HindsightConfig config = new("fixture", "https://memory.invalid", "fixture", null);
            await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher) { ChromeLocalState = state })
            {
                using var client = new HindsightClient(config, root.FullName, http);
                vm.AttachHindsightForTest(client);
                Assert.Equal("Previous", await client.RecallPreferredChromeProfileAsync());
                var run = new RunItem("preference", "fixture", Guid.NewGuid());
                string? reply = await vm.TryExecuteHindsightChatTurnAsync("use Perplexity profile from now on", run, default);
                Assert.Contains("Profile 3", reply);
                Assert.Contains("vendorsyncai-pref-chrome-profile", handler.ProfileWrite);
                Assert.Contains("updated_at_utc", handler.ProfileWrite);
                Assert.Contains("replace", handler.ProfileWrite);
                Assert.Contains("Perplexity", handler.ProfileWrite);
                await client.RetainFormAnswerAsync("Institution", "institution", "New College", "");
            }
            using var next = new HindsightClient(config, root.FullName, http);
            Assert.Equal("Perplexity", await next.RecallPreferredChromeProfileAsync());
            Assert.Equal("New College", (await next.LookupFormFactsAsync(["University"]))["University"].Value);
        }
        finally { root.Delete(true); }
    });

    private sealed class OldResults : System.Net.Http.HttpMessageHandler
    {
        public string ProfileWrite { get; private set; } = "";
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
            if (body.Contains("vendorsyncai-pref-chrome-profile")) ProfileWrite = body;
            return new(HttpStatusCode.OK) { Content = new System.Net.Http.StringContent("""
                {"success":true,"results":[
                    {"text":"Previous profile","metadata":{"key":"preferred_chrome_profile","value":"Previous","updated_at_utc":"2020-01-01T00:00:00Z"}},
                    {"text":"Old college","metadata":{"key":"college","value":"Old College","updated_at_utc":"2020-01-01T00:00:00Z"}}]}
                """, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task AttachesOnlyToMarkedChromeTab()
    {
        var root = Directory.CreateTempSubdirectory();
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var marker = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/#vendorsync-{Guid.NewGuid():N}");
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(marker.GetLeftPart(UriPartial.Authority) + "/");
        listener.Start();
        var start = new System.Diagnostics.ProcessStartInfo(ChromeLauncher.DiscoverChromeExecutable()!) { UseShellExecute = false };
        foreach (var arg in new[] { "--user-data-dir=" + root.FullName, "--remote-debugging-port=0",
            "--no-first-run", "--no-default-browser-check", "about:blank", marker.AbsoluteUri })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        try
        {
            string file = Path.Combine(root.FullName, "DevToolsActivePort");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ctx = await listener.GetContextAsync().WaitAsync(timeout.Token);
            ctx.Response.ContentType = "text/html";
            ctx.Response.Close(Encoding.UTF8.GetBytes("<title>Marked tab</title>"), false);
            while (!File.Exists(file)) await Task.Delay(100, timeout.Token);
            using var chrome = new ChromeFormAutopilot(root.FullName);
            string stale = Path.Combine(root.FullName, "stale-port");
            File.WriteAllText(stale, File.ReadLines(file).First() + "\n/devtools/browser/old-session");
            await chrome.AttachMarkedTabAsync(stale, marker, "Chrome connection failed", timeout.Token);
            var tab = await chrome.InspectCurrentPageAsync(timeout.Token);
            Assert.Equal(marker.AbsoluteUri, tab.Url);
            Assert.Equal("Marked tab", tab.Title);
            var search = new Uri("https://www.google.com/search?q=tea%20time");
            Assert.True(ChromeFormAutopilot.MatchesDestination(search, new("https://www.google.com/search?q=tea+time&client=test")));
            Assert.False(ChromeFormAutopilot.MatchesDestination(search, new("https://www.google.com/search?q=coffee")));
            Assert.False(ChromeFormAutopilot.MatchesDestination(search, new("https://example.org/search?q=tea+time")));
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
            try { root.Delete(true); } catch (IOException) { }
        }
    }

    [Fact]
    public Task ChatCorrectsPrefilledAnswersAndChecksTheDom() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory();
        using var listener = new HttpListener();
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        string url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/form";
        probe.Stop();
        listener.Prefixes.Add(new Uri(url).GetLeftPart(UriPartial.Authority) + "/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var server = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var context = await listener.GetContextAsync();
                Assert.Equal("GET", context.Request.HttpMethod);
                context.Response.ContentType = "text/html";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("""
                    <title>Test form</title><form action="formResponse" method="post">
                    <div role="listitem"><div role="heading">Full Name</div><input></div>
                    <div role="listitem"><div role="heading">Institution</div><input></div>
                    <div role="listitem"><div role="heading">Registration Number</div><input></div>
                    <div role="listitem"><div role="heading">DOB</div><input type="date"></div>
                    <div role="listitem"><div role="heading">Degree</div><input></div>
                    <div role="listitem"><div role="heading">Project description</div><textarea></textarea></div>
                    <div role="listitem"><div role="heading">Academic year</div>
                      <div role="radio" tabindex="0" aria-checked="false" data-value="2" onclick="this.ariaChecked='true'">2</div></div>
                    <div role="listitem"><div role="heading">Skills</div>
                      <div role="checkbox" tabindex="0" aria-checked="true" aria-label="A" onclick="this.ariaChecked='false'">A</div>
                      <div role="checkbox" tabindex="0" aria-checked="false" aria-label="B" onclick="this.ariaChecked='true'">B</div>
                      <div role="checkbox" tabindex="0" aria-checked="false" aria-label="C">C</div></div>
                    <div role="listitem"><div role="heading">Reverts</div>
                      <input onblur="setTimeout(()=>this.value='',25)"></div>
                    <button>Submit</button></form>
                    """));
                context.Response.Close();
            }
        });
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "fixture", null), root.FullName);
            vm.AttachHindsightForTest(client);
            Task<string?> Say(string text) => vm.TryExecuteHindsightChatTurnAsync(text,
                new RunItem("test", "fixture", Guid.NewGuid()), timeout.Token);
            await client.RetainFormAnswerAsync("College", "institution", "Old College", "");
            await client.RetainFormAnswerAsync("DOB", "date_of_birth", "1998-01-01", "");
            await client.RetainFormAnswerAsync("Reg no", "registration_number", "old", "");
            Assert.Contains("filled 3", await Say("Fill this form " + url));
            string? reply = await Say("i am Alex studying B.Tech CSE at Example College, reg no 123456, DOB 02/01/2000, academic year second, project is Paper, Scissors and Rock, Skills: B");
            Assert.Contains("Verified 8", reply);
            Assert.Equal("Alex", await client.RecallUserFirstNameAsync());
            Assert.Equal("Example College", vm.AutopilotFields.Single(i => i.Label == "Institution").Value);
            Assert.Equal("2000-01-02", vm.AutopilotFields.Single(i => i.Label == "DOB").Value);
            Assert.Equal("123456", vm.AutopilotFields.Single(i => i.Label == "Registration Number").Value);
            Assert.Equal("Paper, Scissors and Rock", vm.AutopilotFields.Single(i => i.Label == "Project description").Value);
            Assert.Contains("need review", await Say("Skills: C"));
            Assert.Contains("need review", await Say("Skills: Unknown"));
            Assert.Contains("need review", await Say("Reverts: test"));
            Assert.Contains("Verified 1", await Say("My institution is Final College"));
            Assert.Equal("Final College", (await client.LookupFormFactsAsync(["University"]))["University"].Value);
        }
        finally
        {
            listener.Stop();
            try { await server; } catch (HttpListenerException) { } catch (ObjectDisposedException) { }
            root.Delete(true);
        }
    });

    [Fact]
    public void SpokenAndLabeledCorrectionsKeepEveryValue()
    {
        var answers = FormAnswerParser.Extract("I am Alex and I am pursuing B.Tech in CSE at Example University, " +
            "I am in my second year, reg no. X001, DOB is 01/02/2001, project: A new project for students. " +
            "Registration number: X002", []);
        Assert.Equal("Alex", answers["full_name"]);
        Assert.Equal("Example University", answers["institution"]);
        Assert.Equal("B.Tech in CSE", answers["degree_specialization"]);
        Assert.Equal("second year", answers["academic_year"]);
        Assert.Equal("X002", answers["registration_number"]);
        Assert.Equal("01/02/2001", answers["date_of_birth"]);
        Assert.Equal("A new project for students", answers["project_description"]);
    }

    private static Task OnDesktop(Func<Task> work)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await work(); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
                finally { dispatcher.InvokeShutdown(); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    [Fact]
    public void DotEnvLoaderReadsHindsightConfigAndGuardsSecret()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            string fakeKey = "hsk_test1234567890abcdef_1234567890abcdef";
            File.WriteAllText(Path.Combine(tempDir.FullName, ".env"),
                $"HINDSIGHT_API_KEY={fakeKey}\nHINDSIGHT_API_URL=https://api.hindsight.ai\nHINDSIGHT_BANK_ID=test-bank\n");

            var cfg = DotEnvLoader.Load(tempDir.FullName);
            Assert.True(cfg.IsCloudConfigured);
            Assert.Equal("https://api.hindsight.ai", cfg.ApiUrl);
            Assert.Equal("test-bank", cfg.BankId);
            Assert.DoesNotContain(fakeKey, cfg.MaskedApiKey);
            Assert.True(SecretGuard.ContainsSecretPattern(fakeKey));
            Assert.True(EntryContent.LooksSecret(fakeKey));
        }
        finally { tempDir.Delete(true); }
    }

    [Fact]
    public async Task MirrorSurvivesRestartAndCrossChatRecall()
    {
        var envConfig = new HindsightConfig("", "https://api.hindsight.ai", "isolated", null);


        var mirror1 = Directory.CreateTempSubdirectory();
        try
        {

            using (var client1 = new HindsightClient(envConfig, mirror1.FullName))
            {
                bool connected = await client1.InitializeAsync();
                Assert.False(connected);
                Assert.Equal("local_mirror", client1.Mode);

                bool retained = await client1.RetainUserIdentityAsync("Anish", "Uppala Anish");
                Assert.False(retained);
                Assert.Single(client1.GetCachedItems());
                log.WriteLine($"Session 1 Hindsight Mode: {client1.Mode}, Bank: {client1.Config.BankId}");
            }

            // Session 2 (brand new empty mirror directory, simulating a fresh new chat/app restart):

            await OnDesktop(async () =>
            {
                using var client2 = new HindsightClient(envConfig, mirror1.FullName);
                Assert.False(await client2.InitializeAsync());
                string? recalledName = await client2.RecallUserFirstNameAsync();
                Assert.Equal("Anish", recalledName);

                await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
                vm.AttachHindsightForTest(client2);
                vm.NewThread();
                var run = new RunItem("Hi", "Hindsight Cloud", Guid.NewGuid());
                string? reply = await vm.TryExecuteHindsightChatTurnAsync("Hi", run, CancellationToken.None);
                log.WriteLine($"New chat 'Hi' reply: {reply}");
                Assert.Equal("Hi Anish", reply);
            });
        }
        finally
        {
            mirror1.Delete(true);
        }
    }

    [Fact]
    public async Task LearnedChromeProfilePreferenceResolvesFromLocalState()
    {
        var envConfig = new HindsightConfig("", "https://api.hindsight.ai", "isolated", null);
        var mirror1 = Directory.CreateTempSubdirectory();
        var localStateDir = Directory.CreateTempSubdirectory();
        try
        {
            string localStatePath = Path.Combine(localStateDir.FullName, "Local State");
            File.WriteAllText(localStatePath, """
                {
                  "profile": {
                    "last_used": "Profile 2",
                    "info_cache": {
                      "Default": { "name": "Uppala", "gaia_name": "Uppala Anish" },
                      "Profile 2": { "name": "Work", "gaia_name": "Other User" }
                    }
                  }
                }
                """);

            await OnDesktop(async () =>
            {
                using var client1 = new HindsightClient(envConfig, mirror1.FullName);
                await client1.InitializeAsync();
                await using var vm1 = new WorkspaceViewModel(Dispatcher.CurrentDispatcher) { ChromeLocalState = localStatePath };
                vm1.AttachHindsightForTest(client1);

                var run1 = new RunItem("Save Chrome pref", "Hindsight Cloud", Guid.NewGuid());
                string? reply = await vm1.TryExecuteHindsightChatTurnAsync(
                    "Always use the Uppala Anish account when opening Chrome",
                    run1,
                    CancellationToken.None);
                Assert.NotNull(reply);
                Assert.Equal("Uppala Anish", await client1.RecallPreferredChromeProfileAsync());
                Assert.DoesNotContain("Uppala Anish", reply);
                Assert.Contains("Default", reply);
            });


            using var client2 = new HindsightClient(envConfig, mirror1.FullName);
            await client2.InitializeAsync();
            string? recalledProfile = await client2.RecallPreferredChromeProfileAsync();
            Assert.Equal("Uppala Anish", recalledProfile);

            var resolution = ChromeLauncher.ResolveProfile(recalledProfile!, localStatePath);
            Assert.True(resolution.Found);
            Assert.Equal("Default", resolution.ProfileDirectory);
        }
        finally
        {
            mirror1.Delete(true);
            localStateDir.Delete(true);
        }
    }

    [Fact]
    public Task ZeroConfigGeminiAndGrokAutoDefaultEndpointsAndModels() => OnDesktop(async () =>
    {
        string geminiKey = "AIzaSyTestFakeKey12345678901234567890";
        string grokKey = "xai-TestFakeKey12345678901234567890";
        Assert.True(SecretGuard.ContainsSecretPattern(geminiKey));
        Assert.True(SecretGuard.ContainsSecretPattern(grokKey));
        Assert.True(EntryContent.LooksSecret(geminiKey));
        Assert.True(EntryContent.LooksSecret(grokKey));

        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        Assert.True(vm.ConfigureZeroConfig(VendorSyncAI.Providers.ProviderKind.Gemini, geminiKey, remember: false), vm.Feedback);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent",
            vm.ActiveProfile!.Config.Destination.AbsoluteUri);

        Assert.True(vm.ConfigureZeroConfig(VendorSyncAI.Providers.ProviderKind.Grok, grokKey, remember: false), vm.Feedback);
        Assert.Equal("https://api.x.ai/v1/chat/completions", vm.ActiveProfile!.Config.Destination.AbsoluteUri);
        Assert.Equal("grok-3-mini", vm.ActiveProfile!.Config.Model);
    });

    [Fact]
    public async Task VisibleChromeCrossFormLearningProgression()
    {
        if (ChromeLauncher.DiscoverChromeExecutable() == null)
            return;

        var mirrorDir = Directory.CreateTempSubdirectory();
        var profileDir = Directory.CreateTempSubdirectory();
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var listener = new HttpListener();
        string baseUrl = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(baseUrl);
        listener.Start();

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    string path = ctx.Request.Url?.AbsolutePath ?? "/";
                    string html = path switch
                    {
                        "/form1" => """
                            <!doctype html><html><head><title>Form 1</title></head><body>
                            <form>
                              <label for="f_name">Your Name</label><input id="f_name" name="your_name" type="text" required />
                              <label for="f_email">Business Email</label><input id="f_email" name="business_email" type="email" required />
                              <label for="f_company">Company Legal Name</label><input id="f_company" name="company_legal_name" type="text" required />
                            </form></body></html>
                            """,
                        "/form2" => """
                            <!doctype html><html><head><title>Form 2</title></head><body>
                            <form>
                              <label for="f2_name">Full Name</label><input id="f2_name" name="full_name" type="text" required />
                              <label for="f2_email">Contact Email</label><input id="f2_email" name="contact_email" type="email" required />
                              <label for="f2_gst">GSTIN / Tax ID</label><input id="f2_gst" name="gstin" type="text" required />
                            </form></body></html>
                            """,
                        _ => """
                            <!doctype html><html><head><title>Localhost Website</title></head><body>
                            <form>
                              <label for="w_company">Company legal name</label><input id="w_company" name="legal_name" type="text" required />
                              <label for="w_contact">Primary contact</label><input id="w_contact" name="authorized_signatory_name" type="text" required />
                              <label for="w_email">Business email</label><input id="w_email" name="corporate_email" type="email" required />
                              <label for="w_gst">GSTIN</label><input id="w_gst" name="gst_number" type="text" required />
                            </form></body></html>
                            """
                    };
                    byte[] bytes = Encoding.UTF8.GetBytes(html);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token);
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });

        try
        {
            var offlineConfig = new HindsightConfig("", "https://api.hindsight.ai", "test-form-bank", null);
            using var hindsight = new HindsightClient(offlineConfig, mirrorDir.FullName);
            using var autopilot = new ChromeFormAutopilot(profileDir.FullName);

            // Form 1: All 3 questions unknown -> fill visibly and retain to Hindsight.
            var f1 = await autopilot.NavigateAndInspectAsync(baseUrl + "form1", cts.Token);
            Assert.Equal(3, f1.Fields.Count);
            var matched1 = await hindsight.LookupFormFactsAsync(f1.Fields.Select(f => f.Label), cts.Token);
            Assert.Empty(matched1);

            var answers1 = new Dictionary<string, string>
            {
                ["Your Name"] = "Uppala Anish",
                ["Business Email"] = "anish@vendorsyncai.ai",
                ["Company Legal Name"] = "VendorSyncAI Labs"
            };
            foreach (var field in f1.Fields)
            {
                string val = answers1[field.Label];
                var res = await autopilot.FillFieldAsync(field, val, cts.Token);
                Assert.True(res.Verified, res.Message);
                await hindsight.RetainFormAnswerAsync(field.Label, HindsightClient.CanonicalizeFieldKey(field.Label), val, f1.Url, cts.Token);
            }

            // Form 2: Overlapping questions auto-fill from Hindsight; only 1 new question (GSTIN) asked.
            var f2 = await autopilot.NavigateAndInspectAsync(baseUrl + "form2", cts.Token);
            Assert.Equal(3, f2.Fields.Count);
            var matched2 = await hindsight.LookupFormFactsAsync(f2.Fields.Select(f => f.Label), cts.Token);
            Assert.Equal(2, matched2.Count);
            Assert.True(matched2.ContainsKey("Full Name"));
            Assert.True(matched2.ContainsKey("Contact Email"));
            Assert.False(matched2.ContainsKey("GSTIN / Tax ID"));

            foreach (var field in f2.Fields)
            {
                string val = matched2.TryGetValue(field.Label, out var m) ? m.Value! : "36AABCK1234L1Z5";
                var res = await autopilot.FillFieldAsync(field, val, cts.Token);
                Assert.True(res.Verified, res.Message);
                if (!matched2.ContainsKey(field.Label))
                    await hindsight.RetainFormAnswerAsync(field.Label, HindsightClient.CanonicalizeFieldKey(field.Label), val, f2.Url, cts.Token);
            }

            // Website: All 4 questions auto-fill completely with 0 questions!
            var site = await autopilot.NavigateAndInspectAsync(baseUrl + "website", cts.Token);
            Assert.Equal(4, site.Fields.Count);
            var matchedSite = await hindsight.LookupFormFactsAsync(site.Fields.Select(f => f.Label), cts.Token);
            Assert.Equal(4, matchedSite.Count);
            foreach (var field in site.Fields)
            {
                var res = await autopilot.FillFieldAsync(field, matchedSite[field.Label].Value!, cts.Token);
                Assert.True(res.Verified, res.Message);
            }
            log.WriteLine("Verified Form 1 (3 asked) -> Form 2 (2 auto, 1 asked) -> Website (4 auto, 0 asked) visibly in Chrome.");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await Task.Delay(300);
            try { mirrorDir.Delete(true); } catch { }
            try { profileDir.Delete(true); } catch { }
        }
    }

    [Fact]
    public void GoogleForm1AndForm2CanonicalAliasMatching()
    {
        Assert.Equal("full_name", HindsightClient.CanonicalizeFieldKey("Enter your name."));
        Assert.Equal("full_name", HindsightClient.CanonicalizeFieldKey("Name"));
        Assert.Equal("institution", HindsightClient.CanonicalizeFieldKey("What is the name of your educational institution?"));
        Assert.Equal("institution", HindsightClient.CanonicalizeFieldKey("Which college or university do you study at?"));
        Assert.Equal("degree_specialization", HindsightClient.CanonicalizeFieldKey("Specify your current degree and specialization."));
        Assert.Equal("degree_specialization", HindsightClient.CanonicalizeFieldKey("What is your degree and department?"));
        Assert.Equal("academic_year", HindsightClient.CanonicalizeFieldKey("Which academic year are you pursuing?"));
        Assert.Equal("academic_year", HindsightClient.CanonicalizeFieldKey("Which year of study are you currently in?"));
        Assert.Equal("project_description", HindsightClient.CanonicalizeFieldKey("Describe a project you are currently working on."));
        Assert.Equal("project_description", HindsightClient.CanonicalizeFieldKey("Name and Describe the project you are working on"));
        Assert.Equal("registration_number", HindsightClient.CanonicalizeFieldKey("Registration Number"));
        Assert.Equal("registration_number", HindsightClient.CanonicalizeFieldKey("Registration Numer"));
        Assert.Equal("date_of_birth", HindsightClient.CanonicalizeFieldKey("Date of birth"));
        Assert.Equal("city", HindsightClient.CanonicalizeFieldKey("Registered City"));
        Assert.Equal("state", HindsightClient.CanonicalizeFieldKey("Primary Warehouse State"));
        Assert.Equal("ifsc_code", HindsightClient.CanonicalizeFieldKey("Bank IFSC Code"));
        Assert.Equal("payment_terms", HindsightClient.CanonicalizeFieldKey("Payment Terms Preference"));
    }

    [Fact]
    public Task MixedAssertionsRemainSeparateAcrossChats() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        var origin = vm.SelectedThread;
        Task<string?> Say(string text) => vm.TryExecuteHindsightChatTurnAsync(text, new RunItem("test", "fixture", Guid.NewGuid()), default);
        Assert.Empty(vm.Hindsight!.GetCachedItems());
        await Say("I am human and my name is Anish");
        await Say("My favorite color is blue and I prefer concise answers and never submit automatically");
        vm.NewThread();
        Assert.Equal("Anish", await Say("what is my name?"));
        Assert.Equal("human", await Say("what am I?"));
        Assert.Equal("blue", await Say("what is my favorite color?"));
        Assert.Contains("concise", await Say("what do I prefer?"));
        Assert.Contains("never submit", await Say("what are my rules?"));
        Assert.True(vm.DeleteConversation(origin));
        await vm.MemoryDeletion;
        Assert.Empty(vm.Hindsight.GetCachedItems());
        await Say("My name is human");
        Assert.Null(await vm.Hindsight.RecallUserFirstNameAsync());
        await Say("Hey, my name is Alex buddy and I am a student");
        Assert.Equal("Alex", await Say("what is my name?"));
        Assert.Equal("a student", await Say("what am I?"));
    });

    [Fact]
    public Task ContextualIdentityAutoSaveAndCascadeDeleteWorkInIsolation() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "isolated-fix-test", null), root.FullName);
            vm.AttachHindsightForTest(client);
            var origin = vm.SelectedThread;
            origin.Messages.Add(new("VendorSyncAI", "Hi! What should I call you?"));

            var run1 = new RunItem("identity", "fixture", Guid.NewGuid());
            string? r1 = await vm.TryExecuteHindsightChatTurnAsync("Anish", run1, CancellationToken.None);
            Assert.Contains("Anish", r1);
            Assert.Equal("Anish", await client.RecallUserFirstNameAsync());

            var runAuto = new RunItem("autosave", "fixture", Guid.NewGuid());
            string? rAuto = await vm.TryExecuteHindsightChatTurnAsync("from now on save everything I say", runAuto, CancellationToken.None);
            Assert.Contains("automatically save", rAuto);
            Assert.True(origin.AutoSaveAllTurns);
            Assert.Equal("true", await client.RecallPreferenceAsync("auto_save_all_turns"));

            var runNote = new RunItem("note", "fixture", Guid.NewGuid());
            _ = await vm.TryExecuteHindsightChatTurnAsync("My favorite color is blue", runNote, CancellationToken.None);

            // Cross-chat recall
            vm.NewThread();
            var run2 = new RunItem("name", "fixture", Guid.NewGuid());
            Assert.Equal("Anish", await vm.TryExecuteHindsightChatTurnAsync("say my name", run2, CancellationToken.None));

            // Cascade delete removes everything tagged with origin conversation_id
            Assert.True(vm.DeleteConversation(origin));
            await vm.MemoryDeletion;
            Assert.Null(await client.RecallUserFirstNameAsync());
            Assert.Null(await client.RecallPreferenceAsync("auto_save_all_turns"));
            Assert.Empty(client.GetCachedItems());
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task SessionUrlsSurviveRedactionAndChromeProfileLabelUpdates() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string state = Path.Combine(root.FullName, "Local State");
            File.WriteAllText(state, """
                {"profile":{"last_used":"Default","info_cache":{
                    "Default":{"name":"Uppala","gaia_name":"Uppala Anish","user_name":"uppala@example.test","shortcut_name":"Uppala"},
                    "Profile 3":{"name":"Perplexity","gaia_name":"Perplexity Pro","user_name":"perplexity@example.test","shortcut_name":"Perplexity"},
                    "Profile 6":{"name":"Sai vedh","gaia_name":"Sai vedh s","user_name":"saivedh@example.test","shortcut_name":"Sai vedh"}}}}
                """);
            Assert.Equal("Profile 3", ChromeLauncher.ResolveProfile("Perplexity", state).ProfileDirectory);
            Assert.Equal("Profile 3", ChromeLauncher.ResolveProfile("perplexity pro", state).ProfileDirectory);
            Assert.Equal("Profile 6", ChromeLauncher.ResolveProfile("sai vedh", state).ProfileDirectory);
            Assert.False(ChromeLauncher.ResolveProfile("account", state).Found);
            Assert.Equal("Perplexity", ChromeProfiles.RequestedName("open that link in Perplexity account"));
            Assert.True(WorkspaceViewModel.TryHandleFollowUpChromeLinkRequest("open that link in Perplexity account", out var prof, out var fill));
            Assert.Equal("Perplexity", prof);
            Assert.False(fill);
            Assert.True(WorkspaceViewModel.TryHandleFollowUpChromeLinkRequest("now go to that google form", out _, out _));
            Assert.True(WorkspaceViewModel.TryExtractAutoSavePreference("save everything from now on", out bool autoOn) && autoOn);

            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher) { ChromeLocalState = state };
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "isolated-url-test", null), root.FullName);
            vm.AttachHindsightForTest(client);
            string formUrl = "https://docs.google.com/forms/d/e/synthetic-form-id/viewform";
            vm.SelectedThread.RecordUrl(formUrl, true);
            Assert.Equal(formUrl, vm.CurrentSessionFormUrl);
            string enriched = await vm.EnrichObjectiveWithHindsightAsync("open that link in Perplexity account", new RunItem("test", "fixture", Guid.NewGuid()), CancellationToken.None);
            Assert.Contains(formUrl, enriched);
            Assert.Contains(new HindsightTools(vm).Declarations, t => t.WireName == "chrome_list_profiles");
            Assert.Contains("Sai vedh (Profile 6)", vm.ListChromeProfiles().Message);
            Assert.DoesNotContain("@", vm.ListChromeProfiles().Message);

            Assert.Equal("Chrome profile: Not learned yet", vm.LearnedChromeProfileLabel);
            var tools = new HindsightTools(vm);
            Assert.Contains(tools.Declarations, t => t.WireName == "hindsight_save_memory");
            Assert.Contains(tools.Declarations, t => t.WireName == "hindsight_recall_memory");
            Assert.Contains(tools.Declarations, t => t.WireName == "hindsight_set_chrome_profile");
            Assert.Contains(tools.Declarations, t => t.WireName == "hindsight_set_preference");
            Assert.Contains(tools.Declarations, t => t.WireName == "chrome_open_and_fill");
            Assert.Contains(tools.Declarations, t => t.WireName == "chrome_inspect_active_tab");

            var setProf = tools.Resolve("hindsight.set_chrome_profile");
            var details = setProf.Validate("""{"profile_name":"Perplexity"}""");
            var res = await setProf.ExecuteAsync(details, new VendorSyncAI.Core.ActionExecutionContext(
                new VendorSyncAI.Core.ActionIdentity(Guid.NewGuid(), Guid.NewGuid()),
                DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None));
            Assert.Equal(VendorSyncAI.Core.ExecutionStatus.Verified, res.Status);
            Assert.Equal("Chrome profile: Perplexity (Profile 3)", vm.LearnedChromeProfileLabel);
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public void ApplicationListRejectsHindsightAppSearch()
    {
        var registry = TerminalTool.Register(
            new ProcessSessionRegistry(),
            CommandCatalog.CreateDefault(),
            new ApplicationCatalog([]),
            Path.GetTempPath(),
            "applications://approved",
            Path.GetTempPath(),
            includeTerminalTools: false,
            includeApplicationTools: true);
        var listTool = registry.Resolve("application.list");
        var ex = Assert.Throws<VendorSyncAI.Core.RejectedRequest>(() => listTool.Validate("""{"query":"Hindsight"}"""));
        Assert.Contains("built-in memory backend", ex.Message);
    }

    [Fact]
    public void ConversationFactsRetainsNaturalRememberStatementsAndSkipsQuestions()
    {
        var canary = ConversationFacts.Parse("Remember this exact verification fact: my canary project code is ORCHID-7429. Reply with just: remembered.");
        Assert.Equal("ORCHID-7429", canary.Values["canary_project_code"]);
        Assert.Single(canary.Values);

        var colonFact = ConversationFacts.Parse("Remember: staging port is 8088");
        Assert.Equal("8088", colonFact.Values["staging_port"]);

        var deadline = ConversationFacts.Parse("Remember that the release deadline is Friday");
        Assert.Equal("Friday", deadline.Values["release_deadline"]);

        var colonKv = ConversationFacts.Parse("Note that: backup region: ap-south-1");
        Assert.Equal("ap-south-1", colonKv.Values["backup_region"]);

        Assert.Equal("project_description", HindsightClient.CanonicalizeFieldKey("Describe a project you are currently working on."));
        Assert.Equal("canary_project_code", HindsightClient.CanonicalizeFieldKey("canary project code"));

        Assert.Empty(ConversationFacts.Parse("Remember when we tested?").Values);
        Assert.Empty(ConversationFacts.Parse("What is my canary project code?").Values);
        Assert.Empty(ConversationFacts.Parse("Remember when we launched").Values);
        Assert.Empty(ConversationFacts.Parse("Reply with just: remembered.").Values);
    }

    [Fact]
    public Task PlainChatAutoRetainsRecallsInFreshThreadAndDeletesCleanly() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "isolated-canary-test", null), root.FullName);
            vm.AttachHindsightForTest(client);

            vm.BrowserAutopilotPage.Execute(null);
            Assert.Equal("Browser Autopilot", vm.HeaderTitle);

            var run1 = new RunItem("canary", "fixture", Guid.NewGuid());
            string? saveReply = await vm.TryExecuteHindsightChatTurnAsync(
                "Remember this exact verification fact: my canary project code is ORCHID-7429. Reply with just: remembered.",
                run1, CancellationToken.None);
            Assert.NotNull(saveReply);
            Assert.Contains("Local Mirror", saveReply);

            vm.NewThread();
            var run2 = new RunItem("recall", "fixture", Guid.NewGuid());
            Assert.Equal("ORCHID-7429", await vm.TryExecuteHindsightChatTurnAsync("What is my canary project code?", run2, CancellationToken.None));

            string enriched = await vm.EnrichObjectiveWithHindsightAsync("Do you remember my canary project code?", new RunItem("enrich", "fixture", Guid.NewGuid()), CancellationToken.None);
            Assert.Contains("[Memory context.", enriched);
            Assert.Contains("ORCHID-7429", enriched);

            var item = Assert.Single(client.GetCachedItems(), i => i.Key == "canary_project_code");
            Assert.True(await client.DeleteItemAsync(item));
            Assert.DoesNotContain(client.GetCachedItems(), i => i.Key == "canary_project_code");
        }
        finally { root.Delete(true); }
    });
}
