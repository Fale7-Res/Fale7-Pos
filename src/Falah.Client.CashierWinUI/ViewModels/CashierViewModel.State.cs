using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Client.CashierWinUI.Services;

namespace Falah.Client.CashierWinUI.ViewModels;

public partial class CashierViewModel
{
    partial void OnIsProcessingCheckoutChanged(bool value) => RefreshOperationState();
    partial void OnIsOpeningShiftChanged(bool value) => RefreshOperationState();
    partial void OnIsClosingShiftChanged(bool value) => RefreshOperationState();
    partial void OnIsSubmittingExpenseChanged(bool value) => RefreshOperationState();
    partial void OnIsSubmittingExpenseEditChanged(bool value) => RefreshOperationState();
    partial void OnIsDeletingExpenseChanged(bool value) => RefreshOperationState();
    partial void OnIsSubmittingSafeDropChanged(bool value) => RefreshOperationState();
    partial void OnIsSubmittingCashMovementChanged(bool value) => RefreshOperationState();
    partial void OnIsSubmittingCashDrawerChanged(bool value) => RefreshOperationState();
    partial void OnIsReprintingChanged(bool value) => RefreshOperationState();
    partial void OnIsConfirmingElectronicPaymentChanged(bool value) => RefreshOperationState();
    partial void OnIsCancellingElectronicPaymentChanged(bool value) => RefreshOperationState();
    public bool IsOperationBusy => IsRefunding || IsProcessingCheckout || IsOpeningShift || IsClosingShift || IsSubmittingExpense || IsSubmittingExpenseEdit || IsDeletingExpense ||
        IsSubmittingSafeDrop || IsSubmittingCashMovement || IsSubmittingCashDrawer || IsReprinting ||
        IsConfirmingElectronicPayment || IsCancellingElectronicPayment || IsCollecting || IsCancellingPickup;
    public bool CanEditOperation => !IsOperationBusy && _pendingRefund is null && _pendingReprint is null && _pendingCheckout is null && _pendingExpense is null &&
        _pendingSafeDrop is null && _pendingCashMovement is null && _pendingCashDrawer is null &&
        _pendingOpenShift is null && _pendingCloseShift is null && _pendingExpenseEdit is null && _pendingExpenseDelete is null && !_pendingElectronicConfirm.HasPending && !_pendingElectronicCancel.HasPending &&
        _pendingCollect is null;
    // Read afresh by keyboard accelerators; no shortcut may reach the cart behind a dialog.
    public bool IsAnyModalOpen => IsCheckoutOpen || IsVariantPickerOpen || IsAddExpenseOpen || IsExpenseListOpen || IsEditExpenseOpen || IsDeleteExpenseOpen
        || IsSafeDropOpen || IsCashMovementOpen || IsCashDrawerOpen || IsCashCountOpen || IsOrderLookupOpen
        || IsPickupEditorOpen || IsRefundOpen || IsCloseShiftOpen || IsClearCartOpen || IsCustomerWindowOpen;
    public bool CanUseWorkspaceShortcuts => CanEditOperation && !HasCheckoutResult && !IsAnyModalOpen;
    public bool CanDiscount => _session.HasPermission("orders_discount");
    public bool CanViewDrawerBalance => _session.HasPermission("treasury_manage") || _session.HasPermission("reports_view");
    public bool UsesWallet => IsSplitPaymentEnabled ? SplitMethod1 == "wallet" || SplitMethod2 == "wallet" : PaymentMethod == "wallet";
    public bool IsCashOnDelivery => IsDelivery && !IsSplitPaymentEnabled && PaymentMethod == "cash" && GrandTotalPiastres > 0;
    public bool CanEnterTender => CanEditOperation && !IsCashOnDelivery && !IsSplitPaymentEnabled && PaymentMethod == "cash";
    public string TenderLabel => IsCashOnDelivery ? "يُحصّل عند التوصيل بالجنيه" : "المبلغ المستلم بالجنيه";
    /// <summary>Audit 2026-11-23, F-07: whether the checkout header shows the change - a cash payment taken now. Unlike
    /// CanEnterTender it stays true while the payment is being sent, so the figure does not vanish mid-sale.</summary>
    public bool ShowsChangeDue => !IsCashOnDelivery && !IsSplitPaymentEnabled && PaymentMethod == "cash";
    private void NotifyPaymentPresentation()
    {
        OnPropertyChanged(nameof(UsesWallet)); OnPropertyChanged(nameof(IsCashOnDelivery));
        OnPropertyChanged(nameof(CanEnterTender)); OnPropertyChanged(nameof(TenderLabel)); OnPropertyChanged(nameof(ShowsChangeDue));
    }
    partial void OnPaymentMethodChanged(string value) => NotifyPaymentPresentation();
    partial void OnSplitMethod1Changed(string value) => OnPropertyChanged(nameof(UsesWallet));
    partial void OnSplitMethod2Changed(string value) => OnPropertyChanged(nameof(UsesWallet));
    partial void OnIsSplitPaymentEnabledChanged(bool value)
    {
        // D3 (owner, 2026-11-24): no split on a delivery. The toggle is disabled for one; this catches any other path.
        if (value && IsDelivery)
        {
            IsSplitPaymentEnabled = false;
            CheckoutError = "الدفع بطريقتين مش متاح مع التوصيل: يا الطلب كله كاش مع السائق، يا مدفوع كله.";
            return;
        }
        NotifyPaymentPresentation();
    }
    /// <summary>D3: the split toggle is offered on every order type but delivery.</summary>
    public bool CanSplitPayment => CanEditOperation && !IsDelivery;
    /// <summary>Owner, 2026-11-24: no card on a delivery (the server refuses it too).</summary>
    public bool CanPayByCard => !IsDelivery;
    public bool CanOpenShift => _session.HasPermission("shifts_open_own") || _session.HasPermission("shifts_manage");
    public bool CanCloseShift => _session.HasPermission("shifts_blind_close");
    public bool CanCountCash => _session.HasPermission("cash_count");
    public bool IsDelivery => OrderType == "delivery";
    public bool IsPickup => OrderType == "pickup";
    public string OrderTypeLabel => OrderType switch { "delivery" => "توصيل", "pickup" => "استلام من المطعم", _ => "تيك أواي" };
    public string DeliveryFeeDisplay => CashInput.Display(IsDelivery ? SelectedDeliveryService?.FeePiastres ?? 0 : 0) + " ج";
    public string DiscountDisplay => CashInput.Display(DiscountAmountPiastres) + " ج";
    public string CompDisplay => CashInput.Display(CompAmountPiastres) + " ج";
    public bool HasTax => _taxRule is { Enabled: true, RateBasisPoints: > 0 };
    public string TaxLabel => _taxRule?.Mode == Falah.Domain.Financial.TaxMode.Inclusive ? "الضريبة (مشمولة)" : "الضريبة";
    public string TaxDisplay => CashInput.Display(Falah.Domain.Financial.TaxEngine.Calculate(
        Falah.Domain.Common.Money.FromPiastres(Math.Max(0, CartSubtotalPiastres - DiscountAmountPiastres)), _taxRule).Tax.Piastres) + " ج";
    public string CheckoutTitle => LastCheckoutResult?.Status == "cancelled" ? "تم إلغاء الطلب" : IsElectronicPaymentPending ? "بانتظار تأكيد التحويل"
        : LastCheckoutResult is { ElectronicPaymentStatus: "confirmed" } ? "تم تأكيد استلام التحويل"   // audit 2026-11-25 U20
        : LastCheckoutResult is { AwaitingCollection: true } ? "اتسجل طلب الاستلام" : "تم تسجيل الطلب";
    public string CheckoutSubtitle => IsElectronicPaymentPending ? "الطلب مسجل؛ المبلغ لم يُحصّل بعد"
        : LastCheckoutResult is { AwaitingCollection: true } ? "راح المطبخ. العميل هيدفع وهو بيستلم - حصّله من «البحث عن طلب»." : "راجع رقم الطلب والمبلغ المسجل";

    /// <summary>Shown only when the sale succeeded but its tickets could not be queued. The sale is
    /// never failed for a printing problem, so without this line a ticket that never reached the
    /// kitchen would look exactly like one that did.</summary>
    public bool HasPrintWarning => LastCheckoutResult is { PrintJobsQueued: false };

    public string PrintWarningText => "تم تسجيل الطلب لكن لم تُنشأ تذاكر الطباعة. أعد الطباعة من «البحث عن طلب».";
    public string CatalogueTitle => string.IsNullOrWhiteSpace(SearchQuery) ? SelectedCategory?.Name ?? "قائمة الطعام" : "نتائج البحث";
    [ObservableProperty] private bool _isInitializing;
    [ObservableProperty] private string? _sessionError;
    [ObservableProperty] private bool _isClearCartOpen;

    private void RefreshOperationState()
    {
        OnPropertyChanged(nameof(CanEditOperation)); OnPropertyChanged(nameof(CanEnterTender)); OnPropertyChanged(nameof(CanSplitPayment));
        OnPropertyChanged(nameof(CanConfirmPendingPayment)); OnPropertyChanged(nameof(CanCancelPendingPayment));
        NotifyCheckoutAvailability();
        _header.Refresh();
        NotifyReadiness();   // owner, 2026-12-26: the next delivery's customer window opens once the payment is done
    }
    private void NotifyTotals()
    {
        OnPropertyChanged(nameof(GrandTotalPiastres)); OnPropertyChanged(nameof(GrandTotalDisplay));
        OnPropertyChanged(nameof(DeliveryFeeDisplay)); OnPropertyChanged(nameof(DiscountDisplay));
        OnPropertyChanged(nameof(CompDisplay)); OnPropertyChanged(nameof(ChangeDuePiastres));
        OnPropertyChanged(nameof(DiscountNeedsApproval));
        OnPropertyChanged(nameof(HasTax)); OnPropertyChanged(nameof(TaxLabel)); OnPropertyChanged(nameof(TaxDisplay));
        NotifyPaymentPresentation();
        NotifyCheckoutAvailability();
        if (IsCheckoutOpen && (PaymentMethod != "cash" || IsCashOnDelivery) && CanEditOperation)
            AmountPaidText = CashInput.Format(GrandTotalPiastres);
        else FollowTotalWithPrefilledTender();
        // Owner, 2026-11-25: a gift follows the total (items, discount, comp, tax, delivery).
        ReconcileGifts();
    }

    [RelayCommand]
    public async Task InitializeAsync()
    {
        if (IsInitializing) return;
        IsInitializing = true;
        SessionError = null;
        try
        {
            var shift = await _session.Api.GetCurrentShiftAsync();
            if (!shift.Success && shift.StatusCode != 404) { SessionError = shift.Error; return; }
            _session.ShiftId = shift.Value?.ShiftId;
            _session.ShiftName = shift.Value?.ShiftName;
            OnPropertyChanged(nameof(IsShiftOpen));
            _header.Refresh();
            var settings = await _session.Api.GetSettingsAsync();
            if (settings.Success && settings.Value is not null)
            {
                _header.SetIdentity(settings.Value.RestaurantName);
                _maxDiscountWithoutApprovalBasisPoints = settings.Value.MaxDiscountWithoutApprovalBasisPoints;
                OnPropertyChanged(nameof(DiscountNeedsApproval));
                // Offered, not imposed: the cashier can type over it before opening the shift.
                if (_session.ShiftId is null)
                    await OfferOpeningCashAsync(Math.Max(0, settings.Value.DefaultOpeningCashPiastres));
            }
            if (IsShiftOpen) await LoadMenuAsync();
        }
        finally { IsInitializing = false; }
    }

    [RelayCommand] private void RequestClearCart() { if (CanEditOperation && Cart.Count > 0) IsClearCartOpen = true; }
    [RelayCommand] private void CancelClearCart() => IsClearCartOpen = false;
    [RelayCommand] private void ConfirmClearCart() { if (!CanEditOperation) return; ClearCart(); IsClearCartOpen = false; }
}
