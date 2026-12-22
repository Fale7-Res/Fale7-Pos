using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Customers;
using Falah.Application.Users;
using Xunit;
using Cashier = Falah.Client.CashierWinUI;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-22: the customer's record on the customers page (orders, first and last, what they came to), and
/// a warning while an order is taken when orders never reached this customer before.</summary>
public sealed class CustomerRecordTests
{
    private const string Phone = "01012345678", Other = "01198765432";
    private static readonly DateTimeOffset LastFailed = new(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
    private static string Day(DateTimeOffset at) => at.ToLocalTime().ToString("dd/MM/yyyy");

    private static CustomerHistoryDto History(int undelivered) => new(
        5, new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.Zero), "D-17", Array.Empty<CustomerOrderLineDto>(),
        new DateTimeOffset(2026, 10, 1, 18, 0, 0, TimeSpan.Zero), 123_450,
        undelivered, undelivered > 0 ? LastFailed : null, undelivered > 0 ? "العميل رفض الاستلام" : null);

    [Fact]
    public void No_warning_without_an_order_that_never_arrived()
    {
        Assert.Null(Falah.Client.Ordering.CustomerRecordText.UndeliveredWarning(null));
        Assert.Null(Falah.Client.Ordering.CustomerRecordText.UndeliveredWarning(History(0)));
    }

    [Fact]
    public void The_warning_says_how_many_and_the_last_time_and_why()
    {
        Assert.Equal($"⚠ العميل ده فيه أوردر ما اتسلمش قبل كده ({Day(LastFailed)}: العميل رفض الاستلام).",
            Falah.Client.Ordering.CustomerRecordText.UndeliveredWarning(History(1)));
        Assert.Equal($"⚠ العميل ده فيه 3 أوردرات ما اتسلمتش قبل كده - آخر مرة {Day(LastFailed)}: العميل رفض الاستلام.",
            Falah.Client.Ordering.CustomerRecordText.UndeliveredWarning(History(3)));
    }

    [Fact]
    public void The_record_lists_orders_first_and_last_and_what_they_came_to()
    {
        var h = History(0);
        Assert.Equal(new[]
        {
            "عدد الطلبات: 5",
            $"أول طلب: {Day(h.FirstOrderAtUtc!.Value)}",
            $"آخر طلب: {Day(h.LastOrderAtUtc!.Value)} - رقم D-17",
            "إجمالي طلباته: 1,234.50 ج (بعد المرتجعات، من غير الملغي)",
        }, Falah.Client.Ordering.CustomerRecordText.Lines(h));
        Assert.Equal(new[] { "لسه ما طلبش قبل كده." },
            Falah.Client.Ordering.CustomerRecordText.Lines(new CustomerHistoryDto(0, null, null, Array.Empty<CustomerOrderLineDto>())));
    }

    // ---------------- the stations and the customers page ----------------

    private sealed class Handler(int undelivered) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/customers/lookup")
                return Task.FromResult(request.RequestUri.Query.EndsWith(Phone)
                    ? Json(new CustomerDto("cus", Phone, "أحمد", Array.Empty<CustomerAddressDto>(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                        History: History(undelivered)))
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(Json(Array.Empty<object>()));
        }
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    private static HttpClient Http(int undelivered) => new(new Handler(undelivered)) { BaseAddress = new Uri("http://fixture.invalid") };

    [Fact]
    public async Task Both_stations_warn_for_a_customer_whose_orders_never_arrived_and_drop_it_for_the_next_caller()
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(Http(2)))
            { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(Http(2)))
            { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        till.OrderType = "delivery";

        till.CustomerPhone = desk.CustomerPhone = Phone;
        await till.LookupCustomerCommand.ExecuteAsync(null);
        await desk.LookupCustomerCommand.ExecuteAsync(null);

        var expected = Falah.Client.Ordering.CustomerRecordText.UndeliveredWarning(History(2));
        Assert.NotNull(expected);
        Assert.Equal(expected, till.CustomerWarning);
        Assert.Equal(expected, desk.CustomerWarning);

        till.CustomerPhone = desk.CustomerPhone = Other;
        Assert.Null(till.CustomerWarning);
        Assert.Null(desk.CustomerWarning);
    }

    [Fact]
    public async Task A_customer_with_every_order_delivered_gets_no_warning()
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(Http(0)))
            { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        desk.CustomerPhone = Phone;
        await desk.LookupCustomerCommand.ExecuteAsync(null);

        Assert.NotNull(desk.CustomerId);
        Assert.Null(desk.CustomerWarning);
    }

    [Fact]
    public async Task The_customers_page_shows_the_record_and_the_warning()
    {
        var page = new Cashier.ViewModels.CustomersViewModel(new Cashier.Services.AppSession(new Cashier.Services.ApiClient(Http(1)))
            { CurrentUser = new UserSummaryDto("u", "مدير", "manager", new[] { "delivery_manage" }) }) { PhoneQuery = Phone };

        await page.SearchCommand.ExecuteAsync(null);

        Assert.Equal(Falah.Client.Ordering.CustomerRecordText.Lines(History(1)), page.RecordLines);
        Assert.Equal(Falah.Client.Ordering.CustomerRecordText.UndeliveredWarning(History(1)), page.CustomerWarning);

        page.PhoneQuery = Other;
        await page.SearchCommand.ExecuteAsync(null);
        Assert.Empty(page.RecordLines);
        Assert.Null(page.CustomerWarning);
    }
}
