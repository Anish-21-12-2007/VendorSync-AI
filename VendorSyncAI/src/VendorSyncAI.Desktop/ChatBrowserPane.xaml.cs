using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

public partial class ChatBrowserPane : UserControl
{
    private EmbeddedWebViewHost? host;
    private bool disposed;

    public ChatBrowserPane()
    {
        InitializeComponent();
        Loaded += (_, _) => EnsureHost();
    }

    private EmbeddedWebViewHost EnsureHost()
    {
        if (host != null) return host;
        host = new EmbeddedWebViewHost(InnerWebView);
        host.NavigationStateChanged += (url, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (disposed || DataContext is not WorkspaceViewModel vm) return;
                if (!string.IsNullOrWhiteSpace(url) && !AddressBox.IsFocused)
                    vm.ChatBrowserUrl = url;
            });
        };
        host.FieldEditedByUser += edit =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (disposed || DataContext is not WorkspaceViewModel vm) return;
                vm.RecordEmbeddedUserEdit(edit);
            });
        };
        return host;
    }

    public async Task OpenAndOptionallyFillAsync(string url, bool autoFill = false)
    {
        if (disposed || DataContext is not WorkspaceViewModel vm || string.IsNullOrWhiteSpace(url)) return;
        var wv = EnsureHost();
        vm.ChatBrowserStatus = "Loading…";
        if (!await wv.EnsureInitializedAsync())
        {
            PlaceholderMsg.Text = wv.RuntimeUnavailableReason ?? "WebView2 runtime unavailable — click ↗ Open in Chrome.";
            EmptyPlaceholder.Visibility = Visibility.Visible;
            InnerWebView.Visibility = Visibility.Collapsed;
            vm.ChatBrowserStatus = "WebView2 unavailable";
            return;
        }
        EmptyPlaceholder.Visibility = Visibility.Collapsed;
        InnerWebView.Visibility = Visibility.Visible;
        bool ok = await wv.NavigateAsync(url);
        if (!ok)
        {
            vm.ChatBrowserStatus = "Could not load page";
            return;
        }
        var inspection = await wv.InspectCurrentPageAsync();
        vm.ChatBrowserStatus = $"{inspection.Fields.Count} field(s) detected";
        await vm.PopulateEmbeddedInspectionAsync(inspection, wv, autoFill: autoFill && !vm.ColdRunEnabled);
        if (autoFill && !vm.ColdRunEnabled)
            vm.ChatBrowserStatus = $"Filled {vm.AutopilotFields.Count(f => f.IsFilledInChrome)} / {inspection.Fields.Count} (unsubmitted)";
    }

    public async Task<int> FillDictionaryAsync(Dictionary<string, string> fields, IReadOnlyList<string> pdfPaths)
    {
        var wv = EnsureHost();
        if (!wv.IsReady) return 0;
        var inspection = await wv.InspectCurrentPageAsync();
        int filled = 0;
        foreach (var f in inspection.Fields)
        {
            string canon = HindsightClient.CanonicalizeFieldKey(f.Label);
            string lookupKey = canon == "registered_address" && !fields.ContainsKey("registered_address") ? "address" : canon;
            if (f.Kind == "file")
            {
                string? pdf = pdfPaths.FirstOrDefault(p =>
                    File.Exists(p) &&
                    ((f.Label.Contains("gst", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(p).Contains("gst", StringComparison.OrdinalIgnoreCase)) ||
                     ((f.Label.Contains("bank", StringComparison.OrdinalIgnoreCase) || f.Label.Contains("cheque", StringComparison.OrdinalIgnoreCase)) &&
                      (Path.GetFileName(p).Contains("cheque", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(p).Contains("bank", StringComparison.OrdinalIgnoreCase))) ||
                     (f.Label.Contains("iso", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(p).Contains("iso", StringComparison.OrdinalIgnoreCase))));
                if (pdf != null && (await wv.FillFieldAsync(f, pdf)).Verified) filled++;
                continue;
            }
            if (fields.TryGetValue(lookupKey, out string? val) && !string.IsNullOrWhiteSpace(val))
            {
                if ((await wv.FillFieldAsync(f, val)).Verified) filled++;
            }
        }
        if (DataContext is WorkspaceViewModel vm)
            vm.ChatBrowserStatus = $"Filled {filled} / {inspection.Fields.Count} (unsubmitted)";
        return filled;
    }

    private void BackClicked(object sender, RoutedEventArgs e) => host?.GoBack();
    private void ForwardClicked(object sender, RoutedEventArgs e) => host?.GoForward();
    private void ReloadClicked(object sender, RoutedEventArgs e) => host?.Reload();
    private void CollapseClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm) vm.IsChatBrowserOpen = false;
    }
    private void GoClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm) _ = OpenAndOptionallyFillAsync(vm.ChatBrowserUrl, autoFill: false);
    }
    private void AddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is WorkspaceViewModel vm)
        {
            _ = OpenAndOptionallyFillAsync(vm.ChatBrowserUrl, autoFill: false);
            e.Handled = true;
        }
    }
    private async void AutoFillPageClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        var wv = EnsureHost();
        if (!wv.IsReady) return;
        await vm.AutoFillAllEmbeddedAsync(wv);
        vm.ChatBrowserStatus = $"Filled {vm.AutopilotFields.Count(f => f.IsFilledInChrome)} / {vm.AutopilotFields.Count} (unsubmitted)";
    }
    private async void OpenChromeClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            await vm.OpenInChromeFallbackAsync(string.IsNullOrWhiteSpace(vm.ChatBrowserUrl) ? vm.ChatLinkInput : vm.ChatBrowserUrl);
    }

    internal void DisposeHost()
    {
        disposed = true;
        try { host?.Dispose(); } catch { }
        host = null;
    }
}
