using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Client.Ordering;
using Falah.Client.CallCenterWinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Falah.Client.CallCenterWinUI.Views;

/// <summary>
/// Owner, 2026-12-25: the customer bar. The view model decides everything; this only routes the keyboard (Enter in the
/// search takes the first row, Enter moves name → address → service) and closes the addresses list after a pick.
/// </summary>
public sealed partial class CallCenterCustomerBarView : UserControl
{
    private CallCenterViewModel? ViewModel => DataContext as CallCenterViewModel;

    public CallCenterCustomerBarView() { InitializeComponent(); }

    public void FocusSearch() => SearchBox.Focus(FocusState.Programmatic);

    private async void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (ViewModel is not { } vm) return;
        if (args.ChosenSuggestion is CustomerSearchRowDto row) await vm.PickCustomerSearchResultCommand.ExecuteAsync(row);
        else await vm.PickFirstSearchResultCommand.ExecuteAsync(null);
        // A new customer (or one whose lookup failed) is typed in next: the name first.
        if (vm.CustomerId is null && vm.CustomerSearchError is null && !string.IsNullOrWhiteSpace(vm.CustomerPhone)) NameBox.Focus(FocusState.Programmatic);
    }

    private void OnNameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        AddressLineBox.Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    private void OnAddressLineKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        ServiceBox.Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    private void CloseAddressFlyout(object sender, RoutedEventArgs e) => AddressFlyout.Hide();

    /// <summary>Owner, 2026-12-26: the window opens with the typing where it is needed - the search when there is no customer
    /// yet, otherwise the first thing missing.</summary>
    /// <summary>Esc in the customer window closes an open list first (the search rows, the services, the saved addresses);
    /// true when there was one.</summary>
    public bool CloseOpenList()
    {
        if (ViewModel is { IsCustomerSearchOpen: true } vm) { vm.IsCustomerSearchOpen = false; return true; }
        if (ServiceBox.IsSuggestionListOpen) { ServiceBox.IsSuggestionListOpen = false; return true; }
        if (AddressFlyout.IsOpen) { AddressFlyout.Hide(); return true; }
        return false;
    }

    public bool FocusFirstMissing()
    {
        if (ViewModel is not { } vm || string.IsNullOrWhiteSpace(vm.CustomerPhone)) return SearchBox.Focus(FocusState.Programmatic);
        if (string.IsNullOrWhiteSpace(vm.CustomerName)) return NameBox.Focus(FocusState.Programmatic);
        if (string.IsNullOrWhiteSpace(vm.DeliveryStreet)) return AddressLineBox.Focus(FocusState.Programmatic);
        if (vm.SelectedDeliveryService is null) return ServiceBox.Focus(FocusState.Programmatic);
        return SearchBox.Focus(FocusState.Programmatic);
    }

    // The addresses list is a popup outside this control's tree, where «ElementName=Root» finds nothing (seen on screen
    // 2026-12-25: the list opened empty), so its buttons reach the view model from here with their own card.
    private static T? ItemOf<T>(object sender) where T : class => (sender as FrameworkElement)?.DataContext as T;

    private void OnPickAddress(object sender, RoutedEventArgs e)
    {
        ViewModel?.PickAddressCommand.Execute(ItemOf<SavedAddressCard>(sender));
        AddressFlyout.Hide();
    }

    private void OnEditAddress(object sender, RoutedEventArgs e)
    {
        ViewModel?.EditAddressCommand.Execute(ItemOf<SavedAddressCard>(sender));
        AddressFlyout.Hide();
    }

    private void OnAskDeleteAddress(object sender, RoutedEventArgs e) => ViewModel?.AskDeleteAddressCommand.Execute(ItemOf<SavedAddressCard>(sender));

    private void OnCancelDeleteAddress(object sender, RoutedEventArgs e) => ViewModel?.CancelDeleteAddressCommand.Execute(null);

    private async void OnConfirmDeleteAddress(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && !vm.ConfirmDeleteAddressCommand.IsRunning)
            await vm.ConfirmDeleteAddressCommand.ExecuteAsync(ItemOf<SavedAddressCard>(sender));
    }

    private async void OnMergeLookAlike(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && !vm.MergeLookAlikeCommand.IsRunning)
            await vm.MergeLookAlikeCommand.ExecuteAsync(ItemOf<LookAlikePair>(sender));
    }

    // The service box, as in the delivery editor (owner, 2026-11-26): only the person's typing searches.
    private void OnServiceTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) ViewModel?.SearchDeliveryServices(sender.Text);
    }

    private void OnServiceChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (ViewModel is { } vm && args.SelectedItem is DeliveryServiceDto service) vm.SelectedDeliveryService = service;
    }

    /// <summary>Enter picks the highlighted suggestion, or the first one.</summary>
    private void OnServiceSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (ViewModel is not { } vm) return;
        var service = args.ChosenSuggestion as DeliveryServiceDto ?? vm.DeliveryServiceSuggestions.FirstOrDefault();
        if (service is not null) vm.SelectedDeliveryService = service;
        sender.IsSuggestionListOpen = false;
    }

    /// <summary>On focus the list opens with what matches the text so far (every service when it is empty).</summary>
    private void OnServiceFocused(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not AutoSuggestBox box || vm.SelectedDeliveryService is not null) return;
        vm.SearchDeliveryServices(box.Text);
        box.IsSuggestionListOpen = vm.DeliveryServiceSuggestions.Count > 0;
    }
}
