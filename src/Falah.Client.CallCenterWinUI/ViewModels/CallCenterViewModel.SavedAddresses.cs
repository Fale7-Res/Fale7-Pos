using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Client.Ordering;
using Falah.Domain.Customers;

namespace Falah.Client.CallCenterWinUI.ViewModels;

/// <summary>
/// Owner, 2026-12-21: the caller's saved addresses as cards - pressing one puts all of it in the form, with its service
/// and fee; «تعديل» corrects it in place; «مسح» removes it after a second press. Also what belongs to one caller and must
/// not stay for the next (<see cref="CallerPhone"/>). The same file in both order-taking apps, namespace aside.
/// </summary>
public partial class CallCenterViewModel
{
    /// <summary>The caller's saved addresses, the last used first.</summary>
    public ObservableCollection<CustomerAddressDto> SavedAddresses { get; } = new();
    public ObservableCollection<SavedAddressCard> SavedAddressCards { get; } = new();
    [ObservableProperty] private CustomerAddressDto? _selectedSavedAddress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingAddress))]
    private string? _editingAddressId;
    public bool IsEditingAddress => EditingAddressId is not null;

    [ObservableProperty] private bool _isSavingAddress;
    [ObservableProperty] private string? _savedAddressError;

    /// <summary>The saved address last picked, so a services list that arrives after it still gives it its service.</summary>
    private CustomerAddressDto? _pickedAddress;
    private string? _confirmingDeleteId;
    private AddressForm? _formBeforeEdit;
    private bool _fillingForm;

    /// <summary>The digits the details in the form were typed for.</summary>
    private string _callerPhone = "";
    /// <summary>The last service chosen; an area that only repeats its name follows the next one.</summary>
    private string? _areaFromService;

    // ---------------- owner, 2026-12-22: one-tap suggestions («الاقتراحات بدوسة») ----------------

    /// <summary>What is offered for the address in the form (<see cref="AddressSuggestions"/>); applied only when pressed.</summary>
    public ObservableCollection<AddressSuggestion> AddressSuggestions { get; } = new();
    private IReadOnlyList<AddressHintDto> _addressHints = Array.Empty<AddressHintDto>();
    /// <summary>Offers waved away for this caller; the next caller sees them again.</summary>
    private readonly HashSet<string> _dismissedSuggestions = new();

    /// <summary>The streets and services saved so far. A failure only means fewer suggestions - nothing to show.</summary>
    private async Task LoadAddressHintsAsync()
    {
        var result = await _session.Api.GetAddressHintsAsync();
        if (result.Success && result.Value is not null) _addressHints = result.Value;
        RefreshAddressSuggestions();
    }

    private void RefreshAddressSuggestions()
    {
        if (_fillingForm) return;
        var now = Falah.Client.Ordering.AddressSuggestions.For(CurrentForm, _addressHints, DeliveryServices, _dismissedSuggestions);
        if (now.SequenceEqual(AddressSuggestions)) return;
        AddressSuggestions.Clear();
        foreach (var suggestion in now) AddressSuggestions.Add(suggestion);
    }

    [RelayCommand]
    private void ApplyAddressSuggestion(AddressSuggestion? suggestion)
    {
        if (suggestion is null || !CanEditOperation) return;
        switch (suggestion.Kind)
        {
            case AddressSuggestionKind.Street when suggestion.Street is not null:
                DeliveryStreet = suggestion.Street;
                break;
            case AddressSuggestionKind.Service when suggestion.Service is not null:
                SelectedDeliveryService = DeliveryServices.FirstOrDefault(s => s.Id == suggestion.Service.Id) ?? SelectedDeliveryService;
                break;
            case AddressSuggestionKind.Split when suggestion.Split is { } split:
                DeliveryStreet = split.Street;
                if (split.Building is not null) DeliveryBuilding = split.Building;
                if (split.Floor is not null) DeliveryFloor = split.Floor;
                if (split.Apartment is not null) DeliveryApartment = split.Apartment;
                break;
        }
        RefreshAddressSuggestions();
    }

    [RelayCommand]
    private void DismissAddressSuggestion(AddressSuggestion? suggestion)
    {
        if (suggestion is null) return;
        _dismissedSuggestions.Add(suggestion.Key);
        RefreshAddressSuggestions();
    }

    private AddressForm CurrentForm => new(DeliveryArea, DeliveryStreet, DeliveryBuilding, DeliveryFloor, DeliveryApartment,
        DeliveryLandmark, DeliveryNotes, SelectedDeliveryService, _pickedAddress);

    partial void OnSelectedSavedAddressChanged(CustomerAddressDto? value)
    {
        if (value is not null) ApplySavedAddress(value);
    }

    partial void OnDeliveryAreaChanged(string value) => AddressFieldChanged();
    partial void OnDeliveryStreetChanged(string value) => AddressFieldChanged();
    partial void OnDeliveryBuildingChanged(string value) => AddressFieldChanged();
    partial void OnDeliveryFloorChanged(string value) => AddressFieldChanged();
    partial void OnDeliveryApartmentChanged(string value) => AddressFieldChanged();
    partial void OnDeliveryLandmarkChanged(string value) => AddressFieldChanged();

    private void AddressFieldChanged()
    {
        if (_fillingForm) return;
        if (!_typingAddressLine) ShowAddressLine();
        RefreshAddressLineChips();
        RefreshAddressCards();
        RefreshAddressSuggestions();
        NotifyDeliverySummary();
    }

    // ---------------- owner, 2026-12-25: the address in one line, and «جاهز» before «تسجيل» ----------------

    /// <summary>The address as the caller says it («عباس العقاد عمارة 12 الدور التالت شقة 4»), split by the program into the
    /// saved parts; a saved address picked or a part changed elsewhere is shown back in it.</summary>
    [ObservableProperty] private string _deliveryAddressLine = "";
    /// <summary>What the program understood from the line, piece by piece.</summary>
    public ObservableCollection<AddressLineChip> AddressLineChips { get; } = new();
    private bool _typingAddressLine;

    partial void OnDeliveryAddressLineChanged(string value)
    {
        if (_fillingForm) return;
        var parts = AddressLine.Parse(value);
        _fillingForm = true;
        try
        {
            // A line the program cannot split is kept whole as the street, never lost.
            DeliveryStreet = parts?.Street ?? (value ?? "").Trim();
            DeliveryBuilding = parts?.Building ?? "";
            DeliveryFloor = parts?.Floor ?? "";
            DeliveryApartment = parts?.Apartment ?? "";
            DeliveryLandmark = parts?.Landmark ?? "";
        }
        finally { _fillingForm = false; }
        // What is being typed is not rewritten under the cursor.
        _typingAddressLine = true;
        try { AddressFieldChanged(); }
        finally { _typingAddressLine = false; }
    }

    private void ShowAddressLine()
    {
        var was = _fillingForm;
        _fillingForm = true;
        try { DeliveryAddressLine = AddressLine.Compose(DeliveryStreet, DeliveryBuilding, DeliveryFloor, DeliveryApartment, DeliveryLandmark); }
        finally { _fillingForm = was; }
    }

    private void RefreshAddressLineChips()
    {
        var chips = string.IsNullOrWhiteSpace(DeliveryStreet) ? Array.Empty<AddressLineChip>()
            : CustomerBarRules.Chips(new AddressLineParts(DeliveryStreet.Trim(), PartOrNull(DeliveryBuilding), PartOrNull(DeliveryFloor),
                PartOrNull(DeliveryApartment), PartOrNull(DeliveryLandmark)));
        if (chips.SequenceEqual(AddressLineChips)) return;
        AddressLineChips.Clear();
        foreach (var chip in chips) AddressLineChips.Add(chip);
    }

    private static string? PartOrNull(string? part) => string.IsNullOrWhiteSpace(part) ? null : part.Trim();

    /// <summary>Ready with the delivery fee, or the first thing missing - an address fix not saved yet counts as missing.</summary>
    public DeliveryReadiness Readiness => CustomerBarRules.Readiness(
        CustomerBarRules.FirstMissing(CustomerPhone, CustomerName, SelectedDeliveryService, DeliveryArea, DeliveryStreet),
        IsEditingAddress, SelectedDeliveryService);
    public bool IsDeliveryReady => Readiness.IsReady;

    private void NotifyReadiness()
    {
        OnPropertyChanged(nameof(Readiness));
        OnPropertyChanged(nameof(IsDeliveryReady));
        OnPropertyChanged(nameof(CustomerSideLine));
        var ready = IsDeliveryReady;
        var delivery = IsDelivery;
        if (!delivery) IsCustomerWindowOpen = false;
        else if (!ready && (_wasDeliveryReady || !_wasDelivery) && CustomerWindowMayOpen) IsCustomerWindowOpen = true;
        // Not noted while nothing can be changed (no shift, an operation in flight): the window opens once it can.
        if (!delivery || CustomerWindowMayOpen) { _wasDeliveryReady = delivery && ready; _wasDelivery = delivery; }
    }

    // ---------------- owner, 2026-12-26 («خليه زي ما كان»): the customer's details in a window ----------------

    /// <summary>The bar opens in a window from <see cref="CustomerSideLine"/> in the order panel, as the delivery details did
    /// before 2026-12-25. It opens by itself when a delivery is started (the order type chosen, a new order, the first one
    /// once the shift is open) or when something goes missing after it was ready, and when the order is sent with something
    /// missing; it closes on «تم» once ready, on Esc or ×, and when a known customer is chosen and nothing is missing.</summary>
    [ObservableProperty] private bool _isCustomerWindowOpen;
    private bool _wasDeliveryReady;
    private bool _wasDelivery;

    public string CustomerSideLine => CustomerBarRules.SideLine(CustomerName, CustomerPhone, DeliveryAddressLine, DeliveryArea,
        SelectedDeliveryService, DeliveryNotes);

    [RelayCommand]
    private void OpenCustomerWindow() { if (IsDelivery && CustomerWindowMayOpen) IsCustomerWindowOpen = true; }

    /// <summary>«تم»: closes once nothing is missing; otherwise the window stays and its readiness line says what.</summary>
    [RelayCommand]
    private void FinishCustomerWindow() { if (IsDeliveryReady) IsCustomerWindowOpen = false; }

    [RelayCommand]
    private void CloseCustomerWindow() => IsCustomerWindowOpen = false;

    /// <summary>A customer picked from the search: the window has done its job when nothing is missing.</summary>
    private void OnCustomerChosen()
    {
        if (IsDeliveryReady) IsCustomerWindowOpen = false;
        CustomerChosen?.Invoke(this, EventArgs.Empty);
    }

    partial void OnDeliveryNotesChanged(string value) => OnPropertyChanged(nameof(CustomerSideLine));

    partial void OnEditingAddressIdChanged(string? value) => NotifyDeliverySummary();

    /// <summary>«احفظه عنوان جديد»: the fix is not put on the saved address; the order goes to what was typed and saves it as
    /// another address of this customer after «تسجيل».</summary>
    [RelayCommand]
    private void SaveAddressAsNew()
    {
        if (!IsEditingAddress) return;
        SavedAddressError = null;
        EndAddressEdit();
        _pickedAddress = null;
        SelectedSavedAddress = null;
        RefreshAddressCards();
        NotifyDeliverySummary();
    }

    // ---------------- one caller's details ----------------

    /// <summary>The number in the box changed: what was typed or found for another caller goes, the items stay.</summary>
    private void DropDetailsOfAnotherCaller(bool wasKnown, string phone)
    {
        if (wasKnown || !CallerPhone.MayBeSame(_callerPhone, phone))
        {
            CustomerName = "";
            ClearAddressForm();
            _callerPhone = "";
        }
        var digits = CallerPhone.Digits(phone);
        if (digits.Length >= _callerPhone.Length) _callerPhone = digits;
    }

    private void ClearAddressForm()
    {
        _dismissedSuggestions.Clear();
        FillForm(new AddressForm("", "", "", "", "", "", "", null, null));
        DeliveryServiceSuggestions.Clear();
        SelectedSavedAddress = null;
    }

    /// <summary>The caller's saved addresses are no longer known (another phone, or an emptied form).</summary>
    private void ForgetSavedAddresses()
    {
        SavedAddresses.Clear();
        _pickedAddress = null;
        SelectedSavedAddress = null;
        EndAddressEdit();
        _confirmingDeleteId = null;
        SavedAddressError = null;
        RefreshAddressCards();
        RefreshLookAlikes();
    }

    private void ShowSavedAddresses(CustomerDto customer)
    {
        SavedAddresses.Clear();
        foreach (var address in customer.Addresses.OrderByDescending(a => a.LastUsedAtUtc)) SavedAddresses.Add(address);
        RefreshAddressCards();
        RefreshLookAlikes();
    }

    /// <summary>A known caller usually wants the same place: the last used address is filled in, only into an empty form.</summary>
    private void FillLastAddress()
    {
        if (IsDelivery && CustomerId is not null && !IsEditingAddress && SavedAddresses.Count > 0 && CurrentForm.IsEmpty)
            UseSavedAddress(SavedAddresses[0]);
    }

    private void AreaFollowsService(DeliveryServiceDto? service)
    {
        if (_fillingForm) return;
        if (service is not null)
        {
            if (string.IsNullOrWhiteSpace(DeliveryArea) || DeliveryArea == _areaFromService) DeliveryArea = service.Name;
            _areaFromService = service.Name;
        }
        RefreshAddressSuggestions();
    }

    // ---------------- cards ----------------

    private void UseSavedAddress(CustomerAddressDto address)
    {
        if (Equals(SelectedSavedAddress, address)) ApplySavedAddress(address);
        else SelectedSavedAddress = address;
    }

    private void ApplySavedAddress(CustomerAddressDto address)
    {
        // Notes typed for the address that was in the form do not go to another one.
        var notes = _pickedAddress?.Id == address.Id || CurrentForm.IsEmpty ? DeliveryNotes : "";
        // Owner, 2026-12-08: the address's own service - or none - never the one left from the call before.
        FillForm(new AddressForm(address.Area, address.Street, address.Building ?? "", address.Floor ?? "", address.Apartment ?? "",
            address.Landmark ?? "", notes, DeliveryServiceSearch.ForSavedAddress(DeliveryServices, address.ServiceId, address.Area), address));
    }

    private void FillForm(AddressForm form)
    {
        _fillingForm = true;
        try
        {
            _pickedAddress = form.Picked;
            DeliveryArea = form.Area;
            DeliveryStreet = form.Street;
            DeliveryBuilding = form.Building;
            DeliveryFloor = form.Floor;
            DeliveryApartment = form.Apartment;
            DeliveryLandmark = form.Landmark;
            DeliveryAddressLine = AddressLine.Compose(form.Street, form.Building, form.Floor, form.Apartment, form.Landmark);
            DeliveryNotes = form.Notes;
            SelectedDeliveryService = form.Service;
            DeliveryServiceQuery = form.Service?.Name ?? "";
            _areaFromService = form.Service?.Name;
        }
        finally { _fillingForm = false; }
        RefreshAddressLineChips();
        RefreshAddressCards();
        RefreshAddressSuggestions();
        NotifyDeliverySummary();
    }

    /// <summary>Cards that did not change stay as they are, so the one being pressed keeps the focus.</summary>
    private void RefreshAddressCards()
    {
        var selected = _pickedAddress is { } picked && CurrentForm.Shows(picked) ? picked.Id : null;
        var cards = SavedAddressCard.From(SavedAddresses, DeliveryServices, selected, _confirmingDeleteId).ToList();
        for (var i = 0; i < cards.Count; i++)
        {
            if (i >= SavedAddressCards.Count) SavedAddressCards.Add(cards[i]);
            else if (SavedAddressCards[i] != cards[i]) SavedAddressCards[i] = cards[i];
        }
        while (SavedAddressCards.Count > cards.Count) SavedAddressCards.RemoveAt(SavedAddressCards.Count - 1);
    }

    [RelayCommand]
    private void PickAddress(SavedAddressCard? card)
    {
        if (card is null || !CanEditOperation || IsSavingAddress) return;
        CancelEditAddress();
        _confirmingDeleteId = null;
        UseSavedAddress(card.Address);
    }

    // ---------------- «تعديل» ----------------

    [RelayCommand]
    private void EditAddress(SavedAddressCard? card)
    {
        if (card is null || !CanEditOperation || IsSavingAddress) return;
        CancelEditAddress();
        _confirmingDeleteId = null;
        _formBeforeEdit = CurrentForm;
        ApplySavedAddress(card.Address);
        EditingAddressId = card.Address.Id;
    }

    [RelayCommand]
    private void CancelEditAddress()
    {
        SavedAddressError = null;
        if (IsEditingAddress && _formBeforeEdit is { } before) FillForm(before);
        EndAddressEdit();
    }

    private void EndAddressEdit()
    {
        EditingAddressId = null;
        _formBeforeEdit = null;
    }

    [RelayCommand]
    private Task SaveAddressEditAsync() => SaveRunningAddressEditAsync();

    /// <summary>True when nothing is being corrected, or the correction was saved. The order then goes to it.</summary>
    private async Task<bool> SaveRunningAddressEditAsync()
    {
        if (EditingAddressId is not { } addressId) return true;
        if (CustomerId is not { } customerId || IsSavingAddress) return false;
        SavedAddressError = string.IsNullOrWhiteSpace(DeliveryArea) ? "أدخل المنطقة قبل حفظ التعديل."
            : string.IsNullOrWhiteSpace(DeliveryStreet) ? "أدخل الشارع قبل حفظ التعديل."
            : SelectedDeliveryService is null && DeliveryServices.Count > 0 ? "اختر خدمة التوصيل قبل حفظ التعديل."
            : null;
        if (SavedAddressError is not null) return false;
        // Services that never loaded are not "no service": the address keeps the one it has.
        var serviceId = SelectedDeliveryService?.Id ?? SavedAddresses.FirstOrDefault(a => a.Id == addressId)?.ServiceId;
        IsSavingAddress = true;
        try
        {
            var result = await _session.Api.UpdateCustomerAddressAsync(customerId, addressId, new UpdateCustomerAddressRequest(
                DeliveryArea, DeliveryStreet, DeliveryBuilding, DeliveryFloor, DeliveryApartment, DeliveryLandmark, serviceId));
            if (CustomerId != customerId || EditingAddressId != addressId) return false;   // another caller meanwhile
            if (!result.Success || result.Value is null)
            {
                SavedAddressError = result.Error ?? "تعذر حفظ تعديل العنوان. حاول تاني.";
                return false;
            }
            EndAddressEdit();
            ShowSavedAddresses(result.Value);
            if (SavedAddresses.FirstOrDefault(a => a.Id == addressId) is { } saved) UseSavedAddress(saved);
            SavedAddressesChanged();
            return true;
        }
        finally { IsSavingAddress = false; }
    }

    /// <summary>«+ عنوان جديد»: the customer stays, the address line and the service start empty.</summary>
    [RelayCommand]
    private void NewAddress()
    {
        if (!CanEditOperation || IsSavingAddress) return;
        CancelEditAddress();
        _confirmingDeleteId = null;
        ClearAddressForm();
    }

    // ---------------- owner, 2026-12-25: «خليهم عنوان واحد» (any order taker; the server audits who) ----------------

    /// <summary>Saved addresses of this customer that look like one place written twice, each with the one it goes into.</summary>
    public ObservableCollection<LookAlikePair> LookAlikeAddresses { get; } = new();

    private void RefreshLookAlikes()
    {
        var pairs = CustomerBarRules.LookAlikes(SavedAddresses.ToList());
        if (pairs.SequenceEqual(LookAlikeAddresses)) return;
        LookAlikeAddresses.Clear();
        foreach (var pair in pairs) LookAlikeAddresses.Add(pair);
    }

    /// <summary>The older address goes into the one used last; an order that was going to it goes to the one kept.</summary>
    [RelayCommand]
    private async Task MergeLookAlikeAsync(LookAlikePair? pair)
    {
        if (pair is null || CustomerId is not { } customerId || !CanEditOperation || IsSavingAddress) return;
        SavedAddressError = null;
        IsSavingAddress = true;
        try
        {
            var result = await _session.Api.MergeCustomerAddressesAsync(customerId, new MergeCustomerAddressesRequest(pair.Keep.Id, new[] { pair.Merge.Id }));
            if (CustomerId != customerId) return;   // another caller meanwhile
            if (!result.Success || result.Value is null)
            {
                SavedAddressError = result.Error ?? "تعذر دمج العنوانين. حاول تاني.";
                return;
            }
            if (EditingAddressId == pair.Merge.Id) CancelEditAddress();
            var wentToMerged = _pickedAddress?.Id == pair.Merge.Id;
            // The kept address may come back with parts taken from the merged one (seen on screen 2026-12-25: «عمارة 7»), so
            // the form shows it again when it still shows either address untouched.
            var showsPicked = wentToMerged ? CurrentForm.Shows(pair.Merge) : _pickedAddress?.Id == pair.Keep.Id && CurrentForm.Shows(pair.Keep);
            ShowSavedAddresses(result.Value);
            if (showsPicked && SavedAddresses.FirstOrDefault(a => a.Id == pair.Keep.Id) is { } kept) UseSavedAddress(kept);
            else if (wentToMerged) { _pickedAddress = null; SelectedSavedAddress = null; RefreshAddressCards(); }   // typed over: kept as typed
            SavedAddressesChanged();
        }
        finally { IsSavingAddress = false; }
    }

    // ---------------- «مسح» ----------------

    [RelayCommand]
    private void AskDeleteAddress(SavedAddressCard? card)
    {
        if (card is null || !CanEditOperation || IsSavingAddress) return;
        CancelEditAddress();
        _confirmingDeleteId = card.Address.Id;
        RefreshAddressCards();
    }

    [RelayCommand]
    private void CancelDeleteAddress()
    {
        _confirmingDeleteId = null;
        SavedAddressError = null;
        RefreshAddressCards();
    }

    [RelayCommand]
    private async Task ConfirmDeleteAddressAsync(SavedAddressCard? card)
    {
        if (card is null || CustomerId is not { } customerId || _confirmingDeleteId != card.Address.Id || !CanEditOperation || IsSavingAddress) return;
        SavedAddressError = null;
        IsSavingAddress = true;
        try
        {
            var result = await _session.Api.DeleteCustomerAddressAsync(customerId, card.Address.Id);
            if (CustomerId != customerId) return;   // another caller meanwhile
            if (!result.Success || result.Value is null)
            {
                SavedAddressError = result.Error ?? "تعذر مسح العنوان. حاول تاني.";
                return;
            }
            _confirmingDeleteId = null;
            if (_pickedAddress?.Id == card.Address.Id)
            {
                // The order must not go to the address just removed; one typed over it stays.
                if (CurrentForm.Shows(card.Address)) ClearAddressForm();
                else { _pickedAddress = null; SelectedSavedAddress = null; }
            }
            ShowSavedAddresses(result.Value);
            SavedAddressesChanged();
            // An emptied form takes the next saved address, as for a caller just recognised (seen on screen 2026-12-22).
            FillLastAddress();
        }
        finally { IsSavingAddress = false; }
    }
}
