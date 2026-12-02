namespace Falah.Domain.Orders;

/// <summary>
/// Owner, restaurant trial 2026-11-27: the number everyone reads off a ticket is short and restarts. Takeaway counts
/// from #1 in every shift; delivery orders count from د1 for the whole business day (a delivery taken in the morning is
/// often still on the board in the evening, and the driver keeps the day's numbering). The «د» keeps a delivery from
/// being mistaken for the takeaway with the same number. The order's sequence number stays unique for everything else.
/// </summary>
public static class OrderNumbering
{
    public const string DeliveryPrefix = "د";

    public static string Format(OrderType type, long number) =>
        type == OrderType.Delivery ? $"{DeliveryPrefix}{number}" : $"#{number}";

    /// <summary>The count a printed number carries - 5 for «#5», 12 for «د12», 128 for the older «#0128»; 0 for anything else. The next
    /// number of a shift (or day) is the highest one already issued plus one: counting the orders instead repeats a number once an order
    /// moves between shifts (an unpaid pickup collected in a later shift keeps the number it was given).</summary>
    public static long NumberOf(string? orderNumber)
    {
        if (string.IsNullOrWhiteSpace(orderNumber)) return 0;
        var text = orderNumber.Trim().TrimStart('#');
        if (text.StartsWith(DeliveryPrefix, StringComparison.Ordinal)) text = text.Substring(DeliveryPrefix.Length);
        return long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    /// <summary>What a person typed - "5", "#5", "٥", "د5", "د 5", "د٥" - as the number printed on the ticket.</summary>
    public static bool TryNormalize(string? typed, out string orderNumber)
    {
        orderNumber = "";
        if (string.IsNullOrWhiteSpace(typed)) return false;
        var text = typed.Trim();
        var delivery = text.StartsWith(DeliveryPrefix, StringComparison.Ordinal);
        if (delivery) text = text.Substring(DeliveryPrefix.Length);
        if (!OrderNumberInput.TryParseSequence(text.Replace(" ", ""), out var number)) return false;
        orderNumber = delivery ? $"{DeliveryPrefix}{number}" : $"#{number}";
        return true;
    }
}
