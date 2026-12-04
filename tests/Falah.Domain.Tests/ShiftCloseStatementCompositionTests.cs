using Falah.Domain.Printing;
using Xunit;

namespace Falah.Domain.Tests;

/// <summary>UI-REQ-002: the closing statement's paper - sections, a shift crossing Cairo midnight,
/// drawer versus other-account expenses, the cashier's fresh 1,000 EGP float excluded from the paper,
/// the difference wording, and the recomputed banner.</summary>
public class ShiftCloseStatementCompositionTests
{
    private static ShiftCloseStatement Statement(DateTimeOffset opened, DateTimeOffset closed, long difference = 0,
        IReadOnlyList<string>? outstanding = null) => new(
        ShiftCloseStatement.KindName, 1, "فالح", null, "shift-abcdef123456", "123456", "مسائية", new DateOnly(2026, 11, 7),
        opened, closed, "أحمد", "منى", difference != 0 ? "المدير" : null,
        new ShiftStatementSales(3, 65_000, 0, 0, 0, 60_000, 5_000, 55_000, 40_000, 20_000, 0, 0, 0, 0, 55_000, 1),
        new[]
        {
            new ShiftStatementExpense("مستلزمات تشغيل", "ثلج", 3_000, true, "درج الكاشير", "أحمد", opened.AddHours(1)),
            new ShiftStatementExpense("صيانة سريعة", "ثلاجة", 5_000, false, "الخزينة الرئيسية", "المدير", opened.AddHours(2)),
        },
        new ShiftStatementCash(50_000, 40_000, 0, 0, 3_000, 0, 0, 87_000, 87_000 + difference, difference, 87_000 + difference, "الخزينة الرئيسية"),
        difference != 0 ? "عد مرة أخرى" : null,
        outstanding ?? Array.Empty<string>());

    private static List<string> Text(ComposedTicket ticket) =>
        ticket.Lines.SelectMany(l => l switch
        {
            TicketText t => new[] { t.Text },
            TicketRow r => r.Cells.Select(c => c.Text).ToArray(),
            _ => Array.Empty<string>(),
        }).ToList();

    [Fact]
    public void A_shift_crossing_cairo_midnight_shows_both_full_dates_and_its_own_business_day()
    {
        // 21:00 Cairo on 7 Nov -> 02:00 Cairo on 8 Nov (Cairo is UTC+2 in November).
        var text = Text(PrintRules.ComposeShiftCloseStatement(Statement(
            new DateTimeOffset(2026, 11, 7, 19, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 8, 0, 0, 0, TimeSpan.Zero))));
        Assert.Contains(text, t => t.Contains("07-11-2026") && t.Contains("09:00"));
        Assert.Contains(text, t => t.Contains("08-11-2026") && t.Contains("02:00"));
        Assert.Contains(text, t => t.Contains("07-11-2026") && !t.Contains(":"));   // business day: the day it opened in
    }

    [Fact]
    public void Every_section_is_present_and_only_drawer_expenses_enter_the_cash_count()
    {
        var text = Text(PrintRules.ComposeShiftCloseStatement(Statement(DateTimeOffset.UtcNow.AddHours(-8), DateTimeOffset.UtcNow,
            outstanding: new[] { "تحويلات إلكترونية بانتظار التأكيد: 1 (#0131)" })));
        foreach (var heading in new[] { "ملخص المبيعات", "طرق الدفع والتحصيل", "المصروفات", "حساب الإيراد والتسليم", "التسليم", "بنود مفتوحة عند التسليم" })
            Assert.Contains(heading, text);
        Assert.Contains("الإيراد", text);
        Assert.Contains("400 ج", text); // cash drawer receipts; sales net value is reported separately above.
        Assert.DoesNotContain(text, t => t.Contains("الفكة") || t.Contains("رصيد الافتتاح"));
        Assert.Contains("المطلوب تسليمه", text);
        Assert.Contains("370 ج", text); // 870 EGP expected less the 500 EGP opening float.
        Assert.Contains("نقد مبيعات دخل الدرج", text);
        Assert.Contains(text, t => t.Contains("ثلج - من الدرج"));
        Assert.Contains(text, t => t.Contains("ثلاجة - من الخزينة الرئيسية"));
        Assert.Contains("مصروفات من الدرج", text);
        Assert.Contains("مصروفات من حسابات أخرى", text);
        Assert.Contains("طلبات ملغاة (خارج المبيعات)", text);
        Assert.Contains("أغلقها", text);                                  // closer differs from the cashier
        Assert.Contains("- تحويلات إلكترونية بانتظار التأكيد: 1 (#0131)", text);
        Assert.Contains("الفرق - مطابق", text);
        Assert.Contains("تسليم الكاشير", text);
        Assert.Contains("استلام المسؤول", text);
        Assert.DoesNotContain(text, t => t.Contains("محسوبة من السجلات الحالية"));
    }

    /// <summary>Owner, 2026-12-02: a second, short paper goes with the money - who, the expenses, the revenue and the
    /// handover, the open items and the signatures - while the full statement stays the record. Same figures, same
    /// wording, nothing recomputed: it is the same statement with the sales summary and the payment methods left out.</summary>
    [Fact]
    public void The_short_handover_paper_keeps_who_expenses_revenue_handover_open_items_and_signatures_but_not_the_sales_summary()
    {
        var statement = Statement(DateTimeOffset.UtcNow.AddHours(-8), DateTimeOffset.UtcNow, difference: -1_000,
            outstanding: new[] { "تحويلات إلكترونية بانتظار التأكيد: 1 (#0131)" });
        var full = Text(PrintRules.ComposeShiftCloseStatement(statement));
        var ticket = PrintRules.ComposeShiftHandoverPaper(statement);
        var text = Text(ticket);

        Assert.Equal(PrintRoute.Receipt, ticket.Route);
        Assert.Equal(PrintRules.ShiftHandoverLabel, ticket.OrderNumber);
        Assert.Equal(statement.ShiftReference, ticket.OrderId);
        Assert.Contains("تسليم وردية", text);
        Assert.DoesNotContain("إغلاق وتسليم وردية", text);

        foreach (var kept in new[] { "رقم الوردية", "الوردية", "الكاشير", "المصروفات", "مصروفات من الدرج", "حساب الإيراد والتسليم", "الإيراد",
                     "المطلوب تسليمه", "المعدود فعليًا", "الفرق - عجز", "التسليم", "المسلّم إلى الخزينة الرئيسية", "بنود مفتوحة عند التسليم",
                     "تسليم الكاشير", "استلام المسؤول", "اعتمد الفرق" })
            Assert.Contains(kept, text);
        Assert.Contains(text, t => t.Contains("سبب الفرق: عد مرة أخرى"));
        Assert.Contains("- تحويلات إلكترونية بانتظار التأكيد: 1 (#0131)", text);
        Assert.Contains(text, t => t.Contains("ثلج - من الدرج"));

        foreach (var left in new[] { "ملخص المبيعات", "طرق الدفع والتحصيل", "عدد الطلبات", "صافي المبيعات", "المحصّل فعليًا", "نقدًا" })
            Assert.DoesNotContain(left, text);

        // The handover block is the full paper's block, line for line: same words, same figures.
        var fromRevenue = full.Skip(full.IndexOf("حساب الإيراد والتسليم")).ToList();
        Assert.Equal(fromRevenue, text.Skip(text.IndexOf("حساب الإيراد والتسليم")).ToList());
    }

    [Fact]
    public void The_short_handover_paper_of_a_recomputed_statement_says_it_was_recomputed()
    {
        var text = Text(PrintRules.ComposeShiftHandoverPaper(Statement(DateTimeOffset.UtcNow.AddHours(-8), DateTimeOffset.UtcNow), recomputed: true));
        Assert.Contains(text, t => t.Contains("محسوبة من السجلات الحالية"));
    }

    [Fact]
    public void A_shortage_says_so_with_its_reason_and_approver_and_a_recomputed_paper_says_it_was_recomputed()
    {
        var text = Text(PrintRules.ComposeShiftCloseStatement(Statement(DateTimeOffset.UtcNow.AddHours(-8), DateTimeOffset.UtcNow, difference: -1_000), recomputed: true));
        Assert.Contains("الفرق - عجز", text);
        Assert.Contains("10 ج", text);
        Assert.Contains(text, t => t.Contains("سبب الفرق: عد مرة أخرى"));
        Assert.Contains("اعتمد الفرق", text);
        Assert.Contains(text, t => t.Contains("محسوبة من السجلات الحالية"));
    }

    /// <summary>Driver cash/payouts remain separated, while the standard opening float is not repeated in the
    /// revenue, expected, counted or handover figures printed on the redesigned statement.</summary>
    [Fact]
    public void The_handover_paper_states_driver_cash_the_inherited_and_retained_float_and_the_receiver()
    {
        var v1 = Statement(DateTimeOffset.UtcNow.AddHours(-8), DateTimeOffset.UtcNow);
        var v1Text = Text(PrintRules.ComposeShiftCloseStatement(v1));
        Assert.DoesNotContain(v1Text, t => t.Contains("الفكة") || t.Contains("رصيد الافتتاح") || t.Contains("عهدة متروكة"));

        var v2 = v1 with
        {
            SchemaVersion = ShiftCloseStatement.CurrentSchemaVersion,
            Cash = v1.Cash with
            {
                OpeningPiastres = 100_000, ExpectedPiastres = 163_000, CountedPiastres = 163_000,
                HandedOverPiastres = 163_000, InheritedFloatPiastres = 100_000, CashInPiastres = 1_000,
                DriverCashPiastres = 27_500, DriverPayoutsPiastres = 2_500,
                RetainedFloatPiastres = 0, HandoverReceiverName = "المدير",
            },
        };
        var text = Text(PrintRules.ComposeShiftCloseStatement(v2));
        Assert.DoesNotContain(text, t => t.Contains("الفكة") || t.Contains("رصيد الافتتاح") || t.Contains("عهدة متروكة"));
        Assert.Contains("إضافات نقدية أخرى", text);
        Assert.Contains("تسويات السائقين المستلمة في الوردية", text);
        Assert.Contains("275 ج", text); // driver settlements received in this cashier's shift only.
        Assert.Contains("صرف أجر توصيل للسائقين", text);
        Assert.Contains("الإيراد", text);
        Assert.Contains("685 ج", text); // 400 cash + 275 driver + 10 other cash-in.
        Assert.Contains("المطلوب تسليمه", text);
        Assert.Contains("630 ج", text); // expected and counted minus the 1,000 EGP opening float.
        Assert.Contains("المسلّم إلى الخزينة الرئيسية", text);
        Assert.Contains("المستلم", text);
        Assert.Contains("المدير", text);
    }

    [Fact]
    public void A_drivers_daily_totals_count_his_fee_only_on_delivered_orders_and_state_the_net()
    {
        static Falah.Domain.Delivery.DriverStatementOrder Row(string status, long fee, long collected, bool cancelled = false) => new(
            $"o-{Guid.NewGuid():N}", "#1", DateTimeOffset.UtcNow, null, null, null, "cash", status,
            10_000, fee, 10_000 + fee, 0, 0, cancelled ? 0 : 10_000 + fee, collected, false, null, cancelled);

        var totals = Falah.Domain.Delivery.DriverStatementRules.Totals(new[]
        {
            Row("Delivered", 2_000, 12_000),
            Row("Delivered", 3_000, 13_000),
            Row("Failed", 1_500, 0, cancelled: true),
            Row("Returned", 2_500, 0),
        });
        Assert.Equal(5_000, totals.DriverFeesEarnedPiastres);
        Assert.Equal(25_000 - 5_000, totals.NetAfterFeesPiastres);

        var paper = Text(PrintRules.ComposeDriverStatement("فالح", null, "سائق", new DateOnly(2026, 11, 12), null,
            Array.Empty<Falah.Domain.Delivery.DriverStatementOrder>(), totals, detailed: false, "المدير", DateTimeOffset.UtcNow));
        Assert.Contains("أجر التوصيل المستحق للسائق", paper);
        Assert.Contains("50 ج", paper);
        Assert.Contains("صافي على السائق بعد أجره", paper);
        Assert.Contains("200 ج", paper);
    }
}
