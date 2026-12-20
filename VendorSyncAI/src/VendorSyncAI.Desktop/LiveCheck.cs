using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using VendorSyncAI.Core;
using VendorSyncAI.Providers;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;
using VendorSyncAI.Voice;

namespace VendorSyncAI.Desktop;

// Explicit --isolated-demo --live-check exercises the running WPF application.
// Reports contain only status, control counts and durations.
internal sealed partial class WorkspaceViewModel
{
    internal async Task RunLiveCheckAsync(bool fixtures, bool badges, Action<string> open, CancellationToken token)
    {
        string report = Path.Combine(Path.GetTempPath(), $"vendorsync-live-{Environment.ProcessId}.txt");
        void Log(string message) => File.AppendAllText(report, message + Environment.NewLine);
        void Check(bool ok, string name) => Log((ok ? "PASS " : "FAIL ") + name);
        async Task Run(string name, Func<Task> action)
        {
            Log("START " + name);
            try { await action(); }
            catch (Exception ex)
            {
                Log("FAIL " + name + " " + ex.GetType().Name + " " + new StackTrace(ex, true).GetFrame(0)?.GetFileLineNumber());
            }
        }
        async Task<bool> Listening(int port)
        {
            using var client = new TcpClient();
            try { await client.ConnectAsync("127.0.0.1", port, token); return true; }
            catch (SocketException) { return false; }
        }
        async Task<string> Say(string text, string label)
        {
            int start = thread.Messages.Count;
            Input = text;
            var timer = Stopwatch.StartNew();
            await SubmitComposerAsync();
            string reply = thread.Messages.Skip(start).LastOrDefault(m => m.IsAssistant && m.Run == null)?.Text ?? "";
            bool success = reply.Length > 0 && !reply.Contains("connection ended") && !reply.Contains("didn't receive");
            Check(success, $"{label} {timer.ElapsedMilliseconds}ms chars={reply.Length}");
            return reply;
        }
        void VerifyFields(string label, int count, long ms)
        {
            int filled = AutopilotFields.Count(f => f.IsFilledInChrome);
            Check(filled == count && AutopilotFields.Count == count, $"{label} DOM={filled}/{AutopilotFields.Count} {ms}ms");
            foreach (var field in AutopilotFields.Where(f => !f.IsFilledInChrome))
                Log("pending " + field.CanonicalKey + " " + field.Kind);
        }
        if (Environment.GetCommandLineArgs().Contains("--copilot-check"))
        {
            open("Conversation");
            var window = (MainWindow)System.Windows.Application.Current.MainWindow;
            await Task.Delay(600, token);
            Check(HeaderModelLabel == "Ollama · qwen3:8b", "Ollama default");
            if (Environment.GetCommandLineArgs().Contains("--devices"))
                await Run("devices", () => CheckDevicesAsync(window, Log, Check, token));
            else
                await Run("copilot", () => CheckCopilotAsync(window, Say, Check, token));
            Log("END");
            return;
        }
        Check(fixtures == badges && await Listening(3010) == fixtures && await Listening(3001) == fixtures,
            fixtures ? "fixtures enabled" : "normal dashboard");
        Check(HeaderModelLabel == "Ollama · qwen3:8b", "Ollama qwen3:8b default");
        open("Conversation");
        if (Environment.GetCommandLineArgs().Contains("--runtime-check"))
        {
            var window = (MainWindow)System.Windows.Application.Current.MainWindow;
            if (Environment.GetCommandLineArgs().Contains("--devices"))
            {
                await Run("audio devices", () => CheckDevicesAsync(window, Log, Check, token));
                Log("END");
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--check-cloud"))
            {
                await Run("cloud", async () =>
                {
                    var cfg = DotEnvLoader.Load() with { BankId = "vendorsync-check-" + Guid.NewGuid().ToString("N") };
                    if (!cfg.IsCloudConfigured || new Uri(cfg.ApiUrl).Host != "api.hindsight.ai")
                    {
                        Log("FAIL cloud configuration unavailable");
                        return;
                    }
                    var dir = Directory.CreateTempSubdirectory("vs-cloud-check-");
                    using var cloud = new HindsightClient(cfg, dir.FullName);
                    AttachHindsightForTest(cloud);
                    try
                    {
                        Check(await cloud.InitializeAsync(token), "temporary cloud bank");
                        await VerifyMemory();
                        Check(await cloud.RetainRuleAsync("test rule", "Always ask before submission", token), "retain rule");
                        await RemoveMemoryAsync(cloud.GetCachedItems().Single());
                        Check(!cloud.HasPendingDeletes && (await cloud.ListCloudMemoriesAsync()).Count == 0, "single delete");
                        Check(await cloud.RetainChromeProfilePreferenceAsync("Sample profile", token), "retain profile");
                        using var fresh = new HindsightClient(cfg, Path.Combine(dir.FullName, "fresh"));
                        Check(await fresh.RecallPreferredChromeProfileAsync(token) == "Sample profile", "fresh profile recall");
                        await RemoveMemoryAsync();
                        using var after = new HindsightClient(cfg, Path.Combine(dir.FullName, "after"));
                        Check(!cloud.HasPendingDeletes && !cloud.GetCachedItems().Any() && (await after.ListCloudMemoriesAsync()).Count == 0 &&
                            after.IsCloudActive && await after.RecallPreferredChromeProfileAsync(token) == null, "clear all");
                    }
                    finally
                    {
                        using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false });
                        http.DefaultRequestHeaders.Authorization = new("Bearer", cfg.ApiKey);
                        using var deleted = await http.DeleteAsync(cfg.ApiUrl.TrimEnd('/') + "/v1/default/banks/" + cfg.BankId, token);
                        Check(deleted.IsSuccessStatusCode, "test bank cleanup");
                        dir.Delete(true);
                    }
                });
                Log("END");
                return;
            }
            async Task VerifyMemory()
            {
                Check(hindsightClient!.GetCachedItems().Count == 0 && (await hindsightClient.ListCloudMemoriesAsync()).Count == 0, "clean slate");
                var origin = thread;
                await Say("My name is Anish", "retain");
                Check(hindsightClient.GetCachedItems().Any(i => i.ConversationId == origin.Session.Id.ToString()), "conversation link");
                if (hindsightClient.IsCloudActive)
                {
                    var mirror = Directory.CreateTempSubdirectory("vs-read-");
                    using var reader = new HindsightClient(hindsightClient.Config, mirror.FullName);
                    Check(await reader.RecallUserFirstNameAsync(token) == "Anish", "independent cloud recall");
                    mirror.Delete(true);
                }
                NewThread();
                Check((await Say("Hi", "chat 2")).Trim() == "Hi Anish", "new chat name");
                Check(DeleteConversation(origin), "delete conversation");
                await MemoryDeletion;
                NewThread();
                Check(!hindsightClient.HasPendingDeletes, "deletion acknowledged");
                Check(await hindsightClient.RecallUserFirstNameAsync(token) == null, "immediate recall empty");
                var third = await Say("Hi", "chat 3");
                Check(!third.Contains("Anish", StringComparison.OrdinalIgnoreCase), "forgot name");
                if (hindsightClient.Config.IsCloudConfigured)
                {
                    var mirror = Directory.CreateTempSubdirectory("vs-after-delete-");
                    using var reader = new HindsightClient(hindsightClient.Config, mirror.FullName);
                    try
                    {
                        var items = await reader.ListCloudMemoriesAsync(cancellation: token);
                        var name = await reader.RecallUserFirstNameAsync(token);
                        Check(reader.IsCloudActive && items.Count == 0 && name == null,
                            $"independent cloud deletion count={items.Count} namePresent={name != null}");
                    }
                    finally { mirror.Delete(true); }
                }
            }
            await Run("memory", VerifyMemory);
            await Run("ollama function", async () =>
            {
                var tool = new ToolSchema("weather.lookup", "weather_lookup", "Get the weather for a city",
                    """{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""");
                var reply = await ((IAgentProvider)profile!.Connection!).ContinueAsync(new AgentRequest(
                    "Call weather_lookup for London now. Use the function call, no prose.", [], [tool], [], 32768, 4096), token);
                Check(reply.Calls.Count == 1 && reply.Calls[0].Name == tool.Name &&
                    reply.Calls[0].Arguments.Contains("London") && !reply.Text.Contains("function"), "native Ollama tool proposal only");
            });
            await Run("links", async () =>
            {
                open("BrowserAutopilot");
                var panel = window.BrowserAutopilotPanel;
                var root = Path.GetDirectoryName(linksPath)!;
                var browserRoot = Path.Combine(root, "ChromeProfile");
                ChromeLocalState = Path.Combine(root, "absent", "Local State");
                chromeAutopilot?.Dispose();
                chromeAutopilot = new ChromeFormAutopilot(browserRoot) { AttachSignedIn = true };
                AttachSignedIn = true;
                await Task.Delay(300, token);
                string url = DiagnosticForms.Require(1);
                panel.UrlInput.Text = url;
                panel.LinkLabel.Text = "Public intake";
                Press(panel.SaveLinkButton);
                await Task.Delay(350, token);
                Check(SavedLinks.Count == 1 && File.ReadAllText(linksPath).Contains("Public intake"), "saved link");
                SavedLinks.Clear();
                InitializeLinks(root);
                await Task.Delay(250, token);
                Check(SavedLinks.Single().Url == url, "link reloaded from JSON");
                var buttons = Descendants<System.Windows.Controls.Button>(panel.LinkChips).ToArray();
                Press(buttons.Single(b => (string)b.Content == "Public intake"));
                await Task.Delay(400, token);
                while (AutopilotBusy) await Task.Delay(150, token);
                Check(AutopilotFields.Count == 7 && chromeAutopilot?.CurrentTitle?.Length > 0, "saved link CDP DOM");
                using (var attached = new ChromeFormAutopilot(browserRoot))
                {
                    var existing = await attached.InspectActiveAsync(null, true, token);
                    Check(existing?.Fields.Count == 7 && existing.IsGoogleForm, "persistent automation connection");
                }
                using (var regular = new ChromeFormAutopilot { AttachSignedIn = true })
                {
                    var existing = await regular.InspectActiveAsync(Path.Combine(browserRoot, "Local State"), true, token);
                    Check(existing?.Fields.Count == 7 && existing.IsGoogleForm, "DevToolsActivePort attach in isolated profile");
                }
                Press(buttons.Single(b => (string)b.Content == "\u00d7"));
                await Task.Delay(300, token);
                Check(SavedLinks.Count == 0 && File.ReadAllText(linksPath).Trim() == "[]", "link removed");
                open("Conversation");
                NewThread();
                await hindsightClient!.RetainFormAnswerAsync("Institution", "institution", "Sample University", "", token);
                var observed = await Task.Run(() => ReadChromeAddress(token), token);
                Check(observed != null && new Uri(observed).AbsolutePath == new Uri(url).AbsolutePath, "Chrome toolbar address discovery");
                var view = await Say("do you see a form open in my screen?", "screen question");
                var screen = await Say("my screen", "my screen");
                Check(view.Contains("Google Form") && screen.Contains("Google Form"), "active form identified");
                var answer = await Say("fill the form I have open", "fill active");
                Check(!new[] { view, screen, answer }.Any(s => s.Contains('{') || s.Contains("function")), "no schema leak");
                int verified = AutopilotFields.Count(f => f.IsFilledInChrome);
                Check(verified == 1 && AutopilotQuestionCount == 6 && answer.Contains('?'), $"live form DOM={verified}/{AutopilotFields.Count} missing={AutopilotQuestionCount}");
            });
            Log("END");
            return;
        }
        if (fixtures)
        {
            await Run("website", async () =>
            {
                string[] labels = ["Company legal name","Primary contact","Business email","Contact phone","GSTIN / Tax ID",
                    "PAN / EIN","Registered address","Bank account number","Bank IFSC"];
                string[] values = ["Example Paper","Alex Example","demo@example.test","5550100111","22AAAAA0000A1Z5",
                    "AAAAA0000A","1 Sample Street","123456789","TEST0000012"];
                for (int i = 0; i < labels.Length; i++)
                    await hindsightClient!.RetainFormAnswerAsync(labels[i], HindsightClient.CanonicalizeFieldKey(labels[i]), values[i], "", token);
                var watch = Stopwatch.StartNew();
                open("BrowserAutopilot");
                await AnalyzeUrlInVisibleChromeAsync("http://localhost:3010/?q=sample%20supplier");
                Check(chromeAutopilot?.CurrentUrl?.Contains("q=sample%20supplier") == true &&
                    !string.IsNullOrEmpty(chromeAutopilot.CurrentTitle), "loopback query and title");
                Check(AutopilotFields.Count(i => i.IsFilledInChrome) == 9, "website automatic 9 text controls");
                var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pdf");
                try
                {
                    File.WriteAllText(file, "%PDF-1.4\n% synthetic file selection test\n%%EOF");
                    foreach (var field in AutopilotFields.Where(i => i.IsFile)) field.Value = file;
                    await FillAndRetainAutopilotAsync();
                    VerifyFields("website with explicit attachments", 11, watch.ElapsedMilliseconds);
                }
                finally { File.Delete(file); }
            });
            Log("END");
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--profiles-only"))
        {
            await Run("profiles", async () =>
            {
                var actual = ChromeLauncher.ResolveProfile("Perplexity");
                Check(actual.ProfileDirectory == "Profile 3", "Chrome Local State Profile 3");
                if (!actual.Found) return;
                var root = Directory.CreateTempSubdirectory("vendorsync-profiles-");
                var start = new ProcessStartInfo(ChromeLauncher.DiscoverChromeExecutable()!) { UseShellExecute = false };
                foreach (var arg in new[] { "--user-data-dir=" + root.FullName, "--remote-debugging-port=0",
                    "--no-first-run", "--no-default-browser-check", "about:blank" })
                    start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(100));
                try
                {
                    while (!File.Exists(Path.Combine(root.FullName, "DevToolsActivePort")))
                        await Task.Delay(100, deadline.Token);
                    ChromeLocalState = Path.Combine(root.FullName, "Synthetic Local State");
                    var cache = new Dictionary<string, object> { [actual.ProfileDirectory!] = new { name = "Perplexity" } };
                    void Save() => File.WriteAllText(ChromeLocalState, System.Text.Json.JsonSerializer.Serialize(
                        new { profile = new { info_cache = cache } }));
                    Save();
                    async Task Search(string name, string expected, string query)
                    {
                        var watch = Stopwatch.StartNew();
                        await Say($"use {name} profile from now on", "teach profile");
                        var choice = await hindsightClient!.RecallPreferredChromeProfileAsync(deadline.Token);
                        Check(choice == name, "latest profile");
                        if (choice != name) return;
                        using var tab = new ChromeFormAutopilot();
                        // An independent public URL exercises the same navigation path without relying
                        // on the availability of Google search in a signed-out browser.
                        var result = await tab.VerifyNavigationAsync(choice, "https://www.bing.com/search?q=" +
                            Uri.EscapeDataString(query), ChromeLocalState, deadline.Token);
                        Check(result == null && tab.CurrentTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) == true,
                            $"CDP search URL and title {expected} {watch.ElapsedMilliseconds}ms");
                        if (result != null)
                        {
                            Log(SecretGuard.Redact(result));
                            if (Uri.TryCreate(tab.CurrentUrl, UriKind.Absolute, out var actualPage))
                                Log($"sameHost={actualPage.Host == "www.bing.com"} search={actualPage.AbsolutePath == "/search"} title={tab.CurrentTitle?.Length}");
                        }
                        if (tab.IsConnected)
                            Check(await tab.CheckIsolatedProfileAsync(expected, deadline.Token), "Chrome profile path " + expected);
                    }
                    await Search("Perplexity", actual.ProfileDirectory!, "paper sizes");
                    cache["Profile 12"] = new { user_name = "future@example.test" };
                    Save();
                    await Search("future@example.test", "Profile 12", "paper recycling");
                }
                finally
                {
                    ChromeLocalState = null;
                    if (!process.HasExited) process.Kill(true);
                    await process.WaitForExitAsync();
                    try { root.Delete(true); } catch (IOException) { }
                }
            });
            Log("END");
            return;
        }
        var voice = EnsureVoiceCoordinator();
        int spoken = 0, errors = 0;
        float peak = 0;
        voice.SpokenResponseStarted += (_, _) => Interlocked.Increment(ref spoken);
        voice.Faulted += (_, _) => Interlocked.Increment(ref errors);
        voice.OutputLevelChanged += (_, level) => peak = Math.Max(peak, level);
        bool onlyForms = Environment.GetCommandLineArgs().Contains("--forms-only");
        if (!onlyForms) await Run("chat", async () =>
        {
            await Say("My name is Anish", "identity");
            NewThread();
            Check((await Say("Hi", "new chat")).Trim() == "Hi Anish", "identity recall");
            await Say("Give one reason to review a form before submission. Answer in one sentence.", "Ollama 1");
            await Say("What is eleven plus six? Answer using digits only.", "Ollama 2");
            string longer = await Say("In around 100 words explain how a purchasing team can check incoming supplier forms for missing fields, avoid duplicate entries, handle changes of business address and review tax records before approving the supplier.", "Ollama 3");
            Check(longer.Length > 130 && !longer.Contains("<think>") && spoken == 0, "long reply and typed silence");
            var extract = await ((IAgentProvider)profile!.Connection!).ContinueAsync(new AgentRequest(
                "Extract company and city from 'Example Paper, London' as a JSON object with only the keys company and city.", [], [], [], 32768, 4096), token);
            Check(extract.Text.Contains("Example Paper") && extract.Text.Contains("London"), "local two-field extraction");
        });
        await Run("forms", async () =>
        {
            var watch = Stopwatch.StartNew();
            await Say("Fill this form " + DiagnosticForms.Require(1), "cold open");
            Check(AutopilotFields.Count == 7 && AutopilotFields.All(f => !f.IsFilledInChrome), "cold form");
            await Say("i am Anish studying B.Tech CSE at Example College, I am in my second year, reg no 123456, DOB 02/01/2000, project is Paper, Scissors and Rock", "multipart");
            VerifyFields("form1", 7, watch.ElapsedMilliseconds);
            var year = AutopilotFields.FirstOrDefault(f => f.Kind == "radio");
            if (year != null) Log($"year normalized={year.Value == "2"} offered={year.Options.Contains("2")}");
            if (year?.IsFilledInChrome == false) Log("radio " + await chromeAutopilot!.ChoiceStateAsync(token));
            await Say("My institution is Updated University", "overwrite");
            Check(AutopilotFields.Any(f => f.CanonicalKey == "institution" && f.Value == "Updated University" &&
                f.IsFilledInChrome), "DOM correction");
            open("BrowserAutopilot");
            watch.Restart();
            await AnalyzeUrlInVisibleChromeAsync(DiagnosticForms.Require(2));
            VerifyFields("form2", 7, watch.ElapsedMilliseconds);
            Check(AutopilotFields.Any(f => f.CanonicalKey == "institution" && f.Value == "Updated University" &&
                f.IsFilledInChrome), "updated value recalled");
            open("Conversation");
        });
        if (!onlyForms) await Run("voice", async () =>
        {
            NewThread();
            VoiceModeActive = true;
            VoiceConversationEnabled = true;
            Check(VoiceConversationEnabled && AutoSpeakReplies && !MicMuted, "voice ready");
            Log("STT " + voice.ActiveRecognitionBackendName + " TTS " + voice.ActiveSynthesisBackendName);
            AutopilotUrlInput = DiagnosticForms.Require(1);
            ChangeLinks("form one");
            using var speaker = new WindowsSpeechSynthesizer();
            using var vad = VoiceEngineFactory.CreateVoiceActivityDetector(BuildVoiceConfig(), voiceModelManager!);
            foreach (var (phrase, label) in new[] { ("Hi", "hello"), ("What is two plus two?", "math"), ("Fill form one", "form") })
            {
                Log("START audio " + label);
                var audio = await speaker.SynthesizeAsync(phrase, token);
                // Replay PCM in sample-time order to verify silence detection independently of inference.
                var pcm = PcmAudioUtilities.DecodeToMono16kFloat(audio);
                var framed = new float[4096 + pcm.Length + 32000];
                pcm.CopyTo(framed, 4096);
                int endpoint = -1;
                vad.Reset();
                for (int offset = 0; offset + 512 <= framed.Length; offset += 512)
                {
                    vad.AcceptFrame(framed.AsSpan(offset, 512));
                    if (!vad.TryPopSpeechSegment(out var segment)) continue;
                    endpoint = (offset + 512 - 4096 - pcm.Length) / 16;
                    audio = new EncodedAudio("audio/wav", PcmAudioUtilities.Float32ToWav(segment, 16000));
                    break;
                }
                Check(endpoint is >= 0 and <= 1500, $"VAD {label} additional silence after WAV={endpoint}ms");
                if (endpoint < 0) continue;
                int previous = spoken, before = thread.Messages.Count;
                long latency = -1, replyMs = -1;
                peak = 0;
                var timer = Stopwatch.StartNew();
                var turn = await voice.ProcessAudioTurnAsync(audio, async (transcript, ct) =>
                {
                    latency = timer.ElapsedMilliseconds;
                    Log($"audio {label} recognized {latency}ms");
                    var reply = await ui.InvokeAsync(() => HandleRecognizedVoiceAsync(voice, transcript, ct)).Task.Unwrap();
                    replyMs = timer.ElapsedMilliseconds;
                    return reply;
                }, token);
                bool submitted = thread.Messages.Count > before && !string.IsNullOrWhiteSpace(turn.AssistantReply);
                bool correct = label switch
                {
                    "hello" => turn.AssistantReply?.Contains("Hi Anish") == true,
                    "math" => turn.AssistantReply?.Contains('4') == true || turn.AssistantReply?.Contains("four", StringComparison.OrdinalIgnoreCase) == true,
                    _ => turn.AssistantReply?.Contains("filled 7") == true
                };
                Check(latency is >= 0 and < 3000 && submitted && correct && spoken > previous && errors == 0 && peak > 0 && !turn.WasInterrupted,
                    $"voice {label} STT={latency}ms chat={replyMs-latency}ms playback={timer.ElapsedMilliseconds-replyMs}ms submitted={submitted} correct={correct} peak={peak:F3} errors={errors}");
                if (!correct) Log($"unmatched transcript length={turn.Transcript.Text.Length}");
            }
            VoiceModeActive = false;
        });
        Log("END");
    }
}
