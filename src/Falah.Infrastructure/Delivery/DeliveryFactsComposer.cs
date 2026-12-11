namespace Falah.Infrastructure.Delivery;

using Falah.Domain.Common;
using Falah.Domain.Delivery;
using Falah.Infrastructure.Orders;
using Falah.Infrastructure.Persistence.Entities;

/// <summary>Composes Falah.Domain.Delivery.DeliveryFacts from a DeliveryEntity + its Order, exactly
/// as that record's own doc comment instructs ("Infrastructure may compose it from Order + a
/// delivery-specific table") - no financial fact is ever duplicated onto DeliveryEntity itself.</summary>
internal static class DeliveryFactsComposer
{
    public static DeliveryFacts Compose(DeliveryEntity delivery, OrderEntity order)
    {
        var total = Money.FromPiastres(order.TotalPiastres);
        var outstanding = AmountToCollect(order);
        return new DeliveryFacts(
            Id: delivery.Id,
            OrderId: order.Id,
            OrderNumber: order.OrderNumber,
            DriverId: delivery.DriverId ?? "",
            Status: Enum.Parse<DeliveryStatus>(delivery.Status),
            PaymentMethod: OrderEnumMapping.ParsePaymentMethod(order.PaymentMethod),
            // order.IsPaid is the single source of truth for "has this order's money already
            // changed hands" - true immediately for card, true once ConfirmElectronicPayment fires
            // for InstaPay/Wallet, and always false for cash-on-delivery until the driver actually
            // collects it. Reusing it here (rather than re-deriving from ElectronicPaymentStatus)
            // keeps this in lockstep with Order's own tested definition of "paid".
            PaymentAlreadySettled: order.IsPaid,
            AmountToCollect: outstanding,
            OrderTotal: total,
            ShiftId: delivery.ShiftId,
            TripId: delivery.TripId,
            CompAmount: Money.FromPiastres(order.CompAmountPiastres),
            DeliveredAtUtc: delivery.DeliveredAtUtc,
            FailedAtUtc: delivery.FailedAtUtc,
            ReturnedAtUtc: delivery.ReturnedAtUtc,
            DeliveryFee: Money.FromPiastres(order.DeliveryFeePiastres));
    }

    /// <summary>What the driver is to collect for the order - the one rule the driver's account, the delivery result and the
    /// driver's paper share (owner, 2026-12-08: the paper used total minus the checkout's paid field, which the till fills
    /// with the whole total for cash on delivery, so it asked for 0 - or only the items added in an edit).</summary>
    public static Money AmountToCollect(OrderEntity order)
    {
        // Cash/card split legs already posted at checkout. Only the pending electronic leg
        // remains to be collected; assigning the whole order charges that money a second time.
        if (order.PaymentMethod == "multi" && !order.IsPaid && order.ElectronicPaymentAmountPiastres is { } pending)
            return Money.FromPiastres(pending);
        return Money.FromPiastres(order.TotalPiastres) - Money.FromPiastres(order.RefundAmountPiastres);
    }

    public static DriverCustody ToDriverCustody(DriverCustodyEntity e) => new(
        e.Id, e.TripId, e.DriverId, e.OrderId, e.DeliveryId, Money.FromPiastres(e.ExpectedPiastres),
        Money.FromPiastres(e.CollectedPiastres), Money.FromPiastres(e.SettledPiastres), Money.FromPiastres(e.DifferencePiastres),
        Enum.Parse<CustodyStatus>(e.Status), e.CreatedAtUtc);
}
