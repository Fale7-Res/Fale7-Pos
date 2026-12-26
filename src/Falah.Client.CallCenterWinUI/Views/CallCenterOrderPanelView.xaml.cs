using System.Collections.Specialized;
using Falah.Client.CallCenterWinUI.Models;
using Falah.Client.CallCenterWinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Falah.Client.CallCenterWinUI.Views;

public sealed partial class CallCenterOrderPanelView : UserControl
{
    private CallCenterViewModel? ViewModel => DataContext as CallCenterViewModel;
    private CallCenterViewModel? _subscribed;
    private bool _isLoaded;

    public CallCenterOrderPanelView()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            // As at the till: on a short screen the list of items comes before the drawing.
            OrderStrata.Height = e.NewSize.Height < 800 ? 56 : e.NewSize.Height < 1080 ? 64 : 84;
            OrderStrata.Thickness = e.NewSize.Height < 800 ? 8 : e.NewSize.Height < 1080 ? 8.5 : 11;
        };
        Loaded += (_, _) => { _isLoaded = true; UpdateSubscription(); };
        // Restaurant log 2026-12-08 13:15: the call center closed itself moving from the order screen to the delivery
        // screen - Unloaded read the DataContext of an element already being torn down (COMException in get_DataContext).
        // Leaving only lets go of the cart, as the till's CartPanelView does; it reads nothing from the element.
        Unloaded += (_, _) => { _isLoaded = false; Unsubscribe(); };
        DataContextChanged += (_, _) => UpdateSubscription();
    }

    private void Unsubscribe()
    {
        if (_subscribed is not null) _subscribed.Cart.CollectionChanged -= OnCartChanged;
        _subscribed = null;
    }

    private void UpdateSubscription()
    {
        Unsubscribe();
        if (!_isLoaded) return;
        try
        {
            _subscribed = ViewModel;
            if (_subscribed is not null) _subscribed.Cart.CollectionChanged += OnCartChanged;
            UpdateEmptyCartVisibility(_subscribed);
        }
        catch (System.Runtime.InteropServices.COMException) { Unsubscribe(); }
    }

    /// <summary>Same guard as the till's cart panel (restaurant log 2026-11-28): the handler reads the cart it
    /// subscribed to, and a panel whose window element is gone lets go instead of crashing the station.</summary>
    private void OnCartChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        try { UpdateEmptyCartVisibility(_subscribed); }
        catch (System.Runtime.InteropServices.COMException)
        {
            if (_subscribed is not null) _subscribed.Cart.CollectionChanged -= OnCartChanged;
            _subscribed = null;
        }
    }

    private void UpdateEmptyCartVisibility(CallCenterViewModel? vm)
    {
        var isEmpty = vm is null || vm.Cart.Count == 0;
        EmptyCartHint.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        CartScrollViewer.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
        OrderStrata.Visibility = CartScrollViewer.Visibility;
    }

    private void OnNoteChipClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CartLine line, Tag: string note } && ViewModel is { } vm)
            vm.AppendNoteText(line, note);
    }
}
