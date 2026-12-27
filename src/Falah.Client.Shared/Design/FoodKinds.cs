namespace Falah.Client.Design;

/// <summary>What a card with no photo draws.</summary>
public enum FoodKind { Sandwich, Wrap, Plate, Skewer, Drink }

/// <summary>The drawing of one card: its kind and the colour of what is in it (0xRRGGBB).</summary>
public sealed record FoodPicture(FoodKind Kind, uint Fill)
{
    public static FoodPicture ForItem(string? name, string? section) =>
        new(FoodKinds.Of(name, section), IngredientPalette.FirstLayer(name));
}

/// <summary>
/// Owner, 2026-12-27 («غير الصورة الافتراضية لكروت المنتجات»): a card with no photo shows a drawing of the kind of thing the
/// item is, read from the words of its name and, failing that, of its section. Decoration only: nothing here is read by a
/// price, a paper or a report.
/// </summary>
public static class FoodKinds
{
    private static readonly (FoodKind Kind, string[] Words)[] Table =
    {
        (FoodKind.Sandwich, new[] { "ندوتش", "ندويتش" }),
        (FoodKind.Drink, new[] { "مشروب", "كولا", "بيبسي", "كانز", "مياه", "عصير", "برتقال", "شاي", "قهوه", "لتر", "سفن", "سبرايت", "فانتا", "ليمون" }),
        (FoodKind.Wrap, new[] { "شاورما", "رول", "فاهيتا", "تورتيلا" }),
        (FoodKind.Skewer, new[] { "مشوي", "كفته", "شيش", "سيخ", "كباب", "طرب", "ريش" }),
        (FoodKind.Plate, new[] { "طبق", "اطباق", "وجبه", "وجبات", "فول", "حمص", "مسبحه", "ارز", "مكرونه", "سلطه", "سلطات", "كبسه", "بشاميل", "طاجن", "صينيه", "فته", "مقبلات" }),
    };

    /// <summary>The item's own words first: a drink in «الأكثر مبيعًا» is still a drink.</summary>
    public static FoodKind Of(string? name, string? section) =>
        Match(Normalise(name)) ?? Match(Normalise(section)) ?? FoodKind.Sandwich;

    private static FoodKind? Match(string text)
    {
        if (text.Length == 0) return null;
        foreach (var (kind, words) in Table)
            if (words.Any(w => text.Contains(w, StringComparison.Ordinal))) return kind;
        return null;
    }

    private static string Normalise(string? text) => string.IsNullOrWhiteSpace(text) ? "" : new string(text.Trim()
        .Where(c => c is not ('\u0640' or (>= '\u064B' and <= '\u0652')))
        .Select(c => c switch { 'أ' or 'إ' or 'آ' => 'ا', 'ة' => 'ه', 'ى' => 'ي', _ => c }).ToArray());
}
