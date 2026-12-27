using System.Xml.Linq;
using Falah.Client.Design;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-27: the section tabs carry their icons again (as before the redesign), and a card with no photo
/// shows a drawing of the kind of thing it is - a sandwich, a rolled bread, a plate, a skewer or a drink - instead of the
/// coloured stripes.</summary>
public sealed class FoodPictureTests
{
    [Theory]
    [InlineData("كولا", "المشروبات", FoodKind.Drink)]
    [InlineData("عصير برتقال", "", FoodKind.Drink)]
    [InlineData("مياه صغيرة", null, FoodKind.Drink)]
    [InlineData("كفتة مشوية", "مشويات فالح", FoodKind.Skewer)]
    [InlineData("شيش طاووق", "", FoodKind.Skewer)]
    [InlineData("فول بالزيت الحار", "أطباق فالح", FoodKind.Plate)]
    [InlineData("وجبة فراخ", "وجبات فالح", FoodKind.Plate)]
    [InlineData("طبق مكرونة", "", FoodKind.Plate)]
    [InlineData("شاورما فراخ", "ساندوتشات فالح", FoodKind.Wrap)]
    [InlineData("ساندوتش كبدة", "ساندوتشات اللحوم", FoodKind.Sandwich)]
    [InlineData("سجق بلدي", "ساندوتشات اللحوم", FoodKind.Sandwich)]
    [InlineData("صنف جديد خالص", null, FoodKind.Sandwich)]
    [InlineData(null, null, FoodKind.Sandwich)]
    public void The_card_draws_the_kind_of_thing_the_item_is(string? name, string? section, FoodKind kind) =>
        Assert.Equal(kind, FoodKinds.Of(name, section));

    [Fact]
    public void The_items_own_words_win_over_its_section()
    {
        // A drink sold in the «الأكثر مبيعًا» section is still a drink; a sandwich in a «وجبات» section is still a sandwich.
        Assert.Equal(FoodKind.Drink, FoodKinds.Of("بيبسي كانز", "الأكثر مبيعًا"));
        Assert.Equal(FoodKind.Sandwich, FoodKinds.Of("ساندوتش فلافل", "وجبات فالح"));
    }

    [Theory]
    [InlineData("Falah.Client.CashierWinUI")]
    [InlineData("Falah.Client.CallCenterWinUI")]
    public void Each_section_tab_shows_its_own_icon(string app)
    {
        var xaml = File.ReadAllText(Source(app, "Views", "CategoryStripView.xaml"));
        var template = xaml[xaml.IndexOf("<GridView.ItemTemplate>", StringComparison.Ordinal)..];
        Assert.Contains("{Binding Category.Icon}", template);
        Assert.DoesNotContain("LayersView", template);
    }

    [Theory]
    [InlineData("Falah.Client.CashierWinUI")]
    [InlineData("Falah.Client.CallCenterWinUI")]
    public void A_card_without_a_photo_shows_the_food_drawing(string app)
    {
        var doc = XDocument.Load(Source(app, "Views", "ProductCatalogueView.xaml"));
        var food = doc.Descendants().Where(e => e.Name.LocalName == "FoodView").ToList();
        Assert.Single(food);
        Assert.Equal("{Binding Food}", (string?)food[0].Attribute("Picture"));
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName == "LayersView" && (string?)e.Attribute("Recipe") == "{Binding Layers}");
    }

    private static string Source(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Falah.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName, "src" }.Concat(parts).ToArray());
    }
}
