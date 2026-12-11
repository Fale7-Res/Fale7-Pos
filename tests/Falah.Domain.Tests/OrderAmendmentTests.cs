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
    public void An_amended_ticket_keeps_changes_inside_the_item_table_after_the_original_items()
    {
        var ticket = new ComposedTicket(PrintRoute.Charcoal, "o1", "د12", new TicketElement[]
        {
            new TicketText("رأس البون", Align: TicketAlign.Center),
            new TicketRow(new[] { new TicketCell("1", 16), new TicketCell("الصنف الأصلي", 58), new TicketCell("—", 26) }, Boxed: true),
            new TicketText("بون تحضير - يُسلَّم للمطعم", Align: TicketAlign.Center),
        });
        var changes = OrderAmendment.Diff(new[] { L("بيبسي", 1, station: null) }, new[] { L("وجبة شيش", 2, station: "Charcoal") });

        var marked = PrintRules.MarkAsAmended(ticket, changes);
        var lines = marked.Lines.ToList();
        var cells = lines.OfType<TicketRow>().SelectMany(row => row.Cells).Select(cell => cell.Text).ToList();
        var originalItem = lines.FindIndex(e => e is TicketRow { Cells: var rowCells } && rowCells.Any(c => c.Text == "الصنف الأصلي"));
        var increase = lines.FindIndex(e => e is TicketRow { Cells: var rowCells } && rowCells.Any(c => c.Text == "زيادة: وجبة شيش"));
        var cancellation = lines.FindIndex(e => e is TicketRow { Cells: var rowCells } && rowCells.Any(c => c.Text == "إلغاء: بيبسي"));

        Assert.True(originalItem >= 0 && increase > originalItem && cancellation > increase);
        Assert.True(lines.FindIndex(e => e is TicketText { Text: "رأس البون", Align: TicketAlign.Center }) < originalItem);
        Assert.Equal("بون تحضير - يُسلَّم للمطعم", Assert.IsType<TicketText>(lines[^1]).Text);
        Assert.DoesNotContain(lines.OfType<TicketRow>(), row => row.Inverted);
        Assert.Contains(lines, e => e is TicketRow { Cells: var rowCells } && rowCells[0].Text == "2" && rowCells[1].Text == "زيادة: وجبة شيش");
        Assert.Contains(lines, e => e is TicketRow { Cells: var rowCells } && rowCells[0].Text == "1" && rowCells[1].Text == "إلغاء: بيبسي");
    }

    private static TicketRow Item(string qty, string name, string variant = "—") =>
        new(new[] { new TicketCell(qty, 16, TicketAlign.Center, true), new TicketCell(name, 58), new TicketCell(variant, 26) }, Boxed: true);

    // An item row says its item (cell 1); a line joined under it says what changed or the note (cell 0).
    private static string Text(TicketRow r) => r.Cells.Count == 1 ? r.Cells[0].Text : r.Cells[1].Text;

    private static TicketRow Note(string text) => new(new[] { new TicketCell(text, 100) }, Boxed: true, Continuation: true);

    // Owner, 2026-12-02: «الإضافات وسط الأصناف مش فوق ولا تحت» - an added or reduced item is marked in its own row, where the
    // order lists it, instead of a second block of rows at the end.
    [Fact]
    public void An_added_or_reduced_item_is_marked_in_its_own_row_in_the_order_of_the_order()
    {
        var ticket = new ComposedTicket(PrintRoute.Grill, "o1", "د12", new TicketElement[]
        {
            new TicketText("رأس البون", Align: TicketAlign.Center),
            Item("1", "شاورما فراخ", "جامبو"),
            Item("2", "بطاطس محمرة", "كبير"),
            Item("1", "كفتة"),
            new TicketText("يُسلَّم للمحطة", Align: TicketAlign.Center),
        });
        var changes = new[]
        {
            new AmendmentChange("بطاطس محمرة", "كبير", null, 1, "Grill"),      // 1 → 2
            new AmendmentChange("شاورما فراخ", "جامبو", null, -1, "Grill"),     // 2 → 1
            new AmendmentChange("بيبسي", null, null, -1, null),                // gone from the order
        };

        var lines = PrintRules.MarkAsAmended(ticket, changes).Lines.ToList();
        var rows = lines.OfType<TicketRow>().ToList();

        // The same items in the same order, each changed one followed by its marker line, the removed one after the last item.
        Assert.Equal(new[] { "شاورما فراخ", "نقص -1", "بطاطس محمرة", "زيادة +1", "كفتة", "إلغاء: بيبسي" }, rows.Select(Text));
        Assert.Equal("2", rows[2].Cells[0].Text);                                          // the quantity is the new total
        Assert.True(rows[0].Cells[1].Bold && rows[2].Cells[1].Bold && !rows[4].Cells[1].Bold);
        Assert.Equal("يُسلَّم للمحطة", Assert.IsType<TicketText>(lines[^1]).Text);
        Assert.DoesNotContain(rows, r => Text(r).StartsWith("زيادة:"));                    // no duplicate block of additions
    }

    // On the driver's paper the item grid is in the middle of the paper: an item taken off the order still belongs in that
    // grid, right after the last item, not at the bottom of the paper below the totals and the notes.
    [Fact]
    public void An_item_taken_off_is_listed_in_the_item_grid_even_when_the_grid_is_not_the_last_thing_on_the_paper()
    {
        var header = new ReceiptHeader("o1", "فالح", "ألذ سندوتش", "المعادي", "د12", new DateTimeOffset(2026, 12, 2, 17, 42, 0, TimeSpan.Zero), "أحمد",
            Falah.Domain.Orders.OrderType.Delivery, null, "عميل", "15 شارع 9", "المعادي");
        var items = new[] { new TicketItem("كفتة", "نص كيلو", 1, Falah.Domain.Common.Money.FromEgp(245), Falah.Domain.Common.Money.FromEgp(245), null, null, null, "Charcoal") };
        var totals = new ReceiptTotals(Falah.Domain.Common.Money.FromEgp(245), Falah.Domain.Common.Money.Zero, Falah.Domain.Common.Money.Zero, null,
            Falah.Domain.Common.Money.Zero, Falah.Domain.Common.Money.Zero, Falah.Domain.Common.Money.FromEgp(245), Falah.Domain.Common.Money.Zero,
            Falah.Domain.Common.Money.Zero, Falah.Domain.Financial.PaymentMethod.Cash);
        var paper = PrintRules.ComposeDriverDispatchTicket(header, items, totals,
            new DeliveryOrderTicketInfo("0100", "الجرس بايظ", Falah.Domain.Common.Money.FromEgp(245), true), "محمود", header.CreatedAtUtc, false);

        var lines = PrintRules.MarkAsAmended(paper, new[] { new AmendmentChange("بيبسي", null, null, -1, null) }).Lines.ToList();
        var cancelled = lines.FindIndex(e => e is TicketRow { Cells.Count: >= 2 } r && r.Cells[1].Text == "إلغاء: بيبسي");
        var kofta = lines.FindIndex(e => e is TicketRow { Cells.Count: >= 3 } r && r.Cells[1].Text == "كفتة - نص كيلو");
        var totalsBand = lines.FindIndex(e => e is TicketRow { Inverted: true, Cells: [var only] } && only.Text == "الحساب");

        Assert.True(kofta >= 0 && cancelled > kofta && cancelled < totalsBand, $"kofta {kofta}, cancelled {cancelled}, totals {totalsBand}");
    }

    [Fact]
    public void The_marked_row_is_the_one_with_the_changed_notes()
    {
        var ticket = new ComposedTicket(PrintRoute.Grill, "o1", "د12", new TicketElement[]
        {
            Item("1", "شاورما فراخ", "جامبو"),
            Note("ملاحظات: بدون بصل"),
            Item("1", "شاورما فراخ", "جامبو"),
            Note("ملاحظات: زيادة طحينة"),
        });
        var changes = new[] { new AmendmentChange("شاورما فراخ", "جامبو", "زيادة طحينة", 1, "Grill") };

        var rows = PrintRules.MarkAsAmended(ticket, changes).Lines.OfType<TicketRow>().ToList();

        // The marker sits under the second shawarma (the one with the tahini note), not the first.
        Assert.Equal(new[] { "شاورما فراخ", "ملاحظات: بدون بصل", "شاورما فراخ", "زيادة +1", "ملاحظات: زيادة طحينة" }, rows.Select(Text));
    }

    [Fact]
    public void A_priced_receipt_row_and_a_cashier_row_are_marked_in_place_too()
    {
        var priced = new TicketRow(new[]
        {
            new TicketCell("2", 10, TicketAlign.Center, true), new TicketCell("بطاطس محمرة", 45), new TicketCell("كبير", 20), new TicketCell("60.00", 25, TicketAlign.End),
        }, Boxed: true);
        var cashier = new TicketRow(new[]
        {
            new TicketCell("1", 16, TicketAlign.Center, true), new TicketCell("كفتة - صمون", 62, Bold: true), new TicketCell("245.00", 22, TicketAlign.End),
        }, Boxed: true);
        var ticket = new ComposedTicket(PrintRoute.Receipt, "o1", "#7", new TicketElement[] { priced, cashier });
        var changes = new[]
        {
            new AmendmentChange("بطاطس محمرة", "كبير", null, 1, null),
            new AmendmentChange("كفتة", "صمون", null, 1, null),
        };

        var rows = PrintRules.MarkAsAmended(ticket, changes).Lines.OfType<TicketRow>().ToList();

        Assert.Equal(new[] { "بطاطس محمرة", "زيادة +1", "كفتة - صمون", "زيادة +1" }, rows.Select(Text));
    }

    // Owner, 2026-12-11: «الزيادة بتطبع هي بس بملاحظاتها» - an edit that only adds prints the additions alone; «لما يتلغي حاجه
    // يتطبع الاوردر المعدل بدون ما يكتب ايه ملغي» - an edit that takes anything off prints the whole edited order.
    [Fact]
    public void Only_an_edit_that_adds_and_takes_nothing_off_is_an_additions_paper()
    {
        var added = new AmendmentChange("كفتة", null, null, 1, "Charcoal");
        var reduced = new AmendmentChange("بيبسي", null, null, -1, null);

        Assert.True(OrderAmendment.OnlyAdditions(new[] { added }));
        Assert.False(OrderAmendment.OnlyAdditions(new[] { added, reduced }));
        Assert.False(OrderAmendment.OnlyAdditions(new[] { reduced }));
        Assert.False(OrderAmendment.OnlyAdditions(Array.Empty<AmendmentChange>()));
    }

    [Fact]
    public void An_edit_paper_says_what_it_is_at_the_top_of_every_piece_and_nothing_more()
    {
        var ticket = new ComposedTicket(PrintRoute.Receipt, "o1", "د12", new TicketElement[]
        {
            new TicketText("رأس البون", Align: TicketAlign.Center), Item("1", "كفتة"), new TicketCut(),
            new TicketText("رأس البون", Align: TicketAlign.Center), Item("1", "كفتة"),
        });

        var additions = PrintRules.MarkAsEditPaper(ticket, additionsOnly: true).Lines.ToList();
        var edited = PrintRules.MarkAsEditPaper(ticket, additionsOnly: false).Lines.ToList();

        Assert.Equal("زيادة على الأوردر", Assert.IsType<TicketText>(additions[0]).Text);
        Assert.Equal("زيادة على الأوردر", Assert.IsType<TicketText>(additions[additions.FindIndex(e => e is TicketCut) + 1]).Text);
        Assert.Equal("الأوردر بعد التعديل", Assert.IsType<TicketText>(edited[0]).Text);
        // The item rows are the paper's own, untouched: no «زيادة +n», «نقص» or «إلغاء» line is added.
        Assert.Equal(new[] { "كفتة", "كفتة" }, edited.OfType<TicketRow>().Select(Text));
        Assert.Equal(new[] { "كفتة", "كفتة" }, additions.OfType<TicketRow>().Select(Text));
    }
}
