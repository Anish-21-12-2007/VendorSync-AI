using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace VendorSyncAI.Desktop;

public partial class BrowserAutopilotView : UserControl
{
    private EmbeddedWebViewHost? webViewHost;
    private bool disposed;

    public BrowserAutopilotView()
    {
        InitializeComponent();
        Loaded += (_, _) => EnsureHostCreated();
    }

    private EmbeddedWebViewHost EnsureHostCreated()
    {
        if (webViewHost != null) return webViewHost;
        webViewHost = new EmbeddedWebViewHost(PortalWebView);
        webViewHost.NavigationStateChanged += (url, title) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (disposed || DataContext is not WorkspaceViewModel vm) return;
                if (!string.IsNullOrWhiteSpace(url) && UrlInput.Text != url && !UrlInput.IsFocused)
                    vm.AutopilotUrlInput = url;
                if (!string.IsNullOrWhiteSpace(title))
                    vm.AutopilotPageTitle.Equals(title, StringComparison.Ordinal);
            });
        };
        webViewHost.FieldEditedByUser += edit =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (disposed || DataContext is not WorkspaceViewModel vm) return;
                vm.RecordEmbeddedUserEdit(edit);
            });
        };
        return webViewHost;
    }

    public async Task NavigateAndInspectAsync(string rawUrl, bool autoFill = true)
    {
        if (disposed || DataContext is not WorkspaceViewModel vm || string.IsNullOrWhiteSpace(rawUrl)) return;
        var host = EnsureHostCreated();
        bool ready = await host.EnsureInitializedAsync();
        if (!ready)
        {
            vm.UpdateWebViewRuntimeStatus(host.RuntimeUnavailableReason ?? "WebView2 runtime unavailable. Use ↗ Open in Chrome.");
            BrowserPlaceholder.Visibility = Visibility.Visible;
            PortalWebView.Visibility = Visibility.Collapsed;
            return;
        }

        vm.UpdateWebViewRuntimeStatus(null);
        BrowserPlaceholder.Visibility = Visibility.Collapsed;
        PortalWebView.Visibility = Visibility.Visible;

        bool navigated = await host.NavigateAsync(rawUrl);
        if (!navigated)
        {
            BrowserPlaceholderText.Text = $"Could not load {rawUrl}. Verify the portal is running, or click ↗ Open in Chrome.";
            BrowserPlaceholder.Visibility = Visibility.Visible;
            PortalWebView.Visibility = Visibility.Collapsed;
            return;
        }

        var inspection = await host.InspectCurrentPageAsync();
        await vm.PopulateEmbeddedInspectionAsync(inspection, host, autoFill: autoFill && !vm.ColdRunEnabled);
    }

    private void GoClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            _ = NavigateAndInspectAsync(vm.AutopilotUrlInput, autoFill: !vm.ColdRunEnabled);
    }

    private void UrlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is WorkspaceViewModel vm)
        {
            _ = NavigateAndInspectAsync(vm.AutopilotUrlInput, autoFill: !vm.ColdRunEnabled);
            e.Handled = true;
        }
    }

    private void GoBackClicked(object sender, RoutedEventArgs e) => webViewHost?.GoBack();
    private void GoForwardClicked(object sender, RoutedEventArgs e) => webViewHost?.GoForward();
    private void ReloadClicked(object sender, RoutedEventArgs e) => webViewHost?.Reload();

    private void UsePresetUrl(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button { Tag: string url })
        {
            vm.AutopilotUrlInput = url;
            _ = NavigateAndInspectAsync(url, autoFill: !vm.ColdRunEnabled);
        }
    }

    private async void ColdRunToggled(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        var host = EnsureHostCreated();
        if (host.IsReady)
        {
            var inspection = await host.InspectCurrentPageAsync();
            await vm.PopulateEmbeddedInspectionAsync(inspection, host, autoFill: true);
        }
    }

    private async void CompareClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        await vm.RunColdVsHindsightComparisonAsync(EnsureHostCreated());
    }

    private void CloseCompareCard(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            vm.ShowCompareCard = false;
    }

    private async void AutoFillAllClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        await vm.AutoFillAllEmbeddedAsync(EnsureHostCreated());
    }

    private async void OpenInChromeClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            await vm.OpenInChromeFallbackAsync(vm.AutopilotUrlInput);
    }

    private void SaveLink(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm) vm.ChangeLinks(LinkLabel.Text);
        LinkLabel.Clear();
    }

    private void RemoveLink(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button { DataContext: SavedLink link })
            vm.ChangeLinks(null, link);
    }

    private void OpenLink(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button { DataContext: SavedLink link })
        {
            vm.AutopilotUrlInput = link.Url;
            _ = NavigateAndInspectAsync(link.Url, autoFill: !vm.ColdRunEnabled);
        }
    }

    private void ToggleWhyClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AutopilotFieldViewModel field })
            field.IsWhyExpanded = !field.IsWhyExpanded;
    }

    private void FieldValueEdited(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        if (sender is FrameworkElement { DataContext: AutopilotFieldViewModel field })
        {
            vm.RunAutopilotComplianceChecks();
            if (!string.Equals(field.AutoFilledOriginalValue, field.Value, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(field.Value))
            {
                vm.RecordEmbeddedUserEdit(new UserFieldEditEvent(field.FieldId, field.Label, field.AutoFilledOriginalValue, field.Value));
            }
        }
    }

    private async void SaveRuleClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            await vm.SavePendingRuleAsync();
    }

    private void IgnoreRuleClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            vm.IgnorePendingRule();
    }

    private void AcknowledgeRiskClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            vm.HighRiskAcknowledged = true;
    }

    private async void PickFileForField(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AutopilotFieldViewModel field }) return;
        var dialog = new OpenFileDialog
        {
            Title = $"Select file for {field.Label}",
            Filter = string.IsNullOrWhiteSpace(field.Accept) ? "All files (*.*)|*.*" : "PDF files (*.pdf)|*.pdf|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            field.Value = dialog.FileName;
            field.SourceKind = "FromPdf";
            field.SourceBadge = "From PDF";
            field.WhyProvenance = $"Selected manually: {System.IO.Path.GetFileName(dialog.FileName)}.";
            var host = EnsureHostCreated();
            if (host.IsReady)
            {
                var af = new VendorSyncAI.Tools.AutopilotFormField(field.FieldId, field.Label, "file", "", field.Required, [], field.Accept);
                var res = await host.FillFieldAsync(af, dialog.FileName);
                field.IsFilledInChrome = res.Verified;
                field.IsAutoFilled = res.Verified;
            }
        }
    }

    private void PdfDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void PdfDropped(object sender, DragEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            string? pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
            if (pdf != null)
                await vm.InspectDroppedPdfAsync(pdf);
        }
    }

    private async void BrowsePdfClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        var dialog = new OpenFileDialog
        {
            Title = "Select supplier PDF (GST Registration, Cancelled Cheque, ISO)",
            Filter = "PDF files (*.pdf)|*.pdf|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await vm.InspectDroppedPdfAsync(dialog.FileName);
    }

    private async void ConfirmPdfClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            await vm.ConfirmPdfSaveAndAttachAsync(EnsureHostCreated());
    }

    private void DismissPdfClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            vm.DismissPdfReview();
    }

    internal void DisposeHost()
    {
        disposed = true;
        try { webViewHost?.Dispose(); } catch { }
        webViewHost = null;
    }
}
