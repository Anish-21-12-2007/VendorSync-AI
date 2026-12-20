using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace VendorSyncAI.Desktop;

public partial class MemoryView : UserControl
{
    public MemoryView()
    {
        InitializeComponent();
    }

    private void FitEntryForm(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        bool compact = e.NewSize.Width < 650;
        Grid.SetColumnSpan(KeyField, compact ? 5 : 1);
        Grid.SetRow(ContentField, compact ? 1 : 0);
        Grid.SetColumn(ContentField, compact ? 0 : 4);
        Grid.SetColumnSpan(ContentField, compact ? 5 : 1);
        ContentField.Margin = compact ? new Thickness(0, 8, 0, 0) : default;
        Grid.SetRow(StoreButton, compact ? 1 : 0);
    }

    private async void ClearHindsight(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && MessageBox.Show(Window.GetWindow(this),
            $"Permanently clear all local memory and every memory in the shared Hindsight bank {vm.HindsightBankId}?",
            "Clear All Memory", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await vm.RemoveMemoryAsync();
    }

    private async void DeleteHindsight(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button { DataContext: VendorSyncAI.Storage.HindsightMemoryItem item })
            await vm.RemoveMemoryAsync(item);
    }

    private void DeleteMemory(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && ((Button)sender).DataContext is HudMemoryEntryView item)
            vm.DeleteMemoryEntry(item);
    }

    private void RefreshMemory(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
        {
            vm.RefreshMemoryAndSkills();
            _ = vm.TestHindsightConnectivityAsync();
        }
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is WorkspaceViewModel vm)
            vm.RefreshMemoryAndSkills();
    }

    private async void UploadDocument(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        var dialog = new OpenFileDialog
        {
            Title = "Upload document to Hindsight Cloud",
            Filter = "Documents (*.txt;*.md;*.json;*.csv;*.pdf)|*.txt;*.md;*.json;*.csv;*.pdf|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await vm.UploadDocumentToHindsightAsync(dialog.FileName);
    }
}
