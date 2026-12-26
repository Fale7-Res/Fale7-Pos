using Falah.Client.CashierWinUI.Models;
using Falah.Client.CashierWinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Falah.Client.CashierWinUI.Views;

public sealed partial class CategoryStripView : UserControl
{
    private CashierViewModel? ViewModel => DataContext as CashierViewModel;

    public CategoryStripView() { InitializeComponent(); }

    /// <summary>Puts the caret in the product search box and selects whatever is already there, so a
    /// second press of the shortcut starts a fresh search instead of appending to the last one.</summary>
    public void FocusSearch()
    {
        ProductSearchBox.Focus(FocusState.Programmatic);
        ProductSearchBox.SelectAll();
    }

    /// <summary>Owner, 2026-12-25: Enter in the menu search adds the first item found (its size is asked when it has more
    /// than one), so a delivery is taken from the keyboard: customer, Enter, item, Enter.</summary>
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
