using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.BusinessDay;
using Falah.Client.CashierWinUI.Services;
using Falah.Domain.Common;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>
/// Owner, 2026-11-28: «الصلاحيات تتفعل بجد». A cashier granted «إغلاق يوم العمل» / «إعادة فتح يوم العمل» works from
/// the till itself - no management screen. With no shift open, the till's «افتح الوردية» card offers:
/// - «إغلاق يوم العمل»: what still keeps the day open (the server's own blockers, in its words), the closing
///   checklist to tick, then the close;
/// - «إعادة فتح يوم العمل»: when today's day is already closed (a shift cannot open on it), with a reason.
/// Opening the day needs nothing here: opening a shift starts it (2026-11-09). The server checks every step against
/// the same permissions; an answer that never came back is sent again with the same request id.
/// </summary>
public partial class TillBusinessDayViewModel : ObservableObject
{
    private readonly AppSession _session;
    private CloseBusinessDayRequest? _pendingClose;
    private ReopenBusinessDayRequest? _pendingReopen;

    public TillBusinessDayViewModel(AppSession session) => _session = session;

    /// <summary>Raised after the day was closed or reopened, with the line the till shows.</summary>
    public event Action<string>? DayChanged;

    public bool CanCloseDay => _session.HasPermission("business_day_close");
    public bool CanReopenDay => _session.HasPermission("business_day_reopen");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen), nameof(IsCloseMode), nameof(IsReopenMode), nameof(Title))]
    private string? _mode;   // "close" | "reopen" | null

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(CanConfirmClose))]
    private BusinessDayDto? _day;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmClose), nameof(CanConfirmReopen), nameof(CanChangeChecklist))]
    private bool _isBusy;

    [ObservableProperty] private string? _error;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfirmReopen))] private string _reopenReason = "";

    /// <summary>Today's closed day, found when a shift could not open on it.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OffersReopen))] private BusinessDayDto? _reopenTarget;

    public ObservableCollection<CloseBlockerDto> Blockers { get; } = new();
    public ObservableCollection<BlockerRow> BlockerRows { get; } = new();
    public ObservableCollection<ChecklistItemStatusDto> Checklist { get; } = new();

    /// <summary>Raised when a blocker's button is for the till itself (a pending transfer, a pickup nobody paid): the till opens its order
    /// lookup on what is pending. Anything else opens another screen through the session.</summary>
    public event Action<string>? PendingRequested;

    /// <summary>Owner, 2026-12-02: the button beside what keeps the day open - opens the screen that resolves it and leaves this dialog.</summary>
    [RelayCommand]
    private void ResolveBlocker(BlockerRow? row)
    {
        if (row is not { NavKey: { } key } || IsBusy) return;
        Error = null;
        if (key == "cashier" && row.Intent is { } intent)
        {
            Close();
            PendingRequested?.Invoke(intent);
            return;
        }
        if (_session.NavigateToScreen is null || !_session.NavigateToScreen(key, row.Intent)) { Error = BlockerRow.CannotOpen; return; }
        Close();
    }

    public bool IsOpen => Mode is not null;
    public bool IsCloseMode => Mode == "close";
    public bool IsReopenMode => Mode == "reopen";
    public bool HasBlockers => Blockers.Count > 0;
    public bool HasChecklist => Checklist.Count > 0;
    public bool OffersReopen => CanReopenDay && ReopenTarget is not null;
    public bool IsUnresolved => _pendingClose is not null || _pendingReopen is not null;
    public bool CanChangeChecklist => !IsBusy && _pendingClose is null;
    public bool CanConfirmClose => !IsBusy && Day is not null && (_pendingClose is not null
        || (Blockers.Count == 0 && Checklist.Where(c => c.Required).All(c => c.Completed)));
    public bool CanConfirmReopen => !IsBusy && ReopenTarget is not null && (_pendingReopen is not null || ReopenReason.Trim().Length > 0);

    public string Title => IsReopenMode
        ? $"إعادة فتح يوم العمل {ReopenTarget?.BusinessDate}"
        : Day is { } d ? $"إغلاق يوم العمل {d.BusinessDate}" : "إغلاق يوم العمل";

    /// <summary>The till's open-shift card was refused: offers the reopen when today's day is the closed one.</summary>
    public async Task FindTodaysClosedDayAsync()
    {
        ReopenTarget = null;
        if (!CanReopenDay) return;
        var current = await _session.Api.GetCurrentBusinessDayAsync();
        if (current.Success) return;   // a day is open: nothing to reopen
        var days = await _session.Api.GetBusinessDaysAsync();
        if (!days.Success || days.Value is null) return;
        var today = BusinessClock.Today().ToString("yyyy-MM-dd");
        ReopenTarget = days.Value.FirstOrDefault(d => d.BusinessDate == today && d.Status.Equals("closed", StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private async Task OpenCloseDayAsync()
    {
        if (!CanCloseDay || IsBusy) return;
        Error = null;
        Mode = "close";
        await RefreshAsync();
    }

    [RelayCommand]
    private void OpenReopenDay()
    {
        if (!OffersReopen || IsBusy) return;
        Error = null;
        ReopenReason = "";
        Mode = "reopen";
    }

    [RelayCommand]
    private void Close()
    {
        if (IsBusy) return;
        // An answer never came back: leaving keeps nothing on disk, so the till says how to check.
        var unresolved = IsUnresolved;
        _pendingClose = null;
        _pendingReopen = null;
        Mode = null;
        if (unresolved) DayChanged?.Invoke("ما وصلش رد من السيرفر. افتح «إغلاق يوم العمل» تاني: لو اليوم اتقفل هيقولك مفيش يوم مفتوح.");
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var day = await _session.Api.GetCurrentBusinessDayAsync();
            if (!day.Success || day.Value is null)
            {
                Day = null;
                Blockers.Clear(); BlockerRows.Clear(); Checklist.Clear(); Notify();
                Error = day.StatusCode == 404 ? "مفيش يوم عمل مفتوح دلوقتي." : day.Error ?? "تعذر تحميل يوم العمل.";
                return;
            }
            Day = day.Value;
            var blockers = await _session.Api.GetCloseBlockersAsync(day.Value.Id);
            if (!blockers.Success || blockers.Value is null) { Error = blockers.Error ?? "تعذر تحميل موانع الإغلاق."; return; }
            var checklist = await _session.Api.GetChecklistAsync(day.Value.Id);
            if (!checklist.Success || checklist.Value is null) { Error = checklist.Error ?? "تعذر تحميل قائمة الإغلاق."; return; }
            Blockers.Clear();
            BlockerRows.Clear();
            // The checklist is shown as its own ticks, not again as blockers.
            foreach (var b in blockers.Value.Where(b => b.Code != "CHECKLIST_INCOMPLETE")) { Blockers.Add(b); BlockerRows.Add(BlockerRow.For(b)); }
            Checklist.Clear();
            foreach (var c in checklist.Value.Where(c => c.Phase.Equals("Closing", StringComparison.OrdinalIgnoreCase))) Checklist.Add(c);
            Error = null;
        }
        finally { IsBusy = false; Notify(); }
    }

    [RelayCommand]
    private async Task ToggleChecklistItemAsync(ChecklistItemStatusDto? item)
    {
        if (item is null || Day is null || !CanChangeChecklist) return;
        IsBusy = true;
        try
        {
            var result = await _session.Api.CompleteChecklistItemAsync(
                new CompleteChecklistItemRequest(Day.Id, item.Id, !item.Completed, _session.CurrentUser!.Id));
            if (!result.Success) { Error = result.Error ?? "تعذر تحديث البند."; return; }
        }
        finally { IsBusy = false; }
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task ConfirmCloseDayAsync()
    {
        if (!CanConfirmClose || Day is not { } day) return;
        var request = _pendingClose ?? new CloseBusinessDayRequest($"close-{Guid.NewGuid():N}", day.Id, _session.CurrentUser!.Id, null, null);
        IsBusy = true;
        Error = null;
        var refused = false;
        try
        {
            var result = await _session.Api.CloseBusinessDayAsync(request);
            if (!result.Success || result.Value is null)
            {
                _pendingClose = result.OutcomeUnknown ? request : null;
                refused = !result.OutcomeUnknown;
                Error = result.OutcomeUnknown
                    ? "ما وصلش رد من السيرفر، ومش معروف اليوم اتقفل ولا لأ. دوس «تأكيد إغلاق يوم العمل» تاني علشان نتأكد."
                    : result.Error ?? "تعذر إغلاق يوم العمل.";
                return;
            }
            _pendingClose = null;
            Mode = null;
            DayChanged?.Invoke($"اتقفل يوم العمل {result.Value.BusinessDate}.");
        }
        finally { IsBusy = false; Notify(); }
        if (refused)
        {
            // Show what now keeps it open, under the server's own refusal.
            var why = Error;
            await RefreshAsync();
            Error ??= why;
        }
    }

    [RelayCommand]
    private async Task ConfirmReopenDayAsync()
    {
        if (!CanConfirmReopen || ReopenTarget is not { } day) return;
        var request = _pendingReopen ?? new ReopenBusinessDayRequest($"reopen-{Guid.NewGuid():N}", day.Id, ReopenReason.Trim(), _session.CurrentUser!.Id, null, null);
        IsBusy = true;
        Error = null;
        try
        {
            var result = await _session.Api.ReopenBusinessDayAsync(request);
            if (!result.Success || result.Value is null)
            {
                _pendingReopen = result.OutcomeUnknown ? request : null;
                Error = result.OutcomeUnknown
                    ? "ما وصلش رد من السيرفر، ومش معروف اليوم اتفتح ولا لأ. دوس «تأكيد إعادة الفتح» تاني علشان نتأكد."
                    : result.Error ?? "تعذر إعادة فتح يوم العمل.";
                return;
            }
            _pendingReopen = null;
            ReopenTarget = null;
            Mode = null;
            DayChanged?.Invoke($"اتفتح يوم العمل {result.Value.BusinessDate} تاني. افتح ورديتك.");
        }
        finally { IsBusy = false; Notify(); }
    }

    /// <summary>Another user logged in at this till: what it offers follows their permissions.</summary>
    public void RefreshPermissions()
    {
        ReopenTarget = null;
        OnPropertyChanged(nameof(CanCloseDay)); OnPropertyChanged(nameof(CanReopenDay)); OnPropertyChanged(nameof(OffersReopen));
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(HasBlockers)); OnPropertyChanged(nameof(HasChecklist));
        OnPropertyChanged(nameof(CanConfirmClose)); OnPropertyChanged(nameof(CanConfirmReopen));
        OnPropertyChanged(nameof(CanChangeChecklist)); OnPropertyChanged(nameof(IsUnresolved));
    }
}
