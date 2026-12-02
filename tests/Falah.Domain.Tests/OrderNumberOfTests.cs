using Falah.Domain.Orders;
using Xunit;

namespace Falah.Domain.Tests;

/// <summary>Audit 2026-12-02: the next printed number is the highest one issued plus one, so a pickup that moved into the shift keeping its number
/// can never be numbered again.</summary>
public class OrderNumberOfTests
{
    [Theory]
    [InlineData("#5", 5)]
    [InlineData("د12", 12)]
    [InlineData("#0128", 128)]      // the older four-digit numbers
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("ORD-9", 0)]
    public void A_printed_number_reads_as_its_count(string? printed, long expected) => Assert.Equal(expected, OrderNumbering.NumberOf(printed));
}
