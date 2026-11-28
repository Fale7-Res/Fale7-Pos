using System.Net;
using System.Text;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Restaurant, 2026-11-28: the driver statement opened on the PC's calendar date and showed nothing, because the
/// orders belonged to a business day still open from the day before. It opens on the business day in play.</summary>
public sealed class DriverStatementDateTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(send(request));
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (DriverStatementViewModel Vm, List<string> Asked) Screen(bool dayOpen)
    {
        var asked = new List<string>();
        var http = new HttpClient(new Handler(r =>
        {
            var path = r.RequestUri!.PathAndQuery;
            asked.Add(path);
            if (path.StartsWith("/api/business-day/current"))
                return dayOpen ? Json("""{"id":"day-1","businessDate":"2026-11-26","status":"open","closeRevision":0}""")
                    : Json("""{"error":"لا يوجد يوم عمل مفتوح حاليًا."}""", HttpStatusCode.NotFound);
            if (path.StartsWith("/api/delivery/drivers/all"))
                return Json("""[{"id":"drv-1","name":"هاني","active":true}]""");
            if (path.Contains("/daily-statement"))
                return Json("""{"driverId":"drv-1","driverName":"هاني","businessDate":"2026-11-26","paymentFilter":"all","orders":[],"totals":{"invoiceCount":0}}""");
            return Json("[]");
        })) { BaseAddress = new Uri("http://fixture.invalid") };
        var session = new AppSession(new ApiClient(http)) { CurrentUser = new("u1", "الكاشير", "cashier", new[] { "pos", "delivery_manage" }) };
        return (new DriverStatementViewModel(session), asked);
    }

    [Fact]
    public async Task The_statement_opens_on_the_business_day_still_open()
    {
        var (vm, asked) = Screen(dayOpen: true);
        await vm.OpenAsync();

        Assert.Contains(asked, p => p.Contains("/daily-statement?businessDate=2026-11-26"));
        Assert.Equal(new DateOnly(2026, 11, 26), DateOnly.FromDateTime(vm.BusinessDate.Date));
    }

    [Fact]
    public async Task With_no_day_open_it_opens_on_cairos_date_and_a_picked_date_stays()
    {
        var (vm, asked) = Screen(dayOpen: false);
        await vm.OpenAsync();
        var today = Falah.Domain.Common.BusinessClock.Today();
        Assert.Contains(asked, p => p.Contains($"/daily-statement?businessDate={today:yyyy-MM-dd}"));

        vm.BusinessDate = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        await vm.OpenAsync();
        Assert.Equal(new DateOnly(2026, 11, 20), DateOnly.FromDateTime(vm.BusinessDate.Date));
    }
}
