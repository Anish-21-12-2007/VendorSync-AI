using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace VendorSyncAI.Desktop;

public partial class ExcelAutopilotView : UserControl
{
    public ExcelAutopilotView()
    {
        InitializeComponent();
    }

    private void DocDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DocDropped(object sender, DragEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            string? doc = files.FirstOrDefault(f =>
                f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));
            if (doc != null)
                await vm.ExtractDocumentForExcelAsync(doc);
        }
    }

    private async void BrowseDocClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        var dlg = new OpenFileDialog
        {
            Title = "Select PDF or Photo (cheque, GST certificate, invoice)",
            Filter = "Documents & Photos (*.pdf;*.png;*.jpg;*.jpeg)|*.pdf;*.png;*.jpg;*.jpeg|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            await vm.ExtractDocumentForExcelAsync(dlg.FileName);
    }

    private void LoadHindsightClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            vm.LoadExcelDraftFromHindsight();
    }

    private async void BrowseExcelClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        var dlg = new OpenFileDialog
        {
            Title = "Select Vendor Master Excel Workbook",
            Filter = "Excel workbooks (*.xlsx)|*.xlsx"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            await vm.InspectExcelFileAsync(dlg.FileName);
    }

    private async void CreateSampleClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            await vm.CreateSampleExcelAsync();
    }

    private async void InspectExcelClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            await vm.InspectExcelFileAsync(vm.ExcelFilePath);
    }

    private async void FillExcelClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            await vm.FillExcelRowAsync();
    }

    private async void FillRowInBrowserClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button { DataContext: ExcelRowItemViewModel row })
            await vm.SendExcelRowToBrowserAsync(row);
    }
}
