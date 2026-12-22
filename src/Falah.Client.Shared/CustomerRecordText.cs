using System.Globalization;
using Falah.Application.Customers;

namespace Falah.Client.Ordering;

/// <summary>
/// Owner, 2026-12-22: how a customer's record reads - on the customers page (orders, first and last, what they came to) and,
/// while an order is taken, the warning that orders never reached this customer before (failed or returned). Dates are the
/// station's own (Cairo); the figures are the server's (<see cref="CustomerHistoryDto"/>).
/// </summary>
public static class CustomerRecordText
{
    public static string? UndeliveredWarning(CustomerHistoryDto? history)
    {
        if (history is not { UndeliveredCount: > 0 } h) return null;
        var why = $"{(h.LastUndeliveredAtUtc is { } at ? Day(at) : "")}{(string.IsNullOrWhiteSpace(h.LastUndeliveredReason) ? "" : $": {h.LastUndeliveredReason}")}";
        return h.UndeliveredCount == 1
            ? $"⚠ العميل ده فيه أوردر ما اتسلمش قبل كده ({why})."
            : $"⚠ العميل ده فيه {h.UndeliveredCount} أوردرات ما اتسلمتش قبل كده - آخر مرة {why}.";
    }

    public static IReadOnlyList<string> Lines(CustomerHistoryDto? history)
    {
        if (history is not { OrderCount: > 0 } h) return new[] { "لسه ما طلبش قبل كده." };
        var lines = new List<string> { $"عدد الطلبات: {h.OrderCount}" };
        if (h.FirstOrderAtUtc is { } first) lines.Add($"أول طلب: {Day(first)}");
        if (h.LastOrderAtUtc is { } last)
            lines.Add($"آخر طلب: {Day(last)}{(string.IsNullOrWhiteSpace(h.LastOrderNumber) ? "" : $" - رقم {h.LastOrderNumber}")}");
        lines.Add($"إجمالي طلباته: {Egp(h.OrdersTotalPiastres)} (بعد المرتجعات، من غير الملغي)");
        return lines;
    }

    private static string Day(DateTimeOffset at) => at.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    /// <summary>The stations' own money format (CashInput.Display): display only, from integer piastres.</summary>
    private static string Egp(long piastres) => (piastres / 100m).ToString("#,##0.00", CultureInfo.InvariantCulture) + " ج";
}
