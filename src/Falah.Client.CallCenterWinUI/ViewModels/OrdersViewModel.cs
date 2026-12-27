using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Orders;
using Falah.Client.Ordering;
using Falah.Client.CallCenterWinUI.Services;

namespace Falah.Client.CallCenterWinUI.ViewModels;

/// <summary>
/// Ported from Falah.Client.CashierWinUI (owner request 2026-11-24: the Call Center manages deliveries too).
///
/// Order history. Scope is decided server-side, not here: a user without `orders_view_all` gets
/// only the currently-open shift's orders, and that filtering happens in the endpoint rather than
/// as a client-side slice of a fuller list this screen was never allowed to fetch.
/// </summary>
public partial class OrdersViewModel : ObservableObject
{
    private readonly AppSession _session;

    public OrdersViewModel(AppSession session) => _session = session;

    /// <summary>Another user logged in at this station: what the last one could see is cleared before the new
    /// user's own scope loads, and the date pickers follow the new user's permission.</summary>
    public void RefreshPermissions()
    {
        _all.Clear();
        Orders.Clear();
        SelectedOrder = null;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>The same user's permissions changed (owner, 2026-12-27): only what depends on them; the list stays.</summary>
    public void PermissionsChanged() => OnPropertyChanged(nameof(CanPickDates));

    public ObservableCollection<OrderDetailsDto> Orders { get; } = new();

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _loadError;
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private OrderDetailsDto? _selectedOrder;

    /// <summary>Audit 2026-11-23, F-06: the most rows one load brings back; the screen says when it was reached.</summary>
    public const int PageLimit = 500;

    /// <summary>The Cairo dates shown, for a user who sees every order (today by default). Anyone else sees the
    /// open shift's orders, which the server decides.</summary>
    [ObservableProperty] private DateTimeOffset? _fromDate = CairoToday();
    [ObservableProperty] private DateTimeOffset? _toDate = CairoToday();
    private static DateTimeOffset CairoToday() => new(Falah.Domain.Common.BusinessClock.Today().ToDateTime(TimeOnly.MinValue));
    [ObservableProperty] private bool _isTruncated;
    public bool CanPickDates => _session.HasPermission("orders_view_all");

    private readonly List<OrderDetailsDto> _all = new();

    public bool HasNoOrders => !IsLoading && LoadError is null && Orders.Count == 0;
    public bool IsDetailOpen => SelectedOrder is not null;
    partial void OnSelectedOrderChanged(OrderDetailsDto? value) => OnPropertyChanged(nameof(IsDetailOpen));

    /// <summary>Matches on order number, customer name or phone - the three things someone actually
    /// has in hand when a customer calls back about an order.</summary>
    partial void OnSearchQueryChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        IEnumerable<OrderDetailsDto> source = _all;
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var q = SearchQuery.Trim();
            source = source.Where(o =>
                (o.OrderNumber?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false)
                || (o.CustomerName?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false)
                || (o.CustomerPhone?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false));
        }
        // Owner, 2026-12-27: a row whose order did not change keeps its place on screen; only a changed order's row is replaced.
        CollectionSync.Sync(Orders, CollectionSync.Reuse(Orders, source, CollectionSync.Fingerprint));
        OnPropertyChanged(nameof(HasNoOrders));
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        LoadError = null;
        _generation++;
        try
        {
            var (from, to) = Range();
            var result = await _session.Api.GetOrdersAsync(_session.CurrentUser!.Id, from, to, PageLimit);
            if (!result.Success || result.Value is null)
            {
                LoadError = result.Error ?? "تعذر تحميل الطلبات.";
                return;
            }
            Take(result.Value);
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(HasNoOrders));
        }
    }

    private (DateOnly? From, DateOnly? To) Range()
    {
        if (!CanPickDates) return (null, null);
        var from = DateOnly.FromDateTime((FromDate ?? CairoToday()).Date);
        var to = DateOnly.FromDateTime((ToDate ?? FromDate ?? CairoToday()).Date);
        return to < from ? (to, from) : (from, to);
    }

    private void Take(IReadOnlyList<OrderDetailsDto> orders)
    {
        var fresh = CollectionSync.Reuse(_all, orders, CollectionSync.Fingerprint);
        _all.Clear();
        _all.AddRange(fresh);
        IsTruncated = orders.Count >= PageLimit;
        ApplyFilter();
        // The open order follows its fresh copy; one that left the list stays open as it was.
        if (SelectedOrder is { } open && _all.FirstOrDefault(o => o.Id == open.Id) is { } now) SelectedOrder = now;
    }

    private int _generation;
    private bool _quietReading;

    /// <summary>Owner, 2026-12-27: «الداتا تتحدث دائما تلقائيا بدون ui reload». Read again every minute without the loading state:
    /// the same answer changes nothing on screen, a changed order replaces only its own row, and a failed reading leaves the list
    /// as it is (the next minute tries again). A full load started meanwhile, or other dates picked, wins over this answer.</summary>
    public async Task RefreshQuietlyAsync()
    {
        if (IsLoading || _quietReading || _session.CurrentUser is null) return;
        _quietReading = true;
        try
        {
            var generation = _generation;
            var range = Range();
            var result = await _session.Api.GetOrdersAsync(_session.CurrentUser.Id, range.From, range.To, PageLimit);
            if (IsLoading || generation != _generation || Range() != range || !result.Success || result.Value is null) return;
            Take(result.Value);
        }
        finally { _quietReading = false; }
    }

    [RelayCommand]
    private void OpenOrder(OrderDetailsDto order) => SelectedOrder = order;

    [RelayCommand]
    private void CloseOrder() => SelectedOrder = null;
}
