using VendorSyncAI.Core;
using VendorSyncAI.Security;
using VendorSyncAI.Voice;

namespace VendorSyncAI.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private RunItem? vendorRun;
    private readonly SemaphoreSlim questionAudio = new(1);
    internal bool VendorActive => vendorRun != null;
    internal CancellationToken BeginVendor(string modeName, string title)
    {
        ui.VerifyAccess();
        if (!Editable || paused || stopped || voiceListening || voiceStopping)
            throw new InvalidOperationException("Finish the active task or voice session first. After emergency stop, start a new Assistant conversation.");
        var owner = new UserAuthority([new ScopeGrant("vendor.submit", modeName)]);
        var run = new RunItem(title, "VendorSync AI", Guid.NewGuid()) { State = "Running", Plan = title };
        // The operator selected the specific local route in the trusted launch control.
        var action = new ActionBinding(run.Id, Guid.NewGuid(), "vendor.submit", Risk.HighImpact,
            new ActionDetails(modeName, title, modeName));
        var review = owner.Policy.Evaluate(action, TimeSpan.FromSeconds(10));
        if (!owner.Policy.Consume(review, action, owner.Approve(review)))
            throw new InvalidOperationException("Launch permission expired.");
        authority = owner;
        vendorRun = run;
        Begin(title);
        thread.Session.Start(run, acceptsRevisions: false);
        inspected = run;
        Runs.Insert(0, run);
        thread.Runs.Add(run);
        Refresh();
        return cancel!.Token;
    }

    internal void VendorProgress(string step)
    {
        if (vendorRun is not { } run || run.Progress == step) return;
        run.Progress = step;
        run.Events.Add(step);
        run.Step(Guid.NewGuid(), step).State = "Observed";
    }

    internal void EndVendor(string state, string detail)
    {
        if (vendorRun is not { } run) return;
        run.State = state;
        run.Detail = detail;
        run.Finished = DateTimeOffset.UtcNow;
        thread.Session.Finish(run);
        vendorRun = null;
        authority = null;
        WriteLocal(Snapshot());
        End();
    }

    internal async Task ConfirmSupplierAsync(CancellationToken token)
    {
        if (MicMuted || !CompanionDesktopAvailable) return;
        try { await EnsureVoiceCoordinator().SpeakAsync("Completed. Your receipt is ready.", token); }
        catch (OperationCanceledException) { }
        catch (Exception) { AppendHudLog("Voice", "WARN", "Voice confirmation unavailable."); }
    }

    internal async Task<string> ListenForSupplier(string prompt, CancellationToken token)
    {
        await questionAudio.WaitAsync(token);
        try
        {
            if (!VendorActive || MicMuted || !CompanionDesktopAvailable) return "";
            var core = EnsureVoiceCoordinator();
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var executionHandler = core.ActiveExecution;
            var cloud = core.CloudTranscription;
            try
            {
                core.ActiveExecution = null;
                core.CloudTranscription = null;
                await core.SpeakAsync(prompt, token);
                await core.StartListeningAsync((transcript, _) =>
                {
                    if (transcript.Confidence is not < .6f && !string.IsNullOrWhiteSpace(transcript.Text))
                        answer.TrySetResult(transcript.Text.Trim());
                    return Task.FromResult<string?>(null);
                }, token);
                var text = await answer.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                if (VoiceSessionCoordinator.IsStopCommand(text)) { CancelCurrent(); return ""; }
                return text;
            }
            finally
            {
                await core.StopListeningAsync();
                core.ActiveExecution = executionHandler;
                core.CloudTranscription = cloud;
            }
        }
        finally { questionAudio.Release(); }
    }
}
