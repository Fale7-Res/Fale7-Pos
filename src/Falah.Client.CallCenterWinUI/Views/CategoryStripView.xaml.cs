using Falah.Client.CallCenterWinUI.Models;
using Falah.Client.CallCenterWinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Falah.Client.CallCenterWinUI.Views;

public sealed partial class CategoryStripView : UserControl
{
    private CallCenterViewModel? ViewModel => DataContext as CallCenterViewModel;

    public CategoryStripView() { InitializeComponent(); }

    /// <summary>Owner, 2026-12-25: after the customer is chosen in the bar, the typing goes on in the menu search.</summary>
    public void FocusSearch()
    {
        ProductSearchBox.Focus(FocusState.Programmatic);
        ProductSearchBox.SelectAll();
    }

    /// <summary>Enter in the menu search adds the first item found (its size is asked when it has more than one).</summary>
    private void OnProductSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ViewModel is not { } vm || string.IsNullOrWhiteSpace(vm.SearchQuery)) return;
        if (vm.VisibleProducts.FirstOrDefault(t => t.Product.IsAvailable) is { } tile) vm.SelectProductCommand.Execute(tile.Product);
        e.Handled = true;
    }

    private void OnCategoryClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CategoryTile tile && ViewModel is { } vm)
            vm.SelectCategoryCommand.Execute(tile);
    }
}
