using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Application.Users;
using Xunit;
using Cashier = Falah.Client.CashierWinUI;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-22: «الاقتراحات بدوسة» - while an address is typed, the station offers the street already used in
/// that area («تقصد شارع ...؟»), the service that area usually goes with, and moving «عمارة/دور/شقة» typed in the street box
/// to their own boxes. Each is applied only by pressing it; nothing in the form changes on its own.</summary>
public sealed class AddressSuggestionTests
{
    private static readonly DeliveryServiceDto[] Services =
    {
        new("svc-nasr", "مدينة نصر", 3_000, true, "owner", DateTimeOffset.UtcNow),
        new("svc-near", "قريب", 2_000, true, "owner", DateTimeOffset.UtcNow),
        new("svc-old", "قديم", 1_000, false, "owner", DateTimeOffset.UtcNow),
    };

    private static readonly AddressHintDto[] Hints =
    {
        new("مدينة نصر", "عباس العقاد", "svc-nasr", 6),
        new("مدينة نصر", "عباس العقاد", "svc-near", 1),
        new("مدينة نصر", "عبد الرزاق السنهوري", "svc-nasr", 3),
        new("مدينة نصر", "عبد الحميد بدوي", "svc-nasr", 2),
        new("مدينة نصر", "عبد الله العربي", "svc-nasr", 1),
        new("مدينة نصر", "عبد العزيز فهمي", "svc-nasr", 1),
        new("المعادي", "شارع 9", "svc-near", 1),
        new("المعادي", "شارع 9", "svc-old", 5),
    };

    private static Falah.Client.Ordering.AddressForm Form(string area, string street, string service = "", string building = "", string floor = "", string apartment = "") =>
        new(area, street, building, floor, apartment, "", "", Services.FirstOrDefault(s => s.Id == service), null);

    private static IReadOnlyList<Falah.Client.Ordering.AddressSuggestion> For(Falah.Client.Ordering.AddressForm form, ISet<string>? dismissed = null) =>
        Falah.Client.Ordering.AddressSuggestions.For(form, Hints, Services, dismissed);

    [Fact]
    public void A_close_spelling_of_a_street_used_in_the_area_is_offered()
    {
        var suggestion = Assert.Single(For(Form("مدينه نصر", "عباس العقااد", "svc-nasr")));
        Assert.Equal(("تقصد شارع عباس العقاد؟", "أيوه", "عباس العقاد"), (suggestion.Text, suggestion.ActionLabel, suggestion.Street));
    }

    [Fact]
    public void A_misspelling_saved_once_still_gets_the_spelling_most_addresses_use_and_the_areas_service()
    {
        // Seen on screen 2026-12-22: «عباس العقااد» was saved once (a duplicate), and nothing was offered for it.
        var hints = new[]
        {
            new AddressHintDto("مدينة نصر", "عباس العقاد", "svc-nasr", 3),
            new AddressHintDto("مدينة نصر", "عباس العقااد", "svc-nasr", 1),
            new AddressHintDto("مدينة نصر", "مكرم عبيد", "svc-nasr", 1),
        };
        var suggestions = Falah.Client.Ordering.AddressSuggestions.For(Form("مدينه نصر", "عباس العقااد"), hints, Services, null);
        Assert.Equal(new[] { "تقصد شارع عباس العقاد؟", "العنوان ده عادةً بيتبعت بخدمة مدينة نصر — 30 ج" }, suggestions.Select(s => s.Text));
    }

    [Fact]
    public void While_typing_the_most_used_streets_of_the_area_that_begin_so_are_offered_three_at_most()
    {
        var suggestions = For(Form("مدينة نصر", "عبد", "svc-nasr"));
        Assert.Equal(new[] { "عبد الرزاق السنهوري", "عبد الحميد بدوي", "عبد الله العربي" }, suggestions.Select(s => s.Street));
    }

    [Fact]
    public void A_street_already_known_or_in_another_area_gets_no_street_suggestion()
    {
        Assert.Empty(For(Form("مدينة نصر", "ش عباس العقاد", "svc-nasr")));
        Assert.Empty(For(Form("الزمالك", "عباس العقااد", "svc-nasr")));
    }

    [Fact]
    public void The_service_the_address_usually_goes_with_is_offered_when_another_or_none_is_chosen()
    {
        var change = Assert.Single(For(Form("مدينة نصر", "عباس العقاد", "svc-near")));
        Assert.Equal(("العنوان ده عادةً بيتبعت بخدمة مدينة نصر — 30 ج", "غيّرها", "svc-nasr"), (change.Text, change.ActionLabel, change.Service!.Id));
        Assert.Equal("اختارها", Assert.Single(For(Form("مدينة نصر", "عباس العقاد"))).ActionLabel);
        // A new street in a known area: the area's own habit.
        Assert.Equal("svc-nasr", Assert.Single(For(Form("مدينة نصر", "شارع جديد خالص", "svc-near"))).Service!.Id);
    }

    [Fact]
    public void Before_a_service_gives_the_area_the_streets_own_habit_suggests_the_service()
    {
        // The customer bar takes the address line before the service (2026-12-25): the area is still empty.
        var choose = Assert.Single(For(Form("", "ش عباس العقاد", building: "3")));
        Assert.Equal(("العنوان ده عادةً بيتبعت بخدمة مدينة نصر — 30 ج", "اختارها", "svc-nasr"), (choose.Text, choose.ActionLabel, choose.Service!.Id));
        // A street saved once, or never, says nothing yet; no street spellings are offered without an area.
        Assert.Empty(For(Form("", "عبد الله العربي")));
        Assert.Empty(For(Form("", "شارع جديد خالص")));
        Assert.Empty(For(Form("", "عباس العقااد")));
    }

    [Fact]
    public void A_service_seen_once_or_no_longer_offered_is_not_suggested()
    {
        var hints = new[] { new AddressHintDto("حلوان", "راغب", "svc-nasr", 1) };
        Assert.Empty(Falah.Client.Ordering.AddressSuggestions.For(Form("حلوان", "راغب", "svc-near"), hints, Services, null));
        // «شارع 9» mostly went with a service that is switched off now.
        Assert.Empty(For(Form("المعادي", "شارع 9", "svc-near")));
    }

    [Fact]
    public void A_street_that_carries_the_building_floor_and_flat_is_offered_to_split_into_empty_boxes_only()
    {
        var split = Assert.Single(For(Form("الزمالك", "ورقة عمارة 13 دور 1 شقة 4", "svc-near")));
        Assert.Equal(("الشارع فيه عمارة 13، دور 1، شقة 4 - يتحطوا في خاناتهم؟", "وزّعهم"), (split.Text, split.ActionLabel));
        Assert.Empty(For(Form("الزمالك", "ورقة عمارة 13", "svc-near", building: "15")));
    }

    [Fact]
    public void A_dismissed_suggestion_stays_away()
    {
        var form = Form("مدينه نصر", "عباس العقااد", "svc-nasr");
        var dismissed = new HashSet<string> { For(form)[0].Key };
        Assert.Empty(For(form, dismissed));
    }

    // ---------------- both stations ----------------

    private sealed class Handler : HttpMessageHandler
    {
        public bool HintsFail;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/delivery/services") return Task.FromResult(Json(Services.Where(s => s.Active)));
            if (path == "/api/customers/address-hints")
                return Task.FromResult(HintsFail ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Json(Hints));
            if (path == "/api/customers/lookup") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(Json(Array.Empty<object>()));
        }
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };

    private static async Task<Cashier.ViewModels.CashierViewModel> TillAsync(Handler handler)
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") }))
            { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());
        till.OrderType = "delivery";
        await till.LoadDeliveryServicesCommand.ExecuteAsync(null);
        return till;
    }

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskAsync(Handler handler)
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") })) { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        desk.OrderType = "delivery";
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        return desk;
    }

    [Fact]
    public async Task Pressing_a_street_suggestion_puts_the_street_in_and_nothing_changes_before()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.DeliveryArea = desk.DeliveryArea = "مدينة نصر";
        till.DeliveryStreet = desk.DeliveryStreet = "عباس العقااد";

        Assert.Equal("عباس العقااد", till.DeliveryStreet);
        Assert.Equal("تقصد شارع عباس العقاد؟", till.AddressSuggestions.First(s => s.Street is not null).Text);
        Assert.Equal("تقصد شارع عباس العقاد؟", desk.AddressSuggestions.First(s => s.Street is not null).Text);
        till.ApplyAddressSuggestionCommand.Execute(till.AddressSuggestions.First(s => s.Street is not null));
        desk.ApplyAddressSuggestionCommand.Execute(desk.AddressSuggestions.First(s => s.Street is not null));

        Assert.Equal(("عباس العقاد", "عباس العقاد"), (till.DeliveryStreet, desk.DeliveryStreet));
        Assert.DoesNotContain(till.AddressSuggestions, s => s.Street is not null);
        Assert.DoesNotContain(desk.AddressSuggestions, s => s.Street is not null);
    }

    [Fact]
    public async Task Pressing_the_service_suggestion_changes_the_service_and_keeps_the_typed_area()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.SelectedDeliveryService = till.DeliveryServices.Single(s => s.Id == "svc-near");
        desk.SelectedDeliveryService = desk.DeliveryServices.Single(s => s.Id == "svc-near");
        till.DeliveryArea = desk.DeliveryArea = "مدينة نصر";
        till.DeliveryStreet = desk.DeliveryStreet = "عباس العقاد";

        till.ApplyAddressSuggestionCommand.Execute(Assert.Single(till.AddressSuggestions));
        desk.ApplyAddressSuggestionCommand.Execute(Assert.Single(desk.AddressSuggestions));

        Assert.Equal(("svc-nasr", "مدينة نصر"), (till.SelectedDeliveryService!.Id, till.DeliveryArea));
        Assert.Equal(("svc-nasr", "مدينة نصر"), (desk.SelectedDeliveryService!.Id, desk.DeliveryArea));
        Assert.Empty(till.AddressSuggestions);
        Assert.Empty(desk.AddressSuggestions);
    }

    [Fact]
    public async Task Pressing_split_moves_the_building_floor_and_flat_to_their_boxes()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.DeliveryArea = desk.DeliveryArea = "الزمالك";
        till.DeliveryStreet = desk.DeliveryStreet = "ورقة عمارة 13 دور 1 شقة 4";

        till.ApplyAddressSuggestionCommand.Execute(Assert.Single(till.AddressSuggestions));
        desk.ApplyAddressSuggestionCommand.Execute(Assert.Single(desk.AddressSuggestions));

        Assert.Equal(("ورقة", "13", "1", "4"), (till.DeliveryStreet, till.DeliveryBuilding, till.DeliveryFloor, till.DeliveryApartment));
        Assert.Equal(("ورقة", "13", "1", "4"), (desk.DeliveryStreet, desk.DeliveryBuilding, desk.DeliveryFloor, desk.DeliveryApartment));
    }

    [Fact]
    public async Task A_dismissed_suggestion_stays_away_until_the_next_caller()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.CustomerPhone = desk.CustomerPhone = "01012345678";
        till.DeliveryArea = desk.DeliveryArea = "مدينة نصر";
        till.DeliveryStreet = desk.DeliveryStreet = "عباس العقااد";
        till.DismissAddressSuggestionCommand.Execute(till.AddressSuggestions.First(s => s.Street is not null));
        desk.DismissAddressSuggestionCommand.Execute(desk.AddressSuggestions.First(s => s.Street is not null));
        till.DeliveryLandmark = desk.DeliveryLandmark = "جنب البنك";

        Assert.DoesNotContain(till.AddressSuggestions, s => s.Street is not null);
        Assert.DoesNotContain(desk.AddressSuggestions, s => s.Street is not null);

        till.CustomerPhone = desk.CustomerPhone = "01198765432";
        till.DeliveryArea = desk.DeliveryArea = "مدينة نصر";
        till.DeliveryStreet = desk.DeliveryStreet = "عباس العقااد";
        Assert.Contains(till.AddressSuggestions, s => s.Street is not null);
        Assert.Contains(desk.AddressSuggestions, s => s.Street is not null);
    }

    [Fact]
    public async Task Without_the_saved_streets_only_the_split_is_offered_and_no_error_shows()
    {
        var till = await TillAsync(new() { HintsFail = true }); var desk = await DeskAsync(new() { HintsFail = true });
        till.DeliveryArea = desk.DeliveryArea = "مدينة نصر";
        till.DeliveryStreet = desk.DeliveryStreet = "عباس العقااد عمارة 5";

        Assert.Equal(new[] { "وزّعهم" }, till.AddressSuggestions.Select(s => s.ActionLabel));
        Assert.Equal(new[] { "وزّعهم" }, desk.AddressSuggestions.Select(s => s.ActionLabel));
        Assert.Null(till.DeliveryError);
        Assert.Null(desk.DeliveryServicesError);
    }
}
