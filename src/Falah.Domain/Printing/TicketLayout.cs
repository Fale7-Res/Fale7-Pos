namespace Falah.Domain.Printing;

/// <summary>
/// The shared visual vocabulary every Falah ticket is built from.
///
/// This exists so the tickets look like one system rather than six. Each composition in PrintRules
/// decides WHAT a ticket says; this decides how a brand line, an order number, an item table or a
/// money line is shaped, once. Without it every route re-invents its own column widths and its own
/// idea of a separator, and they drift apart the first time one of them is edited.
///
/// The column percentages are not arbitrary. They were measured against the real 80mm printer:
/// the quantity column at 14% broke the word "الكمية" across two lines, which Arabic must never do,
/// so the priced table settles at 42/20/17/21 and the unpriced station table at 55/27/18.
/// </summary>
internal static class TicketLayout
{
    // Priced table (cashier, delivery, call center).
    private const int ColItem = 42;
    private const int ColVariant = 20;
    private const int ColQty = 17;
    private const int ColPrice = 21;

    // Unpriced station table (charcoal, grill) - the price column's share is given back to the
    // item name, which is what a cook actually reads.
    // Owner, 2026-11-28: the rows are large now; the item name takes the room (quantity as narrow as the cashier
    // table's, whose «الكمية» caption never breaks).
    private const int StationItem = 58;
    private const int StationVariant = 26;
    private const int StationQty = 16;

    /// <summary>Shown when an item has no variant. A dash states "nothing here"; an empty cell
    /// reads as a rendering fault.</summary>
    internal const string NoValue = "—";

    internal static TicketElement Brand(string restaurantName) =>
        new TicketText(restaurantName, Bold: true, Align: TicketAlign.Center, Size: TicketTextSize.Large);

    internal static TicketElement Caption(string text) =>
        new TicketText(text, Align: TicketAlign.Center);

    /// <summary>The line under the restaurant name. Comes from Settings (SubName), never hardcoded -
    /// it is the owner's own wording and they can change it without a rebuild.</summary>
    internal static TicketElement Tagline(string text) =>
        new TicketText(text, Align: TicketAlign.Center, Size: TicketTextSize.Large);

    /// <summary>Date and time as one compact row, each in its own cell.
    ///
    /// Two cells rather than one string because "18-09-2026 02:08 م" mixes a Latin-digit run with an
    /// Arabic meridiem inside a right-to-left line, and the bidi algorithm reorders the pieces of
    /// such a run in ways that read wrong on paper. Separate cells give each its own run and fix the
    /// order by construction.</summary>
    internal static TicketElement DateTimeRow(string date, string time) =>
        new TicketRow(new[]
        {
            new TicketCell(date, 50, TicketAlign.Center),
            new TicketCell(time, 50, TicketAlign.Center),
        }, TicketTextSize.Large);

    // ---- Cashier ticket vocabulary --------------------------------------------------------------
    // Used by the till's two tickets only; the other routes keep the helpers above until they are
    // reviewed in their own right, so redesigning the cashier cannot move them by side effect.
    //
    // Sized for the printer's real 576-dot raster (528 dots between the safe margins). Plain rows,
    // thin rules, no inverted bands and no boxed grid: on paper, whitespace and weight separate the
    // content better than ink does.

    // The item table. The product name takes the width the wider canvas bought; quantity is wide
    // enough that the header word "الكمية" can never break mid-word.
    private const int CashItem = 62;
    private const int CashQty = 16;
    private const int CashPrice = 22;

    /// <summary>The top of every customer paper (paper redesign 2026-11-17): the logo, the name, the
    /// owner's own sub-name from Settings, and a thin rule. The cashier receipt leaves the logo out
    /// (owner, 2026-11-18); the driver's paper keeps it.</summary>
    internal static IEnumerable<TicketElement> CustomerHeader(ReceiptHeader header, bool withLogo = true)
    {
        if (withLogo) yield return new TicketLogo();
        yield return Brand(header.RestaurantName);
        if (!string.IsNullOrWhiteSpace(header.SubName)) yield return Tagline(header.SubName.Trim());
        yield return ThinRule();
    }

    internal static TicketElement BrandTitle(string restaurantName) =>
        new TicketText(restaurantName, Bold: true, Align: TicketAlign.Center, Size: TicketTextSize.Title);

    internal static TicketElement ThinRule() => new TicketRule(TicketRuleStyle.Thin);

    /// <summary>The Falah signature: a short centred rule under the brand name. The only ornament
    /// the tickets carry, so it stays recognisable rather than decorative.</summary>
    internal static TicketElement AccentRule() => new TicketRule(TicketRuleStyle.Accent);

    internal static TicketElement DashedRule() => new TicketRule(TicketRuleStyle.Dashed);

    internal static TicketElement CenteredLine(string text, bool bold = false, TicketTextSize size = TicketTextSize.Large) =>
        new TicketText(text, Bold: bold, Align: TicketAlign.Center, Size: size);

    /// <summary>Two facts side by side, one pinned to each edge - how the metadata breathes without
    /// taking a line each.</summary>
    internal static TicketElement InfoPair(string start, string end) =>
        new TicketRow(new[]
        {
            new TicketCell(start, 50, TicketAlign.Start),
            new TicketCell(end, 50, TicketAlign.End),
        }, TicketTextSize.Large);

    /// <summary>A section's title in white on a full-width black band (owner, Amendment 1, 2026-11-17:
    /// "lines, separators and clarity"). Every section of every paper opens this way.</summary>
    internal static TicketElement SectionBand(string title) =>
        new TicketRow(new[] { new TicketCell(title, 100, TicketAlign.Center, Bold: true) }, TicketTextSize.Large, Inverted: true);

    /// <summary>A note or offer inside the item grid, joined to the item row above it.</summary>
    internal static TicketElement GridNote(string text, bool bold = false, TicketTextSize size = TicketTextSize.Normal) =>
        new TicketRow(new[] { new TicketCell(text, 100, TicketAlign.Start, bold) }, size, Boxed: true, Continuation: true);

    /// <summary>Column captions a size down from the rows beneath them - they label the table, they
    /// are not part of it. The table is a ruled grid (Amendment 1).</summary>
    /// <remarks>Owner, 2026-11-28: the quantity first (at the reading edge), then the item, then the price.</remarks>
    internal static TicketElement CashierItemHeader() =>
        new TicketRow(new[]
        {
            new TicketCell("الكمية", CashQty, TicketAlign.Center, Bold: true),
            new TicketCell("الصنف", CashItem, Bold: true),
            new TicketCell("السعر", CashPrice, TicketAlign.End, Bold: true),
        }, Boxed: true);

    /// <summary>Quantity bold and centred, price at the far edge: two numbers on one row, placed and
    /// weighted so they can never be read as each other.</summary>
    internal static TicketElement CashierItemRow(TicketItem item) =>
        new TicketRow(new[]
        {
            new TicketCell(item.Quantity.ToString(), CashQty, TicketAlign.Center, Bold: true),
            new TicketCell(string.IsNullOrWhiteSpace(item.VariantName)
                ? item.ProductName : $"{item.ProductName} - {item.VariantName}", CashItem, Bold: true),
            new TicketCell(TicketFormat.Amount(item.TotalPrice), CashPrice, TicketAlign.End),
        }, TicketTextSize.Large, Boxed: true);

    /// <summary>A note or offer qualifying the item directly above it, inside the grid under its item.</summary>
    internal static TicketElement CashierItemNote(string text) => GridNote(text, size: TicketTextSize.Large);

    internal static TicketElement Rule() => new TicketRule();

    internal static TicketElement Space() => new TicketRule(TicketRuleStyle.Blank);

    /// <summary>The order number on an operational ticket: large enough to find across a kitchen,
    /// without taking the space the items need.
    ///
    /// The number gets a line of its own rather than sharing one with its label. That is partly
    /// hierarchy - it is the thing anyone picking up this ticket looks for first - and partly
    /// correctness: "#" is a bidi-neutral character, so inside an Arabic line it inherits the
    /// paragraph's right-to-left direction and renders on the wrong side of the digits
    /// ("رقم الطلب 0172#"). Alone on its line the number is its own run and reads "#0172".</summary>
    internal static IEnumerable<TicketElement> LargeOrderNumber(string orderNumber)
    {
        yield return new TicketText("رقم الطلب", Align: TicketAlign.Center);
        yield return new TicketText(orderNumber, Bold: true, Align: TicketAlign.Center, Size: TicketTextSize.Huge);
    }

    /// <summary>The top of every paper that is not the customer's (paper redesign 2026-11-17): the
    /// restaurant's name small, what this paper is large, the order number when it is about one
    /// order, and a heavy rule closing the header.</summary>
    internal static IEnumerable<TicketElement> InternalHeader(string restaurantName, string title, string? orderNumber = null)
    {
        yield return new TicketText(restaurantName, Bold: true, Align: TicketAlign.Center);
        yield return new TicketText(title, Bold: true, Align: TicketAlign.Center, Size: TicketTextSize.Title);
        if (orderNumber is not null)
            foreach (var element in LargeOrderNumber(orderNumber)) yield return element;
        yield return new TicketRule(TicketRuleStyle.Heavy);
    }

    /// <summary>Owner, 2026-11-28: the top of a prep paper (the kitchens', the order taken by phone) was too big. The
    /// paper's name a size down, the number a size down and without its «رقم الطلب» caption - still the largest
    /// thing on the paper - so the items get the room.</summary>
    internal static IEnumerable<TicketElement> PrepHeader(string restaurantName, string title, string orderNumber)
    {
        yield return new TicketText(restaurantName, Bold: true, Align: TicketAlign.Center);
        yield return new TicketText(title, Bold: true, Align: TicketAlign.Center, Size: TicketTextSize.Large);
        yield return new TicketText(orderNumber, Bold: true, Align: TicketAlign.Center, Size: TicketTextSize.Title);
        yield return new TicketRule(TicketRuleStyle.Heavy);
    }

    /// <summary>The close of every paper that is not the customer's: a thin rule and the paper's own
    /// one-line caption.</summary>
    internal static IEnumerable<TicketElement> Footer(string caption, bool afterGrid = false)
    {
        // A ruled grid closes itself; a thin rule right under its bottom edge read as a doubled line.
        if (!afterGrid) yield return ThinRule();
        yield return Caption(caption);
    }

    internal static TicketElement Field(string label, string value) => new TicketText($"{label}: {value}");

    /// <summary>A slip's own title under the brand: what this piece of paper is.</summary>
    internal static TicketElement SlipTitle(string text) =>
        new TicketText(text, Bold: true, Align: TicketAlign.Center, Size: TicketTextSize.Large);

    /// <summary>A label at the reading edge and its value at the other, in body size. The slips'
    /// metadata lines - deliberately the same shape as MoneyLine so labels and values line up
    /// whether the value is a name, a time or an amount.</summary>
    internal static TicketElement SlipLine(string label, string value, bool bold = false,
        TicketTextSize size = TicketTextSize.Large) =>
        new TicketRow(new[]
        {
            new TicketCell(label, 52, TicketAlign.Start, bold),
            new TicketCell(value, 48, TicketAlign.End, bold),
        }, size, FitStart: true);

    /// <summary>A label and an amount on one line, pinned to opposite edges. Two real columns, not
    /// padding: under a proportional RTL font a padded string does not line up, and every total on
    /// the ticket has to sit in the same place to be scannable.</summary>
    internal static TicketElement MoneyLine(string label, string amount, bool bold = false,
        TicketTextSize size = TicketTextSize.Normal) =>
        new TicketRow(new[]
        {
            new TicketCell(label, 60, TicketAlign.Start, bold),
            new TicketCell(amount, 40, TicketAlign.End, bold),
        }, size, FitStart: true);

    /// <remarks>Owner, 2026-11-28: the quantity first (at the reading edge), then the item, its size, then the price.</remarks>
    internal static TicketElement ItemTableHeader(bool withPrice) => withPrice
        ? new TicketRow(new[]
        {
            new TicketCell("الكمية", ColQty, TicketAlign.Center, Bold: true),
            new TicketCell("الصنف", ColItem, Bold: true),
            new TicketCell("الحجم", ColVariant, Bold: true),
            new TicketCell("السعر", ColPrice, TicketAlign.End, Bold: true),
        }, Boxed: true)
        : new TicketRow(new[]
        {
            new TicketCell("الكمية", StationQty, TicketAlign.Center, Bold: true),
            new TicketCell("الصنف", StationItem, Bold: true),
            new TicketCell("الحجم", StationVariant, Bold: true),
        }, Boxed: true);

    /// <summary>Quantity is bold and centred while the price is plain and edge-aligned, so the two
    /// numbers on a row can never be read as each other. A prep paper's table (no price) is the largest part of the
    /// paper, in regular weight with only the quantity bold (owner, 2026-11-28: big, but not heavy).</summary>
    internal static TicketElement ItemRow(TicketItem item, bool withPrice) => withPrice
        ? new TicketRow(new[]
        {
            new TicketCell(item.Quantity.ToString(), ColQty, TicketAlign.Center, Bold: true),
            new TicketCell(item.ProductName, ColItem),
            new TicketCell(VariantOf(item), ColVariant),
            new TicketCell(TicketFormat.Amount(item.TotalPrice), ColPrice, TicketAlign.End),
        }, Boxed: true)
        : new TicketRow(new[]
        {
            new TicketCell(item.Quantity.ToString(), StationQty, TicketAlign.Center, Bold: true),
            new TicketCell(item.ProductName, StationItem),
            new TicketCell(VariantOf(item), StationVariant),
        }, TicketTextSize.Large, Boxed: true);

    /// <summary>An order amendment is another row in the same preparation item grid. The signed
    /// quantity shows direction and the item cell spells out the action, so kitchen staff can spot
    /// additions/removals without a separate banner at the top or a second table.</summary>
    internal static TicketElement AmendmentItemRow(Orders.AmendmentChange change)
    {
        var action = change.QuantityDelta > 0 ? "زيادة" : "إلغاء";
        return new TicketRow(new[]
        {
            new TicketCell(Math.Abs(change.QuantityDelta).ToString(), StationQty, TicketAlign.Center, Bold: true),
            new TicketCell($"{action}: {change.ProductName}", StationItem, Bold: true),
            new TicketCell(string.IsNullOrWhiteSpace(change.VariantName) ? NoValue : change.VariantName!, StationVariant),
        }, TicketTextSize.Large, Boxed: true);
    }

    internal static string VariantOf(TicketItem item) =>
        string.IsNullOrWhiteSpace(item.VariantName) ? NoValue : item.VariantName!;

    /// <summary>Anything qualifying the item directly above it - a modifier, a kitchen note, the
    /// offer that set its price. Emitted immediately after the row and before the next separator,
    /// so it reads as belonging to that item rather than floating between two of them.</summary>
    internal static IEnumerable<TicketElement> ItemAnnotations(TicketItem item, bool withPriceRule)
    {
        if (!string.IsNullOrWhiteSpace(item.Notes))
            yield return withPriceRule ? GridNote($"ملاحظات: {item.Notes}", bold: true) : GridNote($"ملاحظات: {item.Notes}", size: TicketTextSize.Large);
        if (withPriceRule && OfferNote(item) is { } offer)
            yield return GridNote(offer);
    }

    /// <summary>The offer line under a priced item: «عرض: name (بدل 95 ج)», or «هدية: name» for a gift - a line given
    /// free by an offer (owner, 2026-11-25). Null without an offer.</summary>
    internal static string? OfferNote(TicketItem item)
    {
        if (string.IsNullOrWhiteSpace(item.PriceRuleName)) return null;
        if (!item.UnitPrice.IsPositive && item.ListUnitPrice is { IsPositive: true }) return $"هدية: {item.PriceRuleName}";
        return $"عرض: {item.PriceRuleName}" + (item.ListUnitPrice is { IsPositive: true } list ? $" (بدل {TicketFormat.Amount(list)})" : "");
    }
}
