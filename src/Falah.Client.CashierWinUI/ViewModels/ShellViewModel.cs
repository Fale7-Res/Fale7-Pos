using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Client.CashierWinUI.Services;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>Root of the role-adaptive management shell (Reports, Delivery, Inventory, Purchasing,
/// Employees, Users/Audit, Menu, Settings, Backup, Control Center, plus a "الكاشير" entry back into
/// the fast POS workflow). MainViewModel routes here for any logged-in user who holds at least one
/// permission beyond plain "pos" - a pure cashier never sees this shell at all and goes straight to
/// CashierViewModel, keeping the touch-terminal workflow exactly as fast as before this shell
/// existed. Every nav entry is filtered by AppSession.HasPermission before it is ever added, so
/// "do not expose screens users do not have permission to access" holds by construction rather than
/// by a visibility binding a future edit could forget.</summary>
public partial class ShellViewModel : ObservableObject
{
    private readonly AppSession _session;
    private readonly HeaderViewModel _header;

    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private ShellNavItem? _selectedItem;
    [ObservableProperty] private string _queueBadgeText = "";
    [ObservableProperty] private bool _queueHasOverdue;
    [ObservableProperty] private string _stockBadgeText = "";
    private bool _stockBadgeLoading;
    private bool _queueBadgeLoading;

    public ObservableCollection<ShellNavItem> NavItems { get; } = new();

    /// <summary>The same entries arranged for a top bar. Built after filtering, so a group with no
    /// permitted children is never created.</summary>
    public ObservableCollection<ShellNavGroup> NavGroups { get; } = new();

    /// <summary>Exposes the same header view model the persistent app-bar already uses (restaurant
    /// identity, clock, shift status) so the pane's own branding block shows the identical, real
    /// identity rather than a second hardcoded copy.</summary>
    public HeaderViewModel Header => _header;
    public ManagementRecovery Recovery => _session.Recovery;

    public async Task RefreshQueueBadgeAsync()
    {
        // The server answers the queue only to «pos» / «delivery_manage»: for anyone else every 30-second tick was a refusal (audit 2026-12-02).
        if (!_session.HasPermission("pos") && !_session.HasPermission("delivery_manage")) return;
        if (_queueBadgeLoading) return;
        _queueBadgeLoading = true;
        try
        {
            var result = await _session.Api.GetOrderQueueAsync();
            if (!result.Success || result.Value is null) return;
            var rows = result.Value;
            QueueBadgeText = rows.Count > 99 ? "99+" : rows.Count.ToString();
            var now = DateTimeOffset.UtcNow;
            QueueHasOverdue = rows.Any(q => now - q.CreatedAtUtc >= TimeSpan.FromMinutes(30)
                && (q.OrderType == "delivery" && q.Stage is "new" or "preparing" or "ready" or "out"
                    || q.OrderType == "pickup" && q.Stage is "new" or "preparing"));
        }
        finally { _queueBadgeLoading = false; }
    }

    /// <summary>How many stock items are at or under their minimum - the same rule as the stock screen, read from the same
    /// list. Empty when none is, so the bar carries a number only when there is something to buy.</summary>
    public async Task RefreshStockBadgeAsync()
    {
        if (!NavItems.Any(i => i.Key == "inventory") || _stockBadgeLoading) return;
        _stockBadgeLoading = true;
        try
        {
            var result = await _session.Api.GetInventoryItemsAsync();
            if (!result.Success || result.Value is null) return;
            var low = result.Value.Count(i => i.Active && i.IsLowStock);
            StockBadgeText = low == 0 ? "" : low > 99 ? "99+" : low.ToString();
        }
        finally { _stockBadgeLoading = false; }
    }

    partial void OnQueueBadgeTextChanged(string value) => ShareBadges();
    partial void OnQueueHasOverdueChanged(bool value) => ShareBadges();
    partial void OnStockBadgeTextChanged(string value) => ShareBadges();

    /// <summary>The dashboard's shortcuts show the bar's own numbers, so the two can never disagree.</summary>
    private void ShareBadges() => (CurrentPage as OwnerDashboardViewModel)?.ShowBadges(QueueBadgeText, QueueHasOverdue, StockBadgeText);

    /// <param name="startAt">The screen to open first (owner, 2026-12-27: a cashier given a management screen stays on the till).</param>
    public ShellViewModel(AppSession session, HeaderViewModel header, string? startAt = null)
    {
        _session = session;
        _header = header;
        _session.NavigateToScreen = NavigateWithIntent;

        foreach (var candidate in AllCandidates().Where(IsAllowed)) NavItems.Add(candidate);

        BuildGroups();

        if (NavItems.Count > 0)
            Navigate(NavItems.FirstOrDefault(i => i.Key == startAt) ?? NavItems[0]);
    }

    private bool IsAllowed(ShellNavItem candidate) =>
        candidate.Permission is null || _session.HasPermission(candidate.Permission) ||
        candidate.Key == "payroll" && (_session.HasPermission("payroll_approve") || _session.HasPermission("payroll_pay")) ||
        candidate.Key == "shifts" && _session.HasPermission("reports_view") ||
        candidate.Key == "treasury" && _session.HasPermission("treasury_manage") ||
        // Workflow redesign (owner, 2026-11-24): the order queue is the till's too - a cashier hands pickups
        // over and follows deliveries there; dispatch actions stay delivery_manage on the server.
        candidate.Key == "delivery" && _session.HasPermission("pos");

    /// <summary>Owner, 2026-12-27: the order history and the owner dashboard are read again every minute while open, without the
    /// loading state, changing only the rows and cards that changed.</summary>
    public Task RefreshPageQuietlyAsync() => CurrentPage switch
    {
        OrdersViewModel orders => orders.RefreshQuietlyAsync(),
        OwnerDashboardViewModel dashboard => dashboard.RefreshQuietlyAsync(),
        _ => Task.CompletedTask,
    };

    /// <summary>Owner, 2026-12-27: the same user's permissions changed. The bar keeps every entry still allowed (the same objects,
    /// so they are not redrawn), loses the ones taken and gains the ones given; the open screen stays unless its own entry went,
    /// and then the first screen opens.</summary>
    public void ApplyPermissions()
    {
        var fresh = Falah.Client.Ordering.CollectionSync.Reuse(NavItems, AllCandidates().Where(IsAllowed), i => i.Key);
        if (fresh.Select(i => i.Key).SequenceEqual(NavItems.Select(i => i.Key))) return;
        Falah.Client.Ordering.CollectionSync.Sync(NavItems, fresh);
        BuildGroups();
        if (SelectedItem is not null && NavItems.Contains(SelectedItem)) return;
        if (NavItems.Count > 0) Navigate(NavItems[0]);
        else { SelectedItem = null; CurrentPage = null; }
    }

    /// <summary>Related screens travel together so twenty-two of them fit one row. The order is the
    /// order of a working day - what happened, then what is sold, then what it cost, then who did
    /// it - not alphabetical and not the order the modules were built in.</summary>
    private static readonly (string Key, string Label, string[] Members)[] GroupPlan =
    {
        ("dashboard",  "لوحة المتابعة",     new[] { "dashboard" }),
        ("cashier",    "نقطة البيع",        new[] { "cashier" }),
        ("sales",      "الطلبات والتوصيل",  new[] { "orders", "delivery", "customers" }),
        ("menu",       "القائمة والتسعير",  new[] { "menu", "recipes" }),
        ("stock",      "المخزون",           new[] { "inventory", "waste" }),
        ("buying",     "المشتريات",         new[] { "purchasing", "suppliers" }),
        ("money",      "الخزينة",           new[] { "treasury", "shifts", "financial_control" }),
        ("people",     "الموظفون",          new[] { "employees", "attendance", "payroll" }),
        ("insight",    "التقارير",          new[] { "reports", "daily_statement", "daily_summary", "audit" }),
        ("more",       "المزيد",            new[] { "controlcenter", "printing", "users", "backup", "settings" }),
    };

    private void BuildGroups()
    {
        NavGroups.Clear();
        var placed = new HashSet<string>();
        foreach (var (key, label, members) in GroupPlan)
        {
            var items = members
                .Select(m => NavItems.FirstOrDefault(i => i.Key == m))
                .Where(i => i is not null)
                .Select(i => i!)
                .ToList();
            if (items.Count == 0) continue;
            foreach (var item in items) placed.Add(item.Key);
            NavGroups.Add(new ShellNavGroup(key, items.Count == 1 ? items[0].Label : label, items));
        }

        // Anything the plan does not name still has to be reachable - a screen added later must not
        // silently vanish from the bar because nobody remembered to group it.
        var unplaced = NavItems.Where(i => !placed.Contains(i.Key)).ToList();
        if (unplaced.Count == 0) return;
        var more = NavGroups.FirstOrDefault(g => g.Key == "more");
        if (more is null) NavGroups.Add(new ShellNavGroup("more", "المزيد", unplaced));
        else NavGroups[NavGroups.IndexOf(more)] = more with { Items = more.Items.Concat(unplaced).ToList() };
    }

    /// <summary>The complete module catalog this build's shell knows about - one entry per module
    /// named in the final-product spec. Permission keys are the real PermissionCatalog strings (see
    /// Falah.Domain.Authorization.PermissionCatalog), not invented ones, so gating here matches
    /// exactly what the backend itself would authorize. Nav icons are resolved separately in the
    /// View from Key via NavKeyToGlyphConverter - glyph choice is presentation, not nav state.</summary>
    private static IEnumerable<ShellNavItem> AllCandidates() => new List<ShellNavItem>
    {
        new("dashboard", "لوحة المتابعة", "reports_view"),
        new("cashier", "الكاشير", "pos"),
        // Filtered by an extra OR clause above (same pattern as "shifts"/"payroll"): reports_view
        // covers an owner reading balances/movements, treasury_manage covers a manager who can post
        // deposits/withdrawals/transfers but may not hold reports_view. This entry used to be
        // missing from AllCandidates entirely - the group plan and Navigate() both referenced
        // "treasury", but nothing ever added it to NavItems, so no role could ever open the screen.
        new("treasury", "الخزينة", "reports_view"),
        // Cash flow per account, unconfirmed electronic payments, voids, refunds with their sale's
        // date - the reports the owner checks money against. Same gate as every report.
        new("financial_control", "الرقابة المالية", "reports_view"),
        new("orders", "سجل الطلبات", "orders_view_all"),
        new("delivery", "قائمة الانتظار", "delivery_manage"),
        new("customers", "العملاء", "delivery_manage"),
        new("reports", "التقارير", "reports_view"),
        // The fuller owner statement - keeps daily_summary's own compact sheet unchanged and
        // reachable at its existing nav key (Section 13's option B: a new page alongside it, not a
        // rewrite of it - safer given daily_summary's fields are already relied on elsewhere).
        new("daily_statement", "كشف اليوم", "reports_view"),
        new("daily_summary", "ملخص اليوم", "reports_view"),
        // Filtered by an extra OR clause below (same pattern "payroll" already uses): shifts_manage
        // covers a supervisor who can open/close/approve any shift but holds no other management
        // permission, reports_view covers an owner/manager reading the history table's sales
        // figures. Matches the reference's own two separate sub-gates (canOpenShift/canSeeShiftTotals)
        // collapsed into one nav-level OR - a viewer with neither could see nothing useful here.
        new("shifts", "الشيفتات", "shifts_manage"),
        new("inventory", "المخزون", "inventory_manage"),
        new("recipes", "الوصفات والتكلفة", "menu_manage"),
        new("waste", "الهدر والفاقد", "inventory_manage"),
        new("purchasing", "المشتريات", "purchasing_manage"),
        new("suppliers", "الموردون", "suppliers_manage"),
        new("employees", "الموظفون", "employees_manage"),
        new("attendance", "الحضور والانصراف", "attendance_manage"),
        new("payroll", "الرواتب والأجور اليومية", "employees_ledger"),
        new("menu", "القائمة والتسعير", "menu_manage"),
        new("users", "المستخدمون والصلاحيات", "users_manage"),
        new("audit", "سجل المراجعة", "audit_view"),
        new("controlcenter", "مركز التحكم بيوم العمل", "control_center"),
        new("backup", "النسخ الاحتياطي والاستعادة", "backup_manage"),
        new("settings", "الإعدادات", "settings_manage"),
        new("printing", "الطباعة والأجهزة", "settings_manage"),
    };

    [RelayCommand]
    private void Navigate(ShellNavItem item)
    {
        if (_session.HasUnresolvedOperation || !NavItems.Contains(item)) return;
        Falah.Client.Diagnostics.ClientLog.Write("INFO", $"screen: {item.Key}");
        SelectedItem = item;
        CurrentPage = item.Key switch
        {
            "dashboard" => CreateOwnerDashboard(),
            "cashier" => CreateCashier(),
            "delivery" => CreateDelivery(),
            "reports" => CreateReports(),
            "daily_statement" => CreateDailyStatement(),
            "daily_summary" => CreateDailySummary(),
            "financial_control" => CreateFinancialControl(),
            "inventory" => CreateInventory(),
            "treasury" => CreateTreasury(),
            "shifts" => CreateShifts(),
            "purchasing" or "suppliers" => CreatePurchasing(),
            "recipes" => CreateRecipes(),
            "waste" => CreateWaste(),
            "employees" => CreateEmployees(),
            "attendance" => CreateAttendance(),
            "payroll" => CreatePayroll(),
            "users" => CreateUsers(),
            "audit" => CreateAudit(),
            "menu" => CreateMenu(),
            "settings" => CreateSettings(),
            "backup" => CreateBackup(),
            "controlcenter" => CreateControlCenter(),
            "printing" => CreatePrinting(),
            "orders" => CreateOrders(),
            "customers" => CreateCustomers(),
            _ => new ShellPlaceholderViewModel(item.Label),
        };
    }

    private OrdersViewModel CreateOrders()
    {
        var vm = new OrdersViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private CustomersViewModel CreateCustomers() => new(_session);

    // The constructor's period selection already starts the first load.
    private FinancialControlViewModel CreateFinancialControl() => new(_session);

    private MenuViewModel CreateMenu()
    {
        var vm = new MenuViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private SettingsViewModel CreateSettings()
    {
        var vm = new SettingsViewModel(_session, _header);
        _ = vm.LoadAsync();
        return vm;
    }

    private BackupViewModel CreateBackup()
    {
        var vm = new BackupViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private ControlCenterViewModel CreateControlCenter()
    {
        var vm = new ControlCenterViewModel(_session, NavigateWithIntent);
        _ = vm.LoadAsync();
        return vm;
    }

    private PrintingViewModel CreatePrinting()
    {
        var vm = new PrintingViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private UsersViewModel CreateUsers()
    {
        var vm = new UsersViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private AuditViewModel CreateAudit()
    {
        var vm = new AuditViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private EmployeesViewModel CreateEmployees()
    {
        var vm = new EmployeesViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private AttendanceViewModel CreateAttendance()
    {
        var vm = new AttendanceViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private PayrollViewModel CreatePayroll()
    {
        var vm = new PayrollViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private RecipesViewModel CreateRecipes()
    {
        var vm = new RecipesViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private WasteViewModel CreateWaste()
    {
        var vm = new WasteViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private PurchasingViewModel CreatePurchasing()
    {
        var vm = new PurchasingViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private TreasuryViewModel CreateTreasury()
    {
        var vm = new TreasuryViewModel(_session, NavigateWithIntent);
        _ = vm.LoadAsync();
        return vm;
    }

    private ShiftsViewModel CreateShifts()
    {
        var vm = new ShiftsViewModel(_session, _header);
        _ = vm.LoadAsync();
        return vm;
    }

    private InventoryViewModel CreateInventory()
    {
        var vm = new InventoryViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private OwnerDashboardViewModel CreateOwnerDashboard()
    {
        // An attention row opens the screen that resolves it, using the same nav keys and the same
        // permission filter as the pane - a row for a screen this user cannot open never appears,
        // because that screen is not in NavItems at all.
        var vm = new OwnerDashboardViewModel(_session, NavigateByKey, NavItems.Select(i => i.Key).ToList());
        vm.ShowBadges(QueueBadgeText, QueueHasOverdue, StockBadgeText);
        _ = vm.LoadAsync();
        return vm;
    }

    private void NavigateByKey(string key) => NavigateWithIntent(key, null);

    /// <summary>Owner, 2026-12-02: opens a screen from a close blocker or a treasury number, and for the till what to show on it (the
    /// pending transfers, the awaiting pickups). False when this user has no such screen - it is not in their navigation at all.</summary>
    private bool NavigateWithIntent(string key, string? intent)
    {
        if (NavItems.FirstOrDefault(i => i.Key == key) is not { } target) return false;
        Navigate(target);
        if (SelectedItem != target) return false;   // refused: an operation is still unresolved
        if (intent is not null && CurrentPage is CashierViewModel cashier) _ = cashier.ShowPendingAsync(intent);
        return true;
    }

    private ReportsViewModel CreateReports()
    {
        var vm = new ReportsViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private DailySummaryViewModel CreateDailySummary()
    {
        var vm = new DailySummaryViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private DailyStatementViewModel CreateDailyStatement()
    {
        var vm = new DailyStatementViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private DeliveryViewModel CreateDelivery()
    {
        var vm = new DeliveryViewModel(_session);
        _ = vm.LoadAsync();
        return vm;
    }

    private CashierViewModel CreateCashier()
    {
        var vm = _session.GetCashier(_header);
        _ = vm.InitializeAsync();
        return vm;
    }
}
