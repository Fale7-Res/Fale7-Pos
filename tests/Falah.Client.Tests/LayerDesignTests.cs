using Falah.Client.Design;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Redesign 2026-12-26: an item is drawn as the layers of what is in it. The drawing follows the item's name, never
/// fails on a name nobody foresaw, and stays the same from one run to the next.</summary>
public class LayerDesignTests
{
    [Theory]
    [InlineData("ساندوتش فلافل", 0x6F7F2Cu)]
    [InlineData("سندوتش فلافل", 0x6F7F2Cu)]
    [InlineData("بيض بالبسطرمة", 0xFFCB2Eu)]
    [InlineData("كفتة", 0x6E3420u)]
    [InlineData("كفته", 0x6E3420u)]
    public void The_first_layer_is_the_items_own_ingredient(string name, uint color) =>
        Assert.Equal(color, IngredientPalette.ForItem(name, "ساندوتشات فالح").Colors[0]);

    [Fact]
    public void An_order_line_is_never_marked_with_a_colour_that_vanishes_on_white()
    {
        var labneh = IngredientPalette.ForItem("ساندوتش لبنة", "ساندوتشات فالح");
        Assert.NotEqual(labneh.Colors[0], IngredientPalette.FirstLayer("ساندوتش لبنة"));
        Assert.Contains(IngredientPalette.FirstLayer("ساندوتش لبنة"), labneh.Colors);
    }

    [Fact]
    public void Layers_follow_the_order_of_the_words()
    {
        var layers = IngredientPalette.ForItem("مكس بطاطس وفلافل", "ساندوتشات فالح");
        Assert.Equal(new[] { 0xF6B626u, 0x6F7F2Cu }, layers.Colors);
        Assert.True(layers.Bread);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("صنف جديد خالص")]
    [InlineData("Zinger 2")]
    public void Any_name_gets_two_to_four_layers(string? name)
    {
        var layers = IngredientPalette.ForItem(name);
        Assert.InRange(layers.Colors.Count, 2, 4);
        Assert.Equal(layers.Key, IngredientPalette.ForItem(name).Key);
    }

    [Fact]
    public void Drinks_and_plates_have_no_bread_on_top()
    {
        Assert.False(IngredientPalette.ForItem("كانز", "المشروبات").Bread);
        Assert.False(IngredientPalette.ForItem("كفتة", "مشويات فالح").Bread);
    }

    [Fact]
    public void An_order_adds_a_layer_per_line_and_neighbours_never_share_a_colour()
    {
        var order = IngredientPalette.ForOrder(new[] { "ساندوتش فلافل", "ساندوتش فلافل", "ساندوتش فلافل", "كانز" });
        Assert.Equal(4, order.Colors.Count);
        Assert.All(order.Colors.Zip(order.Colors.Skip(1)), pair => Assert.NotEqual(pair.First, pair.Second));
        Assert.Equal(6, IngredientPalette.ForOrder(Enumerable.Repeat("كانز", 20)).Colors.Count);
        Assert.Empty(IngredientPalette.ForOrder(Array.Empty<string>()).Colors);
    }

    [Fact]
    public void Every_stage_of_the_waiting_list_has_its_own_colours()
    {
        var stages = new[] { "جديد (3)", "جاهز (0)", "في الطريق (1)", "اتسلّم / التسوية والمرتجعات (0)", "الاستلام (2)" };
        Assert.Equal(stages.Length, stages.Select(s => IngredientPalette.Scene(s).Key).Distinct().Count());
    }

    [Fact]
    public void The_picture_starts_as_sky_and_ends_as_the_card()
    {
        var plan = new LayerPlan(new[] { 0xC97B2Eu, 0x6F7F2Cu, 0xFFFFFFu }, new[] { .2, .5, .85 }, "فلافل", 0xFBE3B4, true, true, .05);
        var pixels = LayerPainter.Paint(240, 110, 1, plan);
        Assert.Equal(240 * 110 * 4, pixels.Length);
        Assert.Equal(new byte[] { 0xB4, 0xE3, 0xFB, 255 }, pixels[..4]);                 // BGRA
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, pixels[^4..]);
        Assert.Equal(pixels, LayerPainter.Paint(240, 110, 1, plan));                      // the same item, the same drawing
    }

    [Fact]
    public void Without_a_sky_the_top_is_transparent()
    {
        var pixels = LayerPainter.Paint(200, 100, 1, new LayerPlan(new[] { 0xD8392Bu }, new[] { .6 }, "x", null, false, false, .05));
        Assert.Equal(0, pixels[3]);
        Assert.Equal(255, pixels[^1]);
    }
}
