using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using VendorSyncAI.Voice;

namespace VendorSyncAI.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private static void Press(Button button)
    {
        if (!button.IsVisible || !button.IsEnabled) throw new InvalidOperationException("Button unavailable");
        ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) yield return found;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }

    // Only enabled by explicit, isolated Release diagnostics. Capture no recordings or transcript text in logs.
    private async Task CheckDevicesAsync(MainWindow window, Action<string> log, Action<bool, string> check, CancellationToken ct)
    {
        await Task.Delay(600, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(65));
        async Task Until(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(40, timeout.Token);
        }
        Press(window.ChatPanel.VoiceEntry);
        await Until(() => VoiceStateLabel is "Listening" or "Unavailable");
        var hud = Application.Current.Windows.OfType<VoiceModeWindow>().Single();
        float micPeak = 0;
        if (voiceCoordinator != null) voiceCoordinator.InputLevelChanged += (_, level) => micPeak = Math.Max(micPeak, level);
        await Task.Delay(1800, ct);
        check(voiceCoordinator?.LocalVadFramesProcessed > 0 && VoiceStateLabel == "Listening" && ActiveMicrophone.Length > 0,
            $"physical microphone frames={voiceCoordinator?.LocalVadFramesProcessed} peak={micPeak:F6} meter={hud.VoicePanel.VoiceOrb.InputLevel:F4} phase={VoicePhase}");
        hud.Close();
        await Until(() => !voiceListening && !voiceStopping);
        RebuildVoiceCoordinatorIfIdle();
        CompanionVoiceFactory = (config, models) => VoiceEngineFactory.CreateCoordinator(config with { AllowBargeIn = false }, models,
            new WindowsAudioInputCapture { LoopbackDiagnostic = true });
        var bar = Application.Current.Windows.OfType<WorkWindow>().Single();
        var coordinator = EnsureVoiceCoordinator();
        double peak = 0, playback = 0;
        bool spoken = false;
        coordinator.InputLevelChanged += (_, level) =>
        {
            peak = Math.Max(peak, level);
            if (spoken) playback = Math.Max(playback, level);
        };
        coordinator.SpokenResponseStarted += (_, _) => spoken = true;
        coordinator.Faulted += (_, e) => log("FAIL capture " + e.GetType().Name);
        var phases = new List<string>();
        var timer = new System.Diagnostics.Stopwatch();
        long stt = -1, endpoint = -1;
        bool visible = true;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(VoicePhase)) return;
            var current = Application.Current.Windows.OfType<VoiceModeWindow>().FirstOrDefault();
            if (current == null) return;
            string phase = VoicePhase;
            if (phase == "Transcribing") endpoint = timer.ElapsedMilliseconds;
            if (phase == "Thinking") stt = timer.ElapsedMilliseconds - endpoint;
            visible &= current.IsVisible && bar.IsVisible;
            phases.Add(phase);
            log("Phase " + phase);
            ui.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, () =>
            {
                if (VoicePhase == phase && current.IsVisible)
                    check(current.VoicePanel.LivePhase.Text == phase && bar.TaskHint.Text == phase, "HUD and bar " + phase);
            });
        };
        Press(bar.VoiceEntry);
        await Until(() => VoiceStateLabel == "Listening");
        check(VoiceConversationEnabled && AutoSpeakReplies && !MicMuted, "voice conversation enabled");
        await hindsightClient!.RetainUserIdentityAsync("Sample", cancellation: ct);
        using var speaker = new WindowsSpeechSynthesizer();
        using var output = new WindowsAudioOutputPlayer();
        int index = 0;
        foreach (var (phrase, word, expected) in new[] { ("Hello", "hello", "Sample"),
            ("What is my name?", "name", "Sample"), ("Good morning", "morning", "Sample") })
        {
            int before = thread.Messages.Count;
            var sample = await speaker.SynthesizeAsync(phrase, ct);
            var pcm = PcmAudioUtilities.DecodeToMono16kFloat(sample);
            // WASAPI loopback sends no packets during hardware idle. Render the silence as well.
            var test = new float[4800 + pcm.Length + 32000];
            pcm.CopyTo(test, 4800);
            spoken = false;
            playback = 0;
            stt = endpoint = -1;
            phases.Clear();
            phases.Add(VoicePhase);
            timer.Restart();
            await output.PlayAsync(new("audio/wav", PcmAudioUtilities.Float32ToWav(test, 16000)), ct);
            for (int i = 0; i < 180 && !(spoken && VoicePhase == "Listening"); i++) await Task.Delay(100, ct);
            int tail = Array.FindLastIndex(pcm, x => Math.Abs(x) > 0.01f);
            long silence = endpoint - (4800 + tail) / 16;
            string turn = "turn " + ++index;
            check(peak > 0 && coordinator.LocalVadFramesProcessed > 0, $"{turn} loopback frames={coordinator.LocalVadFramesProcessed}");
            check(thread.Messages.Skip(before).Count(m => !m.IsAssistant && m.Run == null && m.Text.Contains(word, StringComparison.OrdinalIgnoreCase)) == 1 &&
                thread.Messages.Skip(before).Any(m => m.IsAssistant && m.Text.Contains(expected)), turn + " transcript and answer");
            check(phases.SequenceEqual(["Listening", "Transcribing", "Thinking", "Speaking", "Listening"]) &&
                visible && LiveTranscription.Length == 0 && SpokenResponse.Length == 0, turn + " phases, HUD and reset");
            check(stt is >= 0 and < 3000 && silence is >= 900 and <= 1500, $"{turn} STT={stt}ms silence={silence}ms");
            check(spoken && playback > 0, $"{turn} speaker TTS loopback={playback:F4}");
            await Task.Delay(700, ct);
        }
        Application.Current.Windows.OfType<VoiceModeWindow>().Single().Close();
    }
}
