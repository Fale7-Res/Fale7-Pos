namespace Falah.Infrastructure.Customers;

using Falah.Application.Customers;
using Falah.Domain.Audit;
using Falah.Domain.Common;
using Falah.Domain.Customers;
using Falah.Domain.Delivery;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>Owner, 2026-12-21: «مفيش مسح من العناوين المحفوظة ولا تعديل». An order taker (the same permission that saves an
/// address) corrects or removes one saved address. No order is touched: every order froze its own address. Both are safe
/// to repeat - the same edit converges, and an address already gone is simply gone. Who did it is audited, with the address
/// as it was, since the row itself is removed.</summary>
public sealed class CustomerAddressHandler
{
    private readonly FalahDbContext _db;
    private readonly IAuditLog _auditLog;

    public CustomerAddressHandler(FalahDbContext db, IAuditLog auditLog) { _db = db; _auditLog = auditLog; }

    public async Task<CustomerDto> UpdateAsync(string customerId, string addressId, UpdateCustomerAddressRequest request, string actorId, CancellationToken ct = default)
    {
        var area = AddressText.Clean(request.Area) ?? "";
        var street = AddressText.Clean(request.Street) ?? "";
        if (area.Length == 0) throw new DomainException("أدخل المنطقة.");
        if (street.Length == 0) throw new DomainException("أدخل الشارع.");
        InputRules.AssertMaxLength(area, InputRules.MaxNameLength, "المنطقة");
        InputRules.AssertMaxLength(street, InputRules.MaxNoteLength, "الشارع");
        InputRules.AssertMaxLength(request.Building, InputRules.MaxNameLength, "المبنى");
        InputRules.AssertMaxLength(request.Floor, InputRules.MaxNameLength, "الدور");
        InputRules.AssertMaxLength(request.Apartment, InputRules.MaxNameLength, "الشقة");
        InputRules.AssertMaxLength(request.Landmark, InputRules.MaxNoteLength, "العلامة المميزة");

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var (actor, customer, addresses) = await LoadAsync(customerId, actorId, ct);
        var address = addresses.FirstOrDefault(a => a.Id == addressId)
            ?? throw new DomainException("العنوان ده اتمسح. ابحث عن العميل تاني.");

        string? serviceName = null;
        if (request.ServiceId is not null)
            serviceName = await _db.DeliveryServices.AsNoTracking().Where(s => s.Id == request.ServiceId && s.Active).Select(s => s.Name).FirstOrDefaultAsync(ct)
                ?? throw new DomainException("خدمة التوصيل المختارة مش متاحة. اختر خدمة تانية.");

        var before = Describe(address);
        address.Area = area;
        address.Street = street;
        address.Building = AddressText.CleanPart(request.Building, AddressPart.Building);
        address.Floor = AddressText.CleanPart(request.Floor, AddressPart.Floor);
        address.Apartment = AddressText.CleanPart(request.Apartment, AddressPart.Apartment);
        address.Landmark = AddressText.Clean(request.Landmark);
        address.ServiceId = request.ServiceId;
        address.ServiceName = serviceName;
        var after = Describe(address);

        // Corrected into an address already saved: one card, not two the same.
        var twins = addresses.Where(a => a.Id != address.Id
            && CustomerRules.AddressMatches(UpsertCustomerHandler.ToDomain(a), address.Area, address.Street, address.Building, address.Floor, address.Apartment)).ToList();
        foreach (var twin in twins)
        {
            if (twin.LastUsedAtUtc > address.LastUsedAtUtc) address.LastUsedAtUtc = twin.LastUsedAtUtc;
            _db.CustomerAddresses.Remove(twin);
            addresses.Remove(twin);
        }

        if (before != after || twins.Count > 0)
            Audit(actor, customer, $"تعديل عنوان محفوظ للعميل {customer.Name}", $"العميل {customer.Phone}: من «{before}» إلى «{after}»");
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return UpsertCustomerHandler.ToDto(customer, addresses);
    }

    public async Task<CustomerDto> DeleteAsync(string customerId, string addressId, string actorId, CancellationToken ct = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var (actor, customer, addresses) = await LoadAsync(customerId, actorId, ct);
        if (addresses.FirstOrDefault(a => a.Id == addressId) is { } address)
        {
            _db.CustomerAddresses.Remove(address);
            addresses.Remove(address);
            Audit(actor, customer, $"مسح عنوان محفوظ للعميل {customer.Name}", $"العميل {customer.Phone}: «{Describe(address)}»");
            await _db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return UpsertCustomerHandler.ToDto(customer, addresses);
    }

    /// <summary>Owner, 2026-12-22 (owner only, checked by the endpoint): keep one saved address and fold the others into it.
    /// A part the kept one lacks (building, floor, flat, landmark, service) is taken from a folded one; the latest use is kept.
    /// An address already folded is simply gone, so repeating it changes nothing.</summary>
    public async Task<CustomerDto> MergeAsync(string customerId, MergeCustomerAddressesRequest request, string actorId, CancellationToken ct = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var (actor, customer, addresses) = await LoadAsync(customerId, actorId, ct);
        var keep = addresses.FirstOrDefault(a => a.Id == request.KeepAddressId)
            ?? throw new DomainException("العنوان ده اتمسح. ابحث عن العميل تاني.");
        var folded = addresses.Where(a => a.Id != keep.Id && (request.MergeAddressIds ?? Array.Empty<string>()).Contains(a.Id))
            .OrderByDescending(a => a.LastUsedAtUtc).ToList();
        if (folded.Count > 0)
        {
            foreach (var other in folded)
            {
                keep.Building ??= other.Building;
                keep.Floor ??= other.Floor;
                keep.Apartment ??= other.Apartment;
                keep.Landmark ??= other.Landmark;
                if (keep.ServiceId is null && other.ServiceId is not null) { keep.ServiceId = other.ServiceId; keep.ServiceName = other.ServiceName; }
                if (other.LastUsedAtUtc > keep.LastUsedAtUtc) keep.LastUsedAtUtc = other.LastUsedAtUtc;
                _db.CustomerAddresses.Remove(other);
                addresses.Remove(other);
            }
            Audit(actor, customer, $"دمج عناوين محفوظة للعميل {customer.Name}",
                $"العميل {customer.Phone}: بقى «{Describe(keep)}» بدل " + string.Join(" و", folded.Select(f => $"«{Describe(f)}»")));
            await _db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return UpsertCustomerHandler.ToDto(customer, addresses);
    }

    private async Task<(UserEntity Actor, CustomerEntity Customer, List<CustomerAddressEntity> Addresses)> LoadAsync(string customerId, string actorId, CancellationToken ct)
    {
        var actor = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actorId, ct) ?? throw new DomainException("المستخدم غير موجود.");
        // Locked in the same order as UpsertCustomerHandler, which an order just registered runs for the same customer.
        var customer = await _db.Customers
            .FromSqlRaw("SELECT * FROM Customers WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", customerId).AsNoTracking().FirstOrDefaultAsync(ct);
        // CUS-0002: a customer the owner deleted is not there for staff.
        if (customer is null || customer.HiddenAtUtc is not null) throw new DomainException("العميل غير موجود.");
        var addresses = await _db.CustomerAddresses
            .FromSqlRaw("SELECT * FROM CustomerAddresses WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE CustomerId = {0}", customerId).ToListAsync(ct);
        return (actor, customer, addresses);
    }

    private void Audit(UserEntity actor, CustomerEntity customer, string title, string details) =>
        _auditLog.Append(new AuditEvent($"audit-{Guid.NewGuid():N}", actor.Id, actor.Name, actor.Role, title, "customer", details, "info",
            DateTimeOffset.UtcNow, ReferenceId: customer.Id));

    private static string Describe(CustomerAddressEntity a) =>
        DeliveryRules.ComposeDeliveryAddress(a.Area, a.Street, a.Building, a.Floor, a.Apartment, a.Landmark)
        + (string.IsNullOrWhiteSpace(a.ServiceName) ? "" : $" - التوصيل: {a.ServiceName}");
}
