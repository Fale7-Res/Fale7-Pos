using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>
/// Owner, 2026-12-31 (UI completion pass): every screen readable in the light AND the dark theme. Found on screen: the
/// dashboard's «معلومة» pill was white text on a near-white pill in dark, because several "accent" brushes (Info, Success,
/// BrandPrimary...) turn light in the dark theme while the text on them stays white. These tests read every XAML file of
/// both stations, pair each explicit Foreground with the Background it is drawn on (its own or the nearest ancestor's),
/// resolve both through Styles/Colors.xaml in each theme, and require a readable contrast.
/// </summary>
public class ThemeContrastTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>WCAG's figure for large or bold text - the till's labels are bold and at arm's length; anything under this is
    /// what the owner saw as "can't read it".</summary>
    private const double MinimumContrast = 3.0;

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Falah.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    public static IEnumerable<object[]> Apps() =>
        new[] { new object[] { "Falah.Client.CashierWinUI" }, new object[] { "Falah.Client.CallCenterWinUI" } };

    private static Dictionary<string, string> Palette(string app, string theme)
    {
        var doc = XDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src", app, "Styles", "Colors.xaml")));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "SolidColorBrush"))
        {
            var key = (string?)e.Attribute(X + "Key");
            var color = (string?)e.Attribute("Color");
            if (key is null || color is null || !color.StartsWith('#')) continue;
            var owner = e.Ancestors().Select(a => (string?)a.Attribute(X + "Key")).FirstOrDefault(k => k is "Light" or "Dark");
            if (owner is null || owner == theme) map[key] = color;
        }
        return map;
    }

    private static readonly Regex Key = new(@"\b([A-Z][A-Za-z]*Brush)\b", RegexOptions.Compiled);

    /// <summary>The brush keys an attribute can resolve to, in order: a plain resource gives one; a converter's parameter
    /// («selected|Brush|OtherBrush» or «TrueBrush|FalseBrush») gives the state brushes in its own order.</summary>
    private static List<string> Keys(string value)
    {
        if (value.Contains("TransparentBrush", StringComparison.Ordinal) && !value.Contains('|')) return new();
        return Key.Matches(value).Select(m => m.Groups[1].Value)
            .Where(k => !k.EndsWith("ToBrush", StringComparison.Ordinal) && !k.EndsWith("Converter", StringComparison.Ordinal))
            .ToList();
    }

    private static double Luminance(string hex)
    {
        var h = hex.TrimStart('#');
        if (h.Length == 8) h = h[2..];
        double Channel(int at)
        {
            var c = int.Parse(h.Substring(at, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(0) + 0.7152 * Channel(2) + 0.0722 * Channel(4);
    }

    private static double Contrast(string a, string b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static IEnumerable<string> XamlFiles(string app)
    {
        var src = Path.Combine(Root(), "src", app);
        foreach (var folder in new[] { "Views", "Controls" })
            foreach (var f in Directory.GetFiles(Path.Combine(src, folder), "*.xaml")) yield return f;
        yield return Path.Combine(src, "Styles", "Controls.xaml");
    }

    /// <summary>Styles that paint a background (a card, a panel): an element using one sits on that brush, not on whatever
    /// an outer overlay paints.</summary>
    private static Dictionary<string, string> StyleBackgrounds(string app)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var doc = XDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src", app, "Styles", "Controls.xaml")));
        foreach (var style in doc.Descendants().Where(e => e.Name.LocalName == "Style"))
        {
            var key = (string?)style.Attribute(X + "Key");
            var setter = style.Elements().FirstOrDefault(s => s.Name.LocalName == "Setter" && (string?)s.Attribute("Property") == "Background");
            if (key is not null && setter?.Attribute("Value") is { } value) map[key] = value.Value;
        }
        return map;
    }

    private static readonly Regex BoundProperty = new(@"\{Binding\s+(?:Path=)?([A-Za-z.]+)", RegexOptions.Compiled);

    private static readonly Regex StyleKey =new(@"\{StaticResource\s+([A-Za-z]+)\}", RegexOptions.Compiled);

    private static string? BackgroundOf(XElement e, Dictionary<string, string> styles)
    {
        if ((string?)e.Attribute("Background") is { } own) return own;
        if ((string?)e.Attribute("Style") is { } style && StyleKey.Match(style) is { Success: true } m
            && styles.TryGetValue(m.Groups[1].Value, out var fromStyle)) return fromStyle;
        return null;
    }

    /// <summary>Pairs the reading cannot settle by itself, each checked by eye: the element is shown only in the state whose
    /// background it is readable on.</summary>
    private static readonly HashSet<string> CheckedByHand = new(StringComparer.Ordinal)
    {
        // The plus icon shows only while the item is not in the order (InfoBackgroundBrush); the count only once it is (BrandDeepBrush).
        "ProductCatalogueView.xaml:BrandPrimaryBrush",
        "ProductCatalogueView.xaml:TextOnDarkBrush",
    };

    public static List<string> Failures(string app)
    {
        var failures = new List<string>();
        var palettes = new[] { "Light", "Dark" }.ToDictionary(t => t, t => Palette(app, t));
        var styles = StyleBackgrounds(app);
        foreach (var file in XamlFiles(app))
        {
            var doc = XDocument.Parse(File.ReadAllText(file), LoadOptions.SetLineInfo);
            foreach (var e in doc.Descendants())
            {
                var fg = (string?)e.Attribute("Foreground");
                if (fg is null) continue;
                var bg = e.AncestorsAndSelf().Select(a => BackgroundOf(a, styles)).FirstOrDefault(b => b is not null);
                if (bg is null) continue;
                var fgKeys = Keys(fg);
                var bgKeys = Keys(bg);
                if (fgKeys.Count == 0 || bgKeys.Count == 0) continue;
                // Text and background switched by the SAME property change together (pair them state by state); switched by
                // different properties (late card + attention text) every text colour can meet every background.
                var fgSource = BoundProperty.Match(fg);
                var bgSource = BoundProperty.Match(bg);
                var together = fgSource.Success && bgSource.Success && fgSource.Groups[1].Value == bgSource.Groups[1].Value;
                var pairs = together
                    ? fgKeys.Select((k, i) => (k, bgKeys[Math.Min(i, bgKeys.Count - 1)]))
                    : fgKeys.SelectMany(k => bgKeys.Select(b => (k, b)));
                foreach (var (fgKey, bgKey) in pairs.Distinct())
                {
                    if (bgKey == "TransparentBrush" || CheckedByHand.Contains($"{Path.GetFileName(file)}:{fgKey}")) continue;
                    foreach (var (theme, palette) in palettes)
                    {
                        if (!palette.TryGetValue(fgKey, out var f) || !palette.TryGetValue(bgKey, out var b)) continue;
                        var ratio = Contrast(f, b);
                        if (ratio < MinimumContrast)
                            failures.Add($"{Path.GetFileName(file)}:{((System.Xml.IXmlLineInfo)e).LineNumber} {theme}: {fgKey} {f} on {bgKey} {b} = {ratio:0.0}");
                    }
                }
            }
        }
        return failures;
    }

    /// <summary>The dashboard's severity word sits on a colour chosen in code (SeverityToBrushConverter), which the XAML
    /// reading above cannot follow: it must ask for the pill colours, and every pill colour must carry white text.</summary>
    [Fact]
    public void The_dashboard_severity_word_is_readable_in_both_themes()
    {
        var view = File.ReadAllText(Path.Combine(Root(), "src", "Falah.Client.CashierWinUI", "Views", "OwnerDashboardView.xaml"));
        Assert.Matches(new Regex(@"SeverityToBrushConverter\}, ConverterParameter=pill\}"">\s*<TextBlock Text=""\{Binding SeverityLabel\}"""), view);
        foreach (var theme in new[] { "Light", "Dark" })
        {
            var palette = Palette("Falah.Client.CashierWinUI", theme);
            foreach (var pill in new[] { "DangerPillBrush", "WarningPillBrush", "NeutralPillBrush", "SuccessPillBrush" })
                Assert.True(Contrast(palette["TextOnDarkBrush"], palette[pill]) >= MinimumContrast, $"{theme} {pill}");
        }
    }

    /// <summary>In the dark theme WinUI fills a ticked box, a chosen radio button and the like with SystemAccentColorLight2
    /// and draws the tick in black. Seen on the users screen: a mid grey box with a faint tick, hard to tell from an empty
    /// one. The fill must stand out from a dark card and carry a black tick clearly.</summary>
    [Theory]
    [MemberData(nameof(Apps))]
    public void A_ticked_box_stands_out_in_the_dark_theme(string app)
    {
        var doc = XDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src", app, "Styles", "Colors.xaml")));
        var fill = doc.Descendants().Single(e => e.Name.LocalName == "Color" && (string?)e.Attribute(X + "Key") == "SystemAccentColorLight2").Value.Trim();
        var card = Palette(app, "Dark")["CardBackgroundBrush"];
        Assert.True(Contrast(fill, "#000000") >= 7, $"tick on {fill}");
        Assert.True(Contrast(fill, card) >= 4.5, $"{fill} on card {card}");
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public void Every_explicit_text_colour_is_readable_on_its_background_in_both_themes(string app)
    {
        var failures = Failures(app);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
