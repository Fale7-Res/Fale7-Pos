namespace Falah.Infrastructure.Customers;

using Falah.Application.Customers;
using Falah.Domain.Customers;
using Falah.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>Ported from findCustomerByPhone - read-only, never creates or modifies anything, so any
/// station (Cashier or Call Center) can call it freely while taking a call, the moment enough
/// digits are typed.</summary>
public sealed class CustomerQueryService
{
    private readonly FalahDbContext _db;
    public CustomerQueryService(FalahDbContext db) => _db = db;

    /// <param name="includeHidden">CUS-0002: only the owner sees a customer they deleted.</param>
    public async Task<CustomerDto?> FindByPhoneAsync(string phone, CancellationToken ct = default, bool includeHidden = false)
    {
        var normalized = CustomerRules.NormalizePhone(phone);
        if (normalized.Length == 0) return null;

        var customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Phone == normalized, ct);
        if (customer is null || (customer.HiddenAtUtc is not null && !includeHidden)) return null;

        var addresses = await _db.CustomerAddresses.AsNoTracking()
            .Where(a => a.CustomerId == customer.Id).OrderByDescending(a => a.LastUsedAtUtc).ToListAsync(ct);
        return UpsertCustomerHandler.ToDto(customer, addresses) with { History = await HistoryAsync(customer.Phone, phone, ct) };
    }

    /// <summary>
    /// Owner, 2026-12-11 («كرّر آخر أوردر»): how many orders this phone made and what the last one held. An order keeps the
    /// phone as it was typed, so both the stored (normalized) form and the typed one are matched. Cancelled orders are neither
    /// counted nor offered; a gift line (0 ج under an offer) is left out - the gift follows the new order's own total.
    /// </summary>
    private async Task<CustomerHistoryDto> HistoryAsync(string normalized, string typed, CancellationToken ct)
    {
        var phones = new[] { normalized, typed.Trim() }.Distinct().ToArray();
        var orders = _db.Orders.AsNoTracking().Where(o => o.CustomerPhone != null && phones.Contains(o.CustomerPhone) && o.Status != "cancelled");
        var count = await orders.CountAsync(ct);
        var last = count == 0 ? null : await orders.Include(o => o.Items).OrderByDescending(o => o.CreatedAtUtc).FirstAsync(ct);
        var lines = last?.Items
            .Where(i => !(i.UnitPricePiastres == 0 && i.PriceRuleId != null))
            .OrderBy(i => i.Id)
            .Select(i => new CustomerOrderLineDto(i.ProductId, i.VariantId, i.ProductName, i.VariantName, i.Quantity, i.Notes))
            .ToList() ?? new List<CustomerOrderLineDto>();
        return new CustomerHistoryDto(count, last?.CreatedAtUtc, last?.OrderNumber, lines);
    }

    public async Task<CustomerDto?> GetByIdAsync(string customerId, CancellationToken ct = default, bool includeHidden = false)
    {
        var customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId, ct);
        if (customer is null || (customer.HiddenAtUtc is not null && !includeHidden)) return null;

        var addresses = await _db.CustomerAddresses.AsNoTracking()
            .Where(a => a.CustomerId == customerId).OrderByDescending(a => a.LastUsedAtUtc).ToListAsync(ct);
        return UpsertCustomerHandler.ToDto(customer, addresses);
    }
}
