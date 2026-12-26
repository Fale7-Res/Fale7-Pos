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
    /// Owner, 2026-12-25 (the customer bar): digits (3 or more) search the start of phones; letters (2 or more) search names
    /// and streets with the address keys (أ/ا, ة/ه, ى/ي alike, «شارع» left out). One row per saved address - only the
    /// matching ones when the street matched and the name did not - the most recently used first, at most 8. Customers are
    /// few enough in one restaurant to compare in memory.
    /// </summary>
    public async Task<IReadOnlyList<CustomerSearchRowDto>> SearchAsync(string q, bool includeHidden, CancellationToken ct = default)
    {
        const int MaxRows = 8;
        var text = AddressText.Clean(q) ?? "";
        var digits = new string(text.Where(char.IsDigit).ToArray());
        // A phone as people write it: digits with spaces, dashes or a leading plus (the stations treat it as a phone too).
        var byPhone = digits.Length > 0 && text.All(c => char.IsDigit(c) || c is ' ' or '-' or '+');
        if (byPhone ? digits.Length < 3 : text.Length < 2) return Array.Empty<CustomerSearchRowDto>();

        var customers = _db.Customers.AsNoTracking().Where(c => includeHidden || c.HiddenAtUtc == null);
        if (byPhone) customers = customers.Where(c => c.Phone.StartsWith(digits));
        var candidates = await customers.Select(c => new { c.Id, c.Name, c.Phone, c.UpdatedAtUtc }).ToListAsync(ct);
        var ids = candidates.Select(c => c.Id).ToList();
        var addresses = (await _db.CustomerAddresses.AsNoTracking().Where(a => ids.Contains(a.CustomerId)).ToListAsync(ct))
            .ToLookup(a => a.CustomerId);

        // The service's name as it is now (an address may have saved none, or an older one).
        var serviceIds = addresses.SelectMany(g => g).Select(a => a.ServiceId).Where(id => id != null).Distinct().ToList();
        var serviceNames = await _db.DeliveryServices.AsNoTracking().Where(s => serviceIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var key = AddressText.Key(text, AddressPart.Area);
        var streetKey = AddressText.Key(text, AddressPart.Street);
        var rows = new List<CustomerSearchRowDto>();
        foreach (var c in candidates)
        {
            var own = addresses[c.Id].ToList();
            var nameMatches = byPhone || AddressText.Key(c.Name, AddressPart.Area).Contains(key, StringComparison.Ordinal);
            var shown = nameMatches ? own
                : own.Where(a => AddressText.Key(a.Street, AddressPart.Street).Contains(streetKey, StringComparison.Ordinal)).ToList();
            if (!nameMatches && shown.Count == 0) continue;
            if (shown.Count == 0) rows.Add(new CustomerSearchRowDto(c.Id, c.Name, c.Phone, null, null, null, null, c.UpdatedAtUtc));
            rows.AddRange(shown.Select(a => new CustomerSearchRowDto(c.Id, c.Name, c.Phone, a.Id,
                Falah.Domain.Delivery.DeliveryRules.ComposeDeliveryAddress(a.Area, a.Street, a.Building, a.Floor, a.Apartment, a.Landmark),
                a.ServiceId, a.ServiceId is not null && serviceNames.TryGetValue(a.ServiceId, out var name) ? name : a.ServiceName,
                a.LastUsedAtUtc)));
        }
        return rows.OrderByDescending(r => r.LastUsedAtUtc).Take(MaxRows).ToList();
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
        var first = count == 0 ? (DateTimeOffset?)null : await orders.MinAsync(o => (DateTimeOffset?)o.CreatedAtUtc, ct);
        var total = count == 0 ? 0 : await orders.SumAsync(o => o.TotalPiastres - o.RefundAmountPiastres, ct);

        // Owner, 2026-12-22: deliveries that never reached them. Failed and returned are final; a failed cash order is voided,
        // so these are read from the delivery rows, whatever the order's status became.
        var undelivered = await (from d in _db.Deliveries.AsNoTracking()
                                 join o in _db.Orders.AsNoTracking() on d.OrderId equals o.Id
                                 where o.CustomerPhone != null && phones.Contains(o.CustomerPhone)
                                       && (d.FailedAtUtc != null || d.ReturnedAtUtc != null)
                                 select new { d.FailedAtUtc, d.ReturnedAtUtc, d.FailureReason, d.FailureNotes, d.ReturnReason }).ToListAsync(ct);
        var latest = undelivered.OrderByDescending(u => u.ReturnedAtUtc ?? u.FailedAtUtc).FirstOrDefault();
        var reason = latest is null ? null
            : latest.ReturnedAtUtc is not null ? (string.IsNullOrWhiteSpace(latest.ReturnReason) ? "رجع للمطعم" : $"رجع: {latest.ReturnReason.Trim()}")
            : FailureLabel(latest.FailureReason, latest.FailureNotes);

        return new CustomerHistoryDto(count, last?.CreatedAtUtc, last?.OrderNumber, lines, first, total,
            undelivered.Count, latest is null ? null : latest.ReturnedAtUtc ?? latest.FailedAtUtc, reason);
    }

    /// <summary>The dispatcher's failure reasons in the words the delivery screens use.</summary>
    private static string FailureLabel(string? code, string? notes) => code switch
    {
        "customer_unreachable" => "العميل ما بيردش",
        "phone_off" => "التليفون مقفول",
        "customer_refused" => "العميل رفض الاستلام",
        "wrong_address" => "العنوان غلط",
        "order_problem" => "مشكلة في الأوردر",
        "driver_problem" => "مشكلة مع الطيار",
        _ when !string.IsNullOrWhiteSpace(notes) => notes.Trim(),
        _ => "فشل التوصيل",
    };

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
