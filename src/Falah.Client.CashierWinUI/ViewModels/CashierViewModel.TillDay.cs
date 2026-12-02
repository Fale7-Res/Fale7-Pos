using CommunityToolkit.Mvvm.ComponentModel;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>Owner, 2026-11-28: closing and reopening the business day from the till's «افتح الوردية» card
/// (<see cref="TillBusinessDayViewModel"/>), for a cashier granted those permissions.</summary>
public partial class CashierViewModel
{
    private TillBusinessDayViewModel? _tillDay;

    public TillBusinessDayViewModel TillDay
    {
        get
        {
            if (_tillDay is not null) return _tillDay;
            _tillDay = new TillBusinessDayViewModel(_session);
            _tillDay.DayChanged += note => { OpenShiftError = null; TillDayNote = note; };
            _tillDay.PendingRequested += intent => _ = ShowPendingAsync(intent);   // a blocker's button for the till itself
            return _tillDay;
        }
    }

    /// <summary>What the last close or reopen of the day did, under the open-shift card.</summary>
    [ObservableProperty] private string? _tillDayNote;

    /// <summary>A shift refused because today's day is already closed: offers the reopen to whoever may.</summary>
    private async Task OfferReopenAfterRefusedOpenAsync()
    {
        try { await TillDay.FindTodaysClosedDayAsync(); }
        catch (Exception ex) { Falah.Client.Diagnostics.ClientLog.Write("WARN", $"business day lookup failed: {ex.Message}"); }
    }
}
