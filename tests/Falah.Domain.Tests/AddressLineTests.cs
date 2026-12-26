using Falah.Domain.Customers;
using Xunit;

namespace Falah.Domain.Tests;

/// <summary>Owner, 2026-12-25 (the customer bar): the address is typed in one line, the way the caller says it, and split
/// into street, building, floor, flat and landmark; a saved address is shown back as one line that splits the same way.</summary>
public class AddressLineTests
{
    [Fact]
    public void A_whole_spoken_address_is_split_into_its_parts() =>
        Assert.Equal(new AddressLineParts("عباس العقاد", "12", "3", "4", "جنب بنك مصر"),
            AddressLine.Parse("عباس العقاد عماره 12 الدور التالت شقه 4 جنب بنك مصر"));

    [Fact]
    public void The_short_building_label_and_a_bare_floor_number_are_read() =>
        Assert.Equal(new AddressLineParts("مكرم عبيد", "5", "2", null, null), AddressLine.Parse("مكرم عبيد ع 5 دور 2"));

    [Theory]
    [InlineData("الأرضي", "0")]
    [InlineData("الارضي", "0")]
    [InlineData("الأول", "1")]
    [InlineData("الاول", "1")]
    [InlineData("التاني", "2")]
    [InlineData("الثاني", "2")]
    [InlineData("التالت", "3")]
    [InlineData("الثالث", "3")]
    [InlineData("الرابع", "4")]
    [InlineData("الخامس", "5")]
    [InlineData("السادس", "6")]
    [InlineData("السابع", "7")]
    [InlineData("التامن", "8")]
    [InlineData("الثامن", "8")]
    [InlineData("التاسع", "9")]
    [InlineData("العاشر", "10")]
    [InlineData("3", "3")]
    public void Floor_words_become_numbers(string word, string floor)
    {
        Assert.Equal(new AddressLineParts("شارع النصر", null, floor, null, null), AddressLine.Parse($"شارع النصر الدور {word}"));
        Assert.Equal(floor, AddressLine.Parse($"شارع النصر دور {word}")?.Floor);
    }

    [Theory]
    [InlineData("جنب")]
    [InlineData("بجوار")]
    [InlineData("قدام")]
    [InlineData("أمام")]
    [InlineData("امام")]
    [InlineData("خلف")]
    [InlineData("ورا")]
    [InlineData("عند")]
    [InlineData("بعد")]
    [InlineData("قبل")]
    public void A_landmark_word_and_what_follows_it_is_the_landmark(string marker) =>
        Assert.Equal(new AddressLineParts("التسعين الشمالي", null, null, null, $"{marker} مول العرب"),
            AddressLine.Parse($"التسعين الشمالي {marker} مول العرب"));

    [Theory]
    [InlineData("شارع 9")]
    [InlineData("التسعين")]
    [InlineData("26 يوليو")]
    [InlineData("عمر بن الخطاب")]
    [InlineData("الدورة")]
    public void Numbered_street_names_stay_in_the_street(string street) =>
        Assert.Equal(new AddressLineParts(street, null, null, null, null), AddressLine.Parse(street));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void An_empty_line_is_null(string? line) => Assert.Null(AddressLine.Parse(line));

    // Review 2026-12-26: «عمارة 12 دور 3» typed before the street used to become the street, and the order counted as ready.
    [Fact]
    public void Parts_without_a_street_keep_their_parts_and_leave_the_street_empty() =>
        Assert.Equal(new AddressLineParts("", "12", "3", null, null), AddressLine.Parse("عمارة 12 دور 3"));

    // Review 2026-12-26: a saved landmark written without «جنب/أمام...» was lost (or joined to the street) on the first edit.
    [Fact]
    public void A_landmark_without_a_marker_word_reads_back_after_an_edit()
    {
        var line = AddressLine.Compose("عباس العقاد", "12", null, null, "بنك مصر");
        Assert.Equal(new AddressLineParts("عباس العقاد", "13", null, null, "بنك مصر"), AddressLine.Parse(line.Replace("12", "13")));
    }

    [Theory]
    [InlineData("علامة")]
    [InlineData("علامه")]
    public void The_word_alama_opens_the_landmark_and_is_not_kept(string word) =>
        Assert.Equal(new AddressLineParts("التسعين", null, null, null, "مول العرب"), AddressLine.Parse($"التسعين {word} مول العرب"));

    // Review 2026-12-26: the caller says the landmark first and the building after it.
    [Fact]
    public void Parts_said_after_the_landmark_are_still_parts() =>
        Assert.Equal(new AddressLineParts("عباس العقاد", "12", "3", null, "جنب بنك مصر"),
            AddressLine.Parse("عباس العقاد جنب بنك مصر عمارة 12 دور 3"));

    [Fact]
    public void A_landmark_that_is_a_building_stays_the_landmark() =>
        Assert.Equal(new AddressLineParts("عباس العقاد", null, null, null, "جنب عمارة 12"), AddressLine.Parse("عباس العقاد جنب عمارة 12"));

    [Fact]
    public void A_line_is_composed_with_labels_and_without_empty_parts()
    {
        Assert.Equal("عباس العقاد عمارة 12 دور 3 شقة 4 جنب بنك مصر", AddressLine.Compose("عباس العقاد", "12", "3", "4", "جنب بنك مصر"));
        Assert.Equal("مكرم عبيد عمارة 5", AddressLine.Compose("مكرم عبيد", "5", null, " ", null));
        Assert.Equal("النصر برج 3 دور 0", AddressLine.Compose("النصر", "برج 3", "0", null, null));
    }

    [Theory]
    [InlineData("عباس العقاد", "12", "3", "4", "جنب بنك مصر")]
    [InlineData("مكرم عبيد", "5", "2", null, null)]
    [InlineData("التسعين الشمالي", null, null, null, "قدام مول العرب")]
    [InlineData("التسعين الشمالي", "7", null, null, "مول العرب")]
    [InlineData("شارع 9", "أ", "0", "12", null)]
    [InlineData("النصر", "برج 3", null, null, null)]
    public void A_composed_line_reads_back_the_same(string street, string? building, string? floor, string? apartment, string? landmark) =>
        Assert.Equal(new AddressLineParts(street, building, floor, apartment, landmark),
            AddressLine.Parse(AddressLine.Compose(street, building, floor, apartment, landmark)));

    [Fact]
    public void Same_place_by_parts_answers_as_for_saved_addresses()
    {
        Assert.True(AddressText.SamePlace(new AddressParts("مدينة نصر", "ش عباس العقاد", "12", "1", null),
            new AddressParts("مدينة نصر", "عباس العقاد", null, "1", null)));
        Assert.False(AddressText.SamePlace(new AddressParts("مدينة نصر", "عباس العقاد", "12", "1", "4"),
            new AddressParts("مدينة نصر", "عباس العقاد", "12", "2", "4")));
    }
}
