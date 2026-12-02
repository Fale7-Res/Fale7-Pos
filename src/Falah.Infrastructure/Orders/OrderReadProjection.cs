namespace Falah.Infrastructure.Orders;
using Falah.Application.Orders;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

public static class OrderReadProjection
{
    public static async Task<IReadOnlyList<OrderDetailsDto>> MapAsync(FalahDbContext db, IReadOnlyList<OrderEntity> orders, CancellationToken ct)
    {
        var ids = orders.Where(o => !o.IsPaid && o.TotalPiastres > 0).Select(o => o.Id).ToList();
        var settlements = ids.Count == 0 ? new Dictionary<string, long>()
            : (await db.DriverCustodies.AsNoTracking().Where(c => ids.Contains(c.OrderId) && c.Status == "Settled")
                .Select(c => new { c.OrderId, c.CollectedPiastres }).ToListAsync(ct))
                .GroupBy(c => c.OrderId).ToDictionary(g => g.Key, g => g.Max(c => c.CollectedPiastres));
        var deliveryIds = orders.Where(o => o.OrderType == "delivery").Select(o => o.Id).ToList();
        var amended = deliveryIds.Count == 0 ? new Dictionary<string, DateTimeOffset>()
            : (await db.DeliveryEvents.AsNoTracking().Where(e => deliveryIds.Contains(e.OrderId) && e.Type == AmendDeliveryOrderHandler.EventType)
                .Select(e => new { e.OrderId, e.CreatedAtUtc }).ToListAsync(ct))
                .GroupBy(e => e.OrderId).ToDictionary(g => g.Key, g => g.Max(e => e.CreatedAtUtc));
        var pickupIds = orders.Where(o => o.OrderType == "pickup").Select(o => o.Id).ToList();
        if (pickupIds.Count > 0)
        {
            var pickupAmendments = await db.AuditEvents.AsNoTracking()
                .Where(a => pickupIds.Contains(a.ReferenceId!) && a.Id.StartsWith("audit-amend-"))
                .Select(a => new { OrderId = a.ReferenceId!, a.TimestampUtc }).ToListAsync(ct);
            foreach (var group in pickupAmendments.GroupBy(a => a.OrderId))
                amended[group.Key] = group.Max(a => a.TimestampUtc);
        }
        return orders.Select(o => OrderMapper.ToDto(o) with {
            AmendedAtUtc = amended.TryGetValue(o.Id, out var at) ? at : null,
            CustomerFundsCollected = o.IsPaid || o.OrderType == "delivery" && o.PaymentMethod == "cash"
                && o.TotalPiastres > 0 && settlements.GetValueOrDefault(o.Id) >= o.TotalPiastres,
            AwaitingCollection = o.AwaitingCollection && o.Status != "cancelled",
            HandedOverAtUtc = o.HandedOverAtUtc,
            HandedOverBy = o.HandedOverBy,
        }).ToList();
    }
}
