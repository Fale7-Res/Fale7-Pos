namespace Falah.Client.Tests;

using Falah.Client.CashierWinUI.Services;
using Xunit;

/// <summary>Owner, 2026-12-31: «فى جزاء بتاع الورديه بتاع القفل عايز يقول الفرق زياده وله نقص» - the close-shift difference
/// says in words whether the drawer is short or over, instead of a bare number whose minus sign is easy to miss.</summary>
public class CashDifferenceTextTests
{
    [Theory]
    [InlineData(-196_900L, "عجز 1,969.00 ج")]
    [InlineData(12_000L, "زيادة 120.00 ج")]
    [InlineData(-50L, "عجز 0.50 ج")]
    [InlineData(0L, "مطابق")]
    public void The_difference_says_short_or_over(long piastres, string expected) =>
        Assert.Equal(expected, DisplayLabels.CashDifference(piastres));

    [Fact]
    public void An_unknown_difference_shows_a_dash() =>
        Assert.Equal("—", DisplayLabels.CashDifference(null));
}
