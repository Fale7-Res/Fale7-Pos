using Falah.Application.Delivery;
using Falah.Application.Menu;
using Falah.Application.Orders;
using Falah.Client.Ordering;

namespace Falah.Client.Tests;

/// <summary>Owner, restaurant trial 2026-11-27: editing a delivery order before it leaves - its lines open in a
/// dialog, items are added from the menu or taken off, and the whole new list is sent (the server prices it).</summary>
public class OrderEditDraftTests
{
    private static MenuResponse Menu() => new(new[]
    {
        new MenuCategoryDto("c1", "سندوتشات", null, new[]
        {
            new MenuProductDto("kofta", "كفتة", 10_000, true, true, new[] { new MenuVariantDto("k-s", "صمون", 10_000), new MenuVariantDto("k-f", "فرنساوي", 11_000) },
                Array.Empty<MenuOfferDto>(), "Charcoal"),
            new MenuProductDto("pepsi", "بيبسي", 2_000, false, true, Array.Empty<MenuVariantDto>(), Array.Empty<MenuOfferDto>(), null),
            new MenuProductDto("hidden", "صنف مخفي", 5_000, false, false, Array.Empty<MenuVariantDto>(), Array.Empty<MenuOfferDto>(), null),
        }),
    }, Array.Empty<string>());

    private static OrderDetailsDto Order(params OrderItemDto[] items) => new(
        "o1", "د12", 1, "delivery", "cash", items, 0, 0, 0, items.Sum(i => i.TotalPricePiastres), 0, 0, "pending", false, null, 0,
        DateTimeOffset.UtcNow, "u1", "أحمد", "010", null, null, null, null, null, null, null, null, "svc", "توصيل", 0, 0, "s1");

    private static OrderEditDraft Draft() => OrderEditDraft.From(
        Order(new OrderItemDto("كفتة", "صمون", 10_000, 1, 10_000, null, "حار", "kofta", "k-s"),
              new OrderItemDto("بيبسي", null, 2_000, 1, 2_000, null, null, "pepsi", null)), Menu());

    [Fact]
    public void The_order_opens_with_its_lines_and_unchanged()
    {
        var draft = Draft();
        Assert.Equal(2, draft.Lines.Count);
        Assert.Equal("كفتة - صمون", draft.Lines[0].Display);
        Assert.False(draft.IsChanged);
        Assert.Equal(12_000, draft.ItemsPiastres);
    }

    [Fact]
    public void Changing_delivery_address_is_an_edit_and_preserves_the_structured_fields()
    {
        var draft = OrderEditDraft.From(Order(new OrderItemDto("كفتة", "صمون", 10_000, 1, 10_000, null, null, "kofta", "k-s")) with
        {
            DeliveryArea = "المنطقة أ",
            DeliveryStreet = "شارع النصر",
            DeliveryBuilding = "5",
            DeliveryFloor = "2",
            DeliveryApartment = "4",
            DeliveryLandmark = "بجوار الصيدلية",
            DeliveryNotes = "اتصل عند الوصول",
        }, Menu());

        Assert.False(draft.IsChanged);
        draft.DeliveryStreet = "شارع التحرير";
        Assert.True(draft.IsChanged);
        Assert.Equal(new DeliveryOrderAddressUpdate("المنطقة أ", "شارع التحرير", "5", "2", "4", "بجوار الصيدلية", "اتصل عند الوصول"),
            draft.ToAddressUpdate());
    }

    [Fact]
    public void Changing_delivery_service_marks_the_draft_changed_and_shows_the_selected_service_fee()
    {
        var current = new DeliveryServiceDto("svc-1", "توصيل قريب", 0, true, "u1", DateTimeOffset.UtcNow);
        var newService = new DeliveryServiceDto("svc-2", "توصيل بعيد", 2_500, true, "u1", DateTimeOffset.UtcNow);
        var order = Order(new OrderItemDto("كفتة", "صمون", 10_000, 1, 10_000, null, null, "kofta", "k-s")) with
        {
            DeliveryServiceId = "svc-1",
            DeliveryServiceName = "توصيل قريب",
            DeliveryFeePiastres = 0,
        };
        var draft = OrderEditDraft.From(order, Menu(), new[] { current, newService });

        Assert.False(draft.IsChanged);
        draft.DeliveryServiceId = "svc-2";
        Assert.True(draft.IsChanged);
        Assert.Equal(2_500, draft.SelectedDeliveryFeePiastres);
        Assert.Equal("25 ج", draft.DeliveryFeeDisplay);
    }

    /// <summary>Owner, 2026-12-08: changing the delivery service of an order meant scrolling a list of some 350 services.
    /// It is searched by typing, as on the new-order screen - spelling differences aside - and the box opens on the current one.</summary>
    [Fact]
    public void The_delivery_service_of_an_order_being_edited_is_found_by_typing()
    {
        var near = new DeliveryServiceDto("svc-1", "توصيل قريب", 0, true, "u1", DateTimeOffset.UtcNow);
        var seventh = new DeliveryServiceDto("svc-7", "الحي السابع", 2_000, true, "u1", DateTimeOffset.UtcNow);
        var eighth = new DeliveryServiceDto("svc-8", "الحي الثامن", 2_500, true, "u1", DateTimeOffset.UtcNow);
        var order = Order(new OrderItemDto("كفتة", "صمون", 10_000, 1, 10_000, null, null, "kofta", "k-s")) with
        {
            DeliveryServiceId = "svc-1", DeliveryServiceName = "توصيل قريب", DeliveryFeePiastres = 0,
        };
        var draft = OrderEditDraft.From(order, Menu(), new[] { near, seventh, eighth });
        Assert.Equal("توصيل قريب", draft.ServiceQuery);

        draft.SearchServices("الحى");   // typed with ى
        Assert.Equal(new[] { "svc-7", "svc-8" }, draft.ServiceSuggestions.Select(s => s.Id).OrderBy(id => id));
        Assert.Equal("svc-1", draft.DeliveryServiceId);   // nothing chosen yet

        draft.ChooseService(seventh);
        Assert.Equal("svc-7", draft.DeliveryServiceId);
        Assert.Equal("الحي السابع", draft.ServiceQuery);
        Assert.Equal(2_000, draft.SelectedDeliveryFeePiastres);
        Assert.True(draft.IsChanged);

        draft.SearchServices("الحي الثامن");   // the whole name typed is a choice too
        Assert.Equal("svc-8", draft.DeliveryServiceId);
    }

    [Fact]
    public void Taking_off_and_adding_items_builds_the_new_list_keeping_the_notes()
    {
        var draft = Draft();
        draft.Remove(draft.Lines.Single(l => l.ProductId == "pepsi"));
        draft.Search = "كفت";
        draft.Add(draft.Results.Single(r => r.VariantId == "k-f"));
        draft.Increase(draft.Lines.Single(l => l.VariantId == "k-f"));

        Assert.True(draft.IsChanged);
        var items = draft.ToItems();
        Assert.Contains(items, i => i.ProductId == "kofta" && i.VariantId == "k-s" && i.Quantity == 1 && i.Notes == "حار");
        Assert.Contains(items, i => i.ProductId == "kofta" && i.VariantId == "k-f" && i.Quantity == 2);
        Assert.DoesNotContain(items, i => i.ProductId == "pepsi");
        Assert.Equal(10_000 + 22_000, draft.ItemsPiastres);
    }

    [Fact]
    public void Adding_the_same_choice_again_raises_its_quantity_and_lowering_to_zero_takes_it_off()
    {
        var draft = Draft();
        draft.Search = "بيبس";
        draft.Add(draft.Results.Single());
        Assert.Equal(2, draft.Lines.Single(l => l.ProductId == "pepsi").Quantity);

        var pepsi = draft.Lines.Single(l => l.ProductId == "pepsi");
        draft.Decrease(pepsi);
        draft.Decrease(pepsi);
        Assert.DoesNotContain(draft.Lines, l => l.ProductId == "pepsi");
    }

    [Fact]
    public void The_search_offers_only_items_on_sale_with_each_size()
    {
        var draft = Draft();
        draft.Search = "";
        Assert.Empty(draft.Results);
        draft.Search = "ك";
        Assert.Equal(new[] { "كفتة - صمون", "كفتة - فرنساوي" }, draft.Results.Select(r => r.Display));
        draft.Search = "مخفي";
        Assert.Empty(draft.Results);
    }

    /// <summary>Review 2026-11-28: an edit used to send every line without its offer, so the server charged a kept
    /// offer line at the full price and a gift at its price.</summary>
    [Fact]
    public void A_line_sold_under_an_offer_or_a_gift_keeps_it_and_its_price()
    {
        var draft = OrderEditDraft.From(Order(
            new OrderItemDto("كفتة", "صمون", 6_000, 2, 12_000, "عرض الكفتة", null, "kofta", "k-s", "rule-kofta"),
            new OrderItemDto("بيبسي", null, 0, 1, 0, "هدية البيبسي", null, "pepsi", null, "rule-gift")), Menu());

        Assert.Equal(12_000, draft.ItemsPiastres);
        Assert.Equal("كفتة - صمون (عرض الكفتة)", draft.Lines[0].Display);
        var items = draft.ToItems();
        Assert.Contains(items, i => i.ProductId == "kofta" && i.RequestedPriceRuleId == "rule-kofta" && i.Quantity == 2);
        Assert.Contains(items, i => i.ProductId == "pepsi" && i.RequestedPriceRuleId == "rule-gift");

        // The same item added from the menu is a line of its own at the menu price, not more of the offer or the gift.
        draft.Search = "بيبس";
        draft.Add(draft.Results.Single());
        Assert.Equal(2, draft.Lines.Count(l => l.ProductId == "pepsi"));
        Assert.Contains(draft.ToItems(), i => i.ProductId == "pepsi" && i.RequestedPriceRuleId is null && i.Quantity == 1);
        Assert.Equal(14_000, draft.ItemsPiastres);
    }
}
