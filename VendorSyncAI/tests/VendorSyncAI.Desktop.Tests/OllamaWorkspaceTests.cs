using System.IO;
using System.Windows.Threading;
using VendorSyncAI.Core;
using VendorSyncAI.Desktop;
using VendorSyncAI.Providers;
using VendorSyncAI.Storage;

namespace VendorSyncAI.Desktop.Tests;

[Collection(nameof(DesktopWindowCollection))]
public sealed class OllamaWorkspaceTests
{
    private static Task OnDesktop(Func<Task> test, int timeoutSeconds = 20)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var screen = new Mutex(false, @"Local\VendorSyncAI-WPF-test-display");
            try
            {
                if (!screen.WaitOne(TimeSpan.FromSeconds(45)))
                {
                    done.TrySetException(new TimeoutException("Desktop fixture is busy."));
                    return;
                }
            }
            catch (AbandonedMutexException) { }
            var ui = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
            ui.BeginInvoke(new Action(async () =>
            {
                try { await test().WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { ui.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            try { Dispatcher.Run(); }
            finally { screen.ReleaseMutex(); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds + 45));
    }

    private sealed class ScriptedConnection(Func<AgentRequest, CancellationToken, Task<AgentReply>> respond)
        : IDesktopConnection, IAgentProvider
    {
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public Task<ProviderReply> RequestAsync(string instruction, CancellationToken cancellation) =>
            Task.FromResult<ProviderReply>(new Conversation("ok"));
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation) =>
            respond(request, cancellation);
        public void Dispose() { }
    }

    [Fact]
    public void DotEnvLoaderReadsAndNormalizesOllamaConfig()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(tempDir.FullName, ".env"),
                "OLLAMA_BASE_URL=http://127.0.0.1:11434\nOLLAMA_MODEL=qwen3:8b\n");
            var env = DotEnvLoader.Load(tempDir.FullName);
            Assert.Equal("http://127.0.0.1:11434/v1", env.OllamaBaseUrl);
            Assert.Equal("qwen3:8b", env.OllamaModel);
        }
        finally { tempDir.Delete(true); }
    }

    [Fact]
    public Task StartupDefaultsToLocalOllamaWhenNoCloudConfigured() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) =>
            new ScriptedConnection((_, _) => Task.FromResult(new AgentReply("ok", []))));
        vm.TryAutoConfigureEnvProvider(new HindsightConfig(
            "", "https://api.hindsight.ai", "vendorsync-org-bank", null,
            OllamaBaseUrl: "http://localhost:11434/v1",
            OllamaModel: "qwen3:8b"));

        Assert.NotNull(vm.ActiveProfile);
        Assert.Equal(ProviderKind.Ollama, vm.ActiveProfile.Saved.Kind);
        Assert.Equal("qwen3:8b", vm.ActiveProfile.Config.Model);
        Assert.Equal("Ollama · qwen3:8b", vm.HeaderModelLabel);
        Assert.True(vm.HasConnectedModel);
        Assert.False(vm.ShowConnectBanner);
    });

    [Fact]
    public Task StartupPreservesCloudKeyWhileKeepingOllamaAvailableForSwitching() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) =>
            new ScriptedConnection((_, _) => Task.FromResult(new AgentReply("ok", []))));
        vm.TryAutoConfigureEnvProvider(new HindsightConfig(
            "", "https://api.hindsight.ai", "vendorsync-org-bank", null,
            GeminiApiKey: "AIzaSyTestFakeKey12345678901234567890",
            OllamaBaseUrl: "http://localhost:11434/v1",
            OllamaModel: "qwen3:8b"));

        Assert.NotNull(vm.ActiveProfile);
        Assert.Equal(ProviderKind.Gemini, vm.ActiveProfile.Saved.Kind);
        var ollama = Assert.Single(vm.Profiles, p => p.Saved.Kind == ProviderKind.Ollama);
        vm.ActiveProfile = ollama;
        Assert.Equal(ProviderKind.Ollama, vm.ActiveProfile.Saved.Kind);
        Assert.Equal("Ollama · qwen3:8b", vm.HeaderModelLabel);
    });

    [Fact]
    public Task ZeroConfigOllamaWorksWithoutApiKeyAndAssistantReplyStripsThink() => OnDesktop(async () =>
    {
        Assert.Equal("Hello!", AssistantReply.Clean("<think>hidden thought</think>\n\nHello!"));
        Assert.Equal("", AssistantReply.Clean("<think>still streaming"));
        Assert.Equal("Saved reply.", AssistantReply.DisplaySavedReply("<think>hidden</think>\n\nSaved reply.", false));

        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) =>
            new ScriptedConnection((_, _) => Task.FromResult(new AgentReply("ok", []))));
        Assert.True(vm.ConfigureZeroConfig(ProviderKind.Ollama, "", remember: false), vm.Feedback);
        Assert.True(vm.ConfigureZeroConfig(ProviderKind.Ollama, "", remember: false), vm.Feedback);
        Assert.Single(vm.Profiles, p => p.Saved.Kind == ProviderKind.Ollama);
        Assert.Equal(ProviderKind.Ollama, vm.ActiveProfile!.Saved.Kind);
        Assert.Equal("http://localhost:11434/v1/chat/completions", vm.ActiveProfile.Config.Destination.AbsoluteUri);
        Assert.Equal("qwen3:8b", vm.ActiveProfile.Config.Model);
    });

    [Fact]
    public Task CloudQuotaOrRateLimitFallsBackToLocalOllama() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (cfg, _) =>
        {
            if (cfg.ProviderId == "Google Gemini")
            {
                return new ScriptedConnection((_, _) => throw new ProviderFailure(
                    "HTTP 429. Provider quota exhausted.", FailureKind.Provider)
                {
                    HttpStatus = 429,
                    IsQuotaExhausted = true
                });
            }
            return new ScriptedConnection((_, _) =>
                Task.FromResult(new AgentReply("<think>fast check</think>\n\nAnswered by local Ollama.", [])));
        });

        vm.TryAutoConfigureEnvProvider(new HindsightConfig(
            "", "https://api.hindsight.ai", "vendorsync-org-bank", null,
            GeminiApiKey: "AIzaSyTestFakeKey12345678901234567890",
            OllamaBaseUrl: "http://localhost:11434/v1",
            OllamaModel: "qwen3:8b"));

        Assert.Equal(ProviderKind.Gemini, vm.ActiveProfile!.Saved.Kind);
        vm.Input = "Hello";
        await vm.SubmitAsync();

        Assert.Equal("ConversationalReply", vm.Inspected!.State);
        Assert.Contains(vm.Inspected.Steps, s => s.Name == "provider.fallback" && s.State == "Verified");
        var assistantMsg = vm.SelectedThread.Messages.Last();
        Assert.Equal("Ollama (Local) · model", assistantMsg.Author);
        Assert.Equal("Answered by local Ollama.", assistantMsg.Text);
    });
}
