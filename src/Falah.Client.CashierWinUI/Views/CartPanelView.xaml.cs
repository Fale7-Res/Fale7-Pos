using System.Collections.Specialized;
using Falah.Client.CashierWinUI.Models;
using Falah.Client.CashierWinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Falah.Client.CashierWinUI.Views;

public sealed partial class CartPanelView : UserControl
{
    private CashierViewModel? _subscribed;
    private CashierViewModel? ViewModel => DataContext as CashierViewModel;

    public CartPanelView()
    {
        InitializeComponent();
        CartSurface.Translation = new System.Numerics.Vector3(0, 0, 8);
        SizeChanged += (_, e) => ApplyFooterDensity(e.NewSize.Height);
        DataContextChanged += (_, _) =>
        {
            if (IsLoaded) Subscribe();
            UpdateEmptyCartVisibility();
        };
        Loaded += (_, _) => { Subscribe(); UpdateEmptyCartVisibility(); };
        Unloaded += (_, _) => Unsubscribe();
    }

    private void Unsubscribe()
    {
        if (_subscribed is not null) _subscribed.Cart.CollectionChanged -= OnCartChanged;
        _subscribed = null;
    }

    private void ApplyFooterDensity(double availableHeight)
    {
        // Reflow controls into explicit cells on short, scaled POS displays. Financial rows
        // remain separate; the cart's star row retains space instead of being squeezed to zero.
        var compact = availableHeight < 1080;
        OrderTypeSegments.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactOrderTypeButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        foreach (var child in FooterGrid.Children.OfType<TextBlock>())
            if (Grid.GetRow(child) < 5) child.MinHeight = compact ? 20 : 22;
        FooterTotalLabel.MinHeight = FooterTotalAmount.MinHeight = compact ? 38 : 44;   // owner 2026-11-23: more room for items
        FooterTotalAmount.FontSize = compact ? 26 : 30;
        // Two items' worth of room on a tall screen, less than one on a short till: the list comes first.
        OrderStrata.Height = availableHeight < 800 ? 56 : compact ? 64 : 84;
        OrderStrata.Thickness = availableHeight < 800 ? 8 : compact ? 8.5 : 11;
        FooterCheckoutButton.MinHeight = compact ? 46 : 52;
        FooterCheckoutButton.Content = compact ? "الدفع ←" : "متابعة إلى الدفع  ←";
        // The hold / cancel pair keeps its own row under checkout in both densities (owner 2026-11-17
        // added «تعليق الأوردر» beside cancel); compact only tightens the gap above it.
        FooterActions.Margin = new Thickness(0, compact ? 4 : 6, 0, 0);
    }

    private void Subscribe()
    {
        if (_subscribed is not null) _subscribed.Cart.CollectionChanged -= OnCartChanged;
        _subscribed = ViewModel;
        if (_subscribed is not null) _subscribed.Cart.CollectionChanged += OnCartChanged;
    }

    /// <summary>Restaurant log 2026-11-28 10:05: the till closed itself after a payment - clearing the cart reached a
    /// panel whose window element was already gone (COMException reading its DataContext). The view model outlives
    /// its views (one per user, kept across screens), so a panel that missed its Unloaded stayed subscribed. The
    /// handler reads the cart it subscribed to, never the dead element's DataContext, and a panel that is gone lets
    /// go instead of taking the till down.</summary>
    private void OnCartChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        try { UpdateEmptyCartVisibility(_subscribed); }
        catch (System.Runtime.InteropServices.COMException) { Unsubscribe(); }
    }

    private void UpdateEmptyCartVisibility() => UpdateEmptyCartVisibility(ViewModel);

    private void UpdateEmptyCartVisibility(CashierViewModel? vm)
    {
        var isEmpty = vm is null || vm.Cart.Count == 0;
        EmptyCartHint.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        CartScrollViewer.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
        OrderStrata.Visibility = CartScrollViewer.Visibility;
    }

    /// <summary>Quick modifier chips ("+ بدون بصل" etc.) - the button's DataContext is the CartLine
    /// (from the cart ItemTemplate) and its Tag carries the fixed note text.</summary>
    private void OnNoteChipClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CartLine line, Tag: string note } && ViewModel is { } vm)
            vm.AppendNoteText(line, note);
    }
}
