using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace VendorSyncAI.Desktop;

public partial class VendorDeck : UserControl
{
    private readonly WorkspaceViewModel vm;
    private readonly Action<string> assistant;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? session, speech;
    private CancellationTokenRegistration stopRegistration;
    private VendorServices? host;
    private VendorKeys keys = new();
    private readonly bool fixtures;
    private readonly bool demo = Environment.GetCommandLineArgs().Contains("--isolated-demo");
    private readonly string demoId = Guid.NewGuid().ToString("N");
    private int page;
    private bool active, paused, starting, closed;
    private string? questionId, hint, runId;
    private string previous = "";
    private VendorServices Host => host ?? throw new InvalidOperationException("Services are starting.");
    private static string Portal(string? id) => id switch
    {
        "portal-1" => "Apex", "portal-2" => "NovaTech", "portal-3" => "Vertex",
        "kyc" => "Supplier KYC", "procurement" => "Procurement stress test",
        "full_demo" => "Apex → NovaTech → Vertex", _ => "Autopilot"
    };

    internal VendorDeck(WorkspaceViewModel workspace, Action<string> open, bool demoFixtures = false)
    {
        InitializeComponent();
        fixtures = demoFixtures;
        FixturePanel.Visibility = DemoReset.Visibility = SiteLampBadge.Visibility = PortalsLampBadge.Visibility =
            fixtures ? Visibility.Visible : Visibility.Collapsed;
        ChromeHome.Visibility = fixtures ? Visibility.Collapsed : Visibility.Visible;
        vm = workspace;
        vm.ClearSupplierMirror = async () =>
        {
            if ((await Host.Post("memory/clear-mirror"))["cleared"]?.GetValue<bool>() != true)
                throw new InvalidOperationException("Supplier mirror could not be cleared.");
        };
        vm.BackendPost = (path, body, token) => Host.Post(path, body, token);
        vm.BackendPostForm = (path, form, token) => Host.PostForm(path, form, token);
        assistant = open;
        Display(0);
        Launchers.IsEnabled = false;
    }

    internal async void Start() => await Guard(async () =>
    {
        keys = demo ? new() : VendorKeys.Load(VendorKeys.Vault) with { Bank = "vendorsync-org-bank" };
        if (!demo) vm.UseVendorMemory(keys);
        Field0.Text = keys.Url;
        Field1.Text = keys.Bank;
        Field6.Text = keys.Model;
        Provider.SelectedIndex = Math.Max(0, Array.IndexOf(new[] { "local", "ollama", "openai", "anthropic", "gemini", "grok" }, keys.Provider));
        bool diagnostic = demo && Environment.GetCommandLineArgs().Contains("--live-check") &&
            Environment.GetCommandLineArgs().Contains("--copilot-check");
        if (!diagnostic) await Connect();
        if (demo && Environment.GetCommandLineArgs().Contains("--live-check"))
        {
            try
            {
                await vm.RunLiveCheckAsync(fixtures, FixturePanel.Visibility == Visibility.Visible &&
                    SiteLampBadge.Visibility == Visibility.Visible && PortalsLampBadge.Visibility == Visibility.Visible,
                    assistant, lifetime.Token);
            }
            finally { vm.RequestExitApplication(); }
            return;
        }
        if (fixtures && demo && Environment.GetCommandLineArgs().Contains("--benchmark"))
            await Benchmark();
    });

    // Explicit offline benchmark only. The isolated host has no credentials, real
    // operator profile or live supplier mirror. Exercise the same native handlers.
    private async Task Benchmark()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        async Task Until(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(100, timeout.Token);
        }
        long WorkingSet()
        {
            using var process = Process.GetCurrentProcess();
            return process.WorkingSet64;
        }
        await Until(() => Launchers.IsEnabled && IsLoaded);
        await Task.Delay(1000, timeout.Token);
        var idle = WorkingSet();
        var peak = idle;
        var counts = new List<int>();
        for (int round = 0; round < 2; round++)
        {
            var button = Launchers.Children.OfType<Button>().Single(b => (string)b.Tag == "full_demo");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var seen = new HashSet<string>();
            await Until(() =>
            {
                peak = Math.Max(peak, WorkingSet());
                if (questionId != null && hint != null && seen.Add(questionId))
                    HintButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return !vm.VendorActive;
            });
            if (vm.Runs.FirstOrDefault()?.State != "Verified")
                throw new InvalidOperationException("The benchmark did not finish. Check the timeline.");
            counts.Add(seen.Count);
            await Until(() => Launchers.IsEnabled);
        }
        var report = new { idle, peak, counts, children = Host.ChildIds, receipts = (await Host.Get("receipts")).AsArray().Count };
        File.WriteAllText(Path.Combine(Host.Data, "benchmark.json"), System.Text.Json.JsonSerializer.Serialize(report));
        vm.RequestExitApplication();
    }

    private async Task Guard(Func<Task> work)
    {
        Notice.Text = "";
        try { await work(); }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception ex) { Notice.Text = VendorSyncAI.Storage.SecretGuard.Redact(ex.Message); }
    }

    private async Task Connect()
    {
        if (active || starting || vm.VendorActive) throw new InvalidOperationException("Stop the run before restarting.");
        starting = true;
        Launchers.IsEnabled = RestartButton.IsEnabled = false;
        Connection.Text = "Starting services…";
        session?.Cancel();
        host?.Dispose();
        session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var ct = session.Token;
        try
        {
            previous = "";
            KeyStatus.Text = "Saved keys · " + string.Join(" / ", new[] { ("Hindsight", keys.Hindsight),
                ("OpenAI", keys.OpenAI), ("Anthropic", keys.Anthropic), ("Gemini", keys.Gemini), ("Grok", keys.Grok) }
                .Where(x => x.Item2.Length > 0).Select(x => x.Item1).DefaultIfEmpty("None"));
            host = new(data: demo ? Path.Combine(VendorServices.Locate(), ".runtime", demoId) : null);
            var config = vm.Hindsight?.Config;
            await host.Start(demo || config == null ? keys : keys with
                { Hindsight = config.ApiKey, Url = config.ApiUrl, Bank = config.BankId }, fixtures);
            ct.ThrowIfCancellationRequested();
            if (fixtures) _ = Watch(host, ct);
            _ = Refresh(host, ct);
        }
        catch
        {
            host?.Dispose();
            host = null;
            Connection.Text = "Offline · check Settings";
            BackendLamp.Foreground = Brushes.IndianRed;
            throw;
        }
        finally { starting = false; RestartButton.IsEnabled = true; }
    }

    private async Task Watch(VendorServices bridge, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var state in bridge.Stream(ct))
                {
                    if (ct.IsCancellationRequested) return;
                    UpdateRun(state);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { Status.Text = "Reconnecting to the run stream…"; }
            await Task.Delay(1200);
        }
    }

    private async Task Refresh(VendorServices bridge, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var backend = await bridge.Healthy(true);
                var portals = fixtures && await bridge.Healthy(false);
                var website = fixtures && await bridge.Healthy(false, true);
                ct.ThrowIfCancellationRequested();
                Brush Lamp(bool ready) => ready ? Brushes.MediumSeaGreen : Brushes.IndianRed;
                BackendLamp.Foreground = Lamp(backend);
                PortalsLamp.Foreground = Lamp(portals);
                SiteLamp.Foreground = Lamp(website);
                Kyc.IsEnabled = Stress.IsEnabled = website;
                WatcherLamp.Foreground = Lamp(bridge.Watching);
                Launchers.IsEnabled = backend && portals && !active && !vm.Busy;
                if (!backend) throw new IOException();
                var health = await bridge.Get("health", ct);
                Connection.Text = (health["hindsight_mode"]!.ToString() == "live_cloud" ? "Hindsight Cloud" : "Local Mirror") +
                    (bridge.OwnBackend ? "" : " · External backend, settings pending");
                var metrics = await bridge.Get("metrics", ct);
                var counts = metrics["question_curve"]!.AsArray();
                Curve.Text = counts.Count == 0 ? "—" : counts.Count == 1 ? counts[0]!.ToString() : $"{counts[0]} → {counts.Last()}";
                Saved.Text = metrics["hours_saved"]!.ToString();
                Recovered.Text = metrics["total_rejections"]!.ToString();
                Fill.Text = $"{metrics["average_fill_ms"]} ms";
                var selection = page;
                var data = await bridge.Get(selection switch { 1 => "memories", 3 => "receipts", _ => "dossier" }, ct);
                ct.ThrowIfCancellationRequested();
                if (selection != page) continue;
                string current = page + data.ToJsonString();
                if (current != previous)
                {
                    if (page == 1) ShowMemory(data, await bridge.Get("dossier", ct));
                    else if (page == 3) ShowReceipts(data);
                    else ShowFacts(data);
                    previous = current;
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception)
            {
                Connection.Text = "Connection lost · retrying";
                Launchers.IsEnabled = false;
                if (vm.VendorActive && !await bridge.Healthy(true))
                {
                    stopRegistration.Dispose();
                    vm.EndVendor("Unverified", "Lost the backend connection. Check receipts.");
                    runId = null;
                    active = false;
                    SetQuestion(null);
                }
            }
            await Task.Delay(active || page != 0 ? 850 : 2500);
        }
    }

    private void UpdateRun(JsonObject state)
    {
        active = state["active"]!.GetValue<bool>();
        paused = state["paused"]!.GetValue<bool>();
        string step = state["step"]!.ToString().Replace('_', ' ');
        var portal = Portal(state["portal"]?.ToString());
        Status.Text = (paused ? "Paused · " : "") + (step == "idle" ? "Ready to run" : $"{portal} · {step}");
        Speed.Text = state["scrape_ms"] == null ? "Direct DOM mapping  /  Hindsight memory" :
            $"DOM scan {state["scrape_ms"]} ms   ·   {state["results"]!.AsArray().Count} submitted";
        PauseButton.IsEnabled = StopButton.IsEnabled = active;
        PauseButton.Content = paused ? "Resume" : "Pause";
        Launchers.IsEnabled = !active && !starting;
        Timeline.Children.Clear();
        foreach (var entry in state["history"]!.AsArray().Reverse())
            Row(Timeline, Portal(entry!["portal"]?.ToString()), entry["step"]!.ToString().Replace('_',' '));
        if (Timeline.Children.Count == 0) Row(Timeline, "No active run", "Choose a portal or run the full sequence.");
        SetQuestion(paused ? null : state["pending"] as JsonObject);
        if (state["error"] != null) Notice.Text = "Run interrupted. Check services and review the current portal.";
        if (!vm.VendorActive || state["run_id"] == null || (runId != null && state["run_id"]!.ToString() != runId)) return;
        runId = state["run_id"]!.ToString();
        vm.VendorProgress(Status.Text);
        if (active) return;
        if (step == "completed" && spokenAnswer) _ = vm.ConfirmSupplierAsync(lifetime.Token);
        spokenAnswer = false;
        stopRegistration.Dispose();
        vm.EndVendor(step switch { "completed" => "Verified", "stopped" => "Cancelled", _ => "Unverified" },
            $"{step} · " + string.Join(", ", state["results"]!.AsArray().Select(x => x!["vendor_code"])));
        runId = null;
    }

    private void SetQuestion(JsonObject? pending)
    {
        string? id = pending?["id"]?.ToString();
        if (id == questionId) return;
        speech?.Cancel();
        questionId = id;
        Review.Visibility = id == null ? Visibility.Collapsed : Visibility.Visible;
        Reply.Clear();
        if (pending == null) return;
        hint = pending["hint"]?.ToString();
        Question.Text = pending["question"]!.ToString();
        Hint.Text = hint == null ? "Operator review required" : "Dossier hint   " + hint;
        HintButton.IsEnabled = hint != null;
        Scroll.ScrollToTop();
        Reply.Focus();
        Speak();
    }

    private async void Speak()
    {
        speech?.Cancel();
        if (Voice.IsChecked != true || questionId is not { } id || !vm.VendorActive) return;
        speech = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = speech.Token;
        try
        {
            var text = await vm.ListenForSupplier(Question.Text, token);
            if (id == questionId && !token.IsCancellationRequested && text.Length > 0) await Offer(id, text, spoken: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (id == questionId) Hint.Text = "Voice unavailable. Type your answer."; }
    }

    private bool spokenAnswer;
    private Task Offer(string? id, string text, bool spoken = false) => Guard(async () =>
    {
        if (id == null || string.IsNullOrWhiteSpace(text)) return;
        spokenAnswer = spoken;
        await Host.Post("runs/answer", new { question_id = id, answer = text.Trim() });
    });

    private async void Run(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!fixtures) return;
        var mode = (string)((Button)sender).Tag;
        var token = vm.BeginVendor(mode, Portal(mode));
        spokenAnswer = false;
        Launchers.IsEnabled = false;
        try
        {
            var state = await Host.Post("runs/start", new { mode, voice = Voice.IsChecked == true });
            runId = state["run_id"]!.ToString();
            stopRegistration = token.Register(() => Dispatcher.InvokeAsync(RequestStop));
        }
        catch { vm.EndVendor("Unverified", "Start failed"); throw; }
    });

    private async void RequestStop() => await Guard(async () => { await Host.Post("runs/stop"); });
    private void Stop(object sender, RoutedEventArgs e)
    {
        speech?.Cancel();
        if (vm.VendorActive) vm.CancelCurrent(); else RequestStop();
    }
    private async void Pause(object sender, RoutedEventArgs e) => await Guard(async () =>
        { await Host.Post("runs/pause?paused=" + (!paused).ToString().ToLowerInvariant()); });
    private void VoiceChanged(object sender, RoutedEventArgs e) => Speak();
    private async void Answer(object sender, RoutedEventArgs e) => await Offer(questionId, Reply.Text);
    private async void UseHint(object sender, RoutedEventArgs e) => await Offer(questionId, hint ?? "");
    private async void AnswerKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await Offer(questionId, Reply.Text); }

    private void Row(Panel panel, string label, string value, Brush? color = null, Button? button = null)
    {
        var line = new DockPanel { Margin = new Thickness(0, 0, 0, 3), LastChildFill = true };
        if (button != null) { DockPanel.SetDock(button, Dock.Right); line.Children.Add(button); }
        var key = new TextBlock { Text = label, Width = 185, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        if (color == null) key.SetResourceReference(ForegroundProperty, "Accent"); else key.Foreground = color;
        line.Children.Add(key);
        line.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        var row = new Border { Child = line, CornerRadius = new CornerRadius(6), Padding = new Thickness(13, 10, 13, 8) };
        row.SetResourceReference(BackgroundProperty, panel.Children.Count % 2 == 0 ? "Subtle" : "Surface");
        panel.Children.Add(row);
    }

    private void ShowMemory(JsonNode data, JsonNode dossier)
    {
        Rules.Children.Clear();
        Events.Children.Clear();
        if (demo)
        {
            Row(Rules, "Synthetic demo", "Northwind Paper · Example supplier");
            Row(Rules, "Example rule", "Use uppercase purchase order codes.");
        }
        else Row(Rules, "Saved rules", $"{dossier["rules"]!.AsArray().Count} rules · Private content hidden");
        foreach (var ev in data["events"]!.AsArray().Reverse().Take(100))
        {
            var layer = ev!["source"]?.ToString() == "cpp_native_watcher" ? "cpp_native_watcher" : ev["layer"]!.ToString();
            Row(Events, $"{ev["operation"]}  /  {layer}", $"{ev["source"] ?? ev["mode"]}   ·   {ev["portal_name"]}\n{ev["result_summary"]}",
                layer switch { "company_data" => Brushes.MediumSeaGreen, "workflow_pref" => Brushes.CornflowerBlue,
                    "portal_rule" => Brushes.DarkOrange, "cpp_native_watcher" => Brushes.MediumOrchid, _ => null });
        }
        if (Events.Children.Count == 0) Row(Events, "Memory stream", "No backend activity yet.");
    }

    private void ShowFacts(JsonNode data)
    {
        Facts.Children.Clear();
        Inbox.Children.Clear();
        Auto.IsChecked = data["auto_promote"]!.GetValue<bool>();
        Supplier.Text = $"{data["facts"]!["legal_name"] ?? "Active supplier"}   /   Local portals";
        foreach (var f in data["facts"]!.AsObject()) Row(Facts, f.Key.Replace('_',' '), f.Value?.ToString() ?? "");
        foreach (var item in data["inbox"]!.AsArray().Reverse())
        {
            var name = item!["filename"]!.ToString();
            var promote = new Button { Content = "Promote to Active Facts", IsEnabled = item["facts"]!.AsObject().Count > 0 };
            promote.Click += async (_, _) => await Guard(async () =>
                { await Host.Post("dossier/promote-ingest", new { filename = name }); previous = ""; });
            Row(Inbox, name, item["status"] + (item["cloud_error"]?.GetValue<bool>() == true ? " · Cloud unavailable" : ""), button: promote);
        }
        if (Inbox.Children.Count == 0) Row(Inbox, "No files yet", "Drop JSON, CSV or searchable PDFs in data/incoming.");
    }

    private void ShowReceipts(JsonNode data)
    {
        Audit.Children.Clear();
        foreach (var record in data.AsArray())
        {
            var path = Path.GetFullPath(record!["receipt"]!.ToString());
            var open = new Button { Content = "Open receipt" };
            open.Click += async (_, _) => await Guard(() =>
            {
                if (path.StartsWith(Host.Data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && Path.GetExtension(path) == ".json" && File.Exists(path))
                    Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path } });
                return Task.CompletedTask;
            });
            Row(Audit, Portal(record["portal_name"]!.ToString()) + "\n" + record["vendor_code"],
                $"{DateTimeOffset.Parse(record["timestamp"]!.ToString()).LocalDateTime:g}\n{record["elapsed_seconds"]} s   ·   {record["questions_asked"]} questions", button: open);
        }
        if (Audit.Children.Count == 0) Row(Audit, "No receipts yet", "Saved receipts appear here.");
    }

    private async void AutoChanged(object sender, RoutedEventArgs e) => await Guard(async () =>
        { await Host.Post("dossier/auto-promote?enabled=" + (Auto.IsChecked == true)); });
    private async void Import(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var picker = new OpenFileDialog { Filter = "Company data|*.json;*.csv;*.pdf" };
        if (picker.ShowDialog() != true || !Confirm("Replace the active supplier and learned rules with this dataset?")) return;
        var filename = Guid.NewGuid().ToString("N")[..8] + "-" + Path.GetFileName(picker.FileName);
        string folder = Directory.CreateDirectory(Path.Combine(Host.Data, "incoming")).FullName;
        File.Copy(picker.FileName, Path.Combine(folder, filename));
        await Host.Post("ingest-dossier", new { filename });
        await Host.Post("dossier/promote-ingest?replace=true", new { filename });
        previous = "";
    });

    private bool Confirm(string prompt) => MessageBox.Show(Window.GetWindow(this), prompt, "VendorSync AI",
        MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    private async void Reset(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (Confirm("Discard active facts and rules and restore the cold demo?"))
            await Host.Post("reset-demo", new { cold_start = true });
    });
    private async void Restart(object sender, RoutedEventArgs e) => await Guard(Connect);
    private void ProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Field6 == null || Provider.SelectedItem is not ComboBoxItem item) return;
        string? selected = item.Content?.ToString();
        string current = Field6.Text.Trim();
        if (selected == "ollama" && (string.IsNullOrWhiteSpace(current) || current is "gpt-5.4-mini" or "gemini-2.5-flash" or "grok-3-mini"))
            Field6.Text = "qwen3:8b";
        else if (selected == "gemini" && (string.IsNullOrWhiteSpace(current) || current is "qwen3:8b" or "gpt-5.4-mini" or "grok-3-mini"))
            Field6.Text = "gemini-2.5-flash";
        else if (selected == "grok" && (string.IsNullOrWhiteSpace(current) || current is "qwen3:8b" or "gpt-5.4-mini" or "gemini-2.5-flash"))
            Field6.Text = "grok-3-mini";
    }

    private async void Save(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (demo || active || starting) throw new InvalidOperationException("Save settings in a normal session with services idle.");
        string Key(PasswordBox box, string old) => box.Password.Length > 0 ? box.Password.Trim() : old;
        var updated = new VendorKeys(Key(Field2, keys.Hindsight), Field0.Text.Trim(), Field1.Text.Trim(),
            ((ComboBoxItem)Provider.SelectedItem).Content.ToString()!, Field6.Text.Trim(),
            Key(Field3, keys.OpenAI), Key(Field4, keys.Anthropic), Key(Field5, keys.Gemini), Key(GrokKey, keys.Grok));
        if (updated.Provider is "gemini" or "grok")
            updated = updated with { Model = updated.Provider == "gemini" ? "gemini-2.5-flash" : "grok-3-mini" };
        else if (updated.Provider == "ollama" && (string.IsNullOrWhiteSpace(updated.Model) || updated.Model == "gpt-5.4-mini"))
            updated = updated with { Model = "qwen3:8b" };
        Field6.Text = updated.Model;
        if (updated.Url != keys.Url && updated.Hindsight.Length > 0 && Field2.Password.Length == 0)
            throw new InvalidOperationException("Re-enter the Hindsight key for the new destination.");
        updated.Save(VendorKeys.Vault);
        keys = updated;
        vm.UseVendorMemory(keys);
        Field2.Clear(); Field3.Clear(); Field4.Clear(); Field5.Clear(); GrokKey.Clear();
        await Connect();
    });
    private async void Forget(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (demo || active || starting || !Confirm("Remove the saved VendorSync provider settings?")) return;
        File.Delete(VendorKeys.Vault);
        Field2.Clear(); Field3.Clear(); Field4.Clear(); Field5.Clear(); GrokKey.Clear();
        keys = new();
        Start();
        await Task.CompletedTask;
    });

    private void Chrome(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        switch (((Button)sender).Tag)
        {
            case "0": SystemCommands.MinimizeWindow(window); break;
            case "1": if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                      else SystemCommands.MaximizeWindow(window); break;
            default: SystemCommands.CloseWindow(window); break;
        }
    }

    private async void OpenWebsite(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!fixtures) return;
        if (!await Host.Healthy(false, true)) throw new IOException("Test website unavailable. Restart services in Settings.");
        Process.Start(new ProcessStartInfo(Host.Website.AbsoluteUri) { UseShellExecute = true });
    });

    private void MoreSettings(object sender, RoutedEventArgs e) => assistant("Settings");
    private void Navigate(object sender, RoutedEventArgs e) => Display(int.Parse((string)((Button)sender).Tag));
    private void Display(int index)
    {
        if (index is 4 or 6 or 7 or 8)
        {
            if (!vm.Busy) assistant(index switch { 6 => "BrowserAutopilot", 7 => "Memory", 8 => "ExcelAutopilot", _ => "Conversation" });
            return;
        }
        page = index;
        previous = "";
        Title.Text = new[] { "Autopilot", "Memory & Rules  /  Hindsight", "Company Dossier & Vault", "Audit & Receipts", "", "Settings" }[page];
        var panels = new StackPanel?[] { Pilot, Memory, Dossier, Audit, null, Preferences };
        for (int i = 0; i < panels.Length; i++)
        {
            if (panels[i] is { } target) target.Visibility = i == page ? Visibility.Visible : Visibility.Collapsed;
            var button = Navigation.Children.OfType<Button>().Single(b => (string)b.Tag == i.ToString());
            if (i == page) button.SetResourceReference(BackgroundProperty, "RailSelect");
            else button.ClearValue(BackgroundProperty);
        }
        Scroll.ScrollToTop();
    }

    internal async Task Shutdown()
    {
        closed = true;
        lifetime.Cancel();
        stopRegistration.Dispose();
        if (vm.VendorActive && host != null)
        {
            try { await host.Post("runs/stop").WaitAsync(TimeSpan.FromSeconds(7)); } catch (Exception) { }
            vm.EndVendor("Cancelled", "Desktop shutdown");
        }
        host?.Dispose();
    }
}
