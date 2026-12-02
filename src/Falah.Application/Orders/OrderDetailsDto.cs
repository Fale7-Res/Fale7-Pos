namespace Falah.Application.Orders;

/// <summary>What a client sees when it (re)opens an order to display or print it - a proper API
/// contract, not the raw EF persistence entity. Read-only by construction: nothing about fetching
/// this can ever mutate financial state.</summary>
public sealed record OrderItemDto(
    string ProductName, string? VariantName, long UnitPricePiastres, int Quantity,
    long TotalPricePiastres, string? PriceRuleName, string? Notes,
    /// <summary>Owner, 2026-11-27: what an edit of a delivery order sends back for the lines it keeps.</summary>
    string? ProductId = null, string? VariantId = null,
    /// <summary>The offer or gift the line was sold under, sent back by an edit so the line keeps it.</summary>
    string? PriceRuleId = null);

public sealed record OrderDetailsDto(
    string Id, string OrderNumber, long SequenceNumber, string OrderType, string PaymentMethod,
    IReadOnlyList<OrderItemDto> Items, long SubtotalPiastres, long TaxAmountPiastres, long CompAmountPiastres,
    long TotalPiastres, long AmountPaidPiastres, long ChangeDuePiastres, string Status, bool IsPaid,
    string? ElectronicPaymentStatus, long RefundAmountPiastres, DateTimeOffset CreatedAtUtc, string CashierId,
    string? CustomerName, string? CustomerPhone, string? DeliveryArea, string? DeliveryAddress,
    string? DeliveryStreet, string? DeliveryBuilding, string? DeliveryFloor, string? DeliveryApartment,
    string? DeliveryLandmark, string? DeliveryNotes, string? DeliveryServiceId, string? DeliveryServiceName,
    long DeliveryFeePiastres, long DiscountPiastres, string ShiftId,
    /// <summary>How a multi-method payment was actually split. Null for an ordinary single-method
    /// order. The legs were always persisted and always used to attribute each channel's total, but
    /// were not exposed here - so an order that read "multi" could not be reconciled from any
    /// screen, receipt or report. An accountant needs to see which part came from where.</summary>
    IReadOnlyList<OrderSplitPaymentDto>? SplitPayments = null,
    /// <summary>The dine-in table this order was for, as it was at the time. Dine-in is gone; this
    /// still reads back for the orders written before it was.</summary>
    string? TableNumber = null,
    /// <summary>When the customer said they would collect a pickup order. Null elsewhere.</summary>
    DateTimeOffset? RequestedPickupAtUtc = null)
{
    /// <summary>Read-side collection fact; the refund command rechecks it transactionally.
    /// Cash on delivery is collected for refunds only after the driver's full cash is settled.</summary>
    public bool CustomerFundsCollected { get; init; }

    /// <summary>UI-0025: a pickup registered unpaid, waiting for its customer to pay at collection.</summary>
    public bool AwaitingCollection { get; init; }

    /// <summary>Workflow redesign 2026-11-24: when a pickup was handed to its customer, and by whom. Null until then.
    /// The till's order lookup offers the handover while it is null (audit 2026-11-25, G1).</summary>
    public DateTimeOffset? HandedOverAtUtc { get; init; }
    public string? HandedOverBy { get; init; }

    /// <summary>Owner, 2026-11-27: when a delivery order was last edited before it left (same number, «معدّل»).
    /// Null for an order never edited.</summary>
    public DateTimeOffset? AmendedAtUtc { get; init; }
}

public sealed record OrderSplitPaymentDto(string Method, long AmountPiastres);

/// <summary>
/// Owner, 2026-12-02: one of the orders a typed number can mean. The printed number restarts every shift (and every day for delivery),
/// so «177» can name two orders - yesterday's transfer nobody confirmed and today's sale. The till shows these to choose from instead of
/// opening the newest one, which was never the one being looked for.
/// </summary>
public sealed record OrderMatchDto(
    string OrderId, string OrderNumber, string OrderType, string Status, long TotalPiastres, string? CustomerName,
    DateTimeOffset CreatedAtUtc, bool IsPaid, bool AwaitingCollection, string? ElectronicPaymentStatus);
