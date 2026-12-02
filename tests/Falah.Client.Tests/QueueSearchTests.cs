using Falah.Application.Orders;
using Falah.Client.Ordering;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-02: the order queue is searched by the number on the paper, the name, the phone, the address or the driver -
/// pickups included - so an order can be found, edited or cancelled from the board.</summary>
public sealed class QueueSearchTests
{
    private static QueueOrderDto Order(string id, string number, string type, string? name = null, string? phone = null,
        string? address = null, string? driver = null) =>
        new(id, number, type, name, phone, null, address, 5_000, "cash", type == "pickup" ? "pay_at_counter" : "cash_on_delivery",
            "new", "جديد", null, null, true, false, false, null, null, null, driver, 0, false, null,
            DateTimeOffset.UtcNow, null, null, null, false);

    private static readonly IReadOnlyList<QueueOrderDto> Queue = new[]
    {
        Order("a", "#177", "pickup", "منى علي", "01011112222"),
        Order("b", "#18", "pickup", "أحمد", "01099998888"),
        Order("c", "د12", "delivery", "كريم", "01233334444", "المعادي - شارع 9", "محمود"),
        Order("d", "#1770", "takeaway"),
    };

    private static string[] Ids(string? query) => QueueSearch.Filter(Queue, query).Select(o => o.OrderId).ToArray();

    [Fact]
    public void Nothing_typed_leaves_the_whole_queue() => Assert.Equal(new[] { "a", "b", "c", "d" }, Ids("  "));

    [Theory]
    [InlineData("177", new[] { "a", "d" })]         // the number on the paper, with or without «#»
    [InlineData("#177", new[] { "a", "d" })]
    [InlineData("١٧٧", new[] { "a", "d" })]         // Arabic-Indic digits typed on an Arabic keyboard
    [InlineData("د12", new[] { "c" })]
    [InlineData("منى", new[] { "a" })]              // a pickup's customer
    [InlineData("0109999", new[] { "b" })]          // part of a phone
    [InlineData("شارع 9", new[] { "c" })]           // the address
    [InlineData("محمود", new[] { "c" })]            // the driver
    [InlineData("غير موجود", new string[0])]
    public void A_typed_text_narrows_the_cards(string query, string[] expected) => Assert.Equal(expected, Ids(query));
}
