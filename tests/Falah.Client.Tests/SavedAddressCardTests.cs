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

/// <summary>Owner, 2026-12-21: «لو دوست على واحد لازم تطلع», «مفيش مسح ... ولا تعديل» - the saved addresses as cards on both
/// stations: pressing one fills the whole form, one is corrected in place, one is removed after a second press.</summary>
public sealed class SavedAddressCardTests
{
    private const string Phone = "01012345678", Other = "01198765432";

    /// <summary>One customer with two addresses, edited and deleted as the server does.</summary>
    private sealed class Handler : HttpMessageHandler
    {
        public List<CustomerAddressDto> Addresses = new()
        {
            Address("last", "الحي السابع", "ورقة", "svc-7", 1), Address("old", "الحي الثامن", "شارع قديم", "svc-8", 30),
        };
        public readonly List<string> Writes = new();
        public UpdateCustomerAddressRequest? LastEdit;
        public bool Refuse;
        public TaskCompletionSource? Hold;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/delivery/services") return Json(Services);
            if (path == "/api/customers/lookup")
                return request.RequestUri.Query.EndsWith(Phone) ? Json(Customer()) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.StartsWith("/api/customers/cus/addresses/"))
            {
                Writes.Add($"{request.Method} {path.Split('/')[^1]}");
                if (Hold is not null) await Hold.Task;
                if (Refuse) return new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"error\":\"مرفوض من السيرفر\"}", Encoding.UTF8, "application/json") };
                var i = Addresses.FindIndex(a => a.Id == path.Split('/')[^1]);
                if (request.Method == HttpMethod.Delete) { if (i >= 0) Addresses.RemoveAt(i); }
                else
                {
                    LastEdit = JsonSerializer.Deserialize<UpdateCustomerAddressRequest>(await request.Content!.ReadAsStringAsync(ct), Web)!;
                    Addresses[i] = Addresses[i] with { Area = LastEdit.Area, Street = LastEdit.Street, Building = LastEdit.Building, Floor = LastEdit.Floor, ServiceId = LastEdit.ServiceId };
                }
                return Json(Customer());
            }
            return Json(Array.Empty<object>());
        }

        private CustomerDto Customer() => new("cus", Phone, "أحمد", Addresses.ToList(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    private static readonly DeliveryServiceDto[] Services =
    {
        new("svc-7", "الحي السابع", 2_000, true, "owner", DateTimeOffset.UtcNow),
        new("svc-8", "الحي الثامن", 2_500, true, "owner", DateTimeOffset.UtcNow),
    };
    private static CustomerAddressDto Address(string id, string area, string street, string service, int daysAgo) =>
        new(id, area, street, "13", "1", "4", "جنب الجامع", service, null, DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(-daysAgo));

    private static async Task<Cashier.ViewModels.CashierViewModel> TillAsync(Handler handler)
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") }))
            { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());
        till.OrderType = "delivery";
        await till.LoadDeliveryServicesCommand.ExecuteAsync(null);
        till.CustomerPhone = Phone;
        await till.LookupCustomerCommand.ExecuteAsync(null);
        return till;
    }

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskAsync(Handler handler)
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") })) { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        desk.CustomerPhone = Phone;
        await desk.LookupCustomerCommand.ExecuteAsync(null);
        return desk;
    }

    [Fact]
    public async Task Each_card_shows_the_address_its_service_and_the_fee_and_the_one_in_use_is_marked()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());

        Assert.Equal(new[] { "last", "old" }, till.SavedAddressCards.Select(c => c.Address.Id));
        Assert.Equal("التوصيل: الحي السابع — 20 ج", till.SavedAddressCards[0].ServiceLine);
        Assert.Equal(new[] { true, false }, till.SavedAddressCards.Select(c => c.IsSelected));
        Assert.Equal(till.SavedAddressCards.Select(c => c.ServiceLine), desk.SavedAddressCards.Select(c => c.ServiceLine));
        Assert.Equal(new[] { true, false }, desk.SavedAddressCards.Select(c => c.IsSelected));

        // Typed over, the form no longer shows that card.
        till.DeliveryStreet = "شارع تاني"; desk.DeliveryStreet = "شارع تاني";
        Assert.DoesNotContain(till.SavedAddressCards, c => c.IsSelected);
        Assert.DoesNotContain(desk.SavedAddressCards, c => c.IsSelected);
    }

    [Fact]
    public async Task Pressing_a_card_fills_everything_even_when_it_was_already_chosen()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());

        till.PickAddressCommand.Execute(till.SavedAddressCards[1]); desk.PickAddressCommand.Execute(desk.SavedAddressCards[1]);
        till.DeliveryStreet = desk.DeliveryStreet = "غلطة";
        till.PickAddressCommand.Execute(till.SavedAddressCards[1]); desk.PickAddressCommand.Execute(desk.SavedAddressCards[1]);

        Assert.Equal(("الحي الثامن", "شارع قديم", "13", "svc-8"), (till.DeliveryArea, till.DeliveryStreet, till.DeliveryBuilding, till.SelectedDeliveryService!.Id));
        Assert.Equal(("الحي الثامن", "شارع قديم", "13", "svc-8"), (desk.DeliveryArea, desk.DeliveryStreet, desk.DeliveryBuilding, desk.SelectedDeliveryService!.Id));
    }

    [Fact]
    public async Task An_edit_is_saved_on_the_same_address_and_used_for_the_order()
    {
        var a = new Handler(); var b = new Handler();
        var till = await TillAsync(a); var desk = await DeskAsync(b);

        till.EditAddressCommand.Execute(till.SavedAddressCards[1]); desk.EditAddressCommand.Execute(desk.SavedAddressCards[1]);
        Assert.True(till.IsEditingAddress && desk.IsEditingAddress);
        till.DeliveryStreet = desk.DeliveryStreet = "شارع متصلح";
        await till.SaveAddressEditCommand.ExecuteAsync(null); await desk.SaveAddressEditCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "PUT old" }, a.Writes);
        Assert.Equal(new[] { "PUT old" }, b.Writes);
        Assert.Equal("svc-8", a.LastEdit!.ServiceId);
        Assert.False(till.IsEditingAddress || desk.IsEditingAddress);
        Assert.Equal((2, "شارع متصلح"), (till.SavedAddressCards.Count, till.DeliveryStreet));
        Assert.Equal((2, "شارع متصلح"), (desk.SavedAddressCards.Count, desk.DeliveryStreet));
        Assert.True(till.SavedAddressCards.Single(c => c.Address.Id == "old").IsSelected);
    }

    [Fact]
    public async Task Cancelling_an_edit_or_closing_the_form_puts_back_what_was_there()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        foreach (var close in new[] { false, true })
        {
            till.DeliveryNotes = desk.DeliveryNotes = "رن الجرس";
            till.EditAddressCommand.Execute(till.SavedAddressCards[1]); desk.EditAddressCommand.Execute(desk.SavedAddressCards[1]);
            till.DeliveryStreet = desk.DeliveryStreet = "نص شارع";
            // The till has no delivery dialog since 2026-12-25 (the customer bar); «رجوع» is its only way back.
            till.CancelEditAddressCommand.Execute(null);
            if (close) desk.CloseDeliveryEditorCommand.Execute(null); else desk.CancelEditAddressCommand.Execute(null);

            Assert.Equal(("ورقة", "رن الجرس", "svc-7", false), (till.DeliveryStreet, till.DeliveryNotes, till.SelectedDeliveryService!.Id, till.IsEditingAddress));
            Assert.Equal(("ورقة", "رن الجرس", "svc-7", false), (desk.DeliveryStreet, desk.DeliveryNotes, desk.SelectedDeliveryService!.Id, desk.IsEditingAddress));
        }
    }

    [Fact]
    public async Task Saving_the_form_during_an_edit_saves_the_edit_first_and_a_refused_one_keeps_the_form_open()
    {
        var handler = new Handler { Refuse = true };
        var desk = await DeskAsync(handler);
        desk.IsDeliveryEditorOpen = true;
        desk.EditAddressCommand.Execute(desk.SavedAddressCards[0]);
        desk.DeliveryStreet = "شارع متصلح";

        await desk.SaveDeliveryDetailsCommand.ExecuteAsync(null);
        Assert.True(desk.IsDeliveryEditorOpen && desk.IsEditingAddress);
        Assert.Equal("مرفوض من السيرفر", desk.SavedAddressError);

        handler.Refuse = false;
        await desk.SaveDeliveryDetailsCommand.ExecuteAsync(null);
        Assert.False(desk.IsDeliveryEditorOpen || desk.IsEditingAddress);
        Assert.Equal("شارع متصلح", handler.Addresses[0].Street);
    }

    [Fact]
    public async Task Deleting_needs_a_second_press_and_empties_the_form_only_if_it_showed_that_address()
    {
        var a = new Handler(); var b = new Handler();
        var till = await TillAsync(a); var desk = await DeskAsync(b);

        // The one not in use: the order's address stays.
        till.AskDeleteAddressCommand.Execute(till.SavedAddressCards[1]); desk.AskDeleteAddressCommand.Execute(desk.SavedAddressCards[1]);
        Assert.Empty(a.Writes);
        Assert.True(till.SavedAddressCards[1].IsConfirmingDelete && desk.SavedAddressCards[1].IsConfirmingDelete);
        await till.ConfirmDeleteAddressCommand.ExecuteAsync(till.SavedAddressCards[1]); await desk.ConfirmDeleteAddressCommand.ExecuteAsync(desk.SavedAddressCards[1]);
        Assert.Equal((1, "ورقة"), (till.SavedAddressCards.Count, till.DeliveryStreet));
        Assert.Equal((1, "ورقة"), (desk.SavedAddressCards.Count, desk.DeliveryStreet));

        // The one in use: the order must not go there.
        till.AskDeleteAddressCommand.Execute(till.SavedAddressCards[0]); desk.AskDeleteAddressCommand.Execute(desk.SavedAddressCards[0]);
        await till.ConfirmDeleteAddressCommand.ExecuteAsync(till.SavedAddressCards[0]); await desk.ConfirmDeleteAddressCommand.ExecuteAsync(desk.SavedAddressCards[0]);
        Assert.Equal((0, "", null, "أحمد"), (till.SavedAddressCards.Count, till.DeliveryStreet, till.SelectedDeliveryService?.Id, till.CustomerName));
        Assert.Equal((0, "", null, "أحمد"), (desk.SavedAddressCards.Count, desk.DeliveryStreet, desk.SelectedDeliveryService?.Id, desk.CustomerName));
        Assert.Equal(new[] { "DELETE old", "DELETE last" }, a.Writes);
    }

    [Fact]
    public async Task Deleting_the_address_in_use_puts_the_next_saved_one_in_the_form()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.AskDeleteAddressCommand.Execute(till.SavedAddressCards[0]); desk.AskDeleteAddressCommand.Execute(desk.SavedAddressCards[0]);
        await till.ConfirmDeleteAddressCommand.ExecuteAsync(till.SavedAddressCards[0]); await desk.ConfirmDeleteAddressCommand.ExecuteAsync(desk.SavedAddressCards[0]);
        Assert.Equal(("شارع قديم", "svc-8", true), (till.DeliveryStreet, till.SelectedDeliveryService?.Id, till.SavedAddressCards.Single().IsSelected));
        Assert.Equal(("شارع قديم", "svc-8", true), (desk.DeliveryStreet, desk.SelectedDeliveryService?.Id, desk.SavedAddressCards.Single().IsSelected));
    }

    [Fact]
    public async Task An_answer_that_arrives_after_another_caller_started_is_ignored()
    {
        var handler = new Handler();
        var desk = await DeskAsync(handler);
        handler.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desk.AskDeleteAddressCommand.Execute(desk.SavedAddressCards[1]);
        var pending = desk.ConfirmDeleteAddressCommand.ExecuteAsync(desk.SavedAddressCards[1]);

        desk.CustomerPhone = Other;
        desk.DeliveryStreet = "شارع العميل الجديد";
        handler.Hold.SetResult();
        await pending;

        Assert.Empty(desk.SavedAddressCards);
        Assert.Equal("شارع العميل الجديد", desk.DeliveryStreet);
    }

    [Fact]
    public async Task The_call_center_panel_says_where_the_order_goes_and_the_fee()
    {
        var desk = await DeskAsync(new());
        Assert.Contains("ش ورقة", desk.DeliveryTargetLine);
        Assert.Contains("الحي السابع — 20 ج", desk.DeliveryTargetLine);
        desk.OrderType = "pickup";
        Assert.Null(desk.DeliveryTargetLine);
    }

    /// <summary>A parked basket comes back with what was typed for it, not with the last address again.</summary>
    [Fact]
    public async Task A_parked_basket_keeps_its_own_address_and_gets_its_cards_back()
    {
        var till = await TillAsync(new());
        till.CustomerName = "أحمد بيه"; till.DeliveryStreet = "شارع مكتوب"; till.DeliveryNotes = "الدور الأول";
        till.AddBasketCommand.Execute(null);
        Assert.Equal(("", "", 0), (till.CustomerPhone, till.DeliveryStreet, till.SavedAddressCards.Count));

        till.SwitchBasketCommand.Execute(till.Baskets[0]);
        Assert.Equal((Phone, "أحمد بيه", "شارع مكتوب", "الدور الأول", "svc-7"),
            (till.CustomerPhone, till.CustomerName, till.DeliveryStreet, till.DeliveryNotes, till.SelectedDeliveryService?.Id));

        // The customer bar looks the customer up again on its own (owner, 2026-12-25: no dialog to open).
        for (var i = 0; i < 200 && till.SavedAddressCards.Count == 0; i++) await Task.Delay(10);
        Assert.Equal(2, till.SavedAddressCards.Count);
        Assert.Equal(("أحمد بيه", "شارع مكتوب"), (till.CustomerName, till.DeliveryStreet));
    }
}
