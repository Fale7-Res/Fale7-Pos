using Falah.Domain.Customers;
using Xunit;

namespace Falah.Domain.Tests;

/// <summary>Owner, 2026-12-22: «ميكانيزم يظبط العناوين ويصححها» - what is fixed silently (spacing, digits, the words «شارع»,
/// «عمارة», «دور», «شقة»), how two spellings of one address are known to be the same, and how a street that carries the
/// building, floor and flat is split.</summary>
public class AddressTextTests
{
    [Theory]
    [InlineData("  مدينة   نصر ", "مدينة نصر")]
    [InlineData("عباس ـــ العقاد", "عباس العقاد")]
    [InlineData("١٣", "13")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Clean_fixes_spacing_tatweel_and_digits_and_keeps_the_letters(string? typed, string? stored) =>
        Assert.Equal(stored, AddressText.Clean(typed));

    [Theory]
    [InlineData(AddressPart.Street, "شارع ورقة", "ورقة")]
    [InlineData(AddressPart.Street, "ش. ورقة", "ورقة")]
    [InlineData(AddressPart.Street, "ش ورقة", "ورقة")]
    [InlineData(AddressPart.Street, "شبرا", "شبرا")]
    [InlineData(AddressPart.Building, "عمارة ١٣", "13")]
    [InlineData(AddressPart.Building, "عماره 13", "13")]
    [InlineData(AddressPart.Building, "ع 13", "13")]
    [InlineData(AddressPart.Building, "برج 5", "برج 5")]
    [InlineData(AddressPart.Floor, "الدور 3", "3")]
    [InlineData(AddressPart.Floor, "دور الأرضي", "الأرضي")]
    [InlineData(AddressPart.Apartment, "شقه 4", "4")]
    public void A_part_loses_its_own_label_word(AddressPart part, string typed, string stored) =>
        Assert.Equal(stored, AddressText.CleanPart(typed, part));

    [Theory]
    [InlineData("مدينة نصر", "مدينه نصر")]
    [InlineData("الأمل", "الامل")]
    [InlineData("المعادى", "المعادي")]
    [InlineData("عباس العقاد،", "عباس  العقاد")]
    public void Spellings_people_mix_have_one_key(string a, string b) =>
        Assert.Equal(AddressText.Key(a, AddressPart.Area), AddressText.Key(b, AddressPart.Area));

    [Fact]
    public void Two_spellings_of_one_address_match_and_a_different_building_does_not()
    {
        var saved = new CustomerAddress("a", "c", "مدينة نصر", "شارع عباس العقاد", "عمارة 12", "1", "4", null, null);
        Assert.True(CustomerRules.AddressMatches(saved, "مدينه نصر", "ش عباس العقاد", "١٢", "دور 1", "شقة 4"));
        Assert.False(CustomerRules.AddressMatches(saved, "مدينة نصر", "عباس العقاد", "13", "1", "4"));
    }

    [Fact]
    public void A_street_carrying_building_floor_and_flat_is_split()
    {
        var split = AddressText.SplitStreet("ورقة عمارة 13 دور 1 شقة 4");
        Assert.Equal(new AddressSplit("ورقة", "13", "1", "4"), split);
        Assert.Equal(new AddressSplit("ش النصر", "برج 5", null, null), AddressText.SplitStreet("ش النصر، برج 5"));
    }

    [Theory]
    [InlineData("ورقة")]
    [InlineData("عمارة 13")]
    [InlineData("")]
    [InlineData("شارع 9")]
    public void A_street_with_nothing_to_split_or_nothing_left_is_not_split(string street) =>
        Assert.Null(AddressText.SplitStreet(street));

    [Theory]
    [InlineData("عباس العقاد", "عباس العقااد", true)]
    [InlineData("عباس العقاد", "عباس", false)]
    [InlineData("ورقة", "ورقه", true)]
    [InlineData("مكرم عبيد", "الطيران", false)]
    [InlineData("9", "8", false)]
    public void Close_spellings_of_a_street_are_told_from_different_streets(string a, string b, bool close) =>
        Assert.Equal(close, AddressText.LooksLikeSameStreet(a, b));
    private static CustomerAddress Saved(string area, string street, string? building = null, string? floor = null, string? apartment = null) =>
        new("a", "c", area, street, building, floor, apartment, null, null);

    [Theory]
    [InlineData("مدينه نصر", "عباس العقااد", "12", true)]      // a slip in the street, the same building
    [InlineData("مدينة نصر", "ش عباس العقاد", null, true)]     // the same street, the building not given
    [InlineData("مدينة نصر", "عباس العقاد", "14", false)]      // another building
    [InlineData("المعادي", "عباس العقاد", "12", false)]        // another area
    [InlineData("مدينة نصر", "مكرم عبيد", "12", false)]        // another street
    public void Two_saved_addresses_are_the_same_place_only_when_nothing_tells_them_apart(string area, string street, string? building, bool same) =>
        Assert.Equal(same, AddressText.SamePlace(Saved("مدينة نصر", "عباس العقاد", "12", "1"), Saved(area, street, building, "1")));

    [Fact]
    public void Another_floor_or_flat_is_another_place() =>
        Assert.False(AddressText.SamePlace(Saved("مدينة نصر", "عباس العقاد", "12", "1", "4"), Saved("مدينة نصر", "عباس العقاد", "12", "2", "4")));

    [Fact]
    public void A_paper_never_prints_a_label_twice() =>
        Assert.Equal("مدينة نصر، ش ورقة، عمارة 13، دور 3، شقة 4",
            Falah.Domain.Delivery.DeliveryRules.ComposeDeliveryAddress("مدينة نصر", "ورقة", "عماره 13", "الدور 3", "شقه 4", null));
    [Theory]
    [InlineData(AddressPart.Building, "عمر بن الخطاب")]
    [InlineData(AddressPart.Building, "عمارات العبور")]
    [InlineData(AddressPart.Building, "عزبة النخل")]
    [InlineData(AddressPart.Apartment, "شققي")]
    [InlineData(AddressPart.Floor, "دورين")]
    public void A_name_that_only_begins_like_a_label_keeps_every_letter(AddressPart part, string typed) =>
        Assert.Equal(typed, AddressText.CleanPart(typed, part));

    [Theory]
    [InlineData("شارع الدورة")]
    [InlineData("برج العرب")]
    [InlineData("مساكن الشقق")]
    public void A_label_word_inside_a_street_name_is_not_split_off(string street) =>
        Assert.Null(AddressText.SplitStreet(street));

    [Fact]
    public void A_tower_with_its_number_is_split_off() =>
        Assert.Equal(new AddressSplit("التحرير", "برج 5", null, null), AddressText.SplitStreet("التحرير برج 5"));
}
