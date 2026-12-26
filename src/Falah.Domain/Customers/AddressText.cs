using System.Text;
using System.Text.RegularExpressions;
using Falah.Domain.Common;

namespace Falah.Domain.Customers;

public enum AddressPart { Area, Street, Building, Floor, Apartment, Landmark }

/// <summary>A street split into the parts that were typed into it («ورقة عمارة 13 دور 1 شقة 4»).</summary>
public sealed record AddressSplit(string Street, string? Building, string? Floor, string? Apartment);

/// <summary>The parts that tell two addresses apart (<see cref="AddressText.SamePlace(AddressParts, AddressParts)"/>).</summary>
public sealed record AddressParts(string? Area, string? Street, string? Building, string? Floor, string? Apartment);

/// <summary>
/// Owner, 2026-12-22 («ميكانيزم يظبط العناوين ويصححها»). What is fixed without asking - only what cannot change where the
/// order goes: spacing, tatweel, Arabic-Indic digits, and a part's own label word («شارع ورقة» -> «ورقة», «عمارة 13» -> «13»;
/// the paper adds «ش»/«عمارة» back). The letters are kept as typed. Two spellings of one address are known by their
/// <see cref="Key"/>, which also treats أ/إ/آ/ا, ة/ه and ى/ي alike. Anything that would change the place itself (another
/// street's spelling, the building moved out of the street) is only ever offered, never applied here.
/// </summary>
public static class AddressText
{
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Trimmed, one space between words, no tatweel, 0-9 digits; null when nothing is left.</summary>
    public static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = Spaces.Replace(InputRules.NormalizeDigits(value).Replace("ـ", ""), " ").Trim();
        return text.Length == 0 ? null : text;
    }

    private static readonly (AddressPart Part, Regex Label)[] Labels =
    {
        (AddressPart.Street, new Regex(@"^(?:شارع|ش\.|ش)\s+(?<rest>.+)$", RegexOptions.Compiled)),
        (AddressPart.Street, new Regex(@"^ش\.(?<rest>\S.*)$", RegexOptions.Compiled)),
        // The word, then a space or a number; «ع» only before a number («ع 13», «ع.13») - «عمر بن الخطاب» keeps its «ع».
        (AddressPart.Building, new Regex(@"^(?:(?:عمارة|عماره)(?:\s+|(?=\d))|ع\.?\s*(?=\d))(?<rest>.+)$", RegexOptions.Compiled)),
        (AddressPart.Floor, new Regex(@"^(?:الدور|دور)(?:\s+|(?=\d))(?<rest>.+)$", RegexOptions.Compiled)),
        (AddressPart.Apartment, new Regex(@"^(?:شقة|شقه)(?:\s+|(?=\d))(?<rest>.+)$", RegexOptions.Compiled)),
    };

    /// <summary><see cref="Clean"/>, and the part's own label word taken off («دور 3» in the floor box is 3).</summary>
    public static string? CleanPart(string? value, AddressPart part)
    {
        var text = Clean(value);
        if (text is null) return null;
        foreach (var (p, label) in Labels)
        {
            if (p != part) continue;
            var m = label.Match(text);
            if (m.Success && m.Groups["rest"].Value.Trim() is { Length: > 0 } rest) return rest;
        }
        return text;
    }

    /// <summary>What two spellings of the same part have in common: the cleaned part with the letters people mix made one,
    /// diacritics and punctuation gone. Empty for an empty part.</summary>
    public static string Key(string? value, AddressPart part)
    {
        var text = CleanPart(value, part);
        if (text is null) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var raw in text.ToLowerInvariant())
        {
            if (raw is >= 'ً' and <= 'ْ' or 'ٰ') continue;   // diacritics
            sb.Append(raw switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ة' => 'ه',
                'ى' => 'ي',
                '،' or ',' or '.' or '-' or '_' or '/' or '\\' or '(' or ')' or '«' or '»' => ' ',
                _ => raw,
            });
        }
        return Spaces.Replace(sb.ToString(), " ").Trim();
    }

    // ---------------- a street that carries the rest ----------------

    // A whole word only (not «دور» inside «الدورة»); a tower or a building («برج», «مبنى») and «ع» only with a number.
    private static readonly Regex Carried = new(
        @"(?<![\p{L}])(?:(?<label>عمارة|عماره|الدور|دور|شقة|شقه)(?:\s+|(?=\d))(?<value>[^\s،,\-]+)|(?<label>برج|مبنى|مبني|ع)\s*(?<value>\d[^\s،,\-]*))",
        RegexOptions.Compiled);

    /// <summary>The street box holding the building, the floor or the flat as well: the street and each part found, or null
    /// when there is nothing to take out or no street would be left.</summary>
    public static AddressSplit? SplitStreet(string? street) =>
        SplitParts(street) is { Street.Length: > 0 } split ? split : null;

    /// <summary>Each part found with its label and what is left of the text (empty when only parts were typed), or null when
    /// the text carries no part.</summary>
    internal static AddressSplit? SplitParts(string? street)
    {
        var text = Clean(street);
        if (text is null) return null;
        string? building = null, floor = null, apartment = null;
        foreach (Match m in Carried.Matches(text))
        {
            var label = m.Groups["label"].Value;
            var value = m.Groups["value"].Value;
            switch (label)
            {
                case "الدور" or "دور": floor ??= value; break;
                case "شقة" or "شقه": apartment ??= value; break;
                case "برج" or "مبنى" or "مبني": building ??= $"{label} {value}"; break;
                default: building ??= value; break;
            }
        }
        if (building is null && floor is null && apartment is null) return null;
        var rest = Carried.Replace(text, " ");
        rest = Spaces.Replace(Regex.Replace(rest, @"[،,\-]+", " "), " ").Trim();
        return new AddressSplit(rest, building, floor, apartment);
    }

    /// <summary>Whether the text opens with a building, floor or flat and its label.</summary>
    internal static bool StartsWithPart(string? text) => Clean(text) is { } t && Carried.Match(t) is { Success: true, Index: 0 };

    // ---------------- close spellings ----------------

    /// <summary>Whether two street spellings are most likely the same street: the same key, or one or two letters apart in a
    /// name long enough for that to mean a slip (never for short names or numbers, «9» and «8» are two streets).</summary>
    public static bool LooksLikeSameStreet(string? a, string? b)
    {
        var x = Key(a, AddressPart.Street);
        var y = Key(b, AddressPart.Street);
        if (x.Length == 0 || y.Length == 0) return false;
        if (x == y) return true;
        if (Math.Min(x.Length, y.Length) < 4 || x.Any(char.IsDigit) || y.Any(char.IsDigit)) return false;
        var allowed = Math.Max(x.Length, y.Length) >= 8 ? 2 : 1;
        return Math.Abs(x.Length - y.Length) <= allowed && Distance(x, y) <= allowed;
    }

    /// <summary>Two saved addresses of one customer that are most likely one place written twice: the same area, the same or
    /// a close street spelling, and no building, floor or flat that tells them apart (one may leave a part out). Only offered
    /// to the owner to merge; never merged on its own.</summary>
    public static bool SamePlace(CustomerAddress a, CustomerAddress b) =>
        SamePlace(new AddressParts(a.Area, a.Street, a.Building, a.Floor, a.Apartment),
            new AddressParts(b.Area, b.Street, b.Building, b.Floor, b.Apartment));

    /// <summary><see cref="SamePlace(CustomerAddress, CustomerAddress)"/> for addresses held as their parts (the stations).</summary>
    public static bool SamePlace(AddressParts a, AddressParts b) =>
        Key(a.Area, AddressPart.Area) == Key(b.Area, AddressPart.Area)
        && LooksLikeSameStreet(a.Street, b.Street)
        && Compatible(a.Building, b.Building, AddressPart.Building)
        && Compatible(a.Floor, b.Floor, AddressPart.Floor)
        && Compatible(a.Apartment, b.Apartment, AddressPart.Apartment);

    private static bool Compatible(string? a, string? b, AddressPart part)
    {
        var x = Key(a, part);
        var y = Key(b, part);
        return x.Length == 0 || y.Length == 0 || x == y;
    }

    public static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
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
        }
        return row[b.Length];
    }
}
