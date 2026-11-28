namespace Falah.Infrastructure.Orders;

using Falah.Domain.Common;
using Falah.Domain.Pricing;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Pricing;

/// <summary>The offer checks a sale and an edit of a delivery order share (owner, 2026-11-25): a gift is earned by the
/// order's total, and an offer's daily / overall limit is not passed.</summary>
internal static class OrderOffers
{
    /// <summary>A gift is earned by what the customer actually pays (with or without the delivery fee, as the offer
    /// says) - the highest tier reached, its product and size, no more than its quantity. The gift lines are 0, so they
    /// never count towards their own threshold.</summary>
    public static void AssertGiftsEarned(IEnumerable<MenuPricingService.ResolvedItem> resolved, Money payableTotal, Money deliveryFee)
    {
        foreach (var gift in resolved.Where(r => r.GiftRule is not null).GroupBy(r => r.GiftRule!.Id))
        {
            var rule = gift.First().GiftRule!;
            var basis = PricingRules.GiftBasis(rule, payableTotal, deliveryFee);
            var tier = PricingRules.GiftTierFor(rule, basis)
                ?? throw new DomainException($"الطلب ما وصلش لمبلغ هدية «{rule.Name}» ({rule.GiftTiers.Min(t => t.Threshold.Piastres) / 100m:0.##} ج). شيل الهدية.");
            var lines = gift.Select(r => r.Item).ToList();
            if (lines.Any(l => l.ProductId != tier.ProductId || (tier.VariantId is not null && l.VariantId != tier.VariantId)))
                throw new DomainException($"هدية «{rule.Name}» للطلب ده {tier.Quantity} من صنف تاني - حدّث الهدية.");
            if (lines.Sum(l => l.Quantity) > tier.Quantity)
                throw new DomainException($"هدية «{rule.Name}» للطلب ده {tier.Quantity} بس.");
        }
    }

    /// <summary>An offer's daily / overall limit. <paramref name="alreadyCounted"/> is what the order being edited
    /// already holds of each offer (it is in the sold figures): only the pieces an edit adds are checked, so an edit
    /// that adds none is never refused for a limit reached since.</summary>
    public static async Task AssertLimitsAsync(FalahDbContext db, IReadOnlyCollection<MenuPricingService.ResolvedItem> resolved,
        DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyDictionary<string, OfferUsage.Sold>? alreadyCounted = null)
    {
        var limited = resolved.Select(r => r.OfferRule ?? r.GiftRule).Where(r => r is { MaxPerDay: not null } or { MaxTotal: not null })
            .DistinctBy(r => r!.Id).Select(r => r!).ToList();
        if (limited.Count == 0) return;
        var sold = await OfferUsage.SoldAsync(db, limited, nowUtc, ct);
        foreach (var rule in limited)
        {
            var here = resolved.Where(r => (r.OfferRule ?? r.GiftRule)?.Id == rule.Id).Sum(r => r.Item.Quantity);
            var mine = alreadyCounted?.GetValueOrDefault(rule.Id) ?? default;
            var s = sold.GetValueOrDefault(rule.Id);
            var addedToday = here - mine.Today;
            var addedTotal = here - mine.Total;
            if (rule.MaxPerDay is { } day && addedToday > 0 && s.Today + addedToday > day)
                throw new DomainException($"العرض «{rule.Name}» فاضل منه {Math.Max(0, day - s.Today)} قطعة النهارده بس.");
            if (rule.MaxTotal is { } total && addedTotal > 0 && s.Total + addedTotal > total)
                throw new DomainException($"العرض «{rule.Name}» فاضل منه {Math.Max(0, total - s.Total)} قطعة بس.");
        }
    }
}
