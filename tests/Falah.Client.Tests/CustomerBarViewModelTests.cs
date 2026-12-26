using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Application.Users;
using Falah.Client.Ordering;
using Xunit;
using Cashier = Falah.Client.CashierWinUI;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-25 (the customer bar, both stations): the address typed in one line and split by the program, the
/// readiness line above «تسجيل», a wrong saved address either fixed in place or kept and a new one saved, and nothing of the
/// previous caller left after a new number.</summary>
public sealed class CustomerBarViewModelTests
{
    private const string Phone = "01012345678", Unknown = "01198765432";
    private const string TypedLine = "عباس العقاد عماره 12 الدور التالت شقه 4";

    private sealed class Handler : HttpMessageHandler
    {
        public List<CustomerAddressDto> Addresses = new()
        {
            new("last", "الحي السابع", "ورقة", "13", "1", "4", "جنب الجامع", "svc-7", null, DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(-1)),
            new("old", "الحي الثامن", "شارع قديم", null, null, null, null, "svc-8", null, DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(-30)),
        };
        public readonly List<string> Writes = new();
        public readonly List<UpsertCustomerRequest> Upserts = new();
        public bool RefuseUpsert;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/delivery/services") return Json(Services);
            if (path == "/api/shifts/current") return Json(new Falah.Application.Shifts.CurrentShiftDto("s", "صباحية", "u", 0, DateTimeOffset.UtcNow, "كاشير"));
            if (path == "/api/customers/lookup")
                return request.RequestUri.Query.EndsWith(Phone) ? Json(Customer()) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path == "/api/customers/upsert")
            {
                Upserts.Add(JsonSerializer.Deserialize<UpsertCustomerRequest>(await request.Content!.ReadAsStringAsync(ct), Web)!);
                return RefuseUpsert
                    ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"error\":\"مرفوض\"}", System.Text.Encoding.UTF8, "application/json") }
                    : Json(Customer());
            }
            if (path.StartsWith("/api/customers/cus/addresses/"))
            {
                Writes.Add($"{request.Method} {path.Split('/')[^1]}");
                var edit = JsonSerializer.Deserialize<UpdateCustomerAddressRequest>(await request.Content!.ReadAsStringAsync(ct), Web)!;
                var i = Addresses.FindIndex(a => a.Id == path.Split('/')[^1]);
                Addresses[i] = Addresses[i] with { Area = edit.Area, Street = edit.Street, Building = edit.Building, Floor = edit.Floor, Apartment = edit.Apartment, Landmark = edit.Landmark, ServiceId = edit.ServiceId };
                return Json(Customer());
            }
            if (path == "/api/orders/checkout")
                return new(HttpStatusCode.OK) { Content = new StringContent(
                    """{"orderId":"o1","orderNumber":"#0128","sequenceNumber":128,"totalPiastres":13000,"amountPaidPiastres":13000,"changeDuePiastres":0,"status":"completed","isPaid":false,"electronicPaymentStatus":null,"wasReplayed":false,"printJobsQueued":true}""",
                    Encoding.UTF8, "application/json") };
            return Json(Array.Empty<object>());
        }

        private CustomerDto Customer() => new("cus", Phone, "أحمد", Addresses.ToList(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    private static readonly DeliveryServiceDto[] Services =
    {
        new("svc-7", "الحي السابع", 3_000, true, "owner", DateTimeOffset.UtcNow),
        new("svc-8", "الحي الثامن", 2_500, true, "owner", DateTimeOffset.UtcNow),
    };

    private static async Task<Cashier.ViewModels.CashierViewModel> TillAsync(Handler handler, string phone = Phone)
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") }))
            { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());
        till.OrderType = "delivery";
        await till.LoadDeliveryServicesCommand.ExecuteAsync(null);
        till.CustomerPhone = phone;
        await till.LookupCustomerCommand.ExecuteAsync(null);
        return till;
    }

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskAsync(Handler handler, string phone = Phone)
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") })) { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        desk.CustomerPhone = phone;
        await desk.LookupCustomerCommand.ExecuteAsync(null);
        return desk;
    }

    private static readonly AddressLineChip[] TypedChips =
        { new("الشارع", "عباس العقاد"), new("عمارة", "12"), new("دور", "3"), new("شقة", "4") };

    [Fact]
    public async Task Typing_the_address_in_one_line_fills_its_parts_and_the_chips()
    {
        var till = await TillAsync(new(), Unknown); var desk = await DeskAsync(new(), Unknown);

        till.DeliveryAddressLine = TypedLine; desk.DeliveryAddressLine = TypedLine;

        Assert.Equal(("عباس العقاد", "12", "3", "4", ""), (till.DeliveryStreet, till.DeliveryBuilding, till.DeliveryFloor, till.DeliveryApartment, till.DeliveryLandmark));
        Assert.Equal(("عباس العقاد", "12", "3", "4", ""), (desk.DeliveryStreet, desk.DeliveryBuilding, desk.DeliveryFloor, desk.DeliveryApartment, desk.DeliveryLandmark));
        Assert.Equal(TypedChips, till.AddressLineChips);
        Assert.Equal(TypedChips, desk.AddressLineChips);
        Assert.Equal(TypedLine, till.DeliveryAddressLine);   // what is being typed is not rewritten under the cursor
    }

    [Fact]
    public async Task A_line_the_program_cannot_split_goes_whole_into_the_street()
    {
        var till = await TillAsync(new(), Unknown); var desk = await DeskAsync(new(), Unknown);
        till.DeliveryAddressLine = desk.DeliveryAddressLine = TypedLine;

        till.DeliveryAddressLine = desk.DeliveryAddressLine = "ورا المحطة";

        Assert.Equal(("ورا المحطة", "", "", "", ""), (till.DeliveryStreet, till.DeliveryBuilding, till.DeliveryFloor, till.DeliveryApartment, till.DeliveryLandmark));
        Assert.Equal(("ورا المحطة", "", "", "", ""), (desk.DeliveryStreet, desk.DeliveryBuilding, desk.DeliveryFloor, desk.DeliveryApartment, desk.DeliveryLandmark));
    }

    // Review 2026-12-26: «عمارة 12 دور 3» typed before the street became the street, and the order counted as ready.
    [Fact]
    public async Task Parts_typed_without_a_street_are_kept_and_the_street_is_missing()
    {
        var till = await TillAsync(new(), Unknown); var desk = await DeskAsync(new(), Unknown);
        till.CustomerName = desk.CustomerName = "منى";
        till.SelectedDeliveryService = till.DeliveryServices[0]; desk.SelectedDeliveryService = desk.DeliveryServices[0];

        till.DeliveryAddressLine = desk.DeliveryAddressLine = "عمارة 12 دور 3";

        Assert.Equal(("", "12", "3"), (till.DeliveryStreet, till.DeliveryBuilding, till.DeliveryFloor));
        Assert.Equal(("", "12", "3"), (desk.DeliveryStreet, desk.DeliveryBuilding, desk.DeliveryFloor));
        Assert.Equal("ناقص: الشارع", till.Readiness.Text);
        Assert.Equal("ناقص: الشارع", desk.Readiness.Text);
        Assert.Equal("عمارة 12 دور 3", till.DeliveryAddressLine);   // what is being typed is not rewritten
    }

    [Fact]
    public async Task Picking_a_saved_address_shows_it_in_the_line()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());

        till.PickAddressCommand.Execute(till.SavedAddressCards[1]); desk.PickAddressCommand.Execute(desk.SavedAddressCards[1]);
        Assert.Equal(CustomerBarRules.LineOf(till.SavedAddresses[1]), till.DeliveryAddressLine);
        Assert.Equal(CustomerBarRules.LineOf(desk.SavedAddresses[1]), desk.DeliveryAddressLine);

        till.PickAddressCommand.Execute(till.SavedAddressCards[0]); desk.PickAddressCommand.Execute(desk.SavedAddressCards[0]);
        Assert.Equal("ورقة عمارة 13 دور 1 شقة 4 جنب الجامع", till.DeliveryAddressLine);
        Assert.Equal("ورقة عمارة 13 دور 1 شقة 4 جنب الجامع", desk.DeliveryAddressLine);
        Assert.Contains(new AddressLineChip("علامة", "جنب الجامع"), till.AddressLineChips);
    }

    [Fact]
    public async Task A_part_changed_elsewhere_shows_in_the_line()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());

        till.DeliveryStreet = desk.DeliveryStreet = "شارع تاني";

        Assert.StartsWith("شارع تاني عمارة 13", till.DeliveryAddressLine);
        Assert.StartsWith("شارع تاني عمارة 13", desk.DeliveryAddressLine);
    }

    [Fact]
    public async Task The_readiness_line_names_what_is_missing_then_says_ready_with_the_fee()
    {
        var till = await TillAsync(new(), Unknown); var desk = await DeskAsync(new(), Unknown);
        Assert.Equal("ناقص: اسم العميل", till.Readiness.Text);

        till.CustomerName = desk.CustomerName = "منى";
        till.DeliveryAddressLine = desk.DeliveryAddressLine = TypedLine;
        Assert.Equal("ناقص: خدمة التوصيل", till.Readiness.Text);
        Assert.Equal("ناقص: خدمة التوصيل", desk.Readiness.Text);
        Assert.False(till.IsDeliveryReady || desk.IsDeliveryReady);

        var raised = new List<string?>();
        desk.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        till.SelectedDeliveryService = till.DeliveryServices[0]; desk.SelectedDeliveryService = desk.DeliveryServices[0];

        Assert.Equal("✓ جاهز • التوصيل 30.00 ج", till.Readiness.Text);
        Assert.Equal("✓ جاهز • التوصيل 30.00 ج", desk.Readiness.Text);
        Assert.True(till.IsDeliveryReady && desk.IsDeliveryReady);
        Assert.Contains(nameof(desk.Readiness), raised);
        Assert.Contains(nameof(desk.IsDeliveryReady), raised);
    }

    [Fact]
    public async Task A_fix_kept_as_a_new_address_leaves_the_saved_one_alone()
    {
        var a = new Handler(); var b = new Handler();
        var till = await TillAsync(a); var desk = await DeskAsync(b);
        till.EditAddressCommand.Execute(till.SavedAddressCards[1]); desk.EditAddressCommand.Execute(desk.SavedAddressCards[1]);
        till.DeliveryAddressLine = desk.DeliveryAddressLine = TypedLine;

        till.SaveAddressAsNewCommand.Execute(null); desk.SaveAddressAsNewCommand.Execute(null);

        Assert.False(till.IsEditingAddress || desk.IsEditingAddress);
        Assert.Empty(a.Writes); Assert.Empty(b.Writes);
        Assert.Equal(("عباس العقاد", "12", "الحي الثامن"), (till.DeliveryStreet, till.DeliveryBuilding, till.DeliveryArea));
        Assert.Equal(("عباس العقاد", "12", "الحي الثامن"), (desk.DeliveryStreet, desk.DeliveryBuilding, desk.DeliveryArea));
        Assert.Null(till.SelectedSavedAddress); Assert.Null(desk.SelectedSavedAddress);
        Assert.DoesNotContain(till.SavedAddressCards, c => c.IsSelected);
        Assert.DoesNotContain(desk.SavedAddressCards, c => c.IsSelected);
        Assert.True(till.IsDeliveryReady && desk.IsDeliveryReady);
    }

    [Fact]
    public async Task A_fix_in_progress_is_not_ready_until_it_is_saved()
    {
        var a = new Handler(); var b = new Handler();
        var till = await TillAsync(a); var desk = await DeskAsync(b);
        Assert.True(till.IsDeliveryReady && desk.IsDeliveryReady);

        till.EditAddressCommand.Execute(till.SavedAddressCards[1]); desk.EditAddressCommand.Execute(desk.SavedAddressCards[1]);
        Assert.False(till.IsDeliveryReady || desk.IsDeliveryReady);
        Assert.Equal("ناقص: احفظ تصليح العنوان الأول", desk.Readiness.Text);

        till.DeliveryAddressLine = desk.DeliveryAddressLine = "شارع متصلح";
        await till.SaveAddressEditCommand.ExecuteAsync(null); await desk.SaveAddressEditCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "PUT old" }, a.Writes);
        Assert.True(till.IsDeliveryReady && desk.IsDeliveryReady);
    }

    [Fact]
    public async Task A_new_number_empties_the_line_the_chips_and_the_service()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        Assert.NotEmpty(till.DeliveryAddressLine); Assert.NotEmpty(desk.AddressLineChips);

        till.CustomerPhone = desk.CustomerPhone = Unknown;

        Assert.Equal(("", 0, null, ""), (till.DeliveryAddressLine, till.AddressLineChips.Count, till.SelectedDeliveryService, till.DeliveryServiceQuery));
        Assert.Equal(("", 0, null, ""), (desk.DeliveryAddressLine, desk.AddressLineChips.Count, desk.SelectedDeliveryService, desk.DeliveryServiceQuery));
    }

    [Fact]
    public async Task Leaving_delivery_and_coming_back_starts_an_empty_bar()
    {
        var till = await TillAsync(new(), Unknown);
        till.Cart.Add(new Cashier.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        till.CustomerName = "منى";
        till.DeliveryAddressLine = TypedLine;
        till.SelectedDeliveryService = till.DeliveryServices[0];

        till.OrderType = "takeaway";
        till.OrderType = "delivery";

        Assert.Equal(("", "", "", null), (till.CustomerPhone, till.CustomerName, till.DeliveryAddressLine, till.SelectedDeliveryService));
        Assert.Equal(10_000, till.GrandTotalPiastres);   // no delivery fee left over
    }

    /// <summary>Owner, 2026-12-26: as before the bar, paying for a delivery that is not ready opens the customer window on
    /// what is missing (2026-12-25 the button was greyed out).</summary>
    [Fact]
    public async Task Paying_for_a_delivery_that_is_not_ready_opens_the_customer_window()
    {
        var till = await TillAsync(new(), Unknown);
        till.CloseCustomerWindowCommand.Execute(null);
        till.Cart.Add(new Cashier.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        till.NotifyCheckoutAvailability();
        Assert.True(till.CanOpenCheckout);
        Assert.Equal("ناقص: اسم العميل", till.CheckoutBlockedReason);

        till.OpenCheckoutCommand.Execute(null);
        Assert.False(till.IsCheckoutOpen);
        Assert.True(till.IsCustomerWindowOpen);

        till.CustomerName = "منى";
        till.DeliveryAddressLine = TypedLine;
        till.SelectedDeliveryService = till.DeliveryServices[0];
        Assert.True(till.CanOpenCheckout);
    }

    [Fact]
    public async Task A_delivery_sold_on_the_till_saves_the_customer_once_from_the_order()
    {
        var handler = new Handler();
        var till = await TillAsync(handler, Unknown);
        till.Cart.Add(new Cashier.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        till.CustomerName = "منى";
        till.DeliveryAddressLine = TypedLine;
        till.SelectedDeliveryService = till.DeliveryServices[0];

        till.OpenCheckoutCommand.Execute(null);
        await till.SubmitPaymentCommand.ExecuteAsync(null);
        for (var i = 0; i < 50 && handler.Upserts.Count == 0; i++) await Task.Delay(10);

        var saved = Assert.Single(handler.Upserts);
        Assert.Equal((Unknown, "منى", "الحي السابع", "عباس العقاد", "12", "3", "4", null, "svc-7", "الحي السابع"),
            (saved.Phone, saved.Name, saved.Area, saved.Street, saved.Building, saved.Floor, saved.Apartment, saved.Landmark, saved.ServiceId, saved.ServiceName));
    }

    // Review 2026-12-26: the customer is saved after the sale now; a save that failed was not shown to anyone.
    [Fact]
    public async Task A_customer_not_saved_after_a_delivery_sale_is_said_under_the_order()
    {
        var handler = new Handler { RefuseUpsert = true };
        var till = await TillAsync(handler, Unknown);
        till.Cart.Add(new Cashier.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        till.CustomerName = "منى";
        till.DeliveryAddressLine = TypedLine;
        till.SelectedDeliveryService = till.DeliveryServices[0];

        till.OpenCheckoutCommand.Execute(null);
        await till.SubmitPaymentCommand.ExecuteAsync(null);
        for (var i = 0; i < 50 && till.PostSaleNotice is null; i++) await Task.Delay(10);

        Assert.Contains("ما اتحفظش", till.PostSaleNotice);
        Assert.Contains("مرفوض", till.PostSaleNotice);
    }

    /// <summary>Owner, 2026-12-26: «تسجيل» on a delivery that is not ready opens the customer window on what is missing and
    /// sends nothing.</summary>
    [Fact]
    public async Task Registering_a_delivery_that_is_not_ready_opens_the_customer_window()
    {
        var handler = new Handler();
        var desk = await DeskAsync(handler, Unknown);
        desk.IsShiftOpen = true;
        desk.CloseCustomerWindowCommand.Execute(null);
        desk.Cart.Add(new CallCenter.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        Assert.True(desk.CanRegisterOrder);

        await desk.SubmitOrderCommand.ExecuteAsync(null);

        Assert.True(desk.IsCustomerWindowOpen);
        Assert.Equal("ناقص: اسم العميل", desk.CheckoutError);
        Assert.Empty(handler.Upserts);
        desk.IsShiftOpen = false;
        Assert.False(desk.CanRegisterOrder);
    }

    [Fact]
    public async Task A_fix_not_saved_stops_the_call_center_order()
    {
        var handler = new Handler();
        var desk = await DeskAsync(handler);
        desk.Cart.Add(new CallCenter.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        desk.EditAddressCommand.Execute(desk.SavedAddressCards[1]);

        await desk.SubmitOrderCommand.ExecuteAsync(null);

        Assert.Equal("ناقص: احفظ تصليح العنوان الأول", desk.CheckoutError);
        Assert.True(desk.IsEditingAddress);
    }

    [Fact]
    public async Task A_new_address_for_a_known_customer_starts_an_empty_line()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());

        till.NewAddressCommand.Execute(null); desk.NewAddressCommand.Execute(null);

        Assert.Equal(("", null, null, "cus"), (till.DeliveryAddressLine, till.SelectedSavedAddress, till.SelectedDeliveryService, till.CustomerId));
        Assert.Equal(("", null, null, "cus"), (desk.DeliveryAddressLine, desk.SelectedSavedAddress, desk.SelectedDeliveryService, desk.CustomerId));
        Assert.Equal("أحمد", desk.CustomerName);
        Assert.DoesNotContain(desk.SavedAddressCards, c => c.IsSelected);
    }

    // ---------------- owner, 2026-12-25: two saved addresses that look like one place, merged by any order taker ----------------

    private sealed class MergeHandler : HttpMessageHandler
    {
        public List<CustomerAddressDto> Addresses = new()
        {
            new("a1", "مدينة نصر", "ش النصر", "3", null, null, null, "svc-7", null, DateTimeOffset.UtcNow.AddDays(-90), DateTimeOffset.UtcNow.AddDays(-10)),
            new("a2", "مدينة نصر", "شارع النصر", "عمارة 3", null, null, null, "svc-7", null, DateTimeOffset.UtcNow.AddDays(-90), DateTimeOffset.UtcNow.AddDays(-1)),
            new("far", "الحي الثامن", "شارع قديم", null, null, null, null, "svc-8", null, DateTimeOffset.UtcNow.AddDays(-90), DateTimeOffset.UtcNow.AddDays(-30)),
        };
        public MergeCustomerAddressesRequest? LastMerge;
        public bool Refuse;
        public TaskCompletionSource? Hold;
        /// <summary>The kept address as the server returns it, with parts filled from the merged one.</summary>
        public CustomerAddressDto? KeptAfterMerge;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/delivery/services") return Json(Services);
            if (path == "/api/customers/lookup")
                return request.RequestUri.Query.EndsWith(Phone) ? Json(Customer()) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path == "/api/customers/cus/addresses/merge")
            {
                LastMerge = JsonSerializer.Deserialize<MergeCustomerAddressesRequest>(await request.Content!.ReadAsStringAsync(ct), Web)!;
                if (Hold is not null) await Hold.Task;
                if (Refuse) return new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"error\":\"مرفوض من السيرفر\"}", Encoding.UTF8, "application/json") };
                Addresses.RemoveAll(a => LastMerge.MergeAddressIds.Contains(a.Id));
                if (KeptAfterMerge is { } kept) Addresses[Addresses.FindIndex(a => a.Id == kept.Id)] = kept;
                return Json(Customer());
            }
            return Json(Array.Empty<object>());
        }

        private CustomerDto Customer() => new("cus", Phone, "أحمد", Addresses.ToList(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Two_saved_addresses_of_one_place_show_as_one_pair()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        Assert.Empty(till.LookAlikeAddresses);

        var till2 = await TillMergeAsync(new()); var desk2 = await DeskMergeAsync(new());

        Assert.Equal(("a2", "a1"), Assert.Single(till2.LookAlikeAddresses) is var t ? (t.Keep.Id, t.Merge.Id) : default);
        Assert.Equal(("a2", "a1"), Assert.Single(desk2.LookAlikeAddresses) is var d ? (d.Keep.Id, d.Merge.Id) : default);
        Assert.Empty(desk.LookAlikeAddresses);
    }

    [Fact]
    public async Task Merging_keeps_the_recent_address_and_the_pair_goes()
    {
        var a = new MergeHandler(); var b = new MergeHandler();
        var till = await TillMergeAsync(a); var desk = await DeskMergeAsync(b);

        await till.MergeLookAlikeCommand.ExecuteAsync(till.LookAlikeAddresses[0]); await desk.MergeLookAlikeCommand.ExecuteAsync(desk.LookAlikeAddresses[0]);

        Assert.Equal(("a2", "a1"), (a.LastMerge!.KeepAddressId, Assert.Single(a.LastMerge.MergeAddressIds)));
        Assert.Equal(("a2", "a1"), (b.LastMerge!.KeepAddressId, Assert.Single(b.LastMerge.MergeAddressIds)));
        Assert.Equal(new[] { "a2", "far" }, till.SavedAddresses.Select(x => x.Id));
        Assert.Equal(new[] { "a2", "far" }, desk.SavedAddressCards.Select(x => x.Address.Id));
        Assert.Empty(till.LookAlikeAddresses); Assert.Empty(desk.LookAlikeAddresses);
    }

    [Fact]
    public async Task The_merged_address_in_use_becomes_the_kept_one()
    {
        var till = await TillMergeAsync(new()); var desk = await DeskMergeAsync(new());
        till.PickAddressCommand.Execute(till.SavedAddressCards.Single(c => c.Address.Id == "a1"));
        desk.PickAddressCommand.Execute(desk.SavedAddressCards.Single(c => c.Address.Id == "a1"));

        await till.MergeLookAlikeCommand.ExecuteAsync(till.LookAlikeAddresses[0]); await desk.MergeLookAlikeCommand.ExecuteAsync(desk.LookAlikeAddresses[0]);

        Assert.Equal(("a2", "شارع النصر"), (till.SelectedSavedAddress?.Id, till.DeliveryStreet));
        Assert.Equal(("a2", "شارع النصر"), (desk.SelectedSavedAddress?.Id, desk.DeliveryStreet));
        Assert.True(desk.SavedAddressCards.Single(c => c.Address.Id == "a2").IsSelected);
    }

    [Fact]
    public async Task The_kept_address_in_use_shows_the_parts_the_merge_brought()
    {
        // Seen on screen 2026-12-25: «ش الطيران» in use took «عمارة 7» from the merged address, and the line still said «الطيران».
        CustomerAddressDto Kept(MergeHandler h) => h.Addresses.Single(a => a.Id == "a2") with { Floor = "2" };
        var a = new MergeHandler(); a.KeptAfterMerge = Kept(a);
        var b = new MergeHandler(); b.KeptAfterMerge = Kept(b);
        var till = await TillMergeAsync(a); var desk = await DeskMergeAsync(b);
        till.PickAddressCommand.Execute(till.SavedAddressCards.Single(c => c.Address.Id == "a2"));
        desk.PickAddressCommand.Execute(desk.SavedAddressCards.Single(c => c.Address.Id == "a2"));

        await till.MergeLookAlikeCommand.ExecuteAsync(till.LookAlikeAddresses[0]); await desk.MergeLookAlikeCommand.ExecuteAsync(desk.LookAlikeAddresses[0]);

        Assert.Equal(("a2", "2"), (till.SelectedSavedAddress?.Id, till.DeliveryFloor));
        Assert.Equal(("a2", "2"), (desk.SelectedSavedAddress?.Id, desk.DeliveryFloor));
        Assert.Contains("دور 2", desk.DeliveryAddressLine);
    }

    [Fact]
    public async Task A_kept_address_typed_over_stays_as_typed()
    {
        var a = new MergeHandler(); a.KeptAfterMerge = a.Addresses.Single(x => x.Id == "a2") with { Floor = "2" };
        var desk = await DeskMergeAsync(a);
        desk.PickAddressCommand.Execute(desk.SavedAddressCards.Single(c => c.Address.Id == "a2"));
        desk.DeliveryApartment = "9";

        await desk.MergeLookAlikeCommand.ExecuteAsync(desk.LookAlikeAddresses[0]);

        Assert.Equal(("9", ""), (desk.DeliveryApartment, desk.DeliveryFloor ?? ""));
    }

    [Fact]
    public async Task A_refused_merge_shows_the_servers_words()
    {
        var till = await TillMergeAsync(new() { Refuse = true }); var desk = await DeskMergeAsync(new() { Refuse = true });

        await till.MergeLookAlikeCommand.ExecuteAsync(till.LookAlikeAddresses[0]); await desk.MergeLookAlikeCommand.ExecuteAsync(desk.LookAlikeAddresses[0]);

        Assert.Equal("مرفوض من السيرفر", till.SavedAddressError);
        Assert.Equal("مرفوض من السيرفر", desk.SavedAddressError);
        Assert.Single(till.LookAlikeAddresses); Assert.Equal(3, desk.SavedAddresses.Count);
    }

    [Fact]
    public async Task A_merge_answered_after_another_caller_is_ignored()
    {
        var a = new MergeHandler { Hold = new() }; var b = new MergeHandler { Hold = new() };
        var till = await TillMergeAsync(a); var desk = await DeskMergeAsync(b);

        var t = till.MergeLookAlikeCommand.ExecuteAsync(till.LookAlikeAddresses[0]); var d = desk.MergeLookAlikeCommand.ExecuteAsync(desk.LookAlikeAddresses[0]);
        till.CustomerPhone = desk.CustomerPhone = Unknown;
        a.Hold.SetResult(); b.Hold.SetResult();
        await t; await d;

        Assert.Empty(till.SavedAddresses); Assert.Empty(desk.SavedAddresses);
        Assert.Empty(till.LookAlikeAddresses); Assert.Empty(desk.LookAlikeAddresses);
    }

    private static async Task<Cashier.ViewModels.CashierViewModel> TillMergeAsync(MergeHandler handler)
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") }))
            { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());
        till.OrderType = "delivery";
        await till.LoadDeliveryServicesCommand.ExecuteAsync(null);
        till.CustomerPhone = Phone;
        await till.LookupCustomerCommand.ExecuteAsync(null);
        return till;
    }

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskMergeAsync(MergeHandler handler)
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") })) { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        desk.CustomerPhone = Phone;
        await desk.LookupCustomerCommand.ExecuteAsync(null);
        return desk;
    }

    // ---------------- owner, 2026-12-26 («خليه زي ما كان»): the customer's details in a window ----------------
    // 2026-12-25 the bar folded into one line above the menu; the owner wanted it back where it was: a line in the order panel
    // that opens a window, with the new bar inside.

    [Fact]
    public async Task The_order_panel_line_says_who_where_and_the_service()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());

        Assert.Equal("أحمد • 01012345678 • ورقة عمارة 13 دور 1 شقة 4 جنب الجامع، الحي السابع • خدمة الحي السابع 30.00 ج", desk.CustomerSideLine);
        Assert.Equal(desk.CustomerSideLine, till.CustomerSideLine);
        till.DeliveryNotes = "اتصل قبلها";
        Assert.EndsWith("• ملاحظات: اتصل قبلها", till.CustomerSideLine);
    }

    [Fact]
    public void Choosing_delivery_opens_the_window()
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(new HttpClient(new Handler()) { BaseAddress = new Uri("http://fixture.invalid") }))
            { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());
        Assert.False(till.IsCustomerWindowOpen);

        till.OrderType = "delivery";

        Assert.True(till.IsCustomerWindowOpen && till.IsAnyModalOpen);
        Assert.Equal("دوس هنا واكتب بيانات الزبون", till.CustomerSideLine);
    }

    [Fact]
    public async Task The_call_center_opens_the_window_for_its_first_delivery_once_the_shift_is_open()
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(
            new HttpClient(new Handler()) { BaseAddress = new Uri("http://fixture.invalid") })) { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        Assert.False(desk.IsCustomerWindowOpen);   // no shift: nothing can be taken

        desk.IsShiftOpen = true;

        Assert.True(desk.IsCustomerWindowOpen);
    }

    [Fact]
    public async Task A_known_customer_chosen_with_Enter_closes_the_window()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        desk.IsShiftOpen = true;
        till.OpenCustomerWindowCommand.Execute(null); desk.OpenCustomerWindowCommand.Execute(null);
        Assert.True(till.IsCustomerWindowOpen && desk.IsCustomerWindowOpen);

        till.CustomerSearchText = desk.CustomerSearchText = Phone;
        await till.PickFirstSearchResultCommand.ExecuteAsync(null); await desk.PickFirstSearchResultCommand.ExecuteAsync(null);

        Assert.False(till.IsCustomerWindowOpen || desk.IsCustomerWindowOpen);
    }

    [Fact]
    public async Task The_window_stays_open_while_a_new_customer_is_typed_and_Done_closes_it_once_ready()
    {
        var till = await TillAsync(new(), Unknown); var desk = await DeskAsync(new(), Unknown);
        desk.IsShiftOpen = true;
        till.OpenCustomerWindowCommand.Execute(null); desk.OpenCustomerWindowCommand.Execute(null);

        till.FinishCustomerWindowCommand.Execute(null); desk.FinishCustomerWindowCommand.Execute(null);
        Assert.True(till.IsCustomerWindowOpen && desk.IsCustomerWindowOpen);   // «تم» with the name missing: still open

        till.CustomerName = desk.CustomerName = "منى";
        till.DeliveryAddressLine = desk.DeliveryAddressLine = TypedLine;
        till.SelectedDeliveryService = till.DeliveryServices[0]; desk.SelectedDeliveryService = desk.DeliveryServices[0];
        Assert.True(till.IsDeliveryReady && desk.IsDeliveryReady);
        Assert.True(till.IsCustomerWindowOpen && desk.IsCustomerWindowOpen);   // ready, but still being typed in

        till.FinishCustomerWindowCommand.Execute(null); desk.FinishCustomerWindowCommand.Execute(null);
        Assert.False(till.IsCustomerWindowOpen || desk.IsCustomerWindowOpen);
    }

    [Fact]
    public async Task Escape_closes_the_window_even_with_something_missing()
    {
        var till = await TillAsync(new(), Unknown); var desk = await DeskAsync(new(), Unknown);
        till.OpenCustomerWindowCommand.Execute(null); desk.OpenCustomerWindowCommand.Execute(null);

        till.CloseCustomerWindowCommand.Execute(null); desk.CloseCustomerWindowCommand.Execute(null);

        Assert.False(till.IsCustomerWindowOpen || desk.IsCustomerWindowOpen);
        Assert.Equal("ناقص: اسم العميل", desk.Readiness.Text);   // the order panel still says what is missing
    }

    [Fact]
    public async Task Anything_missing_after_it_was_ready_opens_the_window_again()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        desk.IsShiftOpen = true;
        till.CloseCustomerWindowCommand.Execute(null); desk.CloseCustomerWindowCommand.Execute(null);

        till.SelectedDeliveryService = null; desk.SelectedDeliveryService = null;

        Assert.True(till.IsCustomerWindowOpen && desk.IsCustomerWindowOpen);
    }

    [Fact]
    public async Task A_new_order_after_a_ready_delivery_opens_the_window()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        desk.IsShiftOpen = true;
        till.CloseCustomerWindowCommand.Execute(null); desk.CloseCustomerWindowCommand.Execute(null);

        till.StartNewOrderCommand.Execute(null); desk.ClearOrderCommand.Execute(null);

        Assert.True(till.IsCustomerWindowOpen && desk.IsCustomerWindowOpen);
    }

    /// <summary>Seen on screen 2026-12-26: the order is cleared while it is still being sent, when nothing may open; the window
    /// opens for the next delivery as soon as the order is done.</summary>
    [Fact]
    public async Task After_a_delivery_is_sent_the_window_opens_for_the_next_one()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        desk.IsShiftOpen = true;
        till.CloseCustomerWindowCommand.Execute(null); desk.CloseCustomerWindowCommand.Execute(null);
        till.Cart.Add(new Cashier.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        desk.Cart.Add(new CallCenter.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });

        till.OpenCheckoutCommand.Execute(null);
        await till.SubmitPaymentCommand.ExecuteAsync(null);
        await desk.SubmitOrderCommand.ExecuteAsync(null);

        Assert.Empty(till.Cart);
        Assert.Empty(desk.Cart);
        Assert.True(till.IsCustomerWindowOpen && desk.IsCustomerWindowOpen);
    }

    [Fact]
    public async Task Leaving_delivery_on_the_till_closes_the_window()
    {
        var till = await TillAsync(new(), Unknown);
        Assert.True(till.IsCustomerWindowOpen);

        till.OrderType = "takeaway";

        Assert.False(till.IsCustomerWindowOpen);
    }
}
