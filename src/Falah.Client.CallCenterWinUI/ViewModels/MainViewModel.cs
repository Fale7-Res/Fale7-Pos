using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Client.CallCenterWinUI.Services;
using Microsoft.UI.Xaml;

namespace Falah.Client.CallCenterWinUI.ViewModels;

/// <summary>Root view model for the Call Center station: decides Login vs the order-intake screen,
/// owns the persistent app header, and polls server health - same shape as CashierWinUI's own
/// MainViewModel, simplified: three screens (order desk, order history, delivery board) and no shift
/// of its own.</summary>
public partial class MainViewModel : ObservableObject
{
    private readonly AppSession _session;
    private readonly DispatcherTimer _healthTimer;
    private readonly DispatcherTimer _queueTimer;
    private readonly DispatcherTimer _permissionTimer;
    private bool _checkingPermissions;
    private bool _queueRefreshing;
    private string? _lastObservedShiftId;
    private string? _pendingSummaryShiftId;
    private bool _stopped;

    [ObservableProperty] private object? _currentView;
    [ObservableProperty] private bool _isOnline = true;
    [ObservableProperty] private bool _isLoggedIn;
    [ObservableProperty] private bool _isCloseBlocked;
    [ObservableProperty] private string _queueBadgeText = "";
    [ObservableProperty] private bool _queueHasOverdue;
    [ObservableProperty] private bool _isCallCenterSummaryOpen;
    [ObservableProperty] private string _callCenterSummaryMessage = "";

    /// <summary>Which screen of the station is shown: "desk" (taking an order), "orders" (order history) or
    /// "delivery" (the dispatch board). Owner request 2026-11-24: the Call Center manages its deliveries too.</summary>
    [ObservableProperty] private string _section = "desk";

    /// <summary>The board's actions are delivery_manage on the server; without it the tab is not offered.</summary>
    public bool CanSeeDelivery => _session.HasPermission("delivery_manage");

    [RelayCommand]
    private void Navigate(string section)
    {
        if (!IsLoggedIn) return;
        switch (section)
        {
            case "orders":
                var orders = _session.OrderHistory;
                orders.RefreshPermissions();
                Section = section;
                CurrentView = orders;
                _ = orders.LoadAsync();
                break;
            case "delivery" when CanSeeDelivery:
                var board = _session.DeliveryBoard;
                board.RefreshPermissions();
                Section = section;
                CurrentView = board;
                _ = board.LoadAsync();
                break;
            default:
                Section = "desk";
                CurrentView = _session.GetOrderDesk(Header);
                break;
        }
    }

    public HeaderViewModel Header { get; }

    public MainViewModel(AppSession? session = null)
    {
        _session = session ?? new AppSession();
        Header = new HeaderViewModel(_session);
        ShowLogin(RetainedRequestStorage.Current?.RecoveryError);

        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _healthTimer.Tick += async (_, _) => await CheckHealthNowAsync();
        _healthTimer.Start();
        _queueTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _queueTimer.Tick += async (_, _) => await RefreshQueueBadgeAsync();
        _queueTimer.Start();
        _permissionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _permissionTimer.Tick += async (_, _) =>
        {
            await RefreshPermissionsAsync();
            // Owner, 2026-12-27: the open order history is read again every minute, changing only the rows that changed.
            if (IsLoggedIn && Section == "orders" && ReferenceEquals(CurrentView, _session.OrderHistory))
                await _session.OrderHistory.RefreshQuietlyAsync();
        };
        _permissionTimer.Start();
        _ = CheckHealthNowAsync();
    }

    private async Task CheckHealthNowAsync()
    {
        var online = await _session.Api.PingHealthAsync();
        if (!_stopped) IsOnline = online;
    }

    public bool TryClose()
    {
        IsCloseBlocked = _session.HasUnresolvedOperation;
        return !IsCloseBlocked;
    }

    public void Stop()
    {
        _stopped = true;
        _healthTimer.Stop();
        _queueTimer.Stop();
        _permissionTimer.Stop();
        Header.Stop();
    }

    private async Task RefreshQueueBadgeAsync()
    {
        if (!IsLoggedIn || _queueRefreshing) return;
        _queueRefreshing = true;
        try
        {
            var priorShiftId = _lastObservedShiftId ?? _session.ShiftId;
            var shiftOpen = await _session.RefreshCurrentShiftAsync();
            var currentShiftId = _session.ShiftId;
            if (CurrentView is CallCenterViewModel desk)
            {
                desk.IsShiftOpen = shiftOpen;
                if (!shiftOpen) desk.ShiftError = "لا توجد وردية مفتوحة حاليا - لا يمكن تسجيل طلبات حتى يفتح الكاشير ورديته.";
                else desk.ShiftError = null;
            }
            if (priorShiftId is not null && priorShiftId != currentShiftId) _pendingSummaryShiftId = priorShiftId;
            if (currentShiftId is not null) _lastObservedShiftId = currentShiftId;
            if (_pendingSummaryShiftId is { } closedShiftId && _session.CurrentUser is { } user)
            {
                var summary = await _session.Api.GetCallCenterShiftSummaryAsync(closedShiftId, user.Id);
                if (summary.Success && summary.Value is { } s)
                {
                    CallCenterSummaryMessage = $"{s.OrderCount} طلب · توصيل {s.DeliveryOrderCount} · استلام {s.PickupOrderCount} · ملغي {s.CancelledOrderCount} · قيمة الطلبات المسجلة {CashInput.Display(s.RegisteredOrderValuePiastres)} ج (قبل المرتجعات والتسويات).";
                    IsCallCenterSummaryOpen = true;
                    _pendingSummaryShiftId = null;
                    _lastObservedShiftId = currentShiftId;
                }
            }
            if (!CanSeeDelivery) return;
            var result = await _session.Api.GetOrderQueueAsync();
            if (!result.Success || result.Value is null) return;
            var rows = result.Value;
            QueueBadgeText = rows.Count > 99 ? "99+" : rows.Count.ToString();
            var now = DateTimeOffset.UtcNow;
            QueueHasOverdue = rows.Any(q => now - q.CreatedAtUtc >= TimeSpan.FromMinutes(30)
                && (q.OrderType == "delivery" && q.Stage is "new" or "preparing" or "ready" or "out"
                    || q.OrderType == "pickup" && q.Stage is "new" or "preparing"));
        }
        finally { _queueRefreshing = false; }
    }

    /// <summary>Owner request 2026-11-27: the log says which screen the station was on when something failed.</summary>
    partial void OnCurrentViewChanged(object? value) =>
        Falah.Client.Diagnostics.ClientLog.Write("INFO", $"screen: {value?.GetType().Name.Replace("ViewModel", "") ?? "none"}");

    [RelayCommand]
    private void Lock()
    {
        if (_session.HasUnresolvedOperation) return;
        var open = _session.CurrentOrderDesk?.UnregisteredOrders() ?? Array.Empty<string>();
        if (open.Count > 0) { LockQuestion = DescribeUnregistered(open); IsLockQuestionOpen = true; return; }
        LockNow();
    }

    private void LockNow()
    {
        IsLockQuestionOpen = false;
        // The last «اتسجل الطلب» card belongs to the call it was for, not to the next user.
        _session.CurrentOrderDesk?.ForgetLastConfirmation();
        // Review 2026-11-28: nothing the last user typed - a dialog, a manager's PIN - waits for the next one.
        _session.DeliveryBoard.ClearForNextUser();
        ShowLogin();
    }

    /// <summary>Owner, 2026-12-27 (choice ج): an order typed and never registered stayed in its basket and came back at the next
    /// sign-in. «قفل» now asks first when a basket holds one - «امسح واقفل» empties every basket, «رجوع» keeps it.</summary>
    [ObservableProperty] private bool _isLockQuestionOpen;
    [ObservableProperty] private string _lockQuestion = "";

    /// <summary>Owner, 2026-12-27: «لما بغير الصلاحيات مش بتتحدث». Asked about once a minute. Nothing on screen is touched when the
    /// permissions are the same; when they changed, the delivery tab and the buttons that depend on them follow, and the board goes
    /// back to the order desk when its permission was taken. Never while an operation is in flight or unresolved: the next tick asks.</summary>
    public async Task RefreshPermissionsAsync()
    {
        if (!IsLoggedIn || _checkingPermissions || IsLockQuestionOpen || _session.HasUnresolvedOperation) return;
        var who = _session.CurrentUser?.Id;
        _checkingPermissions = true;
        try
        {
            var result = await _session.Api.GetCurrentUserAsync();
            if (!result.Success || result.Value is null || !IsLoggedIn || _session.CurrentUser?.Id != who || _session.HasUnresolvedOperation) return;
            if (!_session.ApplyCurrentUser(result.Value)) return;
            Falah.Client.Diagnostics.ClientLog.Write("INFO", $"permissions changed: {string.Join(",", result.Value.Permissions)}");
            if (!_session.HasPermission("pos"))
            {
                _session.DeliveryBoard.ClearForNextUser();
                ShowLogin("صلاحياتك اتغيّرت: الحساب ده مبقاش يقدر يسجّل طلبات في مركز الاتصال.");
                return;
            }
            Header.Refresh();
            _session.DeliveryBoard.RefreshPermissions();
            _session.OrderHistory.PermissionsChanged();
            _session.CurrentOrderDesk?.PermissionsChanged();
            OnPropertyChanged(nameof(CanSeeDelivery));
            if (Section == "delivery" && !CanSeeDelivery) Navigate("desk");
        }
        finally { _checkingPermissions = false; }
    }

    [RelayCommand]
    private void CancelLock() => IsLockQuestionOpen = false;

    [RelayCommand]
    private void DiscardAndLock()
    {
        IsLockQuestionOpen = false;
        if (_session.HasUnresolvedOperation) return;
        // Review 2026-12-27: an order that could not be emptied (a window still open on it) must not be locked away and come back.
        if (_session.CurrentOrderDesk is { } desk && !desk.DiscardUnregisteredOrders())
        {
            LockQuestion = "فيه عنوان بيتعدّل أو بيتحفظ. اقفلها الأول وبعدين دوس «قفل» تاني.";
            IsLockQuestionOpen = true;
            return;
        }
        LockNow();
    }

    private static string DescribeUnregistered(IReadOnlyList<string> orders) =>
        "فيه أوردر مش متسجّل:\n" + string.Join("\n", orders) + "\nلو قفلت هيتمسح. تمسحه وتقفل؟";

    private void ShowLogin(string? errorMessage = null)
    {
        IsLoggedIn = false;
        Section = "desk";
        var vm = new LoginViewModel(_session) { ErrorMessage = errorMessage };
        vm.LoggedIn += OnLoggedIn;
        CurrentView = vm;
    }

    /// <summary>Checkout requires the CashierId user (here, whoever is staffing this station) to
    /// hold "pos" - see CheckoutOrderHandler's own unconditional gate. Gating station access on the
    /// same permission means anyone let past this login can actually complete the orders they take;
    /// no separate "call_center" permission is invented for a check the backend already makes.</summary>
    private async void OnLoggedIn()
    {
        if (RetainedRequestStorage.Current?.RecoveryError is { } recoveryError) { ShowLogin(recoveryError); return; }
        if (!_session.HasPermission("pos"))
        {
            ShowLogin("هذا الحساب لا يملك صلاحية تسجيل الطلبات، ولا يمكن استخدامه في محطة مركز الاتصال.");
            return;
        }

        Header.Refresh();
        // Built at every login, before anything else: a delivery command an earlier run left unanswered is read
        // back from disk here, and until it is retried the station cannot be locked.
        _session.DeliveryBoard.RefreshPermissions();   // whether a kept command blocks the station follows this user
        OnPropertyChanged(nameof(CanSeeDelivery));
        _ = RefreshQueueBadgeAsync();
        Section = "desk";
        IsLoggedIn = true;
        if (_session.CurrentUser is { } user)
            Falah.Client.Diagnostics.ClientLog.Write("INFO", $"signed in: {user.Name} ({user.Id}, {user.Role})");
        var vm = _session.GetOrderDesk(Header);
        CurrentView = vm;
        // async void (an event handler): anything that escaped InitializeAsync used to close the whole
        // call-center app at login. The desk stays open and the operator is told (audit 2026-11-18).
        try
        {
            await vm.InitializeAsync();
            _lastObservedShiftId = _session.ShiftId;
        }
        catch (Exception ex)
        {
            Falah.Client.Diagnostics.CrashLog.Write(System.IO.Path.Combine(Services.FileRetainedRequestStore.DataRoot(), "logs"),
                "callcenter", ex, "order desk start-up");
            Falah.Client.Diagnostics.ClientLog.WriteException("order desk start-up", ex);
            vm.ShiftError = "تعذر تحميل بيانات المحطة. تحقق من الاتصال ثم اضغط تحديث.";
        }
    }
}
