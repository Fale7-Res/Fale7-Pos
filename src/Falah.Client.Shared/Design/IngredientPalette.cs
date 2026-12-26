namespace Falah.Client.Design;

/// <summary>The layers drawn for one item: colours (0xRRGGBB) from top to bottom, and whether it is bread on top.</summary>
public sealed record LayerRecipe(IReadOnlyList<uint> Colors, bool Bread)
{
    public static readonly LayerRecipe Empty = new(Array.Empty<uint>(), false);

    /// <summary>What two equal drawings share; the picture cache is keyed by it.</summary>
    public string Key => (Bread ? "b" : "-") + string.Join(',', Colors.Select(c => c.ToString("X6")));
}

/// <summary>
/// Redesign 2026-12-26 (owner: «ديزاين احترافي كريتيف», no photos): an item is drawn as the cross-section of what is in
/// it, so the cashier finds it by colour. The colours come from the words of the item's own name; an item whose name says
/// nothing takes its section's colours. Decoration only: nothing here is read by a price, a paper or a report.
/// </summary>
public static class IngredientPalette
{
    public const uint Bread = 0xC97B2E;
    private const uint Falafel = 0x6F7F2C, Potato = 0xF6B626, Eggplant = 0x5E2B73, Tomato = 0xD8392B, Green = 0x4C9A3C,
        Roumy = 0xFFD866, Mozzarella = 0xFFF1CF, Cheddar = 0xFF961C, Egg = 0xFFCB2E, Basterma = 0xA01F2D, Kobeba = 0x87492A,
        Labneh = 0xF7F6EC, Mint = 0x7DB46A, Meat = 0x6E3420, Chicken = 0xE0A35A, Liver = 0x7D3A33, Crispy = 0xDF8E2F,
        Rice = 0xF4EBD2, Pasta = 0xF0C56E, Sausage = 0xB5482F, Spinach = 0x2F6B3A, Zaatar = 0x7A7B35, Amba = 0xE8A21C,
        Hummus = 0xE5C58A, Tahina = 0xD9C29A, Garlic = 0xFBF4E1, Cola = 0x5A1F16, Water = 0x8CCBE8, Orange = 0xFF8A1F,
        Shawarma = 0xB8692E;

    /// <summary>Word (normalised) → the layers it adds. Longer phrases first: «مكس فالح» must win over «فالح».</summary>
    private static readonly (string Word, uint[] Layers)[] Words =
    {
        ("مكس فالح", new[] { Falafel, Tomato, Eggplant }),
        ("3 نوع", new[] { Cheddar, Roumy, Mozzarella }), ("2 نوع", new[] { Cheddar, Mozzarella }),
        ("فلافل", new[] { Falafel }), ("طعميه", new[] { Falafel }),
        ("بطاطس", new[] { Potato }), ("باذنجان", new[] { Eggplant }), ("بابا غنوج", new[] { Eggplant, Tahina }),
        ("شاورما", new[] { Shawarma, Garlic }), ("كفته", new[] { Meat }), ("شيش", new[] { Chicken, Tomato }),
        ("كبده", new[] { Liver, Green }), ("سجق", new[] { Sausage }), ("سوسيس", new[] { Sausage }),
        ("برجر", new[] { Meat, Green }), ("كينج", new[] { Egg, Roumy }), ("بانيه", new[] { Crispy, Green }), ("كرسبي", new[] { Crispy, Garlic }),
        ("كريسبي", new[] { Crispy, Garlic }), ("زنجر", new[] { Crispy, Tomato }), ("فاهيتا", new[] { Chicken, Green, Tomato }),
        ("مكسيكان", new[] { Tomato, Chicken }), ("مسحب", new[] { Chicken }), ("فراخ", new[] { Chicken }), ("فرخه", new[] { Chicken }),
        ("دجاج", new[] { Chicken }), ("صدر", new[] { Chicken }), ("ورك", new[] { Shawarma }), ("جريل", new[] { Meat, Chicken }),
        ("لحمه", new[] { Meat }), ("بسطرمه", new[] { Basterma }), ("اومليت", new[] { Egg }), ("بيض", new[] { Egg }),
        ("كبيبه", new[] { Kobeba }), ("لبنه", new[] { Labneh, Mint }),
        ("موزاريلا", new[] { Mozzarella }), ("شيدر", new[] { Cheddar }), ("رومي", new[] { Roumy }), ("كيري", new[] { Labneh }), ("جبنه", new[] { Roumy }),
        ("كبسه", new[] { Amba, Rice }), ("ارز", new[] { Rice }), ("مكرونه", new[] { Pasta }), ("بشاميل", new[] { Mozzarella }), ("نجرسكو", new[] { Cheddar }),
        ("سبانخ", new[] { Spinach }), ("زعتر", new[] { Zaatar }), ("مسخن", new[] { Basterma, Chicken }),
        ("عنبه", new[] { Amba }), ("مسبحه", new[] { Hummus }), ("حمص", new[] { Hummus }), ("طحينه", new[] { Tahina }),
        ("سلطه", new[] { Green, Tomato }), ("ثوميه", new[] { Garlic }), ("تومه", new[] { Garlic }), ("مخلل", new[] { Spinach, Amba }),
        ("كولا", new[] { Cola, Tomato }), ("بيبسي", new[] { Cola, 0x1F4FA3u }), ("كانز", new[] { Tomato, Cola }), ("لتر", new[] { Cola, Tomato }),
        ("مياه", new[] { Water, 0x5AAAD6u }), ("عصير", new[] { Orange, Roumy }), ("برتقال", new[] { Orange }), ("شاي", new[] { Liver }), ("قهوه", new[] { Meat }),
        ("وجبه", new[] { Rice }), ("عائلي", new[] { Potato }), ("موفره", new[] { Potato }), ("اقتصادي", new[] { Green }),
        ("صمون", new[] { Bread }), ("عيش", new[] { Bread }), ("خبز", new[] { Bread }), ("فرنساوي", new[] { Bread }),
    };

    private static readonly (string Word, uint[] Layers)[] Sections =
    {
        ("الاكثر", new[] { Tomato, Cheddar, Roumy }), ("اللحوم", new[] { Meat, Green }), ("مشويات", new[] { Chicken, Meat, Tomato }), ("وجبات", new[] { Rice, Chicken, Green }),
        ("اطباق", new[] { Egg, Falafel, Eggplant }), ("معجنات", new[] { Roumy, Mozzarella }), ("ارز", new[] { Rice, Amba }),
        ("مكرون", new[] { Pasta, Tomato }), ("مقبلات", new[] { Hummus, Green, Eggplant }), ("مشروبات", new[] { Water, Orange, Tomato }),
        ("اضافات", new[] { Roumy, Egg }), ("سلطات", new[] { Green, Tomato }), ("ندوتش", new[] { Falafel, Potato }), ("ندويتش", new[] { Falafel, Potato }),
    };

    private static readonly uint[][] Unknown =
    {
        new[] { Potato, Tomato }, new[] { Falafel, Roumy }, new[] { Eggplant, Cheddar }, new[] { Chicken, Green },
        new[] { Tomato, Mozzarella }, new[] { Meat, Amba },
    };

    /// <summary>The layers of one menu item (2 to 4 colours).</summary>
    public static LayerRecipe ForItem(string? name, string? section = null)
    {
        var text = Normalise(name);
        var place = Normalise(section);
        var colors = Match(text, Words);
        if (colors.Count == 0) colors = Match(place, Sections);
        if (colors.Count == 0) colors = Unknown[Hash(text) % Unknown.Length].ToList();
        if (colors.Count == 1) colors.Add(Deeper(colors[0]));
        return new LayerRecipe(colors.Take(4).ToList(), IsBread(text, place));
    }

    /// <summary>The section's own small mark in the category strip.</summary>
    public static LayerRecipe ForSection(string? section)
    {
        var place = Normalise(section);
        var colors = Match(place, Sections, first: true);
        if (colors.Count == 0) colors = Unknown[Hash(place) % Unknown.Length].ToList();
        return new LayerRecipe(colors.Prepend(IsBread("", place) ? Bread : Deeper(colors[0])).Take(4).ToList(), false);
    }

    /// <summary>One colour for an order line: the item's first layer.</summary>
    public static uint FirstLayer(string? name)
    {
        // A pale layer (labneh, dough) would vanish on a white card: the item is known by its next one.
        var colors = ForItem(name).Colors;
        return colors.FirstOrDefault(c => !IsPale(c), colors[0]);
    }

    private static bool IsPale(uint c) => 0.3 * (c >> 16 & 255) + 0.59 * (c >> 8 & 255) + 0.11 * (c & 255) > 215;

    /// <summary>The order drawn as one sandwich: a layer per line, newest at the bottom, at most <paramref name="max"/>.</summary>
    public static LayerRecipe ForOrder(IEnumerable<string> itemNames, int max = 6)
    {
        var colors = new List<uint>();
        foreach (var name in itemNames)
        {
            var color = FirstLayer(name);
            // Two neighbours of one colour would read as one thick layer: the second takes the item's next colour.
            if (colors.Count > 0 && colors[^1] == color) color = ForItem(name).Colors[1];
            if (colors.Count > 0 && colors[^1] == color) color = Deeper(color);
            colors.Add(color);
        }
        return colors.Count == 0 ? LayerRecipe.Empty : new LayerRecipe(colors.TakeLast(max).ToList(), true);
    }

    /// <summary>A drawing that belongs to a place on screen, not to an item.</summary>
    public static LayerRecipe Scene(string name) => name switch
    {
        "signin" => new(new[] { Roumy, Potato, Cheddar, Tomato, Basterma, Eggplant, Falafel, 0x2E7A53u }, false),
        "house" => new(new[] { Potato, Tomato, Falafel }, false),
        // The waiting list's stages, by the word each column opens with: no two alike, so a column is found by its colour.
        _ when name.StartsWith("جديد", StringComparison.Ordinal) => new(new[] { Potato, Cheddar }, false),
        _ when name.StartsWith("جاهز", StringComparison.Ordinal) => new(new[] { 0x9BC24Au, 0x2E7A53u }, false),
        _ when name.StartsWith("في الطريق", StringComparison.Ordinal) => new(new[] { 0x5B9BD5u, 0x0B4F9Cu }, false),
        _ when name.StartsWith("اتسل", StringComparison.Ordinal) => new(new[] { Basterma, Eggplant }, false),
        _ when name.StartsWith("الاستلام", StringComparison.Ordinal) => new(new[] { Tomato, Roumy }, false),
        _ => ForItem(name) with { Bread = false },
    };

    private static bool IsBread(string text, string place) =>
        place.Contains("ندوتش") || place.Contains("ندويتش") || place.Contains("معجنات") || text.Contains("ندوتش") || text.Contains("ندويتش");

    private static List<uint> Match(string text, (string Word, uint[] Layers)[] table, bool first = false)
    {
        var found = new List<(int At, uint[] Layers)>();
        foreach (var (word, layers) in table)
        {
            var at = text.IndexOf(word, StringComparison.Ordinal);
            if (at < 0) continue;
            found.Add((at, layers));
            text = text.Remove(at, word.Length).Insert(at, new string('_', word.Length));   // a word is read once
            if (first) break;
        }
        return found.OrderBy(f => f.At).SelectMany(f => f.Layers).Distinct().ToList();
    }

    /// <summary>One spelling for the letters people type both ways.</summary>
    private static string Normalise(string? text) => string.IsNullOrWhiteSpace(text) ? "" : new string(text.Trim()
        .Where(c => c is not ('\u0640' or (>= '\u064B' and <= '\u0652')))
        .Select(c => c switch { 'أ' or 'إ' or 'آ' => 'ا', 'ة' => 'ه', 'ى' => 'ي', _ => c }).ToArray());

    private static uint Deeper(uint c) => ((uint)((c >> 16 & 255) * 0.86) << 16) | ((uint)((c >> 8 & 255) * 0.80) << 8) | (uint)((c & 255) * 0.74);

    /// <summary>Stable between runs (string.GetHashCode is not), so an item keeps its drawing.</summary>
    internal static int Hash(string text)
    {
        var h = 2166136261u;
        foreach (var c in text) h = (h ^ c) * 16777619u;
        return (int)(h & 0x7FFFFFFF);
    }
}
