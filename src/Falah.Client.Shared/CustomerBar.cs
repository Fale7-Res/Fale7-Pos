using System.Globalization;
using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Domain.Customers;

namespace Falah.Client.Ordering;

/// <summary>The line above «تسجيل»: ready with the delivery fee, or the first thing missing.</summary>
public sealed record DeliveryReadiness(bool IsReady, string Text);

/// <summary>Two saved addresses of one customer that look like one place: <see cref="Merge"/> goes into <see cref="Keep"/>.</summary>
public sealed record LookAlikePair(CustomerAddressDto Keep, CustomerAddressDto Merge);

/// <summary>One piece of a one-line address as the program understood it («دور» «3»).</summary>
public sealed record AddressLineChip(string Label, string Value);

/// <summary>
/// Owner, 2026-12-25 (the customer bar, the same in the call center and the till): what the order taker is told before
/// «تسجيل», which saved addresses look like one place written twice, and how a one-line address was read. The order of the
/// missing parts is the server's (DeliveryRules.FirstMissingDeliveryField: phone, name, service, area, street).
/// </summary>
public static class CustomerBarRules
{
    /// <summary>The short name of the first part a delivery still needs, or null when nothing is missing.</summary>
    public static string? FirstMissing(string? phone, string? name, DeliveryServiceDto? service, string? area, string? street) =>
        string.IsNullOrWhiteSpace(phone) ? "رقم الهاتف"
        : string.IsNullOrWhiteSpace(name) ? "اسم العميل"
        : service is null ? "خدمة التوصيل"
        : string.IsNullOrWhiteSpace(area) ? "المنطقة"
        : string.IsNullOrWhiteSpace(street) ? "الشارع"
        : null;

    public static DeliveryReadiness Readiness(string? missing, bool isEditingAddress, DeliveryServiceDto? service) =>
        isEditingAddress ? new(false, "ناقص: احفظ تصليح العنوان الأول")
        : missing is not null ? new(false, $"ناقص: {missing}")
        : new(true, $"✓ جاهز • التوصيل {Money(service?.FeePiastres ?? 0)}");

    /// <summary>Every saved address that looks like another one used more recently, paired with the most recent of them.</summary>
    public static IReadOnlyList<LookAlikePair> LookAlikes(IReadOnlyList<CustomerAddressDto> addresses)
    {
        var byRecent = addresses.OrderByDescending(a => a.LastUsedAtUtc).ToList();
        var pairs = new List<LookAlikePair>();
        var merged = new HashSet<string>();
        for (var i = 0; i < byRecent.Count; i++)
        {
            var keep = byRecent[i];
            if (merged.Contains(keep.Id)) continue;
            for (var j = i + 1; j < byRecent.Count; j++)
            {
                var other = byRecent[j];
                if (merged.Contains(other.Id) || !AddressText.SamePlace(Parts(keep), Parts(other))) continue;
                merged.Add(other.Id);
                pairs.Add(new LookAlikePair(keep, other));
            }
        }
        return pairs;
    }

    public static IReadOnlyList<AddressLineChip> Chips(AddressLineParts? parts)
    {
        if (parts is null) return Array.Empty<AddressLineChip>();
        var chips = new List<AddressLineChip> { new("الشارع", parts.Street) };
        if (parts.Building is { } b) chips.Add(new("عمارة", b));
        if (parts.Floor is { } f) chips.Add(new("دور", f));
        if (parts.Apartment is { } a) chips.Add(new("شقة", a));
        if (parts.Landmark is { } l) chips.Add(new("علامة", l));
        return chips;
    }

    /// <summary>Owner, 2026-12-25 («واخد جزء كبير فوق»): a ready bar folds into this one line - who, where, the service with
    /// its fee, and the notes for the driver when there are any.</summary>
    public static string Summary(string? name, string? phone, string? addressLine, string? area, DeliveryServiceDto? service, string? notes)
    {
        var where = string.Join("، ", new[] { addressLine?.Trim(), area?.Trim() }.Where(p => !string.IsNullOrEmpty(p)));
        var parts = new List<string?> { name?.Trim(), phone?.Trim(), where };
        if (service is not null) parts.Add($"خدمة {service.Name} {Money(service.FeePiastres ?? 0)}");
        if (!string.IsNullOrWhiteSpace(notes)) parts.Add($"ملاحظات: {notes.Trim()}");
        return string.Join(" • ", parts.Where(p => !string.IsNullOrEmpty(p)));
    }

    public const string NothingYet = "دوس هنا واكتب بيانات الزبون";

    /// <summary>Owner, 2026-12-26: the line in the order panel that opens the customer window - what is there so far, or a
    /// request for the customer when nothing is.</summary>
    public static string SideLine(string? name, string? phone, string? addressLine, string? area, DeliveryServiceDto? service, string? notes)
    {
        var summary = Summary(name, phone, addressLine, area, service, notes);
        return summary.Length == 0 ? NothingYet : summary;
    }

    public static string LineOf(CustomerAddressDto address) =>
        AddressLine.Compose(address.Street, address.Building, address.Floor, address.Apartment, address.Landmark);

    private static AddressParts Parts(CustomerAddressDto a) => new(a.Area, a.Street, a.Building, a.Floor, a.Apartment);

    private static string Money(long piastres) => (piastres / 100m).ToString("#,##0.00", CultureInfo.InvariantCulture) + " ج";
}
