namespace Falah.Domain.Orders;

/// <summary>One line of an order as the kitchen and the station's copy read it - kept with the amendment, so the
/// ticket printed later can say what changed.</summary>
public sealed record AmendmentLine(string ProductName, string? VariantName, string? Notes, int Quantity, string? PreparationStation);

/// <summary>What an amendment did to one item: +n added, -n taken off.</summary>
public sealed record AmendmentChange(string ProductName, string? VariantName, string? Notes, int QuantityDelta, string? PreparationStation);

/// <summary>
/// Owner, restaurant trial 2026-11-27: a cash-on-delivery order still at the restaurant can be edited - items added or
/// taken off - and keeps its number, marked «معدّل». The kitchen is told only what changed, each kitchen its own items.
/// </summary>
public static class OrderAmendment
{
    public static IReadOnlyList<AmendmentChange> Diff(IEnumerable<AmendmentLine> before, IEnumerable<AmendmentLine> after)
    {
        static (string, string, string) Key(AmendmentLine l) => (l.ProductName, l.VariantName ?? "", (l.Notes ?? "").Trim());
        var was = before.GroupBy(Key).ToDictionary(g => g.Key, g => (Qty: g.Sum(l => l.Quantity), Line: g.First()));
        var now = after.GroupBy(Key).ToDictionary(g => g.Key, g => (Qty: g.Sum(l => l.Quantity), Line: g.First()));

        var changes = new List<AmendmentChange>();
        foreach (var (key, n) in now)
        {
            var delta = n.Qty - (was.TryGetValue(key, out var w) ? w.Qty : 0);
            if (delta != 0) changes.Add(Change(n.Line, delta));
        }
        foreach (var (key, w) in was)
            if (!now.ContainsKey(key)) changes.Add(Change(w.Line, -w.Qty));
        return changes;
    }

    /// <summary>A kitchen's changes; null (the station's own copy) is all of them.</summary>
    public static IReadOnlyList<AmendmentChange> ForStation(IEnumerable<AmendmentChange> changes, string? station) =>
        changes.Where(c => station is null || string.Equals(c.PreparationStation, station, StringComparison.Ordinal)).ToList();

    /// <summary>Owner, 2026-12-11: «الزيادة بتطبع هي بس بملاحظاتها» - a paper whose changes only add prints the additions alone;
    /// one that also takes anything off (an item or part of a quantity) prints the whole order as it now is.</summary>
    public static bool OnlyAdditions(IReadOnlyCollection<AmendmentChange> changes) =>
        changes.Count > 0 && changes.All(c => c.QuantityDelta > 0);

    private static AmendmentChange Change(AmendmentLine line, int delta) =>
        new(line.ProductName, line.VariantName, string.IsNullOrWhiteSpace(line.Notes) ? null : line.Notes.Trim(), delta, line.PreparationStation);
}
