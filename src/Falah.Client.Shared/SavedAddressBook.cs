using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Domain.Customers;

namespace Falah.Client.Ordering;

/// <summary>Owner, 2026-12-21: what was typed for one caller must not stay for the next one. Whether the number in the
/// phone box can still be the caller the details were typed for: the same digits, more or fewer of them, or up to two
/// digits corrected (the number is read back and fixed). Anything further is another caller; so is an emptied box.</summary>
public static class CallerPhone
{
    private const int CorrectedDigits = 2;

    public static bool MayBeSame(string? before, string? now)
    {
        var a = Digits(before);
        var b = Digits(now);
        if (b.Length == 0) return a.Length == 0;
        // Edit distance in which the digits still missing at the end of the shorter number cost nothing.
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        var best = row[b.Length];
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var up = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = up;
            }
            best = Math.Min(best, row[b.Length]);
        }
        return Math.Min(best, row.Min()) <= CorrectedDigits;
    }

    public static string Digits(string? phone) => CustomerRules.NormalizePhone(phone ?? "");

    /// <summary>Egyptian mobile numbers are 11 digits; asking the server any earlier would match nothing.</summary>
    public static bool IsComplete(string? phone) => Digits(phone).Length >= 11;

    public static bool SameDigits(string? a, string? b) => Digits(a) == Digits(b);
}

/// <summary>The address part of the form, kept while a saved address is being corrected in it and put back on «إلغاء».</summary>
public sealed record AddressForm(string Area, string Street, string Building, string Floor, string Apartment, string Landmark,
    string Notes, DeliveryServiceDto? Service, CustomerAddressDto? Picked)
{
    public bool IsEmpty => Service is null && string.IsNullOrWhiteSpace(Area + Street + Building + Floor + Apartment + Landmark);

    /// <summary>Whether the form still shows this saved address, not one typed over it.</summary>
    public bool Shows(CustomerAddressDto a) =>
        Same(Area, a.Area) && Same(Street, a.Street) && Same(Building, a.Building) && Same(Floor, a.Floor)
        && Same(Apartment, a.Apartment) && Same(Landmark, a.Landmark);

    private static bool Same(string? x, string? y) => (x ?? "").Trim() == (y ?? "").Trim();
}

/// <summary>A saved address as both order-taking apps show it: a card pressed to use the address, with «تعديل» and «مسح»
/// (owner, 2026-12-21; it was a drop-down list with neither).</summary>
public sealed record SavedAddressCard(CustomerAddressDto Address, string ServiceLine, bool HasService, bool IsSelected, bool IsConfirmingDelete)
{
    public string Title => Address.FullText;
    public string PickLabel => IsSelected ? "العنوان المختار" : "استخدم العنوان ده";
    public string PickName => $"{PickLabel}: {Title}، {ServiceLine}";
    public string EditName => $"تعديل العنوان: {Title}";
    public string DeleteName => $"مسح العنوان: {Title}";
    public bool ShowsActions => !IsConfirmingDelete;
    public bool NeedsService => !HasService;

    /// <summary>The fee is the service's fee today, never one kept with the address.</summary>
    public static IEnumerable<SavedAddressCard> From(IEnumerable<CustomerAddressDto> addresses, IReadOnlyCollection<DeliveryServiceDto> services,
        string? selectedId, string? confirmingDeleteId) =>
        addresses.Select(a =>
        {
            var service = DeliveryServiceSearch.ForSavedAddress(services, a.ServiceId, a.Area);
            var line = service is not null ? $"التوصيل: {service.PickerLabel}"
                : services.Count == 0 ? (string.IsNullOrWhiteSpace(a.ServiceName) ? "" : $"التوصيل: {a.ServiceName}")
                : "محتاج تختار له خدمة التوصيل";
            return new SavedAddressCard(a, line, service is not null || services.Count == 0, a.Id == selectedId, a.Id == confirmingDeleteId);
        });
}
