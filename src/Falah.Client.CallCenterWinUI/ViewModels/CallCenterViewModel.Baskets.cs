using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Delivery;
using Falah.Client.CallCenterWinUI.Models;
using Falah.Client.Ordering;

namespace Falah.Client.CallCenterWinUI.ViewModels;

/// <summary>Everything one phone order remembers while another is on screen.</summary>
public sealed class BasketContents
{
    public required IReadOnlyList<CartLine> Lines { get; init; }
    public required string OrderType { get; init; }
    public string CustomerName { get; init; } = "";
    public string CustomerPhone { get; init; } = "";
    public string DeliveryArea { get; init; } = "";
    public string DeliveryStreet { get; init; } = "";
    public string DeliveryBuilding { get; init; } = "";
    public string DeliveryFloor { get; init; } = "";
    public string DeliveryApartment { get; init; } = "";
    public string DeliveryLandmark { get; init; } = "";
    public string DeliveryNotes { get; init; } = "";
    public DeliveryServiceDto? DeliveryService { get; init; }
    public DateTimeOffset? PickupDate { get; init; }
    public TimeSpan? PickupTime { get; init; }
    public string PaymentMethod { get; init; } = "cash";
    public string? WalletProvider { get; init; }
}

/// <summary>One basket tab above the order: «سلة 1», «سلة 2» …, with the caller's name once it is known.</summary>
public sealed partial class BasketTab : ObservableObject
{
    public required int Number { get; init; }
    public string Title => $"سلة {Number}";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private int _itemCount;
    [ObservableProperty] private bool _canClose;
    /// <summary>Whose order it is (name, or phone while there is no name): two callers on hold are told apart.</summary>
    [ObservableProperty] private string? _caller;
    /// <summary>What the basket holds while it is not on screen; null while it is the active one.</summary>
    public BasketContents? Stored { get; set; }
    public string Badge => ItemCount > 0 ? ItemCount.ToString() : "";
    public bool HasItems => ItemCount > 0;
    public string AccessibleName => string.IsNullOrEmpty(Caller) ? Title : $"{Title}، {Caller}";
    partial void OnItemCountChanged(int value) { OnPropertyChanged(nameof(Badge)); OnPropertyChanged(nameof(HasItems)); }
    partial void OnCallerChanged(string? value) => OnPropertyChanged(nameof(AccessibleName));
}

/// <summary>
/// Owner, 2026-12-26: the baskets the till has (CashierViewModel.Hold), at the call center too - a second call is taken
/// while the first caller is still deciding. The order on screen is always the active basket's; the others keep their
/// items, order type, caller and address until tapped. Baskets live only on this screen: nothing is sent until one is
/// registered, and they do not survive closing the app or signing out. Switching is refused while an operation is in flight
/// or unresolved (CanEditOperation) and while a saved address is being corrected. A basket closes with × only when it is
/// empty (no items, no caller) and not the last one.
/// </summary>
public partial class CallCenterViewModel
{
    public ObservableCollection<BasketTab> Baskets { get; } = new() { new BasketTab { Number = 1, IsActive = true } };
    private BasketTab ActiveBasket => Baskets.First(b => b.IsActive);
    private bool CanSwitchBaskets => CanEditOperation && !IsSavingAddress && !IsEditingAddress;
    private bool _switchingBasket;

    [RelayCommand]
    private void AddBasket()
    {
        if (!CanSwitchBaskets) return;
        var current = ActiveBasket;
        current.Stored = SnapshotCurrentOrder();
        current.IsActive = false;
        Baskets.Add(new BasketTab { Number = Baskets.Max(b => b.Number) + 1, IsActive = true });
        PutOnScreen(null);
    }

    [RelayCommand]
    private void SwitchBasket(BasketTab? target)
    {
        if (target is null || target.IsActive || !CanSwitchBaskets || !Baskets.Contains(target)) return;
        var current = ActiveBasket;
        current.Stored = SnapshotCurrentOrder();
        current.IsActive = false;
        Activate(target);
    }

    [RelayCommand]
    private void CloseBasket(BasketTab? basket)
    {
        if (basket is null || !CanSwitchBaskets || Baskets.Count < 2 || !Baskets.Contains(basket) || !IsBasketEmpty(basket)) return;
        var index = Baskets.IndexOf(basket);
        Baskets.Remove(basket);
        if (basket.IsActive) Activate(Baskets[Math.Min(index, Baskets.Count - 1)]);
        else RefreshBasketTabs();
    }

    private void Activate(BasketTab target)
    {
        target.IsActive = true;
        var held = target.Stored;
        target.Stored = null;
        PutOnScreen(held);
    }

    private void PutOnScreen(BasketContents? held)
    {
        _switchingBasket = true;
        try
        {
            Cart.Clear();
            ResetCustomerAndDelivery();
            // The request id belongs to the order it was minted for; another basket never sends with it.
            CurrentCheckoutRequestId = null;
            CheckoutError = null;
            VariantPickerProduct = null; PendingOffer = null;
            IsDeliveryEditorOpen = false;
            // A new caller pays cash until told otherwise; a basket put back brings its own payment.
            PaymentMethod = "cash"; WalletProvider = null;
            if (held is not null) Restore(held);
        }
        finally { _switchingBasket = false; }
        RecomputeCartTotals();
        RefreshBasketTabs();
        NotifyDeliverySummary();
    }

    private void Restore(BasketContents held)
    {
        OrderType = held.OrderType;
        // The number looks its caller up again (addresses, last order, warning); what the basket holds is put back after it,
        // so the lookup finds the form filled and leaves it - the name typed for this call included.
        _keepNameFor = held.CustomerPhone;
        CustomerPhone = held.CustomerPhone;
        CustomerName = held.CustomerName;
        // The services may have been reloaded meanwhile: the fresh copy carries today's fee.
        var service = held.DeliveryService is { } kept ? DeliveryServices.FirstOrDefault(s => s.Id == kept.Id) ?? kept : null;
        FillForm(new AddressForm(held.DeliveryArea, held.DeliveryStreet, held.DeliveryBuilding, held.DeliveryFloor,
            held.DeliveryApartment, held.DeliveryLandmark, held.DeliveryNotes, service, null));
        PickupDate = held.PickupDate; PickupTime = held.PickupTime;
        PaymentMethod = held.PaymentMethod; WalletProvider = held.WalletProvider;
        foreach (var line in held.Lines) Cart.Add(line);
    }

    private BasketContents SnapshotCurrentOrder() => new()
    {
        Lines = Cart.ToList(), OrderType = OrderType,
        CustomerName = CustomerName, CustomerPhone = CustomerPhone, DeliveryArea = DeliveryArea,
        DeliveryStreet = DeliveryStreet, DeliveryBuilding = DeliveryBuilding, DeliveryFloor = DeliveryFloor,
        DeliveryApartment = DeliveryApartment, DeliveryLandmark = DeliveryLandmark, DeliveryNotes = DeliveryNotes,
        DeliveryService = SelectedDeliveryService, PickupDate = PickupDate, PickupTime = PickupTime,
        PaymentMethod = PaymentMethod, WalletProvider = WalletProvider,
    };

    private int BasketItemCount(BasketTab basket) =>
        basket.IsActive ? Cart.Sum(l => l.Quantity) : basket.Stored?.Lines.Sum(l => l.Quantity) ?? 0;

    private string? BasketCaller(BasketTab basket)
    {
        var (name, phone) = basket.IsActive ? (CustomerName, CustomerPhone) : (basket.Stored?.CustomerName, basket.Stored?.CustomerPhone);
        return !string.IsNullOrWhiteSpace(name) ? name.Trim() : string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
    }

    private bool IsBasketEmpty(BasketTab basket) => BasketItemCount(basket) == 0 && BasketCaller(basket) is null;

    /// <summary>Badges, callers and × follow the order on screen; called whenever its items or caller change.</summary>
    private void RefreshBasketTabs()
    {
        if (_switchingBasket) return;
        foreach (var basket in Baskets)
        {
            basket.ItemCount = BasketItemCount(basket);
            basket.Caller = BasketCaller(basket);
            basket.CanClose = Baskets.Count > 1 && IsBasketEmpty(basket);
        }
    }

    // ---------------- «قفل» (owner, 2026-12-27) ----------------

    /// <summary>One line per basket holding an order that was not registered, for «قفل» to name; empty when there is none.</summary>
    public IReadOnlyList<string> UnregisteredOrders() => Baskets.Where(b => !IsBasketEmpty(b)).Select(b =>
    {
        var caller = BasketCaller(b);
        var count = BasketItemCount(b);
        return b.Title + (caller is null ? "" : $": {caller}") + (count > 0 ? $" ({count} صنف)" : "");
    }).ToList();

    /// <summary>Every basket emptied, back to one: «امسح واقفل».</summary>
    public bool DiscardUnregisteredOrders()
    {
        // False, and nothing emptied, while a saved address is being edited or saved or an operation holds the order.
        if (!CanSwitchBaskets) return false;
        Baskets.Clear();
        Baskets.Add(new BasketTab { Number = 1, IsActive = true });
        PutOnScreen(null);
        return true;
    }

    /// <summary>The signed-in user's permissions changed (owner, 2026-12-27): only what depends on them.</summary>
    public void PermissionsChanged() => OnPropertyChanged(nameof(ReprintNeedsApproval));

    /// <summary>The last registered order's card is closed when the screen is locked.</summary>
    public void ForgetLastConfirmation()
    {
        if (!CanEditOperation) return;
        ClearResolvedPrint();
        LastCheckoutResult = null;
        if (!HasPendingCheckout) CheckoutError = null;
    }
}
