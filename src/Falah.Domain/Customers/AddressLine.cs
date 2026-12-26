using System.Text.RegularExpressions;

namespace Falah.Domain.Customers;

/// <summary>An address typed in one line, split into the parts a saved address keeps.</summary>
public sealed record AddressLineParts(string Street, string? Building, string? Floor, string? Apartment, string? Landmark);

/// <summary>
/// Owner, 2026-12-25 (the customer bar): the order taker types the address the way the caller says it
/// («عباس العقاد عماره 12 الدور التالت شقه 4 جنب بنك مصر»); the program splits it into street, building, floor, flat and
/// landmark. A saved address is shown back as one line (<see cref="Compose"/>) that splits into the same parts.
/// </summary>
public static class AddressLine
{
    // A whole word only, with something after it: «جنب بنك مصر». The marker opens the landmark and everything after it.
    // «علامة» only says that a landmark follows («علامة بنك مصر»): it opens the landmark and is not kept in it.
    private static readonly Regex Landmark = new(
        @"(?<![\p{L}])(?<word>جنب|بجوار|قدام|أمام|امام|خلف|ورا|عند|بعد|قبل|علامة|علامه)(?![\p{L}])\s+\S", RegexOptions.Compiled);

    private static readonly Regex FloorWord = new(@"(?<![\p{L}])(?:الدور|دور)\s+(?<word>\p{L}+)(?![\p{L}])", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> FloorNumbers = new()
    {
        ["الأرضي"] = "0", ["الارضي"] = "0", ["الأول"] = "1", ["الاول"] = "1", ["التاني"] = "2", ["الثاني"] = "2",
        ["التالت"] = "3", ["الثالث"] = "3", ["الرابع"] = "4", ["الخامس"] = "5", ["السادس"] = "6", ["السابع"] = "7",
        ["التامن"] = "8", ["الثامن"] = "8", ["التاسع"] = "9", ["العاشر"] = "10",
    };

    private static readonly string[] BuildingLabels = { "برج", "مبنى", "مبني", "عمارة", "عماره" };

    /// <summary>The parts of the line, or null when it is empty. Parts typed without a street leave the street empty (the
    /// order is not ready until a street is given), never the parts taken for the street.</summary>
    public static AddressLineParts? Parse(string? line)
    {
        var text = AddressText.Clean(line);
        if (text is null) return null;

        string? marker = null, landmark = null;
        var found = Landmark.Match(text);
        if (found.Success && found.Index > 0)
        {
            marker = found.Groups["word"].Value;
            landmark = text[(found.Index + marker.Length)..].Trim();
            text = text[..found.Index].Trim();
        }

        var split = AddressText.SplitParts(Floors(text));
        var street = split?.Street ?? text;
        string? building = split?.Building, floor = split?.Floor, apartment = split?.Apartment;

        // The building or the floor said after the landmark («جنب بنك مصر عمارة 12») is still the building or the floor;
        // a landmark that is itself a building («جنب عمارة 12») stays the landmark.
        if (landmark is not null && !AddressText.StartsWithPart(landmark)
            && AddressText.SplitParts(Floors(landmark)) is { Street.Length: > 0 } late
            && (late.Building is null || building is null) && (late.Floor is null || floor is null) && (late.Apartment is null || apartment is null))
        {
            landmark = late.Street;
            building ??= late.Building;
            floor ??= late.Floor;
            apartment ??= late.Apartment;
        }

        if (landmark is not null && marker is not ("علامة" or "علامه")) landmark = $"{marker} {landmark}";
        return new AddressLineParts(street, building, floor, apartment, landmark);
    }

    private static string Floors(string text) =>
        FloorWord.Replace(text, m => FloorNumbers.TryGetValue(m.Groups["word"].Value, out var n) ? $"دور {n}" : m.Value);

    /// <summary>The parts as one line: street, «عمارة» building, «دور» floor, «شقة» flat, landmark; empty parts left out.</summary>
    public static string Compose(string? street, string? building, string? floor, string? apartment, string? landmark)
    {
        var parts = new List<string>();
        if (AddressText.Clean(street) is { } s) parts.Add(s);
        if (AddressText.CleanPart(building, AddressPart.Building) is { } b)
            parts.Add(BuildingLabels.Any(l => b.StartsWith(l + " ", StringComparison.Ordinal)) ? b : $"عمارة {b}");
        if (AddressText.CleanPart(floor, AddressPart.Floor) is { } f) parts.Add($"دور {f}");
        if (AddressText.CleanPart(apartment, AddressPart.Apartment) is { } a) parts.Add($"شقة {a}");
        // A landmark that does not open with «جنب/أمام...» is written after «علامة», so the line still reads it back.
        if (AddressText.Clean(landmark) is { } l) parts.Add(Landmark.Match(l) is { Success: true, Index: 0 } ? l : $"علامة {l}");
        return string.Join(" ", parts);
    }
}
