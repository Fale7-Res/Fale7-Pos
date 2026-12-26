using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Client.Ordering;

namespace Falah.Client.CallCenterWinUI.ViewModels;

/// <summary>
/// Customer/address intake: phone-first lookup (a returning caller is recognized the instant enough
/// digits are typed, matching CustomerQueryService.FindByPhoneAsync's own "before checkout, before
/// any name is entered" design - see its doc comment), then the structured delivery-address parts
/// CheckoutOrderHandler actually requires for a Delivery order. DeliveryArea is kept as its own real
/// field here (unlike CashierWinUI's own delivery intake, which sends the delivery SERVICE's name as
/// the area - a known, separately tracked defect this station does not repeat).
/// </summary>
public partial class CallCenterViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResolvedCustomer))]
    private string? _customerId;

    [ObservableProperty] private string _customerPhone = "";
    [ObservableProperty] private string _customerName = "";
    [ObservableProperty] private bool _isLookingUpCustomer;
    [ObservableProperty] private string? _customerLookupNote;

    public bool HasResolvedCustomer => CustomerId is not null;

    private string? _lastLookedUpPhone;
    private long _customerLookupVersion;

    /// <summary>Owner, 2026-12-21: another number is another caller - nothing of the one before stays but the items.</summary>
    partial void OnCustomerPhoneChanged(string? oldValue, string newValue)
    {
        FollowPhoneInSearch(newValue);
        if (newValue != _keepNameFor) _keepNameFor = null;
        if (CallerPhone.SameDigits(oldValue, newValue)) { NotifyDeliverySummary(); return; }
        ++_customerLookupVersion;
        IsLookingUpCustomer = false;
        var wasKnown = CustomerId is not null;
        ResetResolvedCustomer();
        DropDetailsOfAnotherCaller(wasKnown, newValue);
        NotifyDeliverySummary();
        if (!CallerPhone.IsComplete(newValue)) _lastLookedUpPhone = null;
        else if (newValue != _lastLookedUpPhone) _ = LookupCustomerAsync();
    }

    partial void OnCustomerNameChanged(string value) => NotifyDeliverySummary();

    [RelayCommand]
    private Task LookupCustomerAsync() => LookupCustomerCoreAsync();

    private async Task LookupCustomerCoreAsync()
    {
        if (string.IsNullOrWhiteSpace(CustomerPhone)) return;
        var requestedPhone = CustomerPhone;
        var version = ++_customerLookupVersion;
        _lastLookedUpPhone = requestedPhone;
        IsLookingUpCustomer = true;
        CustomerLookupNote = null;
        try
        {
            var result = await _session.Api.LookupCustomerAsync(requestedPhone);
            if (version != _customerLookupVersion || CustomerPhone != requestedPhone) return;
            if (!result.Success || result.Value is null)
            {
                ResetResolvedCustomer();
                // Owner, 2026-12-11: «عميل جديد» only when the server answered that this phone is not known. A lookup that
                // failed (no answer, busy, signed out) said «عميل جديد» too, hid the saved addresses, and the operator typed
                // the address again - reported as «العناوين المحفوظة اختفت».
                if (result.StatusCode == 404)
                {
                    CustomerLookupNote = NewCustomerNote;
                }
                else
                {
                    CustomerLookupFailed = true;
                    CustomerLookupNote = $"تعذر البحث عن العميل - مش معناه إنه عميل جديد. اضغط «بحث عن العميل» تاني. ({result.Error ?? "السيرفر لم يرد"})";
                }
                return;
            }

            CustomerId = result.Value.Id;
            LastOrder = result.Value.History is { LastOrderLines.Count: > 0 } history ? history : null;
            _knownHistory = result.Value.History;
            CustomerWarning = CustomerRecordText.UndeliveredWarning(result.Value.History);
            ShowSavedAddresses(result.Value);
            SavedAddressesChanged();
            FillLastAddress();
            // A basket put back keeps the name typed for its call (someone else calling from the customer's number).
            if (_keepNameFor != requestedPhone || string.IsNullOrWhiteSpace(CustomerName)) CustomerName = result.Value.Name;
        }
        finally
        {
            if (version == _customerLookupVersion) { IsLookingUpCustomer = false; _keepNameFor = null; }
        }
    }

    /// <summary>The number of a basket just put back, whose typed name its lookup must not replace.</summary>
    private string? _keepNameFor;

    private CustomerHistoryDto? _knownHistory;

    /// <summary>Owner, 2026-12-22: orders that never reached this customer before (failed or returned), or null.</summary>
    [ObservableProperty] private string? _customerWarning;

    /// <summary>What is known of the caller, with how many addresses are saved now.</summary>
    private void SavedAddressesChanged()
    {
        var addresses = SavedAddresses.Count > 0 ? $"{SavedAddresses.Count} عنوان محفوظ" : "لا يوجد عنوان محفوظ بعد";
        CustomerLookupNote = _knownHistory is { OrderCount: > 0 } known
            ? $"عميل معروف - {known.OrderCount} أوردر{LastOrderWhen(known)} - {addresses}."
            : $"عميل معروف - {addresses}.";
    }

    private void ResetResolvedCustomer()
    {
        CustomerId = null;
        _knownHistory = null;
        CustomerWarning = null;
        ForgetSavedAddresses();
        CustomerLookupNote = null;
        CustomerLookupFailed = false;
        LastOrder = null;
        RepeatOrderNote = null;
    }

    /// <summary>True when the last lookup got no answer from the server - shown as a warning, not as a new customer.</summary>
    [ObservableProperty] private bool _customerLookupFailed;

    // ---------------- «كرّر آخر أوردر» (owner, 2026-12-11) ----------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRepeatLastOrder))]
    [NotifyPropertyChangedFor(nameof(RepeatLastOrderLabel))]
    private CustomerHistoryDto? _lastOrder;

    /// <summary>What the last repeat could not add (an item no longer on the menu or stopped today), or null.</summary>
    [ObservableProperty] private string? _repeatOrderNote;

    public bool CanRepeatLastOrder => LastOrder is { LastOrderLines.Count: > 0 };

    public string RepeatLastOrderLabel => LastOrder?.LastOrderNumber is { Length: > 0 } number ? $"كرّر آخر أوردر ({number})" : "كرّر آخر أوردر";

    private static string LastOrderWhen(CustomerHistoryDto history) =>
        history.LastOrderAtUtc is { } at
            ? $"، آخر واحد {TimeZoneInfo.ConvertTime(at, Falah.Domain.Common.BusinessClock.CairoTimeZone):d/M}"
              + (string.IsNullOrWhiteSpace(history.LastOrderNumber) ? "" : $" ({history.LastOrderNumber})")
            : "";

    /// <summary>The caller's last order back in the cart, added to whatever is there: the same items, sizes, quantities and
    /// notes, at today's menu prices and without the offers of that day (the operator applies today's). An item no longer
    /// on the menu, or stopped today, is left out and named.</summary>
    [RelayCommand]
    private void RepeatLastOrder()
    {
        if (!CanEditOperation || LastOrder is null) return;
        var menu = Categories.SelectMany(c => c.Products).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
        var missing = new List<string>();
        var added = 0;
        foreach (var line in LastOrder.LastOrderLines)
        {
            var label = string.IsNullOrWhiteSpace(line.VariantName) ? line.ProductName : $"{line.ProductName} - {line.VariantName}";
            if (!menu.TryGetValue(line.ProductId, out var product) || !product.IsAvailable || line.Quantity <= 0) { missing.Add(label); continue; }
            var variant = line.VariantId is null ? null : product.Variants.FirstOrDefault(v => v.Id == line.VariantId);
            if (line.VariantId is not null && variant is null) { missing.Add(label); continue; }
            var notes = string.IsNullOrWhiteSpace(line.Notes) ? null : line.Notes.Trim();
            var same = notes is null
                ? Cart.FirstOrDefault(l => l.ProductId == product.Id && l.VariantId == variant?.Id && !l.IsGift && l.AppliedOfferId is null && string.IsNullOrWhiteSpace(l.Notes))
                : null;
            if (same is not null) same.Quantity += line.Quantity;
            else Cart.Add(new Models.CartLine
            {
                ProductId = product.Id,
                VariantId = variant?.Id,
                ProductName = product.Name,
                VariantName = variant?.Name,
                SendToGrill = product.SendToGrill,
                UnitPricePiastres = variant?.PricePiastres ?? product.BasePricePiastres,
                Quantity = line.Quantity,
                Notes = notes,
            });
            added++;
        }
        RecomputeCartTotals();
        RepeatOrderNote = missing.Count == 0
            ? $"اتضاف آخر أوردر ({added} صنف) بأسعار النهارده."
            : $"اتضاف {added} صنف. مش موجود دلوقتي: {string.Join("، ", missing)}.";
    }

    // ---------------- Caller/address editor ----------------

    /// <summary>The address form lives in its own full-screen editor rather than stacked above the
    /// item list: on a 15" station the order lines are what the operator watches while the customer
    /// talks, and an always-expanded seven-field address form starved that list down to a couple of
    /// visible rows. Same split the Cashier station uses for its own delivery details.</summary>
    [ObservableProperty] private bool _isDeliveryEditorOpen;
    [ObservableProperty] private string? _deliveryError;

    [RelayCommand]
    private void OpenDeliveryEditor()
    {
        if (!CanEditOperation) return;
        DeliveryError = null;
        IsDeliveryEditorOpen = true;
    }

    [RelayCommand]
    private void CloseDeliveryEditor()
    {
        CancelEditAddress();
        IsDeliveryEditorOpen = false;
    }

    /// <summary>Validates against the SAME field order the server enforces
    /// (DeliveryRules.FirstMissingDeliveryField: phone → name → service → area → street), so the
    /// operator is told what is missing here instead of at submit time.</summary>
    [RelayCommand]
    private async Task SaveDeliveryDetailsAsync()
    {
        // A saved address still being corrected is saved first, so the order never carries what the card does not.
        if (!await SaveRunningAddressEditAsync()) return;
        DeliveryError = FirstMissingDeliveryField();
        if (DeliveryError is not null) return;
        IsDeliveryEditorOpen = false;
        // Audit 2026-11-25 U25: "new customer - enter the name and address" is done once they are saved.
        if (CustomerLookupNote == NewCustomerNote) CustomerLookupNote = null;
        NotifyDeliverySummary();
    }

    public const string NewCustomerNote = "عميل جديد - أدخل الاسم والعنوان.";

    private string? FirstMissingDeliveryField()
    {
        if (string.IsNullOrWhiteSpace(CustomerPhone)) return "أدخل رقم هاتف العميل قبل المتابعة.";
        if (string.IsNullOrWhiteSpace(CustomerName)) return "أدخل اسم العميل قبل المتابعة.";
        // A pickup is matched at the counter by name and phone (DeliveryRules.FirstMissingPickupField).
        if (IsPickup) return null;
        if (SelectedDeliveryService is null) return "اختر خدمة التوصيل قبل المتابعة.";
        if (string.IsNullOrWhiteSpace(DeliveryArea)) return "أدخل المنطقة قبل المتابعة.";
        if (string.IsNullOrWhiteSpace(DeliveryStreet)) return "أدخل الشارع قبل المتابعة.";
        return null;
    }

    public bool HasDeliveryDetails => FirstMissingDeliveryField() is null;

    /// <summary>What the compact button in the order panel shows: either the caller and where the
    /// order is going, or a plain prompt when nothing has been captured yet.</summary>
    public string DeliverySummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(CustomerPhone) && string.IsNullOrWhiteSpace(CustomerName))
                return IsPickup ? "اضغط لإدخال اسم العميل وموعد الاستلام" : "اضغط لإدخال بيانات العميل والعنوان";
            var who = string.IsNullOrWhiteSpace(CustomerName) ? CustomerPhone : $"{CustomerName} • {CustomerPhone}";
            if (IsPickup)
                return string.Join("\n", new[] { who, PickupTimeLine ?? "يستلم أول ما يوصل (بدون موعد)" });
            var where = string.Join("، ", new[] { DeliveryArea, DeliveryStreet }.Where(p => !string.IsNullOrWhiteSpace(p)));
            var service = SelectedDeliveryService?.Name;
            var parts = new[] { who, where, service }.Where(p => !string.IsNullOrWhiteSpace(p));
            return string.Join("\n", parts);
        }
    }

    /// <summary>Owner, 2026-12-21: where the order goes and what the delivery costs, in the order panel itself (it was only
    /// in a tooltip), so a wrong address is seen before the order is sent. Null when there is no address yet.</summary>
    public string? DeliveryTargetLine => !IsDelivery || string.IsNullOrWhiteSpace(DeliveryStreet) ? null
        : Falah.Domain.Delivery.DeliveryRules.ComposeDeliveryAddress(DeliveryArea, DeliveryStreet, DeliveryBuilding, DeliveryFloor, DeliveryApartment, DeliveryLandmark)
          + (SelectedDeliveryService is { } service ? $"\nالتوصيل: {service.PickerLabel}" : "\nلسه من غير خدمة توصيل");

    private void NotifyDeliverySummary()
    {
        OnPropertyChanged(nameof(DeliveryTargetLine));
        OnPropertyChanged(nameof(DeliverySummary));
        OnPropertyChanged(nameof(HasDeliveryDetails));
        NotifyReadiness();
        RefreshBasketTabs();   // owner, 2026-12-26: a basket's tab names its caller
        OnPropertyChanged(nameof(CanRegisterOrder));
    }

    /// <summary>Owner, 2026-12-26: «تسجيل» is usable with a shift open; a delivery with something missing opens the customer
    /// window instead of being sent (2026-12-25 the button was greyed out until ready).</summary>
    public bool CanRegisterOrder => IsShiftOpen;
    /// <summary>F12 registers only from the order itself, never behind a question, a picker or another window.</summary>
    public bool CanRegisterByKey => CanRegisterOrder && !IsClearOrderOpen && !IsQuantityPadOpen && !IsVariantPickerOpen
        && !IsOrderLookupOpen && !IsDeliveryEditorOpen && !HasCheckoutResult;

    /// <summary>The customer window opens by itself only where an order can be taken.</summary>
    private bool CustomerWindowMayOpen => CanEditOperation && IsShiftOpen;

    // Owner, 2026-12-26: the day's first delivery opens the customer window as soon as the shift is open.
    partial void OnIsShiftOpenChanged(bool value) => NotifyReadiness();

    // ---------------- Delivery address ----------------

    [ObservableProperty] private string _deliveryArea = "";
    [ObservableProperty] private string _deliveryStreet = "";
    [ObservableProperty] private string _deliveryBuilding = "";
    [ObservableProperty] private string _deliveryFloor = "";
    [ObservableProperty] private string _deliveryApartment = "";
    [ObservableProperty] private string _deliveryLandmark = "";
    [ObservableProperty] private string _deliveryNotes = "";

    public ObservableCollection<DeliveryServiceDto> DeliveryServices { get; } = new();
    [ObservableProperty] private DeliveryServiceDto? _selectedDeliveryService;
    [ObservableProperty] private string? _deliveryServicesError;

    partial void OnSelectedDeliveryServiceChanged(DeliveryServiceDto? value)
    {
        OnPropertyChanged(nameof(GrandTotalPiastres));
        OnPropertyChanged(nameof(GrandTotalDisplay));
        OnPropertyChanged(nameof(DeliveryFeeDisplay));
        NotifyDeliverySummary();
        ReconcileGifts();   // owner, 2026-11-25: a gift may count the delivery fee
        SyncDeliveryServiceQuery(value);   // owner, 2026-11-26: the search box shows the chosen service
        AreaFollowsService(value);
    }

    [RelayCommand]
    private void SelectDeliveryService(DeliveryServiceDto service) => SelectedDeliveryService = service;

    [RelayCommand]
    private async Task LoadDeliveryServicesAsync()
    {
        var result = await _session.Api.GetActiveDeliveryServicesAsync();
        if (!result.Success || result.Value is null)
        {
            DeliveryServicesError = result.Error ?? "تعذر تحميل خدمات التوصيل.";
            return;
        }
        DeliveryServicesError = null;
        // Keep the operator's choice, but bound to the freshly loaded copy: the old object carries the old fee. The choice
        // is read after the load (owner, 2026-12-08), so a saved address picked meanwhile keeps its service.
        var selectedId = SelectedDeliveryService?.Id;
        DeliveryServices.Clear();
        foreach (var s in result.Value) DeliveryServices.Add(s);
        SelectedDeliveryService = selectedId is not null ? DeliveryServices.FirstOrDefault(s => s.Id == selectedId)
            : _pickedAddress is { } picked ? DeliveryServiceSearch.ForSavedAddress(DeliveryServices, picked.ServiceId, picked.Area)
            : null;
        RefreshAddressCards();
        await LoadAddressHintsAsync();
    }

    private void ResetCustomerAndDelivery()
    {
        CustomerPhone = "";
        CustomerName = "";
        _lastLookedUpPhone = null;
        ResetResolvedCustomer();
        ClearAddressForm();
        _callerPhone = "";
        PickupDate = null;
        PickupTime = null;
        // The next call starts as the common case again.
        OrderType = "delivery";
    }
}
