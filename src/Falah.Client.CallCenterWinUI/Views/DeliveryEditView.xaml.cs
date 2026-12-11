using Falah.Application.Delivery;
using Falah.Client.Ordering;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Falah.Client.CallCenterWinUI.Views;

public sealed partial class DeliveryEditView : UserControl
{
    public DeliveryEditView()
    {
        InitializeComponent();
    }

    private OrderEditDraft? Draft => (DataContext as ViewModels.DeliveryViewModel)?.EditDraft;

    // Owner, 2026-12-08: the delivery service is searched by typing. Only the person's typing searches; the box's own
    // text updates (a chosen suggestion, the draft's value) do not.
    private void OnServiceTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) Draft?.SearchServices(sender.Text);
    }

    private void OnServiceChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is DeliveryServiceDto service) Draft?.ChooseService(service);
    }

    /// <summary>Enter picks the highlighted suggestion, or the first one.</summary>
    private void OnServiceSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (Draft is not { } draft) return;
        if ((args.ChosenSuggestion as DeliveryServiceDto ?? draft.ServiceSuggestions.FirstOrDefault()) is { } service) draft.ChooseService(service);
        sender.IsSuggestionListOpen = false;
    }

    /// <summary>On focus the list opens with every service, the current one included, to pick from or type over.</summary>
    private void OnServiceFocused(object sender, RoutedEventArgs e)
    {
        if (Draft is not { } draft || sender is not AutoSuggestBox box) return;
        draft.SearchServices("");
        box.IsSuggestionListOpen = draft.ServiceSuggestions.Count > 0;
    }
}
