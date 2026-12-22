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

    /// <summary>Owner, 2026-12-22: the streets saved so far (customers the owner deleted left out), one row per area, street
    /// and service as their <see cref="AddressText.Key"/> sees them, written as most addresses write them. Read only.</summary>
    public async Task<IReadOnlyList<AddressHintDto>> AddressHintsAsync(CancellationToken ct = default)
    {
        var rows = await (from a in _db.CustomerAddresses.AsNoTracking()
                          join c in _db.Customers.AsNoTracking() on a.CustomerId equals c.Id
                          where c.HiddenAtUtc == null
                          select new { a.Area, a.Street, a.ServiceId }).ToListAsync(ct);
        return rows
            .GroupBy(r => (Area: AddressText.Key(r.Area, AddressPart.Area), Street: AddressText.Key(r.Street, AddressPart.Street), r.ServiceId))
            .Where(g => g.Key.Area.Length > 0 && g.Key.Street.Length > 0)
            .Select(g => new AddressHintDto(
                MostWritten(g.Select(r => AddressText.Clean(r.Area)!)), MostWritten(g.Select(r => AddressText.Clean(r.Street)!)), g.Key.ServiceId, g.Count()))
            .OrderByDescending(h => h.Uses).ThenBy(h => h.Area, StringComparer.Ordinal).ThenBy(h => h.Street, StringComparer.Ordinal)
            .ToList();
    }

    private static string MostWritten(IEnumerable<string> spellings) =>
        spellings.GroupBy(s => s, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;

    /// <summary>Owner, 2026-12-22 (owner only, checked by the endpoint): each customer's saved addresses that look like one
    /// place written twice (<see cref="AddressText.SamePlace"/>), grouped, for the owner to merge by hand. Nothing changes.</summary>
    public async Task<IReadOnlyList<DuplicateAddressGroupDto>> DuplicateAddressesAsync(CancellationToken ct = default)
    {
        var customerIds = await _db.CustomerAddresses.AsNoTracking()
            .GroupBy(a => a.CustomerId).Where(g => g.Count() > 1).Select(g => g.Key).ToListAsync(ct);
        var customers = await _db.Customers.AsNoTracking().Where(c => customerIds.Contains(c.Id) && c.HiddenAtUtc == null).ToListAsync(ct);
        var addresses = (await _db.CustomerAddresses.AsNoTracking().Where(a => customerIds.Contains(a.CustomerId)).ToListAsync(ct))
            .ToLookup(a => a.CustomerId);

        var groups = new List<DuplicateAddressGroupDto>();
        foreach (var customer in customers.OrderBy(c => c.Name, StringComparer.Ordinal).ThenBy(c => c.Phone, StringComparer.Ordinal))
        {
            var own = addresses[customer.Id].OrderByDescending(a => a.LastUsedAtUtc).ToList();
            var domain = own.Select(UpsertCustomerHandler.ToDomain).ToList();
            var placed = new bool[own.Count];
            for (var i = 0; i < own.Count; i++)
            {
                if (placed[i]) continue;
                var members = new List<int> { i };
                for (var m = 0; m < members.Count; m++)
                    for (var j = 0; j < own.Count; j++)
                        if (!placed[j] && !members.Contains(j) && AddressText.SamePlace(domain[members[m]], domain[j])) members.Add(j);
                foreach (var m in members) placed[m] = true;
                if (members.Count > 1)
                    groups.Add(new DuplicateAddressGroupDto(customer.Id, customer.Name, customer.Phone,
                        UpsertCustomerHandler.ToDto(customer, members.Select(m => own[m]).ToList()).Addresses));
            }
        }
        return groups;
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
