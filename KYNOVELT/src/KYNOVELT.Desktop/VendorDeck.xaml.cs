using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KYNOVELT.Desktop;

public partial class VendorDeck : UserControl
{
    private readonly WorkspaceViewModel vm;
    private readonly Action<bool> assistant;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? session, speech;
    private CancellationTokenRegistration stopRegistration;
    private VendorServices? host;
    private VendorKeys keys = new();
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

    internal VendorDeck(WorkspaceViewModel workspace, Action<bool> open)
    {
        InitializeComponent();
        vm = workspace;
        assistant = open;
        Display(0);
        Launchers.IsEnabled = false;
    }

    internal async void Start() => await Guard(async () =>
    {
        keys = demo ? new() : VendorKeys.Load(VendorKeys.Vault);
        Field0.Text = keys.Url;
        Field1.Text = keys.Bank;
        Field6.Text = keys.Model;
        Provider.SelectedIndex = Math.Max(0, Array.IndexOf(new[] { "local", "openai", "anthropic", "gemini" }, keys.Provider));
        await Connect();
        if (demo && Environment.GetCommandLineArgs().Contains("--benchmark"))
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
        catch (Exception ex) { Notice.Text = ex.Message; }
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
                ("OpenAI", keys.OpenAI), ("Anthropic", keys.Anthropic), ("Gemini", keys.Gemini) }
                .Where(x => x.Item2.Length > 0).Select(x => x.Item1).DefaultIfEmpty("None"));
            host = new(data: demo ? Path.Combine(VendorServices.Locate(), ".runtime", demoId) : null);
            await host.Start(keys);
            ct.ThrowIfCancellationRequested();
            _ = Watch(host, ct);
            _ = Refresh(host, ct);
        }
        catch
        {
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
                var portals = await bridge.Healthy(false);
                var website = await bridge.Healthy(false, true);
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
                Connection.Text = (health["hindsight_mode"]!.ToString() == "live_cloud" ? "Hindsight Cloud" : "Local mirror") +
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
        if (state["error"] != null) Notice.Text = state["error"]!.ToString();
        if (!vm.VendorActive || state["run_id"] == null || (runId != null && state["run_id"]!.ToString() != runId)) return;
        runId = state["run_id"]!.ToString();
        vm.VendorProgress(Status.Text);
        if (active) return;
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
            if (id == questionId && !token.IsCancellationRequested && text.Length > 0) await Offer(id, text);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (id == questionId) Hint.Text = "Voice unavailable. Type your answer."; }
    }

    private Task Offer(string? id, string text) => Guard(async () =>
    {
        if (id == null || string.IsNullOrWhiteSpace(text)) return;
        await Host.Post("runs/answer", new { question_id = id, answer = text.Trim() });
    });

    private async void Run(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var mode = (string)((Button)sender).Tag;
        var token = vm.BeginVendor(mode, Portal(mode));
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
        foreach (var rule in dossier["rules"]!.AsArray()) Row(Rules, "Learned rule", rule!["rule"]!.ToString());
        foreach (var ev in data["events"]!.AsArray().Reverse().Take(100))
        {
            var layer = ev!["source"]?.ToString() == "cpp_native_watcher" ? "cpp_native_watcher" : ev["layer"]!.ToString();
            Row(Events, $"{ev["operation"]}  /  {layer}", $"{ev["source"] ?? ev["mode"]}   ·   {ev["portal_name"]}\n{ev["result_summary"]}",
                layer switch { "company_data" => Brushes.MediumSeaGreen, "workflow_pref" => Brushes.CornflowerBlue,
                    "portal_rule" => Brushes.DarkOrange, "cpp_native_watcher" => Brushes.MediumOrchid, _ => null });
        }
        if (Events.Children.Count == 0) Row(Events, "Memory stream", "Run a portal to view Hindsight activity.");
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
        if (Audit.Children.Count == 0) Row(Audit, "No receipts yet", "Completed submissions appear here.");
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
    private async void Save(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (demo || active || starting) throw new InvalidOperationException("Save settings in a normal session with services idle.");
        string Key(PasswordBox box, string old) => box.Password.Length > 0 ? box.Password.Trim() : old;
        var updated = new VendorKeys(Key(Field2, keys.Hindsight), Field0.Text.Trim(), Field1.Text.Trim(),
            ((ComboBoxItem)Provider.SelectedItem).Content.ToString()!, Field6.Text.Trim(),
            Key(Field3, keys.OpenAI), Key(Field4, keys.Anthropic), Key(Field5, keys.Gemini));
        if (updated.Url != keys.Url && updated.Hindsight.Length > 0 && Field2.Password.Length == 0)
            throw new InvalidOperationException("Re-enter the Hindsight key for the new destination.");
        updated.Save(VendorKeys.Vault);
        keys = updated;
        Field2.Clear(); Field3.Clear(); Field4.Clear(); Field5.Clear();
        await Connect();
    });
    private async void Forget(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (demo || active || starting || !Confirm("Remove the saved VendorSync provider settings?")) return;
        File.Delete(VendorKeys.Vault);
        Field2.Clear(); Field3.Clear(); Field4.Clear(); Field5.Clear();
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
        if (!await Host.Healthy(false, true)) throw new IOException("Test website unavailable. Restart services in Settings.");
        Process.Start(new ProcessStartInfo(Host.Website.AbsoluteUri) { UseShellExecute = true });
    });

    private void MoreSettings(object sender, RoutedEventArgs e) => assistant(true);
    private void Navigate(object sender, RoutedEventArgs e) => Display(int.Parse((string)((Button)sender).Tag));
    private void Display(int index)
    {
        if (index == 4) { if (!vm.Busy) assistant(false); return; }
        page = index;
        previous = "";
        Title.Text = new[] { "Autopilot", "Memory & Rules  /  Hindsight", "Company Dossier & Vault", "Audit & Receipts", "", "Settings" }[page];
        var panels = new StackPanel?[] { Pilot, Memory, Dossier, Audit, null, Preferences };
        for (int i = 0; i < panels.Length; i++)
        {
            if (panels[i] is { } target) target.Visibility = i == page ? Visibility.Visible : Visibility.Collapsed;
            var button = (Button)Navigation.Children[i];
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
