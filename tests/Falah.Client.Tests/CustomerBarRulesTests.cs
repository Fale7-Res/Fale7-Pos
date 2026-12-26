using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Client.Ordering;
using Falah.Domain.Customers;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-25 (the customer bar): the line above «تسجيل» that says ready or exactly what is missing, the
/// warning on two saved addresses that look like one place, and the pieces a one-line address was understood as.</summary>
public sealed class CustomerBarRulesTests
{
    private static DeliveryServiceDto Service(long? fee) => new("s1", "مدينة نصر", fee, true, "owner", DateTimeOffset.UtcNow);

    private static CustomerAddressDto Address(string id, string street, string? building, int minutesAgo, string area = "مدينة نصر") =>
        new(id, area, street, building, null, null, null, "s1", "مدينة نصر",
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMinutes(-minutesAgo));

    [Fact]
    public void Ready_says_the_delivery_fee() =>
        Assert.Equal(new DeliveryReadiness(true, "✓ جاهز • التوصيل 30.00 ج"), CustomerBarRules.Readiness(null, false, Service(3_000)));

    [Fact]
    public void A_service_without_a_fee_is_ready_at_nothing() =>
        Assert.Equal(new DeliveryReadiness(true, "✓ جاهز • التوصيل 0.00 ج"), CustomerBarRules.Readiness(null, false, Service(null)));

    [Theory]
    [InlineData("", "أحمد", true, "م", "ش", "ناقص: رقم الهاتف")]
    [InlineData("010", "", true, "م", "ش", "ناقص: اسم العميل")]
    [InlineData("010", "أحمد", false, "م", "ش", "ناقص: خدمة التوصيل")]
    [InlineData("010", "أحمد", true, "", "ش", "ناقص: المنطقة")]
    [InlineData("010", "أحمد", true, "م", " ", "ناقص: الشارع")]
    public void Not_ready_names_the_first_missing_part(string phone, string name, bool hasService, string area, string street, string text)
    {
        var service = hasService ? Service(3_000) : null;
        var missing = CustomerBarRules.FirstMissing(phone, name, service, area, street);
        Assert.Equal(new DeliveryReadiness(false, text), CustomerBarRules.Readiness(missing, false, service));
    }

    [Fact]
    public void Nothing_missing_is_null() =>
        Assert.Null(CustomerBarRules.FirstMissing("01012345678", "أحمد", Service(3_000), "مدينة نصر", "عباس العقاد"));

    [Fact]
    public void An_unsaved_fix_comes_first() =>
        Assert.Equal(new DeliveryReadiness(false, "ناقص: احفظ تصليح العنوان الأول"), CustomerBarRules.Readiness(null, true, Service(3_000)));

    [Fact]
    public void Two_spellings_of_one_place_are_a_pair_keeping_the_one_used_last()
    {
        var old = Address("a1", "ش النصر", "3", minutesAgo: 600);
        var recent = Address("a2", "شارع النصر", "عمارة 3", minutesAgo: 5);

        var pair = Assert.Single(CustomerBarRules.LookAlikes(new[] { old, recent }));

        Assert.Equal(("a2", "a1"), (pair.Keep.Id, pair.Merge.Id));
    }

    [Fact]
    public void Another_building_or_area_is_another_place()
    {
        Assert.Empty(CustomerBarRules.LookAlikes(new[] { Address("a1", "شارع النصر", "3", 10), Address("a2", "شارع النصر", "5", 5) }));
        Assert.Empty(CustomerBarRules.LookAlikes(new[] { Address("a1", "شارع النصر", "3", 10), Address("a2", "شارع النصر", "3", 5, area: "التجمع") }));
    }

    [Fact]
    public void Three_look_alikes_keep_the_same_one()
    {
        var pairs = CustomerBarRules.LookAlikes(new[]
        {
            Address("a1", "ش النصر", "3", 600), Address("a2", "شارع النصر", "3", 5), Address("a3", "النصر", null, 60),
        });

        Assert.Equal(new[] { ("a2", "a3"), ("a2", "a1") }, pairs.Select(p => (p.Keep.Id, p.Merge.Id)));
    }

    [Fact]
    public void The_chips_show_how_the_line_was_understood()
    {
        var chips = CustomerBarRules.Chips(AddressLine.Parse("عباس العقاد عماره 12 الدور التالت شقه 4 جنب بنك مصر"));

        Assert.Equal(new[]
        {
            new AddressLineChip("الشارع", "عباس العقاد"), new AddressLineChip("عمارة", "12"), new AddressLineChip("دور", "3"),
            new AddressLineChip("شقة", "4"), new AddressLineChip("علامة", "جنب بنك مصر"),
        }, chips);
        Assert.Empty(CustomerBarRules.Chips(null));
        Assert.Equal(new[] { new AddressLineChip("الشارع", "التسعين") }, CustomerBarRules.Chips(AddressLine.Parse("التسعين")));
    }

    [Fact]
    public void A_saved_address_reads_as_its_one_line()
    {
        var address = new CustomerAddressDto("a1", "مدينة نصر", "عباس العقاد", "12", "3", "4", "جنب بنك مصر", "s1", null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Assert.Equal("عباس العقاد عمارة 12 دور 3 شقة 4 جنب بنك مصر", CustomerBarRules.LineOf(address));
    }

    // Owner, 2026-12-25 («واخد جزء كبير فوق»): a ready bar folds into this one line.
    [Fact]
    public void The_folded_line_says_who_where_and_the_service_with_its_fee() =>
        Assert.Equal("أحمد • 01012345678 • عباس العقاد عمارة 12، مدينة نصر • خدمة مدينة نصر 30.00 ج",
            CustomerBarRules.Summary("أحمد", "01012345678", "عباس العقاد عمارة 12", "مدينة نصر", Service(3_000), " "));

    [Fact]
    public void The_folded_line_ends_with_the_notes_for_the_driver() =>
        Assert.Equal("أحمد • 01012345678 • عباس العقاد، مدينة نصر • خدمة مدينة نصر 0.00 ج • ملاحظات: اتصل قبلها",
            CustomerBarRules.Summary(" أحمد ", "01012345678", "عباس العقاد", "مدينة نصر", Service(null), " اتصل قبلها "));

    // Owner, 2026-12-26 («خليه زي ما كان»): the same line sits in the order panel and opens the customer window; before a
    // service is chosen it says what is there so far, and with nothing typed it asks for the customer.
    [Fact]
    public void The_order_panel_line_says_what_is_there_so_far_without_an_empty_service() =>
        Assert.Equal("منى • 01198765432", CustomerBarRules.Summary("منى", "01198765432", "", " ", null, null));

    [Fact]
    public void With_nothing_typed_the_order_panel_line_asks_for_the_customer()
    {
        Assert.Equal("", CustomerBarRules.Summary(" ", "", null, null, null, null));
        Assert.Equal("دوس هنا واكتب بيانات الزبون", CustomerBarRules.SideLine(" ", "", null, null, null, null));
        Assert.Equal("منى • 01198765432", CustomerBarRules.SideLine("منى", "01198765432", null, null, null, null));
    }
}
