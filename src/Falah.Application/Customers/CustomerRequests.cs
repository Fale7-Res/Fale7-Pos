namespace Falah.Application.Customers;

/// <summary>Ported from upsertCustomer in lib/store.tsx. No RequestId/idempotency-key - unlike a
/// financial/stock movement, this is a plain content-addressed upsert (phone is the identity,
/// address matched by geographic content), idempotent by construction the same way saveRecipe is:
/// re-applying the exact same save converges on the exact same customer+address rows, never a
/// duplicate. Area/Street both present is what triggers an address upsert; omit both to save just
/// the identity (e.g. a Call Center operator who has the phone/name but not yet the address).</summary>
/// <summary>CUS-0002 (owner decision 2026-11-22): the owner deletes a customer from staff screens; the
/// record stays stored for the owner.</summary>
public sealed record HideCustomerRequest(string CustomerId, string ActorUserId);

public sealed record UpsertCustomerRequest(
    string Phone, string Name, string? Area, string? Street, string? Building, string? Floor,
    string? Apartment, string? Landmark, string? ServiceId, string? ServiceName);

/// <summary>Owner, 2026-12-21: an order taker corrects a saved address in place, instead of saving a second one beside it.
/// Orders keep the address they were sent to. Repeating the same edit changes nothing more. The service's name is the
/// server's own; none may be given.</summary>
public sealed record UpdateCustomerAddressRequest(
    string Area, string Street, string? Building, string? Floor, string? Apartment, string? Landmark, string? ServiceId);

/// <summary>Owner, 2026-12-22: a street already saved in an area, with the delivery service it was saved with and how many
/// saved addresses use it. The order takers' one-tap suggestions («تقصد شارع ...؟», «العنوان ده عادةً بيتبعت بخدمة ...»)
/// are made from these; nothing is changed by reading them.</summary>
public sealed record AddressHintDto(string Area, string Street, string? ServiceId, int Uses);

/// <summary>Owner only: one customer's saved addresses that look like one place written twice, to merge by hand.</summary>
public sealed record DuplicateAddressGroupDto(string CustomerId, string Name, string Phone, IReadOnlyList<CustomerAddressDto> Addresses);

/// <summary>Owner only: keep one saved address and fold the others into it (a part the kept one lacks is taken from them).
/// Orders keep the address they were sent to. Repeating it changes nothing more.</summary>
public sealed record MergeCustomerAddressesRequest(string KeepAddressId, IReadOnlyList<string> MergeAddressIds);

public sealed record CustomerAddressDto(
    string Id, string Area, string Street, string? Building, string? Floor, string? Apartment,
    string? Landmark, string? ServiceId, string? ServiceName, DateTimeOffset CreatedAtUtc, DateTimeOffset LastUsedAtUtc)
{
    /// <summary>Owner, 2026-11-25: the address in full - floor, apartment and landmark too - as a saved-address list and
    /// the customers page show it, worded exactly as the order's own composed address. Not sent on the wire.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string FullText => Falah.Domain.Delivery.DeliveryRules.ComposeDeliveryAddress(Area, Street, Building, Floor, Apartment, Landmark);
}

/// <summary>Owner, 2026-12-25 (the customer bar): one search result - a customer and one of their saved addresses (or none).</summary>
public sealed record CustomerSearchRowDto(string CustomerId, string Name, string Phone, string? AddressId, string? AddressLine,
    string? ServiceId, string? ServiceName, DateTimeOffset? LastUsedAtUtc);

public sealed record CustomerDto(
    string Id, string Phone, string Name, IReadOnlyList<CustomerAddressDto> Addresses, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc,
    bool IsHidden = false,
    // Owner, 2026-12-11 («كرّر آخر أوردر»): filled by the phone lookup only; null from an older server or another read.
    CustomerHistoryDto? History = null);

/// <summary>How many orders this phone has made (cancelled ones not counted) and the last one's items - what the call
/// center puts back in the cart at today's menu prices. No money and no payment: only what was ordered.</summary>
public sealed record CustomerHistoryDto(
    int OrderCount, DateTimeOffset? LastOrderAtUtc, string? LastOrderNumber, IReadOnlyList<CustomerOrderLineDto> LastOrderLines,
    // Owner, 2026-12-22: the customer's record on the customers page - the first order, and what the counted orders came to
    // (each order's total less what was refunded on it; cancelled orders not counted). Not a sales figure.
    DateTimeOffset? FirstOrderAtUtc = null, long OrdersTotalPiastres = 0,
    // Deliveries that never reached the customer (failed or returned - final states), voided orders included, with the last
    // one's date and reason in words. Order taking warns about them.
    int UndeliveredCount = 0, DateTimeOffset? LastUndeliveredAtUtc = null, string? LastUndeliveredReason = null);

public sealed record CustomerOrderLineDto(
    string ProductId, string? VariantId, string ProductName, string? VariantName, int Quantity, string? Notes);
