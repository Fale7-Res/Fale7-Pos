namespace Falah.Application.Orders;

/// <summary>
/// Owner, restaurant trial 2026-11-27: the whole new item list of a cash-on-delivery order still at the restaurant.
/// The order keeps its number, customer, address, delivery fee and any discount; its items, total and stock follow the
/// new list. «delivery_edit» edits directly; anyone else sends a manager's approval issued for "delivery_edit".
/// CustomerPrintRoute is the editing station's own copy (Receipt or CallCenter), printed again marked «معدّل».
/// RequestId is minted once per press and reused by a retry.
/// </summary>
public sealed record AmendDeliveryOrderRequest(
    string RequestId,
    string OrderId,
    IReadOnlyList<CheckoutItemRequest> Items,
    string ActorUserId,
    string? ManagerApprovalId = null,
    string? ManagerApproverUserId = null,
    string? CustomerPrintRoute = null,
    DeliveryOrderAddressUpdate? Address = null,
    string? DeliveryServiceId = null);

/// <summary>Optional structured address change on the same eligible delivery edit. Null means
/// leave the address as it is; null fields inside a supplied value clear that optional part.</summary>
public sealed record DeliveryOrderAddressUpdate(
    string? Area, string? Street, string? Building, string? Floor, string? Apartment, string? Landmark, string? Notes);

public sealed record AmendDeliveryOrderResult(
    string OrderId, string OrderNumber, long TotalPiastres, bool WasReplayed, bool PrintJobsQueued = true,
    bool AddressOnly = false, bool DeliveryServiceChanged = false);
