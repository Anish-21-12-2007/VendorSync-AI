using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using VendorSyncAI.Core;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

internal sealed record SavedLink(string Label, string Url);

internal sealed partial class WorkspaceViewModel
{
    private string linksPath = "";
    private bool useRegularChrome;
    public ObservableCollection<SavedLink> SavedLinks { get; } = [];
    public bool AttachSignedIn
    {
        get => useRegularChrome;
        set { if (Set(ref useRegularChrome, value) && chromeAutopilot != null) chromeAutopilot.AttachSignedIn = value; }
    }

    private static string VendorRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VendorSyncAI");

    private void InitializeLinks(string root)
    {
        linksPath = Path.Combine(root, "saved_links.json");
        if (!File.Exists(linksPath)) return;
        try
        {
            foreach (var item in JsonSerializer.Deserialize<SavedLink[]>(File.ReadAllText(linksPath)) ?? [])
                SavedLinks.Add(ValidateLink(item.Url, item.Label));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or RejectedRequest or ArgumentException)
        {
            AutopilotStatusText = "Some saved links could not be read.";
        }
    }

    private static SavedLink ValidateLink(string url, string? label)
    {
        var uri = BrowserAutomationService.ValidateBrowserUri(url);
        var title = string.IsNullOrWhiteSpace(label) ? uri.Host : label.Trim();
        SecretGuard.EnsureNonSecret(title, nameof(label));
        SecretGuard.EnsureNonSecret(uri.AbsoluteUri, nameof(url));
        if (Regex.IsMatch(uri.Query, @"(?i)[?&](password|token|access_token|api_key|signature)="))
            throw new RejectedRequest("Use a link without credentials.");
        return new(title, uri.AbsoluteUri);
    }

    internal void ChangeLinks(string? label, SavedLink? remove = null)
    {
        try
        {
            var next = SavedLinks.ToList();
            if (remove != null) next.Remove(remove);
            else
            {
                var link = ValidateLink(AutopilotUrlInput, label);
                if (next.Any(l => l.Url != link.Url && l.Label.Equals(link.Label, StringComparison.OrdinalIgnoreCase)))
                {
                    AutopilotStatusText = "Choose a different name for this link.";
                    return;
                }
                next.RemoveAll(l => l.Url == link.Url);
                next.Add(link);
            }
            SecretGuard.EnsureSafeDirectory(Path.GetDirectoryName(linksPath)!);
            var tmp = linksPath + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, JsonSerializer.Serialize(next));
            File.Move(tmp, linksPath, true);
            SavedLinks.Clear();
            foreach (var item in next) SavedLinks.Add(item);
            AutopilotStatusText = remove == null ? "Link saved on this device." : "Saved link removed.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or RejectedRequest or InvalidOperationException)
        {
            AutopilotStatusText = "Could not update saved links. Use a valid HTTPS URL without credentials and check local storage.";
        }
    }

    internal static bool ScreenRequest(string text) => !TryExtractUrl(text, out _) &&
        Regex.IsMatch(text.Trim(), @"(?i)^(?:(?:please |can you |could you )?(?:auto-?fill|fill|complete|inspect|analy[sz]e|read|check)\b.{0,65}\bform\b|(?:inspect|read|describe|check|what|which|do you|can you|is there|show me|tell me|look at)\b.{0,100}\b(?:screen|tab|browser|form|chrome|window|desktop)\b|(?:my |the |current |active )?(?:screen|tab|browser|desktop|window)[?!.]*$)");

    private string SafeObservation(string text)
    {
        var safe = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !w.Contains("://") && !w.Contains('@') && !w.StartsWith("www.", StringComparison.OrdinalIgnoreCase)));
        if (ContainsSessionSecret(safe) || EntryContent.LooksSecret(safe) || SecretGuard.ContainsSecretPattern(safe)) return "";
        return SecretGuard.Redact(safe[..Math.Min(900, safe.Length)]);
    }

    private async Task<string> InspectScreenAsync(string request, CancellationToken ct)
    {
        bool browser = request.Split(' ').Any(w => w is "tab" or "form" or "chrome" or "browser");
        var window = await Task.Run(() =>
        {
            var windows = DesktopTarget.Discover([], ct);
            return windows.Where(w => !browser || w.Application == "Google Chrome")
                .OrderByDescending(DesktopTarget.IsForegroundSurface).FirstOrDefault();
        }, ct).WaitAsync(TimeSpan.FromSeconds(4), ct);
        if (browser || window == null || window.Application == "Google Chrome")
        {
            var tab = await ActiveTabAsync(false, ct);
            if (tab != null && tab.Title.Length > 0 && chromeAutopilot!.IsConnected)
            {
                string kind = tab.IsGoogleForm ? "Google Form" : tab.Fields.Count > 0 ? "web form" : "page";
                string text = await chromeAutopilot.ReadVisibleTextAsync(ct);
                return $"Chrome {kind} · {SafeObservation(tab.Title)} · {tab.Fields.Count} editable fields. " + SafeObservation(text);
            }
        }
        if (window == null) return "I couldn't identify a visible window or Chrome tab.";
        return await InspectWindowAsync(window, ct);
    }

    private async Task<string> InspectWindowAsync(DesktopCandidate window, CancellationToken ct)
    {
        var labels = await Task.Run(() =>
        {
            var names = new List<string>();
            var walker = TreeWalker.ControlViewWalker;
            int visited = 0;
            void Read(AutomationElement node, int depth)
            {
                if (++visited > 160 || depth > 10 || names.Count >= 16) return;
                ct.ThrowIfCancellationRequested();
                var info = node.Current;
                if (info.IsOffscreen || info.IsPassword || info.ControlType == ControlType.Edit) return;
                if ((info.ControlType == ControlType.Text || info.ControlType == ControlType.TabItem ||
                     info.ControlType == ControlType.Button) && info.Name.Length is > 0 and < 140) names.Add(info.Name);
                for (var child = walker.GetFirstChild(node); child != null && visited < 160 && names.Count < 16;
                     child = walker.GetNextSibling(child)) Read(child, depth + 1);
            }
            try { Read(AutomationElement.FromHandle(window.Handle), 0); }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            return string.Join(", ", names.Distinct());
        }, ct).WaitAsync(TimeSpan.FromSeconds(4), ct);
        string position = DesktopTarget.IsForegroundSurface(window) ? "Foreground" : "Visible";
        return $"{position} window · {window.Application} · {SafeObservation(window.Title)}. {SafeObservation(labels)}";
    }

    // Only read Chrome's toolbar, never a page edit control. No pixels or URLs go to a model.
    private static string? ReadChromeAddress(CancellationToken ct)
    {
        foreach (var candidate in DesktopTarget.Discover([], ct).Where(w => w.Application == "Google Chrome"))
        try
        {
            var window = AutomationElement.FromHandle(candidate.Handle);
            var address = window.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, candidate.Pid),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new OrCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, "OmniboxViewViews"),
                    new PropertyCondition(AutomationElement.NameProperty, "Address and search bar"))));
            if (address?.TryGetCurrentPattern(ValuePattern.Pattern, out object pattern) != true) continue;
            string value = ((ValuePattern)pattern).Current.Value;
            if (!value.Contains("://")) value = "https://" + value;
            return BrowserAutomationService.ValidateBrowserUri(value).AbsoluteUri;
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or RejectedRequest or System.Runtime.InteropServices.COMException) { }
        return null;
    }

    private async Task<AutopilotPageInspection?> ActiveTabAsync(bool form, CancellationToken ct)
    {
        AutopilotPageInspection? page;
        try { page = await chromeAutopilot!.InspectActiveAsync(ChromeLocalState, form, ct); }
        catch (Exception ex) when (!form && !ct.IsCancellationRequested &&
            ex is TimeoutException or OperationCanceledException or System.Net.WebSockets.WebSocketException or IOException or RejectedRequest)
        {
            // An unavailable DevTools target must not suppress local UI Automation.
            return null;
        }
        if (page != null || !AttachSignedIn) return page;
        string? address = await Task.Run(() => ReadChromeAddress(ct), ct).WaitAsync(TimeSpan.FromSeconds(4), ct);
        if (address == null || SecretGuard.ContainsSecretPattern(address)) return null;
        if (!form) return new(address, "", address.Contains("docs.google.com/forms/"), false, []);
        throw new RejectedRequest("The visible Chrome tab needs a DevTools connection. Paste the link to fill a new tab.");
    }
}
