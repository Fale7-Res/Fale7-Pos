namespace Falah.Server.IntegrationTests;

using System.Net.Http.Json;
using Falah.Application.Approvals;
using Falah.Application.Expenses;
using Falah.Application.Orders;
using Falah.Application.Printing;
using Falah.Application.Reports;
using Falah.Application.Shifts;
using Falah.Domain.Printing;
using Falah.Infrastructure.Reports;
using Falah.Infrastructure.Shifts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// UI-REQ-002: one seeded shift end to end - float, cash/card/InstaPay(pending)/wallet sales, a cash
/// refund, a drawer expense and a main-treasury expense, a counted shortage with a reason, the close,
/// a confirmation that happens AFTER the close, a reprint and a retried close. The statement the close
/// froze must agree with the shift report and the persisted shift row, list what was still open, and
/// never change, duplicate or move money afterwards.
/// </summary>
public class ShiftCloseStatementTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private string _managerId = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        _managerId = await _factory.SeedUserAsync("المدير", "manager", "all");
        await _factory.SeedOpenBusinessDayWithFundedMainAsync();
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private async Task<CheckoutOrderResult> SellAsync(string shiftId, long price, string method)
    {
        var productId = await _factory.SeedProductAsync(price);
        var response = await _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _managerId, ShiftId: shiftId,
            OrderType: "takeaway", PaymentMethod: method,
            Items: new[] { new CheckoutItemRequest(productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0,
            CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: price, SplitPayments: null, WalletProvider: method == "wallet" ? "vodafone_cash" : null,
            TableNumber: null, CustomerName: null, CustomerPhone: null, DeliveryAddress: null, DeliveryArea: null, BusinessDayId: null));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
    }

    private async Task<List<string>> TicketTextAsync(string jobId)
    {
        var ticket = await (await _client.GetAsync($"/api/print-jobs/{jobId}/ticket")).Content.ReadFromJsonAsync<ComposedTicketDto>();
        return ticket!.Lines.SelectMany(TicketDtoText.Of).Where(t => t is not null).Select(t => t!).ToList();
    }

    private static async Task Ok(Task<HttpResponseMessage> call)
    {
        var r = await call;
        Assert.True(r.IsSuccessStatusCode, $"{r.RequestMessage?.RequestUri?.AbsolutePath} -> {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
    }

    private Task<int> CountAsync(Func<Falah.Infrastructure.Persistence.FalahDbContext, Task<int>> q) => _factory.QueryAsync(q);

    [Fact]
    public async Task The_close_freezes_a_statement_that_reconciles_and_never_changes_or_duplicates()
    {
        // ---- the shift ----
        var shiftId = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _managerId, 50_000)))
            .Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;

        var cash = await SellAsync(shiftId, 20_000, "cash");
        await SellAsync(shiftId, 15_000, "card");
        var pending = await SellAsync(shiftId, 12_000, "instapay");          // left unconfirmed at close
        var wallet = await SellAsync(shiftId, 8_000, "wallet");
        await Ok(_client.PostAsJsonAsync("/api/orders/confirm-electronic-payment",
            new ConfirmElectronicPaymentRequest(wallet.OrderId, _managerId)));

        var refund = await _client.PostAsJsonAsync("/api/orders/refund",
            new RefundOrderRequest($"rf-{Guid.NewGuid():N}", cash.OrderId, 2_000, "صنف ناقص", _managerId, null, null));
        Assert.True(refund.IsSuccessStatusCode, await refund.Content.ReadAsStringAsync());

        (await _client.PostAsJsonAsync("/api/expenses", new AddExpenseRequest(
            $"exp-{Guid.NewGuid():N}", shiftId, "مستلزمات تشغيل", 3_000, "شراء ثلج", "tre-drawer", _managerId, null, null)))
            .EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/api/expenses", new AddExpenseRequest(
            $"exp-{Guid.NewGuid():N}", shiftId, "صيانة سريعة", 5_000, "إصلاح ثلاجة", "tre-main", _managerId, null, null)))
            .EnsureSuccessStatusCode();

        // ---- the blind close, 10 short, with a reason ----
        var counted = await _factory.ExpectedDrawerCashAsync(shiftId) - 1_000;
        var close = new CloseShiftRequest($"close-{Guid.NewGuid():N}", shiftId, _managerId, counted, "عجز بسيط", null, null);
        var closed = await (await _client.PostAsJsonAsync("/api/shifts/close", close)).Content.ReadFromJsonAsync<CloseShiftResult>();
        Assert.Equal("Closed", closed!.Status);

        // ---- the frozen statement reconciles with the shift report and the persisted shift row ----
        var statement = await _factory.QueryAsync(db => ShiftCloseStatements.LoadFrozenAsync(db, shiftId, default));
        Assert.NotNull(statement);
        using (var scope = _factory.Services.CreateScope())
        {
            var report = await scope.ServiceProvider.GetRequiredService<ReportingQueryService>().GetShiftSummaryAsync(shiftId);
            Assert.Equal(report.Sales.OrderCount, statement!.Sales.OrderCount);
            Assert.Equal(report.Sales.GrossSalesPiastres, statement.Sales.GrossSalesPiastres);
            Assert.Equal(report.Sales.NetSalesPiastres, statement.Sales.NetSalesPiastres);
            Assert.Equal(report.Sales.RefundsPiastres, statement.Sales.RefundsPiastres);
            Assert.Equal(report.Sales.CashPiastres, statement.Sales.CashPiastres);
            Assert.Equal(report.Sales.CardPiastres, statement.Sales.CardPiastres);
            Assert.Equal(report.Sales.WalletPiastres, statement.Sales.WalletPiastres);
            Assert.Equal(report.Sales.PendingElectronicSalesPiastres, statement.Sales.PendingElectronicPiastres);
            Assert.Equal(report.ExpensesTotalPiastres, statement.DrawerExpensesPiastres + statement.OtherAccountExpensesPiastres);
        }
        Assert.Equal(4, statement.Sales.OrderCount);
        Assert.Equal(55_000, statement.Sales.GrossSalesPiastres);
        Assert.Equal(2_000, statement.Sales.RefundsPiastres);
        Assert.Equal(12_000, statement.Sales.PendingElectronicPiastres);
        Assert.Equal(0, statement.Sales.InstaPayPiastres);

        Assert.Equal(new[] { ("مستلزمات تشغيل", 3_000L, true), ("صيانة سريعة", 5_000L, false) },
            statement.Expenses.Select(e => (e.Category, e.AmountPiastres, e.PaidFromDrawer)).ToArray());
        Assert.Equal(3_000, statement.Cash.DrawerExpensesPiastres);             // only the drawer one enters the cash count
        Assert.Equal(50_000 + 20_000 - 2_000 - 3_000, statement.Cash.ExpectedPiastres);

        // ---- the Shifts management screen's row (owner, 2026-12-02: "how are its numbers computed?") says the same thing ----
        var history = await _client.GetFromJsonAsync<List<ShiftSummaryDto>>($"/api/reports/shifts?actorUserId={_managerId}");
        var row = Assert.Single(history!, s => s.ShiftId == shiftId);
        Assert.Equal(statement.Sales.NetSalesPiastres, row.Sales.NetSalesPiastres);
        Assert.Equal(53_000, row.Sales.NetSalesPiastres);                       // 55,000 sold - 2,000 refunded
        Assert.Equal(50_000, row.OpeningCashPiastres);
        Assert.Equal(8_000, row.ExpensesTotalPiastres);                         // every account: 3,000 drawer + 5,000 main treasury
        Assert.Equal(statement.Cash.ExpectedPiastres, row.ExpectedCashPiastres);
        Assert.Equal(statement.Cash.CountedPiastres, row.ActualCashPiastres);
        Assert.Equal(-1_000, row.CashDifferencePiastres);
        Assert.Equal("عجز بسيط", row.DifferenceReason);
        // the expected drawer is the float + cash sales - cash refunds - the DRAWER expenses (3,000 of the 8,000)
        Assert.Equal(row.OpeningCashPiastres + statement.Cash.CashSalesPiastres - statement.Cash.RefundsPiastres - statement.Cash.DrawerExpensesPiastres, row.ExpectedCashPiastres);

        var shift = await _factory.QueryAsync(db => db.Shifts.AsNoTracking().SingleAsync(s => s.Id == shiftId));
        Assert.Equal(shift.ExpectedCashPiastres, statement.Cash.ExpectedPiastres);
        Assert.Equal(shift.ActualCashPiastres, statement.Cash.CountedPiastres);
        Assert.Equal(shift.CashDifferencePiastres, statement.Cash.DifferencePiastres);
        Assert.Equal(-1_000, statement.Cash.DifferencePiastres);
        Assert.Equal("عجز بسيط", statement.DifferenceReason);
        var handover = await _factory.QueryAsync(db => db.TreasuryMovements.AsNoTracking().SingleAsync(m => m.ShiftId == shiftId && m.Type == "shift_handover"));
        Assert.Equal(handover.AmountPiastres, statement.Cash.HandedOverPiastres);
        Assert.Contains(statement.Outstanding, o => o.Contains(pending.OrderNumber));

        // ---- the printed statement states the same figures ----
        // The close itself prints only the short handover paper; the full statement is asked for (owner, 2026-12-02).
        await Ok(_client.PostAsJsonAsync("/api/print-jobs/reprint-document",
            new ReprintDocumentRequest($"rp-{Guid.NewGuid():N}", "ShiftClose", shiftId, _managerId, "الورقة الكاملة")));
        var closeJob = await _factory.QueryAsync(db => db.PrintJobs.AsNoTracking().SingleAsync(j => j.OrderId == shiftId && j.OrderNumber == PrintRules.ShiftCloseLabel));
        var original = await TicketTextAsync(closeJob.Id);
        foreach (var heading in new[] { "ملخص المبيعات", "طرق الدفع والتحصيل", "المصروفات", "حساب الإيراد والتسليم", "التسليم", "بنود مفتوحة عند التسليم" })
            Assert.Contains(heading, original);
        Assert.Contains("الإيراد", original);
        Assert.Contains("المطلوب تسليمه", original);
        Assert.Contains("المعدود فعليًا", original);
        Assert.DoesNotContain(original, line => line.Contains("الفكة") || line.Contains("رصيد الافتتاح"));
        Assert.Contains("شراء ثلج - من الدرج", string.Join("\n", original));
        Assert.Contains("إصلاح ثلاجة - من الخزينة الرئيسية", string.Join("\n", original));
        Assert.Contains("الفرق - عجز", original);

        // ---- after the close: the pending transfer is confirmed, then the statement is reprinted ----
        // A confirmation needs an open shift: it happens during the NEXT shift, as it would at the till.
        await Ok(_client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "مسائية", _managerId, 10_000)));
        var movementsBefore = await CountAsync(db => db.TreasuryMovements.CountAsync());
        await Ok(_client.PostAsJsonAsync("/api/orders/confirm-electronic-payment",
            new ConfirmElectronicPaymentRequest(pending.OrderId, _managerId)));
        var movementsAfterConfirm = await CountAsync(db => db.TreasuryMovements.CountAsync());

        await Ok(_client.PostAsJsonAsync("/api/print-jobs/reprint-document",
            new ReprintDocumentRequest($"rp-{Guid.NewGuid():N}", "ShiftClose", shiftId, _managerId, "نسخة للمحاسب")));
        var reprintJob = await _factory.QueryAsync(db => db.PrintJobs.AsNoTracking().SingleAsync(j => j.OrderId == shiftId && j.IsReprint && j.OrderNumber == PrintRules.ShiftCloseLabel));
        var reprinted = await TicketTextAsync(reprintJob.Id);
        // Same paper as the close produced, plus the reprint banner - the later confirmation moved nothing.
        Assert.Contains("إعادة طباعة", reprinted);
        Assert.Equal(original, reprinted.Skip(reprinted.Count - original.Count).ToList());
        Assert.Equal(movementsAfterConfirm, await CountAsync(db => db.TreasuryMovements.CountAsync()));
        Assert.True(movementsAfterConfirm > movementsBefore);                    // the confirmation itself posted, the reprint did not

        // ---- a retried close is a replay: no second close, statement, handover or paper ----
        var retry = await (await _client.PostAsJsonAsync("/api/shifts/close", close)).Content.ReadFromJsonAsync<CloseShiftResult>();
        Assert.True(retry!.WasReplayed);
        Assert.Equal(1, await CountAsync(db => db.AuditEvents.CountAsync(a => a.ShiftId == shiftId && a.NewValue != null && a.NewValue.StartsWith("{\"Kind\":\"shift-close-statement\""))));
        Assert.Equal(1, await CountAsync(db => db.TreasuryMovements.CountAsync(m => m.ShiftId == shiftId && m.Type == "shift_handover")));
        Assert.Equal(1, await CountAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == shiftId && j.OrderNumber == PrintRules.ShiftCloseLabel && !j.IsReprint)));
        Assert.Equal(movementsAfterConfirm, await CountAsync(db => db.TreasuryMovements.CountAsync()));
    }

    /// <summary>Owner, 2026-12-02: the Shifts screen's live card and each history row hold only THEIR shift's own numbers - what the
    /// shift before it sold, spent and counted never leaks into the next one.</summary>
    [Fact]
    public async Task A_shifts_numbers_on_the_shifts_screen_are_its_own_and_nobody_elses()
    {
        var first = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _managerId, 0)))
            .Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
        await SellAsync(first, 10_000, "cash");
        await SellAsync(first, 4_000, "card");
        (await _client.PostAsJsonAsync("/api/expenses", new AddExpenseRequest(
            $"exp-{Guid.NewGuid():N}", first, "مستلزمات تشغيل", 1_000, "ثلج", "tre-drawer", _managerId, null, null))).EnsureSuccessStatusCode();
        await Ok(_client.PostAsJsonAsync("/api/shifts/close",
            new CloseShiftRequest($"close-{Guid.NewGuid():N}", first, _managerId, 9_000, null, null, null)));

        var second = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "مسائية", _managerId, 0)))
            .Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
        await SellAsync(second, 7_000, "cash");
        (await _client.PostAsJsonAsync("/api/expenses", new AddExpenseRequest(
            $"exp-{Guid.NewGuid():N}", second, "مستلزمات تشغيل", 500, "مناديل", "tre-drawer", _managerId, null, null))).EnsureSuccessStatusCode();

        // The live card: the active shift's own summary.
        var live = await _client.GetFromJsonAsync<ShiftSummaryDto>($"/api/reports/shifts/{second}?actorUserId={_managerId}");
        Assert.Equal(1, live!.Sales.OrderCount);
        Assert.Equal(7_000, live.Sales.NetSalesPiastres);
        Assert.Equal(7_000, live.Sales.CashPiastres);
        Assert.Equal(0, live.Sales.CardPiastres);
        Assert.Equal(500, live.ExpensesTotalPiastres);
        Assert.Null(live.ExpectedCashPiastres);                    // blind: an open shift never shows the drawer it expects

        // The history rows: each shift keeps its own.
        var history = await _client.GetFromJsonAsync<List<ShiftSummaryDto>>($"/api/reports/shifts?actorUserId={_managerId}");
        var one = Assert.Single(history!, s => s.ShiftId == first);
        var two = Assert.Single(history!, s => s.ShiftId == second);
        Assert.Equal((2, 14_000, 10_000, 4_000, 1_000), (one.Sales.OrderCount, one.Sales.NetSalesPiastres, one.Sales.CashPiastres, one.Sales.CardPiastres, one.ExpensesTotalPiastres));
        Assert.Equal((1, 7_000, 7_000, 0, 500), (two.Sales.OrderCount, two.Sales.NetSalesPiastres, two.Sales.CashPiastres, two.Sales.CardPiastres, two.ExpensesTotalPiastres));
        Assert.Equal(9_000, one.ExpectedCashPiastres);              // 10,000 cash - 1,000 drawer expense
    }

    /// <summary>Owner, 2026-12-02: closing a shift prints only the short handover paper; the full statement comes out
    /// when someone asks for it (the first time it is a plain paper, after that a marked reprint), on the same printer.</summary>
    [Fact]
    public async Task Closing_a_shift_prints_only_the_short_handover_paper_and_the_full_statement_comes_out_when_asked()
    {
        var shiftId = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _managerId, 0)))
            .Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
        await SellAsync(shiftId, 40_000, "cash");
        var close = new CloseShiftRequest($"close-{Guid.NewGuid():N}", shiftId, _managerId, 40_000, null, null, null);
        await Ok(_client.PostAsJsonAsync("/api/shifts/close", close));

        // ---- at the close: the short paper alone ----
        var automatic = await _factory.QueryAsync(db => db.PrintJobs.AsNoTracking().Where(j => j.OrderId == shiftId).ToListAsync());
        var shortPaper = Assert.Single(automatic);
        Assert.Equal(PrintRules.ShiftHandoverLabel, shortPaper.OrderNumber);
        Assert.Equal("ShiftHandover", shortPaper.DocumentKind);
        Assert.Equal("Receipt", shortPaper.Route);
        Assert.False(shortPaper.IsReprint);
        var shortText = await TicketTextAsync(shortPaper.Id);
        Assert.Contains("تسليم وردية", shortText);
        Assert.DoesNotContain("ملخص المبيعات", shortText);
        Assert.Contains("المطلوب تسليمه", shortText);
        Assert.Contains("400 ج", shortText);
        Assert.Contains("استلام المسؤول", shortText);

        // A retried close queues nothing more.
        await Ok(_client.PostAsJsonAsync("/api/shifts/close", close));
        Assert.Equal(1, await CountAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == shiftId)));

        // ---- on request: the full statement, a plain paper the first time ----
        var ask = new ReprintDocumentRequest($"rp-{Guid.NewGuid():N}", "ShiftClose", shiftId, _managerId, "الورقة الكاملة للمحاسب");
        var first = (await (await _client.PostAsJsonAsync("/api/print-jobs/reprint-document", ask)).Content.ReadFromJsonAsync<CreatePrintJobsResult>())!;
        var fullJob = Assert.Single(first.Jobs);
        var full = await _factory.QueryAsync(db => db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fullJob.Id));
        Assert.Equal(PrintRules.ShiftCloseLabel, full.OrderNumber);
        Assert.Equal("Receipt", full.Route);
        Assert.False(full.IsReprint);
        var fullText = await TicketTextAsync(full.Id);
        Assert.Contains("ملخص المبيعات", fullText);
        Assert.Contains("طرق الدفع والتحصيل", fullText);
        Assert.DoesNotContain(fullText, line => line.Contains("إعادة طباعة"));

        // The same press again is a replay, not another paper.
        var replay = (await (await _client.PostAsJsonAsync("/api/print-jobs/reprint-document", ask)).Content.ReadFromJsonAsync<CreatePrintJobsResult>())!;
        Assert.True(replay.WasReplayed);
        Assert.Equal(2, await CountAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == shiftId)));

        // A second request for the full statement is a reprint, marked on the paper.
        var again = (await (await _client.PostAsJsonAsync("/api/print-jobs/reprint-document",
            new ReprintDocumentRequest($"rp-{Guid.NewGuid():N}", "ShiftClose", shiftId, _managerId, "نسخة تانية")))
            .Content.ReadFromJsonAsync<CreatePrintJobsResult>())!;
        var second = await _factory.QueryAsync(db => db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == again.Jobs.Single().Id));
        Assert.True(second.IsReprint);
        Assert.Contains("إعادة طباعة", await TicketTextAsync(second.Id));

        // The short paper can be printed again too (marked), if it was lost.
        var lost = (await (await _client.PostAsJsonAsync("/api/print-jobs/reprint-document",
            new ReprintDocumentRequest($"rp-{Guid.NewGuid():N}", "ShiftHandover", shiftId, _managerId, "الورقة ضاعت")))
            .Content.ReadFromJsonAsync<CreatePrintJobsResult>())!;
        var lostJob = await _factory.QueryAsync(db => db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == lost.Jobs.Single().Id));
        Assert.True(lostJob.IsReprint);
        Assert.Equal(PrintRules.ShiftHandoverLabel, lostJob.OrderNumber);
        var lostText = await TicketTextAsync(lostJob.Id);
        Assert.Contains("إعادة طباعة", lostText);
        Assert.Contains("تسليم وردية", lostText);
    }

    /// <summary>A shift closed before statements were frozen still prints, rebuilt from its records
    /// around the persisted closing figures, and the paper says it was recomputed.</summary>
    [Fact]
    public async Task A_shift_closed_before_statements_were_frozen_prints_a_recomputed_statement_that_says_so()
    {
        var shiftId = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _managerId, 50_000)))
            .Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
        await Ok(_client.PostAsJsonAsync("/api/shifts/close",
            new CloseShiftRequest($"close-{Guid.NewGuid():N}", shiftId, _managerId, 50_000, null, null, null)));
        // Simulate a pre-change close: remove the frozen copy from the TEST database only.
        await _factory.QueryAsync(async db =>
        {
            var events = await db.AuditEvents.Where(a => a.ShiftId == shiftId && a.NewValue != null).ToListAsync();
            foreach (var e in events) e.NewValue = null;
            return await db.SaveChangesAsync();
        });

        var job = await _factory.QueryAsync(db => db.PrintJobs.AsNoTracking().SingleAsync(j => j.OrderId == shiftId && j.OrderNumber == PrintRules.ShiftHandoverLabel));
        var text = await TicketTextAsync(job.Id);
        Assert.Contains("محسوبة من السجلات الحالية - أُغلقت قبل حفظ ورقة الإغلاق", text);
        Assert.Contains("الفرق - مطابق", text);
    }
}
