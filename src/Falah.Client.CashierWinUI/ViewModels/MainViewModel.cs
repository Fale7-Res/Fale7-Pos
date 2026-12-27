using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Client.CashierWinUI.Services;
using Microsoft.UI.Xaml;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>Root view model: decides Login vs Cashier, owns the persistent app header, and polls
/// the server's health so an Online/Offline indicator is always honest - if the Host's server
/// process is unreachable, this client must say so plainly rather than let the cashier discover it
/// only when a payment fails.</summary>
public partial class MainViewModel : ObservableObject
{
    private readonly AppSession _session;
    private readonly DispatcherTimer _healthTimer;
    private bool _stopped;

    [ObservableProperty] private object? _currentView;
    [ObservableProperty] private bool _isOnline = true;
    [ObservableProperty] private bool _isLoggedIn;
    [ObservableProperty] private bool _isCloseBlocked;

    public HeaderViewModel Header { get; }
    private readonly DispatcherTimer _permissionTimer;
    private bool _checkingPermissions;

    public MainViewModel(AppSession? session = null)
    {
        _session = session ?? new AppSession();
        Header = new HeaderViewModel(_session);
        ShowLogin();

        RecoveredOperationsNotice = DescribeRecoveredOperations();
        _session.OperationStateChanged += RefreshRecoveredNotice;

        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _healthTimer.Tick += async (_, _) => await CheckHealthNowAsync();
        _healthTimer.Start();
        _permissionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _permissionTimer.Tick += async (_, _) => await RefreshPermissionsAsync();
        _permissionTimer.Start();
        _ = CheckHealthNowAsync();
    }

    /// <summary>Operations whose outcome was still unknown when this station last stopped. They are
    /// surfaced, never re-sent on their own: the screen that submitted one recovers the exact request
    /// and its own retry re-sends those same bytes, which is the only safe way to ask the server what
    /// actually happened.</summary>
    [ObservableProperty] private string? _recoveredOperationsNotice;

    /// <summary>Where the operator finds the operation - the screen, never the storage key
    /// ("treasury.action"), which said nothing to the person reading it.</summary>
    private static string ScreenOf(string ownerKey) => ownerKey.Split('.')[0] switch
    {
        "cashier" => "نقطة البيع",
        "treasury" => "الخزينة",
        "delivery" => "قائمة الانتظار",
        "employees" => "الموظفون",
        "payroll" => "الرواتب",
        "purchasing" => "المشتريات",
        "inventory" => "المخزون",
        "attendance" => "الحضور والانصراف",
        "backup" => "النسخ الاحتياطي",
        "business-day" or "controlcenter" => "مركز التحكم بيوم العمل",
        "menu" => "القائمة والتسعير",
        "users" => "المستخدمون والصلاحيات",
        "shifts" => "الشيفتات",
        _ => "إحدى شاشات الإدارة",
    };

    private static string? DescribeRecoveredOperations()
    {
        if (RetainedRequestStorage.Current?.RecoveryError is { } protectionError) return protectionError;
        var records = RetainedRequestStorage.Current?.List();
        if (records is null || records.Count == 0) return null;
        var oldest = records.Min(r => r.SavedAtUtc).ToLocalTime();
        var names = string.Join("، ", records.Select(r => ScreenOf(r.OwnerKey)).Distinct());
        return records.Count == 1
            ? $"عملية واحدة لم تُحسم نتيجتها قبل إغلاق البرنامج ({names}، منذ {oldest:yyyy/MM/dd HH:mm}). افتح شاشتها واضغط زر التحقق لمعرفة ما إذا كانت قد نُفِّذت."
            : $"{records.Count} عمليات لم تُحسم نتيجتها قبل إغلاق البرنامج ({names}، أقدمها {oldest:yyyy/MM/dd HH:mm}). افتح شاشة كل منها واضغط زر التحقق لمعرفة ما إذا كانت قد نُفِّذت.";
    }

    [RelayCommand]
    private void DismissRecoveredNotice() => RecoveredOperationsNotice = null;

    /// <summary>The notice described the store at startup. Once a screen resolves a recovered operation
    /// its record leaves the store, and a notice still claiming it is unresolved would send the operator
    /// looking for nothing. Only ever narrows or clears the notice - a dismissed one stays dismissed.</summary>
    private void RefreshRecoveredNotice()
    {
        if (RecoveredOperationsNotice is not null) RecoveredOperationsNotice = DescribeRecoveredOperations();
    }

    /// <summary>One check at a time (audit 2026-11-18): the timer fires every 5 s and a ping can wait the
    /// full 10 s request timeout, so with the server unreachable the checks used to pile up.</summary>
    private bool _checkingHealth;

    private async Task CheckHealthNowAsync()
    {
        if (_checkingHealth) return;
        _checkingHealth = true;
        try
        {
            var online = await _session.Api.PingHealthAsync();
            if (!_stopped) IsOnline = online;
        }
        finally { _checkingHealth = false; }
    }

    public bool TryClose()
    {
        IsCloseBlocked = _session.HasUnresolvedOperation;
        return !IsCloseBlocked;
    }

    public void Stop()
    {
        _stopped = true;
        _session.OperationStateChanged -= RefreshRecoveredNotice;
        _healthTimer.Stop();
        _permissionTimer.Stop();
        Header.Stop();
    }

    /// <summary>Matches the reference app's "قفل" button: returns to the PIN screen without
    /// ending the shift or clearing anything server-side - a different person can unlock with
    /// their own PIN, or the same person can resume.</summary>
    [RelayCommand]
    private void Lock()
    {
        if (_session.HasUnresolvedOperation) return;
        var open = _session.CurrentCashier?.UnregisteredOrders() ?? Array.Empty<string>();
        if (open.Count > 0) { LockQuestion = DescribeUnregistered(open); IsLockQuestionOpen = true; return; }
        LockNow();
    }

    private void LockNow()
    {
        IsLockQuestionOpen = false;
        // The last sale's card belongs to that customer, not to the next user (an electronic payment still to confirm stays).
        _session.CurrentCashier?.ForgetLastConfirmation();
        ShowLogin();
    }

    /// <summary>Owner, 2026-12-27 (choice ج): an order typed and never registered stayed in its basket and came back at the next
    /// sign-in. «قفل» now asks first when a basket holds one - «امسح واقفل» empties every basket, «رجوع» keeps it.</summary>
    [ObservableProperty] private bool _isLockQuestionOpen;
    [ObservableProperty] private string _lockQuestion = "";

    /// <summary>Owner, 2026-12-27: «لما بغير الصلاحيات مش بتتحدث». Asked about once a minute. Nothing on screen is touched when the
    /// permissions are the same. When they changed: the bar gains or loses its screens (a screen whose permission was taken goes back
    /// to the first one), a cashier given a management screen gets the bar on the same order, one left with only «pos» goes back
    /// to the plain till, and one left with nothing goes to the PIN screen with the reason. Never while an operation is in flight,
    /// unresolved or a payment is open: the next tick asks.</summary>
    public async Task RefreshPermissionsAsync()
    {
        if (!IsLoggedIn || _checkingPermissions || IsLockQuestionOpen || !CanChangeScreen()) return;
        var who = _session.CurrentUser?.Id;
        _checkingPermissions = true;
        try
        {
            var result = await _session.Api.GetCurrentUserAsync();
            if (!result.Success || result.Value is null || !IsLoggedIn || _session.CurrentUser?.Id != who || !CanChangeScreen()) return;
            if (!_session.ApplyCurrentUser(result.Value)) return;
            Falah.Client.Diagnostics.ClientLog.Write("INFO", $"permissions changed: {string.Join(",", result.Value.Permissions)}");
            Header.Refresh();
            _session.CurrentCashier?.PermissionsChanged();
            var management = HasAnyManagementPermission();
            if (!management && !_session.HasPermission("pos"))
            {
                ShowLogin();
                if (CurrentView is LoginViewModel login) login.ErrorMessage = "صلاحياتك اتغيّرت: الحساب ده مبقاش له شاشات على الجهاز ده.";
                return;
            }
            switch (CurrentView)
            {
                case ShellViewModel shell when management:
                    shell.ApplyPermissions();
                    break;
                case ShellViewModel:
                    CurrentView = CreateCashier();
                    break;
                case CashierViewModel when management:
                    CurrentView = new ShellViewModel(_session, Header, startAt: "cashier");
                    break;
            }
        }
        finally { _checkingPermissions = false; }
    }

    private bool CanChangeScreen() => !_session.HasUnresolvedOperation && _session.CurrentCashier?.IsCheckoutOpen != true;

    [RelayCommand]
    private void CancelLock() => IsLockQuestionOpen = false;

    [RelayCommand]
    private void DiscardAndLock()
    {
        IsLockQuestionOpen = false;
        if (_session.HasUnresolvedOperation) return;
        // Review 2026-12-27: an order that could not be emptied (a window still open on it) must not be locked away and come back.
        if (_session.CurrentCashier is { } desk && !desk.DiscardUnregisteredOrders())
        {
            LockQuestion = "فيه نافذة دفع مفتوحة. اقفلها الأول وبعدين دوس «قفل» تاني.";
            IsLockQuestionOpen = true;
            return;
        }
        LockNow();
    }

    private static string DescribeUnregistered(IReadOnlyList<string> orders) =>
        "فيه أوردر مش متسجّل:\n" + string.Join("\n", orders) + "\nلو قفلت هيتمسح. تمسحه وتقفل؟";

    /// <summary>Owner request 2026-11-27: the log says which screen the station was on when something failed.</summary>
    partial void OnCurrentViewChanged(object? value) =>
        Falah.Client.Diagnostics.ClientLog.Write("INFO", $"screen: {value?.GetType().Name.Replace("ViewModel", "") ?? "none"}");

    private void ShowLogin()
    {
        IsLoggedIn = false;
        var vm = new LoginViewModel(_session);
        vm.LoggedIn += ShowMain;
        CurrentView = vm;
    }

    /// <summary>Routes a freshly-logged-in user to the fast, chrome-free Cashier screen if "pos" is
    /// all they hold, or to the role-adaptive management shell if they hold at least one permission
    /// a management module gates on - a pure cashier's touch-terminal workflow must stay exactly as
    /// fast as it was before the shell existed, so it never even constructs a NavigationView for
    /// that user. The shell itself still exposes "الكاشير" as its first nav entry, so anyone who does
    /// see the shell can always reach the same POS screen from inside it.</summary>
    private void ShowMain()
    {
        if (RetainedRequestStorage.Current?.RecoveryError is { } recoveryError)
        {
            ShowLogin();
            if (CurrentView is LoginViewModel login) login.ErrorMessage = recoveryError;
            return;
        }
        Header.Refresh();
        IsLoggedIn = true;
        if (_session.CurrentUser is { } user)
            Falah.Client.Diagnostics.ClientLog.Write("INFO", $"signed in: {user.Name} ({user.Id}, {user.Role})");
        CurrentView = HasAnyManagementPermission() || !_session.HasPermission("pos")
            ? new ShellViewModel(_session, Header)
            : CreateCashier();
        _ = LoadCurrentShiftAsync();
    }

    /// <summary>The header's shift pill must be true on every screen, not only after the POS screen
    /// has loaded: a manager landing on the dashboard was told "مغلق" while a shift was open. A
    /// failed read leaves what the session already knew rather than claiming the shift is closed.</summary>
    private async Task LoadCurrentShiftAsync()
    {
        try
        {
            var shift = await _session.Api.GetCurrentShiftAsync();
            if (!shift.Success && shift.StatusCode != 404) return;
            _session.ShiftId = shift.Value?.ShiftId;
            _session.ShiftName = shift.Value?.ShiftName;
            Header.Refresh();
        }
        catch (Exception ex)
        {
            // The POS screen and the next login read it again.
            Falah.Client.Diagnostics.ClientLog.WriteException("reading the current shift after sign-in", ex, "WARN");
        }
    }

    private bool HasAnyManagementPermission() =>
        ShellManagementPermissions.Any(_session.HasPermission);

    private static readonly string[] ShellManagementPermissions =
    {
        "orders_view_all", "delivery_manage", "reports_view", "treasury_manage", "inventory_manage",
        "purchasing_manage", "suppliers_manage", "employees_manage", "attendance_manage",
        "employees_ledger", "payroll_approve", "payroll_pay", "menu_manage", "users_manage", "audit_view", "control_center",
        "backup_manage", "settings_manage",
        // Added for the new Shifts management screen: a supervisor holding ONLY shifts_manage (no
        // other management permission) must still reach the shell to see it - without this they
        // would have a nav entry gated on a permission the shell itself would never let them in for.
        "shifts_manage", "all",
    };

    private CashierViewModel CreateCashier()
    {
        var vm = _session.GetCashier(Header);
        _ = vm.InitializeAsync();
        return vm;
    }
}
