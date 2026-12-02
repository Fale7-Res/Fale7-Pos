using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Approvals;
using Falah.Application.Delivery;
using Falah.Application.Orders;
using Falah.Client.Ordering;
using Falah.Client.CallCenterWinUI.Services;

namespace Falah.Client.CallCenterWinUI.ViewModels;

/// <summary>
/// Owner, restaurant trial 2026-11-27: «تعديل» on a cash-on-delivery order still at the restaurant opens its lines in a
/// dialog; items are added from the menu or taken off and «حفظ التعديل» sends the whole new list. The order keeps its
/// number and the queue marks it «معدّل»; the kitchens whose items changed get a paper saying so. Whoever lacks
/// «delivery_edit» types a manager's PIN.
///
/// Review 2026-11-28: an edit whose answer never came back is kept as it was sent and the draft is locked; «حفظ» sends
/// those same lines again with the same request id, so the server either applies it or says it already did - a
/// changed draft is never answered with the first edit's success. Only a definite answer frees the draft; the next
/// save is then a new request. No money moves on an edit (the order is unpaid), so it is not kept on disk: if the
/// dialog is left, the queue shows whether the order was edited («معدّل» and its total).
/// </summary>
public partial class DeliveryViewModel
{
    [ObservableProperty] private QueueCard? _editTarget;
    [ObservableProperty] private OrderEditDraft? _editDraft;
    [ObservableProperty] private string _editManagerPin = "";
    [ObservableProperty] private string? _editError;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditUnresolved), nameof(CanChangeEdit))]
    private AmendDeliveryOrderRequest? _pendingEdit;

    public bool IsEditOpen => EditTarget is not null;
    public bool IsPickupEdit => EditTarget?.Order.OrderType == "pickup";
    public bool IsPaidPickupEdit => IsPickupEdit && EditTarget?.Order.PaymentState == "paid";
    public bool EditAsksForPin => !_session.HasPermission("delivery_edit") && PendingEdit is null;
    public string EditTitle => EditTarget is { } t ? $"تعديل الأوردر {t.OrderNumber} - {t.CustomerDisplay}" : "";
    /// <summary>An edit was sent and its answer never came back: the draft stays as it was sent.</summary>
    public bool IsEditUnresolved => PendingEdit is not null;
    public bool CanChangeEdit => !IsBusy && PendingEdit is null;

    partial void OnEditTargetChanged(QueueCard? value)
    {
        OnPropertyChanged(nameof(IsEditOpen)); OnPropertyChanged(nameof(EditTitle)); OnPropertyChanged(nameof(EditAsksForPin));
        OnPropertyChanged(nameof(IsPickupEdit)); OnPropertyChanged(nameof(IsPaidPickupEdit));
        OnPropertyChanged(nameof(CanAutoRefresh));
    }

    partial void OnPendingEditChanged(AmendDeliveryOrderRequest? value) => OnPropertyChanged(nameof(EditAsksForPin));

    [RelayCommand]
    private async Task OpenEditAsync(QueueCard card)
    {
        if (!CanEditAction || !card.CanEdit) return;
        ActionError = null;
        ActionNote = null;
        IsBusy = true;
        try
        {
            var order = await _session.Api.GetOrderAsync(card.OrderId);
            if (!order.Success || order.Value is null) { ActionError = order.Error ?? "تعذر فتح الأوردر."; return; }
            var menu = await _session.Api.GetMenuAsync();
            if (!menu.Success || menu.Value is null) { ActionError = menu.Error ?? "تعذر تحميل المنيو."; return; }
            IReadOnlyList<DeliveryServiceDto>? services = null;
            if (order.Value.OrderType == "delivery")
            {
                var serviceResult = await _session.Api.GetActiveDeliveryServicesAsync();
                if (!serviceResult.Success || serviceResult.Value is null) { ActionError = serviceResult.Error ?? "تعذر تحميل خدمات التوصيل."; return; }
                services = serviceResult.Value;
            }
            EditDraft = OrderEditDraft.From(order.Value, menu.Value, services);
            EditManagerPin = "";
            EditError = null;
            PendingEdit = null;
            EditTarget = card;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task CloseEditAsync()
    {
        if (!CanEditAction || EditTarget is null) return;
        var unresolved = PendingEdit is not null;
        EditTarget = null;
        EditDraft = null;
        EditManagerPin = "";
        PendingEdit = null;
        if (!unresolved) return;
        await LoadAsync();
        ActionNote = "ما وصلش رد على التعديل. بص على الأوردر في قائمة الانتظار: لو مكتوب عليه «معدّل» بالحساب الجديد يبقى اتحفظ.";
    }

    [RelayCommand]
    private void EditAdd(MenuChoice? choice)
    {
        if (choice is null || EditDraft is not { } draft || !CanChangeEdit) return;
        draft.Add(choice);
        draft.Search = "";
        EditError = null;
    }

    [RelayCommand] private void EditIncrease(EditLine? line) { if (line is not null && CanChangeEdit) EditDraft?.Increase(line); }
    [RelayCommand] private void EditDecrease(EditLine? line) { if (line is not null && CanChangeEdit) EditDraft?.Decrease(line); }
    [RelayCommand] private void EditRemove(EditLine? line) { if (line is not null && CanChangeEdit) EditDraft?.Remove(line); }

    [RelayCommand]
    private async Task SaveEditAsync()
    {
        if (EditTarget is not { } card || EditDraft is not { } draft || !CanEditAction) return;
        var request = PendingEdit;
        if (request is null)
        {
            if (draft.IsEmpty) { EditError = "الأوردر لازم يفضل فيه صنف. لو عايز تلغيه استخدم «إلغاء الطلب»."; return; }
            if (!draft.IsChanged) { EditError = "ما غيّرتش حاجة في الأوردر."; return; }
            if (EditAsksForPin && EditManagerPin.Trim().Length < 4) { EditError = "تعديل الأوردر محتاج رمز المدير."; return; }
        }
        IsBusy = true;
        OnPropertyChanged(nameof(CanChangeEdit));
        EditError = null;
        try
        {
            if (request is null)
            {
                string? approvalId = null, approverId = null;
                if (EditAsksForPin)
                {
                    var approval = await _session.Api.IssueManagerApprovalAsync(
                        new IssueManagerApprovalRequest(EditManagerPin.Trim(), "delivery_edit", $"تعديل الأوردر {card.OrderNumber}"));
                    if (!approval.Success || approval.Value is null) { EditError = approval.Error ?? "رمز المدير غير صحيح."; return; }
                    (approvalId, approverId) = (approval.Value.ApprovalId, approval.Value.ApproverUserId);
                }
                request = new AmendDeliveryOrderRequest($"amend-{Guid.NewGuid():N}", card.OrderId, draft.ToItems(),
                    _session.CurrentUser!.Id, approvalId, approverId, "CallCenter",
                    IsPickupEdit ? null : draft.ToAddressUpdate(), IsPickupEdit ? null : draft.DeliveryServiceId);
            }
            var r = await _session.Api.AmendDeliveryOrderAsync(request);
            if (!r.Success || r.Value is null)
            {
                // Unknown: kept as sent, the draft locked, «حفظ» asks again. Definite: the edit was not made.
                PendingEdit = r.OutcomeUnknown ? request : null;
                EditError = r.OutcomeUnknown
                    ? "ما وصلش رد من السيرفر، ومش معروف التعديل اتحفظ ولا لأ. دوس «حفظ التعديل» تاني علشان نتأكد (هيتبعت نفس التعديل)."
                    : r.Error ?? "تعذر تعديل الأوردر.";
                return;
            }
            PendingEdit = null;
            ActionNote = r.Value.AddressOnly
                ? $"اتعدّل عنوان الأوردر {r.Value.OrderNumber} من غير تغيير الأصناف أو الحساب."
                : !r.Value.PrintJobsQueued && r.Value.DeliveryServiceChanged
                    ? $"اتعدلت بيانات التوصيل للأوردر {r.Value.OrderNumber}؛ إجمالي الطلب الجديد {CashInput.Display(r.Value.TotalPiastres)} ج."
                : $"اتعدّل الأوردر {r.Value.OrderNumber} - الحساب الجديد {CashInput.Display(r.Value.TotalPiastres)} ج"
                    + (r.Value.PrintJobsQueued ? "." : " - ورقة التعديل ما اتبعتتش للطباعة، ابعتها من البحث عن طلب.");
            EditTarget = null;
            EditDraft = null;
            EditManagerPin = "";
        }
        finally { IsBusy = false; OnPropertyChanged(nameof(CanChangeEdit)); }
        await LoadAsync();
    }
}
