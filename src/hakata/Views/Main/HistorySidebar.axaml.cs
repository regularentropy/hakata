using System.Linq;
using Avalonia.Controls;
using Hakata.Models;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class HistorySidebar : UserControl
{
    public HistorySidebar()
    {
        InitializeComponent();
    }

    public void CloseContextMenu() => HistoryList.ContextMenu?.Close();

    void OnHistorySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            vm.History.SetSelection(HistoryList.SelectedItems?.OfType<HistoryEntry>() ?? []);
    }
}
