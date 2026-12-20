using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace VendorSyncAI.Desktop;

public partial class BrowserAutopilotView : UserControl
{
    public BrowserAutopilotView()
    {
        InitializeComponent();
    }

    private void UrlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is WorkspaceViewModel vm && vm.AutopilotAnalyzeCommand.CanExecute(null))
        {
            vm.AutopilotAnalyzeCommand.Execute(null);
            e.Handled = true;
        }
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

    private async void OpenLink(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button { DataContext: SavedLink link })
            await vm.AnalyzeUrlInVisibleChromeAsync(link.Url);
    }

    private void UsePresetUrl(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button { Tag: string url })
        {
            vm.AutopilotUrlInput = url;
            if (vm.AutopilotAnalyzeCommand.CanExecute(null))
                vm.AutopilotAnalyzeCommand.Execute(null);
        }
    }

    private void ClearUrl(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
        {
            vm.AutopilotUrlInput = "";
            UrlInput.Focus();
        }
    }

    private void PickFileForField(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AutopilotFieldViewModel field }) return;
        var dialog = new OpenFileDialog
        {
            Title = $"Select file for {field.Label}",
            Filter = string.IsNullOrWhiteSpace(field.Accept) ? "All files (*.*)|*.*" : "PDF files (*.pdf)|*.pdf|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            field.Value = dialog.FileName;
    }
}
