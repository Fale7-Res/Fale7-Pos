using Falah.Application.BusinessDay;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>
/// Owner, 2026-12-02: a blocker that only says what stands in the way sends the owner hunting for the screen that resolves it. Each
/// row is the server's blocker plus a button that opens exactly that screen: an open shift to the shifts, a transfer nobody confirmed
/// to the till's pending transfers, a pickup nobody paid to the awaiting pickups, a driver's cash to the delivery board.
/// A blocker with nothing to open (a checklist item, a reconciliation check) has no button.
/// </summary>
public sealed record BlockerRow(CloseBlockerDto Blocker, string? ActionLabel, string? NavKey, string? Intent)
{
    /// <summary>What the till opens its order lookup on: the transfers waiting for a confirmation.</summary>
    public const string PendingTransfers = "pending-transfers";
    /// <summary>What the till opens its order lookup on: the pickups waiting to be paid.</summary>
    public const string AwaitingPickups = "awaiting-pickups";

    /// <summary>What a screen says when the button cannot open its target (no such screen for this user, or an operation still unresolved).</summary>
    public const string CannotOpen = "مش مسموحلك تفتح الشاشة دي، أو فيه عملية لسه ما خلصتش. اطلب من حد عنده الصلاحية أو خلّص العملية الأول.";

    public string Message => Blocker.Message;
    public bool HasAction => ActionLabel is not null;

    public static BlockerRow For(CloseBlockerDto blocker) => blocker.Code switch
    {
        "OPEN_SHIFT" => new(blocker, "اقفلها", "shifts", null),
        "PENDING_ELECTRONIC_PAYMENT" => new(blocker, "راجع التحويل", "cashier", PendingTransfers),
        "UNCOLLECTED_PICKUP" => new(blocker, "حصّل أو الغي", "cashier", AwaitingPickups),
        "UNSETTLED_DRIVER_CUSTODY" or "UNSETTLED_DRIVER_BALANCE" => new(blocker, "سوّي السائق", "delivery", null),
        "UNFINISHED_DELIVERY" => new(blocker, "افتح التوصيل", "delivery", null),
        _ => new(blocker, null, null, null),
    };
}
