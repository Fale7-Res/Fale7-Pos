using Falah.Application.Orders;

namespace Falah.Client.Ordering;

/// <summary>
/// Owner, 2026-12-02: the order queue (deliveries and pickups) can be searched - by the number on the paper, the customer's name or
/// phone, the address or area, the driver. «177», «#177», «د12» and Arabic-Indic digits all find the order; the board keeps its
/// stages and every card its buttons (edit, cancel, hand over) - only the cards shown are narrowed.
/// </summary>
public static class QueueSearch
{
    public static IReadOnlyList<QueueOrderDto> Filter(IReadOnlyList<QueueOrderDto> all, string? query)
    {
        var q = Normalize(query);
        if (q.Length == 0) return all;
        bool Has(string? value) => value is not null && Normalize(value).Contains(q, StringComparison.CurrentCultureIgnoreCase);
        return all.Where(o => Has(o.OrderNumber) || Has(o.CustomerName) || Has(o.CustomerPhone) || Has(o.DeliveryAddress)
            || Has(o.DeliveryArea) || Has(o.DriverName) || Has(o.DeliveryServiceName)).ToList();
    }

    /// <summary>Trimmed, with Arabic-Indic (٠-٩) and Persian (۰-۹) digits read as the Latin digits the papers print.</summary>
    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var chars = text.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is >= '\u0660' and <= '\u0669') chars[i] = (char)('0' + (chars[i] - '\u0660'));
            else if (chars[i] is >= '\u06F0' and <= '\u06F9') chars[i] = (char)('0' + (chars[i] - '\u06F0'));
        }
        return new string(chars);
    }
}
