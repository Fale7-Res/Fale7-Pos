using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>
/// Owner, 2026-12-27: «خلي الديزاين ابيض واسود» with «حاجات دهبي», the food drawings as they are. Every colour of both
/// stations is black, white or a grey, except gold (the last step of an order, the chosen place, the total, warnings) and
/// red (something wrong). These tests read the XAML itself. The food drawings (Falah.Client.Shared/Design) and the
/// sections' emoji stay in their own colours (owner: «أيقونات الأقسام الايموجي ... سيبها ملونة زي ما هي»).
/// </summary>
public class BlackWhiteGoldTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string Gold = "#D4AF37";

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Falah.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    public static IEnumerable<object[]> Apps() =>
        new[] { new object[] { "Falah.Client.CashierWinUI" }, new object[] { "Falah.Client.CallCenterWinUI" } };

    private static string Read(string app, params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { Root(), "src", app }.Concat(parts).ToArray()));

    /// <summary>Every literal colour in Colors.xaml with its key and theme ("Light", "Dark" or "" for the flat ones).</summary>
    private static List<(string Theme, string Key, string Hex)> Colours(string app)
    {
        var doc = XDocument.Parse(Read(app, "Styles", "Colors.xaml"));
        var list = new List<(string, string, string)>();
        foreach (var e in doc.Descendants())
        {
            var key = (string?)e.Attribute(X + "Key");
            if (key is null) continue;
            var value = e.Name.LocalName switch
            {
                "Color" => e.Value.Trim(),
                "SolidColorBrush" => (string?)e.Attribute("Color"),
                _ => null,
            };
            if (value is null || !value.StartsWith('#')) continue;
            var theme = e.Ancestors().Select(a => (string?)a.Attribute(X + "Key")).FirstOrDefault(k => k is "Light" or "Dark") ?? "";
            list.Add((theme, key, value));
        }
        return list;
    }

    private static (int R, int G, int B) Rgb(string hex)
    {
        var h = hex.TrimStart('#');
        if (h.Length == 8) h = h[2..];
        return (int.Parse(h[..2], NumberStyles.HexNumber), int.Parse(h[2..4], NumberStyles.HexNumber), int.Parse(h[4..], NumberStyles.HexNumber));
    }

    private static bool IsGrey(string hex)
    {
        var (r, g, b) = Rgb(hex);
        return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 6;
    }

    private static double Hue(string hex)
    {
        var (r, g, b) = Rgb(hex);
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        if (d == 0) return -1;
        double h = max == r ? (g - b) / d % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60 + 360) % 360;
    }

    private static bool IsGoldKey(string key) =>
        key.StartsWith("Commit", StringComparison.Ordinal) && key != "CommitTextBrush"
        || key.StartsWith("Warning", StringComparison.Ordinal) || key == "LiveBrush";

    private static bool IsRedKey(string key) => key.StartsWith("Danger", StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(Apps))]
    public void Every_colour_is_black_white_or_grey_except_gold_and_red(string app)
    {
        var colours = Colours(app);
        Assert.True(colours.Count > 100, "Colors.xaml was not read");
        var wrong = colours.Where(c =>
                IsGoldKey(c.Key) ? Hue(c.Hex) is < 38 or > 56
                : IsRedKey(c.Key) ? Hue(c.Hex) is > 12 and < 348
                : !IsGrey(c.Hex))
            .Select(c => $"{c.Theme} {c.Key} {c.Hex}").ToList();
        Assert.True(wrong.Count == 0, "Not black/white/grey, gold or red: " + string.Join(", ", wrong));
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public void The_house_colour_is_black_and_the_gold_is_the_quiet_metal_one(string app)
    {
        var light = Colours(app).Where(c => c.Theme == "Light").ToDictionary(c => c.Key, c => c.Hex);
        foreach (var key in new[] { "BrandPrimaryBrush", "BrandDeepBrush", "CartFooterBrush", "GraphiteBrush", "ShellNavBrush" })
        {
            var (r, g, b) = Rgb(light[key]);
            Assert.True(IsGrey(light[key]) && r + g + b < 3 * 0x30, $"{key} is {light[key]}, not black");
        }
        foreach (var key in new[] { "SurfaceBrush", "CardBackgroundBrush", "ShellBackgroundBrush" })
        {
            var (r, _, _) = Rgb(light[key]);
            Assert.True(IsGrey(light[key]) && r >= 0xF0, $"{key} is {light[key]}, not white");
        }
        foreach (var theme in new[] { "Light", "Dark" })
            Assert.Equal(Gold, Colours(app).Single(c => c.Theme == theme && c.Key == "CommitBrush").Hex, ignoreCase: true);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public void The_chosen_category_and_the_total_are_gold(string app)
    {
        var strip = Read(app, "Views", "CategoryStripView.xaml");
        Assert.Contains("ConverterParameter=CommitBrush|CardBorderBrush", strip);
        Assert.Contains("ConverterParameter=CommitBrush|TextPrimaryBrush", strip);

        var panel = Read(app, "Views", app.Contains("Cashier") ? "CartPanelView.xaml" : "CallCenterOrderPanelView.xaml");
        var total = Regex.Match(panel, "<TextBlock[^>]*Text=\"\\{Binding GrandTotalDisplay\\}\"[^>]*>").Value;
        Assert.Contains("Foreground=\"{ThemeResource CommitBrush}\"", total);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public void Sign_in_has_a_gold_line_under_the_restaurant_name(string app)
    {
        var login = Read(app, "Views", "LoginView.xaml");
        var line = Regex.Match(login, "<Border[^>]*AutomationProperties.AutomationId=\"Login_GoldLine\"[^>]*>").Value;
        Assert.Contains("Background=\"{ThemeResource CommitBrush}\"", line);
        Assert.True(login.IndexOf("فالح أبو العنبه", StringComparison.Ordinal) < login.IndexOf("Login_GoldLine", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public void The_shift_dot_is_gold_when_open_and_grey_when_closed(string app)
    {
        var converters = Read(app, "Converters", "Converters.cs");
        Assert.Contains("Open = new(Color.FromArgb(0xFF, 0xD4, 0xAF, 0x37))", converters);
        Assert.Contains("Closed = new(Color.FromArgb(0xFF, 0x6B, 0x6B, 0x6B))", converters);
    }
}
