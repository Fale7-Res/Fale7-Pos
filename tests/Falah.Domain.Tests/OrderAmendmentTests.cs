namespace Falah.Domain.Tests;

using Falah.Domain.Orders;
using Falah.Domain.Printing;
using Xunit;

/// <summary>Owner, restaurant trial 2026-11-27: a delivery order edited before it leaves keeps its number, is marked
/// «معدّل», and the kitchen is told exactly what was added and what was taken off.</summary>
public class OrderAmendmentTests
{
    private static AmendmentLine L(string name, int qty, string? variant = null, string? station = "Grill", string? notes = null) =>
        new(name, variant, notes, qty, station);

    [Fact]
    public void Added_and_removed_lines_are_told_apart_and_unchanged_ones_are_left_out()
    {
        var before = new[] { L("كفتة", 1, "صمون", "Charcoal"), L("بيبسي", 1, station: null) };
        var after = new[] { L("كفتة", 1, "صمون", "Charcoal"), L("وجبة شيش", 1, station: "Charcoal") };

        var changes = OrderAmendment.Diff(before, after);

        Assert.Equal(2, changes.Count);
        Assert.Contains(changes, c => c.ProductName == "وجبة شيش" && c.QuantityDelta == 1);
        Assert.Contains(changes, c => c.ProductName == "بيبسي" && c.QuantityDelta == -1);
    }

    [Fact]
    public void A_quantity_change_is_the_difference_and_a_size_is_its_own_line()
    {
        var before = new[] { L("كفتة", 2, "صمون"), L("فلافل", 1, "صمون") };
        var after = new[] { L("كفتة", 3, "صمون"), L("فلافل", 1, "فرنساوي") };

        var changes = OrderAmendment.Diff(before, after);

        Assert.Contains(changes, c => c.ProductName == "كفتة" && c.QuantityDelta == 1);
        Assert.Contains(changes, c => c.ProductName == "فلافل" && c.VariantName == "فرنساوي" && c.QuantityDelta == 1);
        Assert.Contains(changes, c => c.ProductName == "فلافل" && c.VariantName == "صمون" && c.QuantityDelta == -1);
    }

    [Fact]
    public void The_same_item_split_over_two_lines_counts_as_one()
    {
        var changes = OrderAmendment.Diff(new[] { L("كفتة", 1), L("كفتة", 1) }, new[] { L("كفتة", 2) });
        Assert.Empty(changes);
    }

    [Fact]
    public void Each_kitchen_is_told_only_its_own_changes()
    {
        var changes = OrderAmendment.Diff(
            new[] { L("كفتة", 1, station: "Charcoal"), L("بطاطس", 1, station: "Grill") },
            new[] { L("كفتة", 2, station: "Charcoal") });

        Assert.Equal(new[] { "كفتة" }, OrderAmendment.ForStation(changes, "Charcoal").Select(c => c.ProductName));
        Assert.Equal(new[] { "بطاطس" }, OrderAmendment.ForStation(changes, "Grill").Select(c => c.ProductName));
        Assert.Equal(2, OrderAmendment.ForStation(changes, null).Count);   // the station's own copy: everything
    }

    [Fact]
    public void An_amended_ticket_opens_with_the_banner_and_what_changed()
    {
        var ticket = new ComposedTicket(PrintRoute.Charcoal, "o1", "د12", new TicketElement[] { new TicketText("صنف") });
        var changes = OrderAmendment.Diff(new[] { L("بيبسي", 1, station: null) }, new[] { L("وجبة شيش", 2, station: "Charcoal") });

        var marked = PrintRules.MarkAsAmended(ticket, changes);
        var texts = marked.Lines.OfType<TicketText>().Select(t => t.Text).ToList();

        Assert.Equal("د12 — معدّل", texts[0]);
        Assert.Contains(texts, t => t.Contains("زيادة") && t.Contains("2") && t.Contains("وجبة شيش"));
        Assert.Contains(texts, t => t.Contains("إلغاء") && t.Contains("بيبسي"));
        Assert.Equal("صنف", texts[^1]);   // the order itself follows
    }
}
