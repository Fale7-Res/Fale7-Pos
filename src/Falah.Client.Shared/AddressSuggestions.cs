using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Domain.Customers;

namespace Falah.Client.Ordering;

public enum AddressSuggestionKind { Split, Street, Service }

/// <summary>One thing the station offers while an address is typed. Nothing happens until it is pressed.</summary>
public sealed record AddressSuggestion(AddressSuggestionKind Kind, string Text, string ActionLabel,
    string? Street = null, DeliveryServiceDto? Service = null, AddressSplit? Split = null)
{
    /// <summary>What a dismissal is remembered by: the same offer for the same caller does not come back.</summary>
    public string Key => $"{Kind}|{Street}|{Service?.Id}|{Split}";
    public string ActionName => $"{ActionLabel}: {Text}";
    public string DismissName => $"مش عايز الاقتراح: {Text}";
}

/// <summary>
/// Owner, 2026-12-22 («الاقتراحات بدوسة»): what the order taker is offered for the address in the form, from the streets
/// and services already saved (<see cref="AddressHintDto"/>). In order: moving «عمارة/دور/شقة» out of the street box, the
/// street as it was saved before in that area («تقصد شارع ...؟», or the most used ones that begin with what was typed), and
/// the service that address - or else that area - usually goes with. A service is offered only after at least two saved
/// addresses and two thirds of them agree, and only while it is still offered.
/// </summary>
public static class AddressSuggestions
{
    public const int MaxStreets = 3;

    public static IReadOnlyList<AddressSuggestion> For(AddressForm form, IReadOnlyList<AddressHintDto> hints,
        IReadOnlyList<DeliveryServiceDto> services, ISet<string>? dismissed)
    {
        var list = new List<AddressSuggestion>();
        if (SplitOf(form) is { } split) list.Add(split);

        var area = AddressText.Key(form.Area, AddressPart.Area);
        var street = AddressText.Key(form.Street, AddressPart.Street);
        if (area.Length > 0 && street.Length > 0)
        {
            var inArea = hints.Where(h => AddressText.Key(h.Area, AddressPart.Area) == area).ToList();
            var streets = inArea
                .GroupBy(h => AddressText.Key(h.Street, AddressPart.Street))
                .Select(g => (Key: g.Key, Name: g.OrderByDescending(h => h.Uses).First().Street, Uses: g.Sum(h => h.Uses)))
                .OrderByDescending(s => s.Uses).ToList();
            var typedUses = streets.Where(s => s.Key == street).Sum(s => s.Uses);
            var known = typedUses > 0;
            // A spelling saved once or twice is not "right" because it was saved: one most addresses use (at least twice as
            // many, and at least two) is still offered (seen on screen 2026-12-22, «عباس العقااد» saved once by mistake).
            var close = streets.FirstOrDefault(s => s.Key != street && AddressText.LooksLikeSameStreet(s.Name, form.Street)
                && (!known || (s.Uses >= 2 && s.Uses >= typedUses * 2)));
            if (close.Name is not null)
                list.Add(new(AddressSuggestionKind.Street, $"تقصد {StreetLabel(close.Name)}؟", "أيوه", Street: close.Name));
            else if (!known && street.Length >= 2)
                list.AddRange(streets.Where(s => s.Key.StartsWith(street, StringComparison.Ordinal)).Take(MaxStreets)
                    .Select(s => new AddressSuggestion(AddressSuggestionKind.Street, $"{StreetLabel(s.Name)} - متسجل في المنطقة دي", "اختار", Street: s.Name)));

            // The street's own habit when it has one (two saved addresses or more), else the area's.
            var habit = typedUses >= 2 ? inArea.Where(h => AddressText.Key(h.Street, AddressPart.Street) == street).ToList() : inArea;
            if (UsualService(habit, services) is { } usual && usual.Id != form.Service?.Id)
                list.Add(new(AddressSuggestionKind.Service, $"العنوان ده عادةً بيتبعت بخدمة {usual.PickerLabel}",
                    form.Service is null ? "اختارها" : "غيّرها", Service: usual));
        }
        else if (area.Length == 0 && street.Length > 0 && form.Service is null)
        {
            // The customer bar takes the address line before the service, so there is no area yet: the street's own
            // habit in any area (UsualService still asks for two uses and a clear majority).
            var habit = hints.Where(h => AddressText.Key(h.Street, AddressPart.Street) == street);
            if (UsualService(habit, services) is { } usual)
                list.Add(new(AddressSuggestionKind.Service, $"العنوان ده عادةً بيتبعت بخدمة {usual.PickerLabel}", "اختارها", Service: usual));
        }

        return dismissed is null || dismissed.Count == 0 ? list : list.Where(s => !dismissed.Contains(s.Key)).ToList();
    }

    private static DeliveryServiceDto? UsualService(IEnumerable<AddressHintDto> rows, IReadOnlyList<DeliveryServiceDto> services)
    {
        var counted = rows
            .Select(h => (Service: services.FirstOrDefault(s => s.Active && s.Id == h.ServiceId), h.Uses))
            .Where(r => r.Service is not null)
            .GroupBy(r => r.Service!.Id)
            .Select(g => (Service: g.First().Service!, Uses: g.Sum(r => r.Uses)))
            .OrderByDescending(r => r.Uses).ToList();
        if (counted.Count == 0) return null;
        var total = counted.Sum(r => r.Uses);
        var top = counted[0];
        return top.Uses >= 2 && top.Uses * 3 >= total * 2 ? top.Service : null;
    }

    private static AddressSuggestion? SplitOf(AddressForm form)
    {
        if (AddressText.SplitStreet(form.Street) is not { } split) return null;
        if ((split.Building is not null && !string.IsNullOrWhiteSpace(form.Building))
            || (split.Floor is not null && !string.IsNullOrWhiteSpace(form.Floor))
            || (split.Apartment is not null && !string.IsNullOrWhiteSpace(form.Apartment)))
            return null;
        var parts = new[]
        {
            split.Building is null ? null : split.Building.Contains(' ') ? split.Building : $"عمارة {split.Building}",
            split.Floor is null ? null : $"دور {split.Floor}",
            split.Apartment is null ? null : $"شقة {split.Apartment}",
        }.Where(p => p is not null);
        return new(AddressSuggestionKind.Split, $"الشارع فيه {string.Join("، ", parts)} - يتحطوا في خاناتهم؟", "وزّعهم", Split: split);
    }

    /// <summary>«شارع عباس العقاد», or the street as saved when it already carries its word.</summary>
    private static string StreetLabel(string street) =>
        AddressText.CleanPart(street, AddressPart.Street) != AddressText.Clean(street) ? street : $"شارع {street}";
}
