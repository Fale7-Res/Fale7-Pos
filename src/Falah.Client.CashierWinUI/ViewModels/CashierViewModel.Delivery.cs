using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Delivery;
using Falah.Application.Customers;
using Falah.Client.Ordering;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>
/// Delivery order-type details: customer association and the structured address parts the server
/// actually composes the final DeliveryAddress from (see CheckoutOrderRequest's own doc comment - a
/// raw free-text address is never trusted, only Street/Building/Floor/Apartment/Landmark/Notes are).
/// Delivery-area pricing/service selection reuses the real backend delivery-services list rather
/// than a client-side guess at fees, matching "the client never computes a price."
/// </summary>
public partial class CashierViewModel
{
    [ObservableProperty] private string _customerName = "";
    [ObservableProperty] private string _customerPhone = "";
    [ObservableProperty] private string _deliveryArea = "";
    [ObservableProperty] private bool _isDeliveryEditorOpen;
    [ObservableProperty] private bool _isLoadingDelivery;
    [ObservableProperty] private string? _deliveryError;
    [ObservableProperty] private string? _customerLookupMessage;
    /// <summary>The known customer whose phone is in the box, or null.</summary>
    [ObservableProperty] private string? _customerId;
    [ObservableProperty] private bool _isLookingUpCustomer;
    /// <summary>True when the last lookup got no answer - shown as a warning, never as a new customer.</summary>
    [ObservableProperty] private bool _customerLookupFailed;
    private long _customerLookupVersion;
    /// <summary>A parked basket being put back: its phone is not a new caller's.</summary>
    private bool _restoringBasket;
    [ObservableProperty] private string _deliveryStreet = "";
    [ObservableProperty] private string _deliveryBuilding = "";
    [ObservableProperty] private string _deliveryFloor = "";
    [ObservableProperty] private string _deliveryApartment = "";
    [ObservableProperty] private string _deliveryLandmark = "";
    [ObservableProperty] private string _deliveryNotes = "";

    public ObservableCollection<DeliveryServiceDto> DeliveryServices { get; } = new();
    [ObservableProperty] private DeliveryServiceDto? _selectedDeliveryService;
    public string DeliverySummary => string.IsNullOrWhiteSpace(CustomerPhone)
        ? "أضف العميل وعنوان التوصيل" : $"{CustomerName} · {CustomerPhone}\n{DeliveryArea}، {DeliveryStreet}";

    private void NotifyDeliverySummary() => OnPropertyChanged(nameof(DeliverySummary));

    partial void OnOrderTypeChanged(string value)
    {
        // Owner, 2026-11-25: an offer may be limited to order types - the item buttons follow the order type.
        RefreshVisibleProducts();
        NotifyTotals();
        OnPropertyChanged(nameof(IsDelivery));
        OnPropertyChanged(nameof(IsPickup));
        OnPropertyChanged(nameof(OrderTypeLabel));
        OnPropertyChanged(nameof(PickupSummary));
        // Customer details left over from the last order must not ride along on a walk-in takeaway,
        // which asks for nobody's name.
        // Owner, 2026-12-25: nor the address, the service or its fee - back on delivery the details start empty.
        if (value == "takeaway") ResetDelivery();
        // A collection time belongs to a pickup and to nothing else - it must not ride along on a
        // delivery or a walk-in.
        if (value != "pickup") { ClearRequestedPickupTime(); PayOnCollection = false; }
        else PayOnCollection = true;
        // D3 (owner, 2026-11-24): a delivery is all cash with the driver or all paid; the server refuses a split on it.
        if (value == "delivery") IsSplitPaymentEnabled = false;
        // Owner, 2026-11-24: no card on a delivery.
        if (value == "delivery" && PaymentMethod == "card") PaymentMethod = "cash";
        OnPropertyChanged(nameof(CanSplitPayment));
        OnPropertyChanged(nameof(CanPayByCard));
        OnPropertyChanged(nameof(IsPayOnCollection));
        if (value == "delivery") { FillLastAddress(); OpenDeliveryEditor(); }
        if (value == "pickup") OpenPickupEditor();
    }

    partial void OnSelectedDeliveryServiceChanged(DeliveryServiceDto? value)
    {
        NotifyTotals();
        SyncDeliveryServiceQuery(value);   // owner, 2026-11-26: the search box shows the chosen service
        AreaFollowsService(value);
    }
    /// <summary>Owner, 2026-12-21: another number is another customer - nothing of the one before stays but the items - and
    /// a complete one is looked up without pressing «بحث» (as the call center does).</summary>
    partial void OnCustomerPhoneChanged(string? oldValue, string newValue)
    {
        OnPropertyChanged(nameof(PickupSummary));
        NotifyDeliverySummary();
        if (CallerPhone.SameDigits(oldValue, newValue)) return;
        ++_customerLookupVersion;
        var wasKnown = CustomerId is not null;
        ForgetCustomer();
        if (_restoringBasket) { _callerPhone = CallerPhone.Digits(newValue); return; }
        DropDetailsOfAnotherCaller(wasKnown, newValue);
        if (CallerPhone.IsComplete(newValue)) _ = LookupCustomerAsync();
    }

    /// <summary>Owner, 2026-12-22: orders that never reached this customer before (failed or returned), or null.</summary>
    [ObservableProperty] private string? _customerWarning;

    private void ForgetCustomer()
    {
        CustomerId = null;
        CustomerWarning = null;
        IsLookingUpCustomer = false;
        CustomerLookupMessage = null;
        CustomerLookupFailed = false;
        ForgetSavedAddresses();
    }

    private void SavedAddressesChanged() => CustomerLookupMessage = SavedAddresses.Count > 0
        ? $"عميل معروف - {SavedAddresses.Count} عنوان محفوظ." : "عميل معروف - لا يوجد عنوان محفوظ بعد.";

    partial void OnCustomerNameChanged(string value) { OnPropertyChanged(nameof(PickupSummary)); NotifyDeliverySummary(); }

    [RelayCommand] private void OpenDeliveryEditor()
    {
        if (!CanEditOperation) return;
        IsDeliveryEditorOpen = true;
        _ = LoadDeliveryServicesAsync();
        // A basket put back carries the phone but not the customer's saved addresses.
        if (CustomerId is null && !IsLookingUpCustomer && CallerPhone.IsComplete(CustomerPhone)) _ = LookupCustomerCoreAsync(keepName: true);
    }
    [RelayCommand] private void CloseDeliveryEditor() { CancelEditAddress(); IsDeliveryEditorOpen = false; }
    [RelayCommand]
    private async Task LoadDeliveryServicesAsync()
    {
        if (IsLoadingDelivery) return;
        IsLoadingDelivery = true; DeliveryError = null;
        try
        {
            var result = await _session.Api.GetActiveDeliveryServicesAsync();
            if (!result.Success || result.Value is null) { DeliveryError = result.Error; return; }
            // Owner, 2026-12-08: what is selected NOW, not before the load - a saved address picked while the list was on
            // its way had its service put back to nothing. Read before Clear, which a bound picker may answer with null.
            var selectedId = SelectedDeliveryService?.Id;
            DeliveryServices.Clear();
            foreach (var s in result.Value) DeliveryServices.Add(s);
            SelectedDeliveryService = selectedId is not null ? DeliveryServices.FirstOrDefault(s => s.Id == selectedId)
                : _pickedAddress is { } picked ? DeliveryServiceSearch.ForSavedAddress(DeliveryServices, picked.ServiceId, picked.Area)
                : null;
            RefreshAddressCards();
        }
        finally { IsLoadingDelivery = false; }
        await LoadAddressHintsAsync();
    }

    [RelayCommand] private Task LookupCustomerAsync() => LookupCustomerCoreAsync(keepName: false);

    private async Task LookupCustomerCoreAsync(bool keepName)
    {
        var phone = CustomerPhone.Trim();
        if (phone.Length == 0) { DeliveryError = "أدخل رقم الهاتف أولاً."; return; }
        var version = ++_customerLookupVersion;
        IsLookingUpCustomer = true;
        CustomerLookupFailed = false;
        try
        {
            var result = await _session.Api.LookupCustomerAsync(phone);
            if (version != _customerLookupVersion) return;
            if (!result.Success || result.Value is null)
            {
                ForgetCustomer();
                CustomerLookupFailed = result.StatusCode != 404;
                CustomerLookupMessage = result.StatusCode == 404 ? "عميل جديد — أدخل الاسم والعنوان"
                    : $"تعذر البحث عن العميل - مش معناه إنه عميل جديد. اضغط «بحث عن العميل» تاني. ({result.Error ?? "السيرفر لم يرد"})";
                return;
            }
            CustomerId = result.Value.Id;
            CustomerWarning = CustomerRecordText.UndeliveredWarning(result.Value.History);
            ShowSavedAddresses(result.Value);
            SavedAddressesChanged();
            FillLastAddress();
            if (!keepName || string.IsNullOrWhiteSpace(CustomerName)) CustomerName = result.Value.Name;
        }
        finally { if (version == _customerLookupVersion) IsLookingUpCustomer = false; }
    }

    [RelayCommand] private async Task SaveDeliveryDetailsAsync()
    {
        if (IsLoadingDelivery || !CanEditOperation) return;
        // A saved address still being corrected is saved first, so the order never carries what the card does not.
        if (!await SaveRunningAddressEditAsync()) return;
        if (string.IsNullOrWhiteSpace(CustomerPhone) || string.IsNullOrWhiteSpace(CustomerName) ||
            string.IsNullOrWhiteSpace(DeliveryArea) || string.IsNullOrWhiteSpace(DeliveryStreet) || SelectedDeliveryService is null)
        { DeliveryError = "أكمل الاسم والهاتف والمنطقة والشارع وخدمة التوصيل."; return; }
        IsLoadingDelivery = true;
        try
        {
            var result = await _session.Api.SaveCustomerAsync(new UpsertCustomerRequest(CustomerPhone.Trim(), CustomerName.Trim(),
                DeliveryArea, DeliveryStreet, NullIfEmpty(DeliveryBuilding), NullIfEmpty(DeliveryFloor),
                NullIfEmpty(DeliveryApartment), NullIfEmpty(DeliveryLandmark), SelectedDeliveryService.Id, SelectedDeliveryService.Name));
            if (!result.Success) { DeliveryError = result.Error; return; }
            if (result.Value is { } customer && CallerPhone.SameDigits(customer.Phone, CustomerPhone))
            {
                // The address just saved is one of the customer's cards from now on.
                CustomerId = customer.Id;
                CustomerLookupFailed = false;
                ShowSavedAddresses(customer);
                SavedAddressesChanged();
                _pickedAddress = SavedAddresses.FirstOrDefault(CurrentForm.Shows) ?? _pickedAddress;
                RefreshAddressCards();
            }
            DeliveryError = null;
            NotifyDeliverySummary(); IsDeliveryEditorOpen = false;
        }
        finally { IsLoadingDelivery = false; }
    }

    private void ResetDelivery()
    {
        CustomerName = CustomerPhone = "";
        ++_customerLookupVersion;
        ForgetCustomer();
        ClearAddressForm();
        _callerPhone = "";
        DeliveryError = null;
        PickupDate = null; PickupTime = null; PickupError = null; PayOnCollection = false;
        OnPropertyChanged(nameof(DeliverySummary));
    }

    [RelayCommand]
    private void SelectDeliveryService(DeliveryServiceDto service) => SelectedDeliveryService = service;
}
