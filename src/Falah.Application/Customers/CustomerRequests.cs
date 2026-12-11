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

public sealed record CustomerAddressDto(
    string Id, string Area, string Street, string? Building, string? Floor, string? Apartment,
    string? Landmark, string? ServiceId, string? ServiceName, DateTimeOffset CreatedAtUtc, DateTimeOffset LastUsedAtUtc)
{
    /// <summary>Owner, 2026-11-25: the address in full - floor, apartment and landmark too - as a saved-address list and
    /// the customers page show it, worded exactly as the order's own composed address. Not sent on the wire.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string FullText => Falah.Domain.Delivery.DeliveryRules.ComposeDeliveryAddress(Area, Street, Building, Floor, Apartment, Landmark);
}

public sealed record CustomerDto(
    string Id, string Phone, string Name, IReadOnlyList<CustomerAddressDto> Addresses, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc,
    bool IsHidden = false,
    // Owner, 2026-12-11 («كرّر آخر أوردر»): filled by the phone lookup only; null from an older server or another read.
    CustomerHistoryDto? History = null);

/// <summary>How many orders this phone has made (cancelled ones not counted) and the last one's items - what the call
/// center puts back in the cart at today's menu prices. No money and no payment: only what was ordered.</summary>
public sealed record CustomerHistoryDto(
    int OrderCount, DateTimeOffset? LastOrderAtUtc, string? LastOrderNumber, IReadOnlyList<CustomerOrderLineDto> LastOrderLines);

public sealed record CustomerOrderLineDto(
    string ProductId, string? VariantId, string ProductName, string? VariantName, int Quantity, string? Notes);
