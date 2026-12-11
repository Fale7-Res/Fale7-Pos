namespace Falah.Server.IntegrationTests;

using System.Net;
using System.Net.Http.Json;
using Falah.Application.Approvals;
using Falah.Application.Orders;
using Falah.Application.Shifts;
using Falah.Infrastructure.Printing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Owner, restaurant trial 2026-11-27: a cash-on-delivery order not yet handed to a driver can be edited - items added
/// or taken off - and keeps its number, marked «معدّل». The kitchen gets a ticket saying what changed. Whoever holds
/// «delivery_edit» edits directly; anyone else needs a manager's PIN.
/// </summary>
public class DeliveryAmendmentTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private string _cashierId = default!;
    private string _clerkId = default!;
    private string _managerId = default!;
    private string _shiftId = default!;
    private string _kofta = default!, _pepsi = default!, _shishMeal = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        _cashierId = await _factory.SeedUserAsync("كاشير الاختبار", "cashier", "pos", "shifts_open_own", "shifts_blind_close", "delivery_edit");
        _clerkId = await _factory.SeedUserAsync("موظف بدون صلاحية", "cashier", "pos");
        _managerId = await _factory.SeedUserAsync("المدير", "manager", "all");
        await _factory.SeedOpenBusinessDayWithFundedMainAsync();
        await _factory.SeedDeliveryServiceAsync("svc-1", 0, "توصيل سريع");
        await _factory.SeedDeliveryServiceAsync("svc-2", 2_500, "توصيل منطقة بعيدة");
        _kofta = await _factory.SeedProductAsync(10_000, "كفتة", sendToGrill: true);
        _pepsi = await _factory.SeedProductAsync(2_000, "بيبسي");
        _shishMeal = await _factory.SeedProductAsync(19_000, "وجبة شيش", sendToGrill: true);
        await _factory.QueryAsync(async db =>
        {
            foreach (var p in await db.Products.Where(p => p.Id == _kofta || p.Id == _shishMeal).ToListAsync()) p.PreparationStation = "Charcoal";
            return await db.SaveChangesAsync();
        });
        _shiftId = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _cashierId, 50_000))).Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private static CheckoutItemRequest Line(string productId, int quantity = 1) => new(productId, null, quantity, null, null);

    private async Task<CheckoutOrderResult> OrderAsync(string paymentMethod = "cash", params CheckoutItemRequest[] items)
    {
        var total = 0L;   // a prepaid transfer pays the whole order; cash on delivery pays nothing now
        if (paymentMethod != "cash")
            total = await _factory.QueryAsync(async db => (await db.Products.Where(p => items.Select(i => i.ProductId).Contains(p.Id)).ToListAsync())
                .Sum(p => p.BasePricePiastres * items.Where(i => i.ProductId == p.Id).Sum(i => i.Quantity)));
        var response = await _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: _shiftId, OrderType: "delivery", PaymentMethod: paymentMethod,
            Items: items, DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0, CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: total, SplitPayments: null, WalletProvider: null, TableNumber: null, CustomerName: "أحمد", CustomerPhone: "01012345678",
            DeliveryAddress: null, DeliveryArea: "المنطقة أ", BusinessDayId: null, DeliveryStreet: "شارع النصر", DeliveryServiceId: "svc-1",
            DeliveryServiceName: "توصيل سريع", CustomerPrintRoute: "Receipt"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
    }

    private Task<HttpResponseMessage> AmendAsync(string actorId, string orderId, CheckoutItemRequest[] items, string? requestId = null,
        string? approvalId = null, string? approverId = null, DeliveryOrderAddressUpdate? address = null, string? serviceId = null) =>
        _factory.PostAsSessionOfAsync(_client, actorId, "/api/orders/amend-delivery", new AmendDeliveryOrderRequest(
            requestId ?? $"amend-{Guid.NewGuid():N}", orderId, items, actorId, approvalId, approverId, "Receipt", address, serviceId));

    private Task<OrderDetailsDto> ReadOrderAsync(string orderId) =>
        _client.GetFromJsonAsync<OrderDetailsDto>($"/api/orders/{orderId}")!;

    [Fact]
    public async Task An_edit_keeps_the_number_changes_the_items_and_the_total_and_marks_the_order_amended()
    {
        var order = await OrderAsync("cash", Line(_kofta), Line(_pepsi));
        Assert.Equal(12_000, order.TotalPiastres);

        var response = await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta), Line(_shishMeal) });
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!;

        Assert.Equal(order.OrderNumber, result.OrderNumber);
        Assert.Equal(29_000, result.TotalPiastres);
        var saved = await ReadOrderAsync(order.OrderId);
        Assert.Equal(order.OrderNumber, saved.OrderNumber);
        Assert.Equal(29_000, saved.TotalPiastres);
        Assert.Equal(new[] { "كفتة", "وجبة شيش" }, saved.Items.Select(i => i.ProductName).OrderBy(n => n == "كفتة" ? 0 : 1));
        Assert.NotNull(saved.AmendedAtUtc);
        Assert.Equal("New", await _factory.QueryAsync(db => db.Deliveries.Where(d => d.OrderId == order.OrderId).Select(d => d.Status).SingleAsync()));
    }

    [Fact]
    public async Task Changing_only_the_address_keeps_the_total_and_stock_and_does_not_queue_an_amendment_ticket()
    {
        var (productId, _, inventoryItemId) = await _factory.SeedProductWithRecipeAsync(10_000, 100);
        var order = await OrderAsync("cash", Line(productId, 2));
        var stockMovementCount = await _factory.QueryAsync(db => db.StockMovements.CountAsync(m => m.InventoryItemId == inventoryItemId));
        var requestId = $"amend-{Guid.NewGuid():N}";
        var address = new DeliveryOrderAddressUpdate("المنطقة ب", "شارع جديد", "12", "3", "5", "بجوار المخبز", "اتصل عند الوصول");

        var response = await AmendAsync(_cashierId, order.OrderId, new[] { Line(productId, 2) }, requestId, address: address);
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!;
        var saved = await ReadOrderAsync(order.OrderId);

        Assert.True(result.AddressOnly);
        Assert.False(result.PrintJobsQueued);
        Assert.Equal(order.TotalPiastres, saved.TotalPiastres);
        Assert.Equal("المنطقة ب", saved.DeliveryArea);
        Assert.Equal("شارع جديد", saved.DeliveryStreet);
        Assert.Equal("12", saved.DeliveryBuilding);
        Assert.Equal("3", saved.DeliveryFloor);
        Assert.Equal("5", saved.DeliveryApartment);
        Assert.Equal("بجوار المخبز", saved.DeliveryLandmark);
        Assert.Equal("اتصل عند الوصول", saved.DeliveryNotes);
        Assert.Equal("المنطقة ب، شارع جديد، عمارة 12، دور 3، شقة 5 — بجوار المخبز", saved.DeliveryAddress);
        Assert.Equal(stockMovementCount, await _factory.QueryAsync(db => db.StockMovements.CountAsync(m => m.InventoryItemId == inventoryItemId)));
        Assert.Equal(0, await _factory.QueryAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == order.OrderId && j.DocumentKind == "OrderAmendment")));

        var replay = await AmendAsync(_cashierId, order.OrderId, new[] { Line(productId, 2) }, requestId, address: address);
        replay.EnsureSuccessStatusCode();
        var replayed = (await replay.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!;
        Assert.True(replayed.WasReplayed);
        Assert.True(replayed.AddressOnly);
    }

    [Fact]
    public async Task Changing_delivery_service_before_driver_assignment_recalculates_the_fee_and_total()
    {
        var order = await OrderAsync("cash", Line(_kofta));
        Assert.Equal(10_000, order.TotalPiastres);
        var address = new DeliveryOrderAddressUpdate("المنطقة ب", "شارع جديد", "12", null, null, null, null);
        var requestId = $"amend-{Guid.NewGuid():N}";

        var response = await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta) }, requestId: requestId, address: address, serviceId: "svc-2");
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!;
        var saved = await ReadOrderAsync(order.OrderId);

        Assert.True(result.DeliveryServiceChanged);
        Assert.False(result.PrintJobsQueued);
        Assert.Equal(12_500, result.TotalPiastres);
        Assert.Equal("svc-2", saved.DeliveryServiceId);
        Assert.Equal("توصيل منطقة بعيدة", saved.DeliveryServiceName);
        Assert.Equal(2_500, saved.DeliveryFeePiastres);
        Assert.Equal(12_500, saved.TotalPiastres);
        Assert.Equal("المنطقة ب، شارع جديد، عمارة 12", saved.DeliveryAddress);
        Assert.Equal(0, await _factory.QueryAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == order.OrderId && j.DocumentKind == "OrderAmendment")));

        var replay = await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta) }, requestId: requestId, address: address, serviceId: "svc-2");
        replay.EnsureSuccessStatusCode();
        Assert.True((await replay.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!.WasReplayed);
    }

    /// <summary>The order's papers came out of their printers (an agent printed them).</summary>
    private Task MarkPrintedAsync(string orderId) => _factory.QueryAsync(async db =>
    {
        foreach (var job in await db.PrintJobs.Where(j => j.OrderId == orderId).ToListAsync()) { job.Status = "Succeeded"; job.AttemptCount = 1; }
        return await db.SaveChangesAsync();
    });

    private async Task<List<string>> TicketAsync(string jobId)
    {
        using var scope = _factory.Services.CreateScope();
        var tickets = scope.ServiceProvider.GetRequiredService<PrintJobQueryService>();
        // A text line's text, or a table row's cells joined.
        return (await tickets.ComposeTicketContentAsync(jobId)).Lines
            .Select(l => l.Text ?? string.Join(" ", l.Cells?.Select(c => c.Text) ?? Array.Empty<string>())).ToList();
    }

    private static async Task RefusedAsync(HttpResponseMessage response, string contains)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(contains, await response.Content.ReadAsStringAsync());
    }

    // Owner, 2026-12-11: «الزيادة بتطبع هي بس بملاحظاتها فقط بدون باقي الاصناف القديمه» and «لما يتلغي حاجه يتطبع الاوردر المعدل
    // بدون ما يكتب ايه ملغي» - each paper is decided by its own changes: the charcoal kitchen only gained an item, the station copy
    // also lost one.
    [Fact]
    public async Task A_paper_that_only_gains_items_prints_them_alone_and_one_that_loses_an_item_prints_the_whole_edited_order()
    {
        var order = await OrderAsync("cash", Line(_kofta), Line(_pepsi));
        await MarkPrintedAsync(order.OrderId);
        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta), Line(_shishMeal) })).EnsureSuccessStatusCode();

        var jobs = await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == order.OrderId && j.DocumentKind == "OrderAmendment").ToListAsync());
        Assert.Equal(new[] { "Charcoal", "Receipt" }, jobs.Select(j => j.Route).OrderBy(r => r));

        var kitchen = await TicketAsync(jobs.Single(j => j.Route == "Charcoal").Id);
        Assert.Contains("زيادة على الأوردر", kitchen);
        Assert.Contains(kitchen, t => t.Contains("وجبة شيش"));
        Assert.DoesNotContain(kitchen, t => t.Contains("كفتة"));     // already made: not printed again
        Assert.DoesNotContain(kitchen, t => t.Contains("بيبسي"));

        var station = await TicketAsync(jobs.Single(j => j.Route == "Receipt").Id);
        Assert.Contains("الأوردر بعد التعديل", station);
        Assert.Contains(station, t => t.Contains("كفتة"));
        Assert.Contains(station, t => t.Contains("وجبة شيش"));
        Assert.DoesNotContain(station, t => t.Contains("بيبسي"));     // the order as it now is - the removed item is simply not on it
        Assert.DoesNotContain(station, t => t.Contains("إلغاء") || t.Contains("نقص") || t.Contains("زيادة"));
    }

    [Fact]
    public async Task An_added_item_prints_with_its_notes_and_the_old_items_notes_do_not()
    {
        var order = await OrderAsync("cash", new CheckoutItemRequest(_kofta, null, 1, null, "حار"));
        await MarkPrintedAsync(order.OrderId);
        (await AmendAsync(_cashierId, order.OrderId, new[]
        {
            new CheckoutItemRequest(_kofta, null, 1, null, "حار"), new CheckoutItemRequest(_shishMeal, null, 2, null, "بدون طحينة"),
        })).EnsureSuccessStatusCode();

        var jobs = await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == order.OrderId && j.DocumentKind == "OrderAmendment").ToListAsync());
        foreach (var job in jobs)
        {
            var paper = await TicketAsync(job.Id);
            Assert.Contains("زيادة على الأوردر", paper);
            Assert.Contains(paper, t => t.StartsWith("2 وجبة شيش"));
            Assert.Contains(paper, t => t.Contains("بدون طحينة"));
            Assert.DoesNotContain(paper, t => t.Contains("كفتة") || t.Contains("حار"));
        }
        Assert.Equal(new[] { "Charcoal", "Receipt" }, jobs.Select(j => j.Route).OrderBy(r => r));
    }

    [Fact]
    public async Task Taking_one_off_a_quantity_prints_the_whole_edited_order_without_saying_what_went()
    {
        var order = await OrderAsync("cash", Line(_kofta, 3), Line(_shishMeal));
        await MarkPrintedAsync(order.OrderId);
        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta, 2), Line(_shishMeal) })).EnsureSuccessStatusCode();

        var kitchenJob = await _factory.QueryAsync(db => db.PrintJobs.SingleAsync(j => j.OrderId == order.OrderId && j.Route == "Charcoal" && j.DocumentKind == "OrderAmendment"));
        var kitchen = await TicketAsync(kitchenJob.Id);
        Assert.Contains("الأوردر بعد التعديل", kitchen);
        Assert.Contains(kitchen, t => t.StartsWith("2 كفتة"));
        Assert.Contains(kitchen, t => t.StartsWith("1 وجبة شيش"));
        Assert.DoesNotContain(kitchen, t => t.Contains("نقص") || t.Contains("إلغاء") || t.Contains("زيادة"));
    }

    [Fact]
    public async Task Without_the_permission_a_managers_pin_is_needed()
    {
        var order = await OrderAsync("cash", Line(_kofta));

        var refused = await AmendAsync(_clerkId, order.OrderId, new[] { Line(_kofta, 2) });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal(10_000, (await ReadOrderAsync(order.OrderId)).TotalPiastres);

        var approval = (await (await _factory.PostAsSessionOfAsync(_client, _clerkId, "/api/approvals/issue",
            new IssueManagerApprovalRequest(_factory.PinFor(_managerId), "delivery_edit", "تعديل أوردر"))).Content.ReadFromJsonAsync<IssueManagerApprovalResult>())!.ApprovalId;
        (await AmendAsync(_clerkId, order.OrderId, new[] { Line(_kofta, 2) }, approvalId: approval, approverId: _managerId)).EnsureSuccessStatusCode();
        Assert.Equal(20_000, (await ReadOrderAsync(order.OrderId)).TotalPiastres);
    }

    [Fact]
    public async Task An_order_already_with_its_driver_cannot_be_edited()
    {
        var order = await OrderAsync("cash", Line(_kofta));
        await _factory.QueryAsync(async db =>
        {
            (await db.Deliveries.SingleAsync(d => d.OrderId == order.OrderId)).Status = "OutForDelivery";
            return await db.SaveChangesAsync();
        });

        var response = await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta, 2) });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(10_000, (await ReadOrderAsync(order.OrderId)).TotalPiastres);
    }

    [Fact]
    public async Task A_prepaid_order_cannot_be_edited()
    {
        var order = await OrderAsync("instapay", Line(_kofta));

        var response = await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta, 2) });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    private async Task CloseShiftAndOpenNextAsync()
    {
        (await _client.PostAsJsonAsync("/api/shifts/close",
            new CloseShiftRequest($"close-{Guid.NewGuid():N}", _shiftId, _cashierId, 50_000, null, null, null))).EnsureSuccessStatusCode();
        _shiftId = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "مسائية", _cashierId, 1_000))).Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
    }

    // Review 2026-12-02: "closed periods never move". A delivery taken in a shift that has since closed is still sold in that
    // shift; changing its items or fee would change a closed shift's sales, so only the address (no money) may still change.
    [Fact]
    public async Task An_order_from_a_closed_shift_cannot_have_its_items_or_delivery_fee_changed()
    {
        var order = await OrderAsync("cash", Line(_kofta), Line(_pepsi));
        await CloseShiftAndOpenNextAsync();

        await RefusedAsync(await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta, 2) }), "وردية");
        await RefusedAsync(await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta), Line(_pepsi) }, serviceId: "svc-2"), "وردية");

        // A cashier cannot read an earlier shift's order through the API, so the stored row is read.
        Assert.Equal(12_000, (await _factory.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.OrderId))).TotalPiastres);
    }

    [Fact]
    public async Task An_order_from_a_closed_shift_can_still_have_its_address_changed()
    {
        var order = await OrderAsync("cash", Line(_kofta), Line(_pepsi));
        await CloseShiftAndOpenNextAsync();
        var address = new DeliveryOrderAddressUpdate("المنطقة ب", "شارع جديد", null, null, null, null, null);

        var response = await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta), Line(_pepsi) }, address: address);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saved = await _factory.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.OrderId));
        Assert.Equal(12_000, saved.TotalPiastres);
        Assert.Equal("شارع جديد", saved.DeliveryStreet);
    }

    [Fact]
    public async Task A_retried_edit_is_applied_once()
    {
        var order = await OrderAsync("cash", Line(_kofta), Line(_pepsi));
        await MarkPrintedAsync(order.OrderId);
        var requestId = $"amend-{Guid.NewGuid():N}";

        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta) }, requestId)).EnsureSuccessStatusCode();
        var again = await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta) }, requestId);
        again.EnsureSuccessStatusCode();

        Assert.True((await again.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!.WasReplayed);
        Assert.Equal(1, await _factory.QueryAsync(db => db.DeliveryEvents.CountAsync(e => e.OrderId == order.OrderId && e.Type == "amended")));
        // Only the Pepsi was taken off - no kitchen's item - so only the station's own copy prints, once.
        Assert.Equal(1, await _factory.QueryAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == order.OrderId && j.DocumentKind == "OrderAmendment")));
    }

    [Fact]
    public async Task The_queue_offers_the_edit_while_the_order_is_at_the_restaurant_and_says_when_it_was_edited()
    {
        var order = await OrderAsync("cash", Line(_kofta), Line(_pepsi));
        var before = (await _client.GetFromJsonAsync<List<QueueOrderDto>>("/api/orders/queue"))!.Single(q => q.OrderId == order.OrderId);
        Assert.True(before.CanEdit);
        Assert.False(before.IsAmended);
        var lines = (await ReadOrderAsync(order.OrderId)).Items;
        Assert.Contains(lines, i => i.ProductId == _kofta);   // what the edit screen sends back for the kept lines

        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta) })).EnsureSuccessStatusCode();
        Assert.True((await _client.GetFromJsonAsync<List<QueueOrderDto>>("/api/orders/queue"))!.Single(q => q.OrderId == order.OrderId).IsAmended);

        await _factory.QueryAsync(async db =>
        {
            (await db.Deliveries.SingleAsync(d => d.OrderId == order.OrderId)).Status = "OutForDelivery";
            return await db.SaveChangesAsync();
        });
        Assert.False((await _client.GetFromJsonAsync<List<QueueOrderDto>>("/api/orders/queue"))!.Single(q => q.OrderId == order.OrderId).CanEdit);
    }

    [Fact]
    public async Task Stock_follows_the_edit_without_counting_the_kept_items_twice()
    {
        var (productId, _, inventoryItemId) = await _factory.SeedProductWithRecipeAsync(10_000, 100);
        var order = await OrderAsync("cash", Line(productId, 2));

        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(productId, 1) })).EnsureSuccessStatusCode();

        var net = await _factory.QueryAsync(async db =>
        {
            var moves = await db.StockMovements.Where(m => m.InventoryItemId == inventoryItemId && m.ReferenceId == order.OrderId).ToListAsync();
            return moves.Where(m => m.Direction == "Out").Sum(m => m.QuantityMilliUnits) - moves.Where(m => m.Direction == "In").Sum(m => m.QuantityMilliUnits);
        });
        Assert.Equal(100, net);
    }

    // ---- review 2026-11-28 ----

    private async Task<string> SeedRuleAsync(Action<Falah.Infrastructure.Persistence.Entities.PriceRuleEntity> shape)
    {
        var id = $"rule-{Guid.NewGuid():N}";
        await _factory.QueryAsync(async db =>
        {
            var rule = new Falah.Infrastructure.Persistence.Entities.PriceRuleEntity { Id = id, Name = "عرض الاختبار", Active = true };
            shape(rule);
            db.PriceRules.Add(rule);
            return await db.SaveChangesAsync();
        });
        return id;
    }

    [Fact]
    public async Task A_kept_line_keeps_the_offer_it_was_sold_under()
    {
        var offer = await _factory.SeedPriceRuleAsync(_kofta, 6_000);
        var order = await OrderAsync("cash", new CheckoutItemRequest(_kofta, null, 1, offer, null), Line(_pepsi));
        Assert.Equal(8_000, order.TotalPiastres);
        var kept = (await ReadOrderAsync(order.OrderId)).Items.Single(i => i.ProductId == _kofta);
        Assert.Equal(offer, kept.PriceRuleId);   // what the edit screen sends back

        var response = await AmendAsync(_cashierId, order.OrderId, new[] { new CheckoutItemRequest(_kofta, null, 1, kept.PriceRuleId, null), Line(_shishMeal) });

        response.EnsureSuccessStatusCode();
        Assert.Equal(25_000, (await response.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!.TotalPiastres);   // 60 + 190, not 100 + 190
    }

    [Fact]
    public async Task A_gift_stays_free_while_the_order_still_earns_it_and_is_refused_once_it_does_not()
    {
        var fries = await _factory.SeedProductAsync(5_000, "بطاطس");
        var gift = await SeedRuleAsync(r =>
        {
            r.Kind = "OrderGift";
            r.GiftTiers.Add(new() { Id = $"tier-{Guid.NewGuid():N}", PriceRuleId = r.Id, ThresholdPiastres = 10_000, ProductId = _pepsi, Quantity = 1 });
        });
        var giftLine = new CheckoutItemRequest(_pepsi, null, 1, gift, null);
        var order = await OrderAsync("cash", Line(_kofta), giftLine);
        Assert.Equal(10_000, order.TotalPiastres);

        var kept = await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta), Line(_shishMeal), giftLine });
        kept.EnsureSuccessStatusCode();
        Assert.Equal(29_000, (await kept.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!.TotalPiastres);

        await RefusedAsync(await AmendAsync(_cashierId, order.OrderId, new[] { Line(fries), giftLine }), "ما وصلش لمبلغ هدية");
        Assert.Equal(29_000, (await ReadOrderAsync(order.OrderId)).TotalPiastres);
    }

    [Fact]
    public async Task An_edit_cannot_pass_an_offers_daily_limit_but_may_keep_what_the_order_has()
    {
        var offer = await SeedRuleAsync(r =>
        {
            r.FixedPricePiastres = 6_000; r.MaxPerDay = 2;
            r.Products.Add(new() { PriceRuleId = r.Id, ProductId = _kofta });
        });
        var order = await OrderAsync("cash", new CheckoutItemRequest(_kofta, null, 2, offer, null));

        await RefusedAsync(await AmendAsync(_cashierId, order.OrderId, new[] { new CheckoutItemRequest(_kofta, null, 3, offer, null) }), "فاضل منه");

        var kept = await AmendAsync(_cashierId, order.OrderId, new[] { new CheckoutItemRequest(_kofta, null, 2, offer, null), Line(_pepsi) });
        kept.EnsureSuccessStatusCode();
        Assert.Equal(14_000, (await kept.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!.TotalPiastres);
    }

    [Fact]
    public async Task Taking_items_off_cannot_push_the_discount_past_the_managers_limit()
    {
        var order = await OrderAsync("cash", Line(_kofta, 5));
        await _factory.QueryAsync(async db =>
        {
            var o = await db.Orders.SingleAsync(x => x.Id == order.OrderId);
            o.DiscountPiastres = 5_000; o.TaxableBasePiastres = 45_000; o.TotalPiastres = 45_000;   // 10%: within the limit
            return await db.SaveChangesAsync();
        });

        await RefusedAsync(await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta, 1) }), "محتاج مدير");   // 50 of 100
        Assert.Equal(45_000, (await ReadOrderAsync(order.OrderId)).TotalPiastres);

        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta, 6) })).EnsureSuccessStatusCode();         // adding is fine
        var byManager = await AmendAsync(_managerId, order.OrderId, new[] { Line(_kofta, 1) });
        byManager.EnsureSuccessStatusCode();
        Assert.Equal(5_000, (await byManager.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!.TotalPiastres);
    }

    [Fact]
    public async Task While_the_first_kitchen_ticket_still_waits_it_prints_the_edited_order_and_no_second_paper_is_queued()
    {
        var order = await OrderAsync("cash", Line(_kofta));
        var first = await _factory.QueryAsync(db => db.PrintJobs.SingleAsync(j => j.OrderId == order.OrderId && j.Route == "Charcoal"));
        Assert.Equal("Pending", first.Status);

        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta), Line(_shishMeal) })).EnsureSuccessStatusCode();

        Assert.False(await _factory.QueryAsync(db => db.PrintJobs.AnyAsync(j => j.OrderId == order.OrderId && j.Route == "Charcoal" && j.DocumentKind == "OrderAmendment")));
        var ticket = await TicketAsync(first.Id);
        // The kitchen has not seen the first paper, so it gets the order as it stands, said to have been edited.
        Assert.Contains(ticket, t => t.Contains("وجبة شيش"));
        Assert.Contains(ticket, t => t.Contains("سبق تعديل الأوردر"));
    }

    [Fact]
    public async Task Two_edits_while_the_edit_paper_waits_print_once_with_both_changes()
    {
        var order = await OrderAsync("cash", Line(_kofta));
        await MarkPrintedAsync(order.OrderId);

        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta), Line(_shishMeal) })).EnsureSuccessStatusCode();
        (await AmendAsync(_cashierId, order.OrderId, new[] { Line(_kofta, 2), Line(_shishMeal) })).EnsureSuccessStatusCode();

        var paper = await _factory.QueryAsync(db => db.PrintJobs.SingleAsync(j => j.OrderId == order.OrderId && j.Route == "Charcoal" && j.DocumentKind == "OrderAmendment"));
        var ticket = await TicketAsync(paper.Id);
        // Both edits only added: one additions paper, the shish meal (new) and one more kofta - not the first kofta again.
        Assert.Contains("زيادة على الأوردر", ticket);
        Assert.Contains(ticket, t => t.StartsWith("1 وجبة شيش"));
        Assert.Contains(ticket, t => t.StartsWith("1 كفتة"));
    }

    [Fact]
    public async Task A_request_id_that_edited_another_order_is_refused()
    {
        var first = await OrderAsync("cash", Line(_kofta));
        var second = await OrderAsync("cash", Line(_kofta));
        var requestId = $"amend-{Guid.NewGuid():N}";
        (await AmendAsync(_cashierId, first.OrderId, new[] { Line(_kofta, 2) }, requestId)).EnsureSuccessStatusCode();

        await RefusedAsync(await AmendAsync(_cashierId, second.OrderId, new[] { Line(_kofta, 3) }, requestId), "أوردر تاني");
        Assert.Equal(10_000, (await ReadOrderAsync(second.OrderId)).TotalPiastres);
    }
}
