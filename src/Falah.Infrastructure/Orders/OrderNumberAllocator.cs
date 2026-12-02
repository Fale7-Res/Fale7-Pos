namespace Falah.Infrastructure.Orders;

using System.Data;
using Falah.Domain.Common;
using Falah.Domain.Orders;
using Falah.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// The number printed on an order (owner, restaurant trial 2026-11-27): takeaway counts from #1 in its shift, delivery
/// from د1 in its business day - see <see cref="OrderNumbering"/>. Checkouts only share the financial admission lock, so
/// two tills can be inside checkout at once; the count is taken under an exclusive application lock on the shift (or
/// the day) owned by the checkout's transaction, and released when that transaction commits with its order - the next
/// till then counts it. Orders are never deleted (a cancelled one keeps its number), so the count is the last number.
/// </summary>
internal static class OrderNumberAllocator
{
    internal static async Task<string> NextAsync(FalahDbContext db, OrderType type, string shiftId, string businessDayId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Order numbering requires the checkout's transaction.");
        var delivery = type == OrderType.Delivery;
        var deliveryWire = OrderType.Delivery.ToWireString();

        var result = new SqlParameter("@numberLock", SqlDbType.Int) { Direction = ParameterDirection.Output };
        var name = delivery ? "FalahOrderNumber:day:" + businessDayId : "FalahOrderNumber:shift:" + shiftId;
        var resource = new SqlParameter("@resource", name.Length > 255 ? name[..255] : name);   // sp_getapplock's limit
        await db.Database.ExecuteSqlRawAsync(
            "EXEC @numberLock = sys.sp_getapplock @Resource=@resource, @LockMode=N'Exclusive', @LockOwner=N'Transaction', @LockTimeout="
            + LockTimeouts.Milliseconds, new object[] { result, resource }, ct);
        if (result.Value is not int code || code < 0)
            throw new DomainException("الطلب ما اتسجلش علشان جهاز تاني بيسجّل طلب في نفس اللحظة. أعد المحاولة.");

        // The highest number already issued + 1 - not a count of rows: an unpaid pickup collected in a later shift moves into it keeping
        // its number, and a count would reach that number again a few sales later (audit 2026-12-02).
        var issued = delivery
            ? await db.Orders.Where(o => o.BusinessDayId == businessDayId && o.OrderType == deliveryWire).Select(o => o.OrderNumber).ToListAsync(ct)
            : await db.Orders.Where(o => o.ShiftId == shiftId && o.OrderType != deliveryWire).Select(o => o.OrderNumber).ToListAsync(ct);
        return OrderNumbering.Format(type, issued.Select(OrderNumbering.NumberOf).DefaultIfEmpty(0).Max() + 1);
    }
}
