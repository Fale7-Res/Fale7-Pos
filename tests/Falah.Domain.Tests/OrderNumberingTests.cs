namespace Falah.Domain.Tests;

using Falah.Domain.Orders;
using Xunit;

public class OrderNumberingTests
{
    [Theory]
    [InlineData(OrderType.Takeaway, 1, "#1")]
    [InlineData(OrderType.Pickup, 27, "#27")]
    [InlineData(OrderType.Delivery, 1, "د1")]
    [InlineData(OrderType.Delivery, 135, "د135")]
    public void Takeaway_is_a_plain_number_and_delivery_carries_the_letter(OrderType type, long number, string expected) =>
        Assert.Equal(expected, OrderNumbering.Format(type, number));

    [Theory]
    [InlineData("5", "#5")]
    [InlineData(" #5 ", "#5")]
    [InlineData("005", "#5")]
    [InlineData("٥", "#5")]
    [InlineData("د5", "د5")]
    [InlineData("د 5", "د5")]
    [InlineData("د٥", "د5")]
    [InlineData("#0128", "#128")]
    public void A_typed_number_reads_as_the_number_on_the_ticket(string typed, string expected)
    {
        Assert.True(OrderNumbering.TryNormalize(typed, out var number));
        Assert.Equal(expected, number);
    }

    [Theory]
    [InlineData("")]
    [InlineData("د")]
    [InlineData("abc")]
    [InlineData("0")]
    public void Anything_else_is_not_an_order_number(string typed) =>
        Assert.False(OrderNumbering.TryNormalize(typed, out _));
}
