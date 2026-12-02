using Falah.Domain.Common;
using Falah.Domain.Financial;
using Falah.Domain.Orders;
using Falah.Domain.Printing;
using Xunit;

namespace Falah.Domain.Tests;

/// <summary>Paper redesign spec 2026-11-17, Amendment 1 (owner): black section bands, ruled item
/// grids with notes inside their item, and the menu QR on the call-center copy only.</summary>
public class DesignAmendmentTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 17, 42, 0, TimeSpan.Zero);

    private static ReceiptHeader Header(OrderType type = OrderType.Takeaway) =>
        new("ord-1", "فالح أبو العنبه", "ألذ سندوتش", "المعادي", "#0286", Now, "أحمد", type, null,
            type == OrderType.Delivery ? "عميل" : null, type == OrderType.Delivery ? "15 شارع 9" : null, type == OrderType.Delivery ? "المعادي" : null,
            MenuUrl: "https://example.test/menu");

    private static readonly TicketItem[] Items =
    {
        new("كفتة", "نص كيلو", 1, Money.FromEgp(245), Money.FromEgp(245), "حار", null, null, "Charcoal"),
        new("بيبسي", null, 2, Money.FromEgp(20), Money.FromEgp(40), null, null, null, null),
    };

    private static readonly ReceiptTotals Totals = new(Money.FromEgp(285), Money.Zero, Money.Zero, null, Money.Zero, Money.Zero,
        Money.FromEgp(285), Money.FromEgp(300), Money.FromEgp(15), PaymentMethod.Cash);

    private static bool IsBand(TicketElement e, string title) =>
        e is TicketRow { Inverted: true, Cells: [var only] } && only.Text == title;

    private static void AssertBoxedItemGrid(ComposedTicket t)
    {
        // Owner, 2026-11-28: the quantity is the first column now; the item is wherever its column is.
        var header = t.Lines.OfType<TicketRow>().Single(r => r.Cells.Count >= 3 && r.Cells.Any(c => c.Text == "الصنف"));
        Assert.True(header.Boxed);
        var kofta = t.Lines.OfType<TicketRow>().Single(r => r.Cells.Count >= 3 && r.Cells.Any(c => c.Text.StartsWith("كفتة")));
        Assert.True(kofta.Boxed);
        var index = t.Lines.ToList().IndexOf(kofta);
        var note = Assert.IsType<TicketRow>(t.Lines[index + 1]);
        Assert.True(note.Boxed && note.Continuation, "the item's note sits inside the grid, joined to its item");
        Assert.Contains("حار", note.Cells.Single().Text);
    }

    [Fact]
    public void Neither_the_takeaway_receipt_nor_the_order_taking_copy_carries_the_menu_qr()
    {
        // Amendment 2 moved the QR from the call-center copy to the driver's paper (DeliveryPapersTests).
        Assert.Empty(PrintRules.ComposeReceiptTicket(PrintRoute.Receipt, Header(), Items, Totals).Lines.OfType<TicketQr>());
        Assert.Empty(PrintRules.ComposeReceiptTicket(PrintRoute.CallCenter, Header(OrderType.Delivery), Items, Totals).Lines.OfType<TicketQr>());
    }

    [Fact]
    public void Papers_title_their_sections_on_black_bands_and_rule_their_items()
    {
        var receipt = PrintRules.ComposeReceiptTicket(PrintRoute.Receipt, Header(), Items, Totals);
        Assert.Contains(receipt.Lines, e => IsBand(e, "الأصناف"));
        Assert.Contains(receipt.Lines, e => IsBand(e, "الحساب"));
        AssertBoxedItemGrid(receipt);

        // The order-taking copy has items but no money (Amendment 2): an items band, no totals band.
        var callCenter = PrintRules.ComposeReceiptTicket(PrintRoute.CallCenter, Header(OrderType.Delivery), Items, Totals);
        Assert.Contains(callCenter.Lines, e => IsBand(e, "الأصناف"));
        Assert.DoesNotContain(callCenter.Lines, e => IsBand(e, "الحساب"));
        AssertBoxedItemGrid(callCenter);
    }

    [Fact]
    public void Kitchen_item_tables_are_ruled_grids() =>
        AssertBoxedItemGrid(PrintRules.ComposeKitchenTicket(PrintRoute.Charcoal, "فالح أبو العنبه", "o", "#0286", OrderType.Takeaway, Items, Now));

    // Owner, 2026-12-02: the address is ONE line on every paper - the delivery service first, then the area and the rest - instead of
    // «خدمة التوصيل» / «المنطقة» / «العنوان» on separate lines.
    private static void AssertOneAddressLine(ComposedTicket paper, string expected)
    {
        var texts = paper.Lines.OfType<TicketText>().Select(t => t.Text).ToList();
        Assert.Equal(expected, Assert.Single(texts, t => t.StartsWith("العنوان")));
        Assert.DoesNotContain(texts, t => t.StartsWith("المنطقة") || t.StartsWith("خدمة التوصيل"));
    }

    [Fact]
    public void The_call_center_paper_has_one_address_line_with_the_service_first()
    {
        var header = Header(OrderType.Delivery) with { DeliveryServiceName = "خدمة المطعم" };

        AssertOneAddressLine(PrintRules.ComposeReceiptTicket(PrintRoute.CallCenter, header, Items, Totals), "العنوان: خدمة المطعم - المعادي، 15 شارع 9");
    }

    [Fact]
    public void The_driver_paper_has_one_address_line_with_the_service_first()
    {
        var header = Header(OrderType.Delivery) with { DeliveryServiceName = "خدمة المطعم" };

        AssertOneAddressLine(PrintRules.ComposeDriverDispatchTicket(header, Items, Totals, new DeliveryOrderTicketInfo("0100", null, Money.FromEgp(285), true),
            "محمود", Now, false), "العنوان: خدمة المطعم - المعادي، 15 شارع 9");
    }

    [Fact]
    public void A_delivery_customer_receipt_has_one_address_line_and_a_paper_without_a_service_needs_none()
    {
        AssertOneAddressLine(PrintRules.ComposeReceiptTicket(PrintRoute.Receipt, Header(OrderType.Delivery), Items, Totals), "العنوان: المعادي، 15 شارع 9");
    }

    [Fact]
    public void Slip_sections_open_on_black_bands()
    {
        var statement = PrintRules.ComposeShiftCloseStatement(new ShiftCloseStatement(
            ShiftCloseStatement.KindName, 1, "فالح أبو العنبه", null, "shift-abcdef123456", "123456", "مسائية", new DateOnly(2026, 11, 17),
            Now.AddHours(-8), Now, "أحمد", "منى", null,
            new ShiftStatementSales(3, 60_000, 0, 0, 0, 60_000, 0, 60_000, 40_000, 20_000, 0, 0, 0, 0, 60_000, 1),
            Array.Empty<ShiftStatementExpense>(),
            new ShiftStatementCash(50_000, 40_000, 0, 0, 0, 0, 0, 90_000, 90_000, 0, 90_000, "الخزينة الرئيسية"),
            null, Array.Empty<string>()));
        foreach (var title in new[] { "ملخص المبيعات", "طرق الدفع والتحصيل", "حساب الإيراد والتسليم", "التسليم" })
            Assert.Contains(statement.Lines, e => IsBand(e, title));
    }

    [Fact]
    public void Prep_tickets_show_a_drawn_order_type_icon_and_keep_the_text_label()
    {
        var header = Header(OrderType.Delivery) with
        {
            DeliveryArea = "المعادي", DeliveryAddress = "شارع 9",
        };
        var delivery = PrintRules.ComposeReceiptTicket(PrintRoute.CallCenter, header, Array.Empty<TicketItem>(), Totals);
        var pickup = PrintRules.ComposeReceiptTicket(PrintRoute.CallCenter, header with { OrderType = OrderType.Pickup }, Array.Empty<TicketItem>(), Totals);

        Assert.Contains(delivery.Lines.OfType<TicketOrderIcon>(), icon => icon.Kind == TicketOrderIconKind.Delivery);
        Assert.Contains(pickup.Lines.OfType<TicketOrderIcon>(), icon => icon.Kind == TicketOrderIconKind.Pickup);
        Assert.Contains(delivery.Lines, element => element is TicketRow row && row.Cells.Any(cell => cell.Text.Contains("دليفري")));
        Assert.Contains(pickup.Lines, element => element is TicketRow row && row.Cells.Any(cell => cell.Text.Contains("استلام من المطعم")));
        Assert.Contains(delivery.Lines.OfType<TicketText>(), line => line.Text.Contains("العنوان: المعادي، شارع 9"));
    }
}
